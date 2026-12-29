// Hush.cs - nothing out loud while your AirPods are in your ears.
//   Before PodPC takes the AirPods it waits a second and a half, so that a short "ping" doesn't pull them off the iPhone.
//   In that time the sound used to come out of the speakers, which is the last thing you want in a library. So while the
//   AirPods are worn next to this PC, elsewhere, and would come over by themselves:
//     - the speakers are muted beforehand, so there isn't even a blip (muting at the first sound took up to 90 ms);
//     - if the AirPods come over, they stay muted until the sound has moved, and then go back to how they were;
//     - a ping isn't heard; if you turn the speakers up yourself, they're left alone;
//     - if the AirPods don't come, what was playing stays paused.
//   The list of what was muted is on disk (muted.txt), so a crash can't leave the speakers off: it's undone at the next start.
using System;
using System.Collections.Generic;
using System.Threading;

partial class App
{
    volatile bool hushArmed; volatile List<string> hushed; DateTime hushAt = DateTime.MinValue; volatile bool hushNotAgain;
    internal Action<string, bool> muteForTest;
    void Mute(string id, bool on) { if (muteForTest != null) muteForTest(id, on); else AudioRouting.SetMute(id, on); }

    internal static bool ShouldArm(bool auto, bool btOk, bool here, bool yielded, bool worn, double heardAgo, bool onCall)
    { return auto && btOk && !here && !yielded && worn && heardAgo < 10 && !onCall; }

    DateTime hushArmedAt = DateTime.MinValue, hushSeen = DateTime.MinValue, hushSound = DateTime.MinValue, hushLooked = DateTime.MinValue; volatile bool hushLeave; bool quietSpeakers = true;
    // What to do with speakers that were hushed: 0 wait, 1 on again (the AirPods aren't worn here any more), 2 on again (this has
    // been playing for a while and the AirPods aren't coming: leave this sound alone)
    internal static int HushVerdict(bool taking, bool armed, double playingFor, double takeAfter)
    {
        if (taking) return 0;
        if (!armed) return 1;
        return playingFor > takeAfter + 2 ? 2 : 0;
    }

    void StartHush()
    {
        var t = new Thread(() =>
        {
            string id = null; object meter = null; DateTime looked = DateTime.MinValue;
            while (!quitting)
            {
                try
                {
                    if (!hushArmed || hushed != null || connectMuted != null || hushNotAgain || hushLeave) { Thread.Sleep(hushArmed ? 30 : 120); continue; }
                    if ((DateTime.Now - hushArmedAt).TotalSeconds > 1) { string d = AudioRouting.DefaultRender(); if (d != null && d != podsEp) { Hush(d); continue; } }
                    if ((DateTime.Now - looked).TotalSeconds > 1) { looked = DateTime.Now; string now = AudioRouting.DefaultRender(); if (now != id || meter == null) { id = now; meter = AudioRouting.Meter(id); } }
                    if (id != null && id != podsEp && meter != null && AudioRouting.Peak(meter) > threshold) Hush(id);
                }
                catch { meter = null; Thread.Sleep(200); }
                Thread.Sleep(12);
            }
        }) { IsBackground = true, Name = "hush", Priority = ThreadPriority.AboveNormal };
        t.SetApartmentState(ApartmentState.MTA); t.Start();
    }

    void Hush(string first)
    {
        lock (muteLock)
        {
            if (hushed != null || connectMuted != null) return;
            var m = new List<string>();
            if (first != null && (muteForTest != null || !AudioRouting.IsMuted(first))) { Mute(first, true); m.Add(first); }       // the one that's making the sound, at once
            if (muteForTest == null)
                foreach (var id in AudioRouting.ActiveRender()) if (id != podsEp && id != first && !AudioRouting.IsMuted(id)) { Mute(id, true); m.Add(id); }
            if (m.Count == 0) { hushLeave = true; return; }                             // muted already: nothing to do, and nothing to undo later
            hushed = m; hushAt = DateTime.Now;
            if (!testing) try { System.IO.File.WriteAllLines(MutePath, m); } catch { }
            if (!testing && first != null) Log("this PC's speakers are off while you wear your AirPods");
        }
    }

    void HushTick(DateTime now, bool here, bool playing)
    {
        bool was = hushArmed;
        hushArmed = quietSpeakers && !aimed && ShouldArm(auto, bt == Bt.Ok, here, yielded, mine != null && mine.AnyInEar, mine == null ? 9999 : (now - mine.At).TotalSeconds, mine != null && mine.OnCall);
        if (hushArmed && !was) hushArmedAt = now; if (hushArmed) hushSeen = now; else if ((now - hushSeen).TotalSeconds > 3) hushLeave = false;
        if (!playing && (now - lastSound).TotalSeconds > 3) hushNotAgain = false;
        if (!playing) hushSound = DateTime.MinValue; else if (hushSound == DateTime.MinValue) hushSound = now;
        if (hushed == null) return;
        if ((now - hushLooked).TotalSeconds > 1 && muteForTest == null)
        {
            hushLooked = now; var h = hushed;      // turned back on by hand: that's the end of it, until the AirPods are next put in
            if (h != null && h.Count > 0 && (now - hushAt).TotalSeconds > 1 && !AudioRouting.IsMuted(h[0])) { hushLeave = true; EndHush("you turned them on"); return; }
        }
        bool taking = busyAct || TakePending || (now - takeSentAt).TotalSeconds < 12 || (popup != null && popup.Phase == 1) || here;
        int v = HushVerdict(taking, hushArmed || (now - hushSeen).TotalSeconds < 3, hushSound == DateTime.MinValue ? 0 : (now - hushSound).TotalSeconds, takeAfter);
        if (v == 0) return;
        if (v == 2) hushNotAgain = true;
        EndHush(v == 1 ? "you're not wearing the AirPods here" : "the AirPods aren't coming");
    }

    void EndHush(string why)
    {
        List<string> m; lock (muteLock) { m = hushed; hushed = null; if (m == null) return; foreach (var id in m) Mute(id, false); if (!testing) try { System.IO.File.Delete(MutePath); } catch { } }
        Log("speakers on again: " + why);
    }

    // The take has begun: from here on the speakers belong to the connecting mute, which ends when the sound has moved.
    void AdoptHush()
    {
        int gen;
        lock (muteLock)
        {
            if (hushed == null || connectMuted != null) return;
            connectMuted = hushed; hushed = null; gen = ++connectMuteGen;
        }
        Log("speakers kept quiet until the AirPods have the sound");
        if (testing) return;
        ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(15000); lock (muteLock) if (connectMuted == null || connectMuteGen != gen) return; EndConnectMute(); });
    }
}
