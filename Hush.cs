// Hush.cs - nothing out loud while your AirPods are in your ears.
//   Before PodPC takes the AirPods it waits a second and a half, so that a short "ping" doesn't pull them off the iPhone.
//   In that time the sound used to come out of the speakers, which is the last thing you want in a library. So while the
//   AirPods are worn next to this PC, elsewhere, and would come over by themselves:
//     - the speakers are muted within about 15 ms of any sound starting;
//     - if the AirPods come over, they stay muted until the sound has moved, and then go back to how they were;
//     - if it was only a ping, they're back on right after it (the ping itself isn't heard);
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

    // What to do with speakers that were hushed: 0 wait, 1 on again (it was a ping), 2 on again (nobody is coming: leave this sound alone)
    internal static int HushVerdict(bool taking, bool playing, double since, double takeAfter)
    {
        if (taking) return 0;
        if (!playing && since > 0.7) return 1;
        return since > takeAfter + 2 ? 2 : 0;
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
                    if (!hushArmed || hushed != null || connectMuted != null || hushNotAgain) { Thread.Sleep(hushArmed ? 30 : 120); continue; }
                    if ((DateTime.Now - looked).TotalSeconds > 1) { looked = DateTime.Now; string now = AudioRouting.DefaultRender(); if (now != id || meter == null) { id = now; meter = AudioRouting.Meter(id); } }
                    if (id != null && id != podsEp && AudioRouting.Peak(meter) > threshold) Hush(id);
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
            if (m.Count == 0) { hushNotAgain = true; return; }                          // muted already: nothing to do
            hushed = m; hushAt = DateTime.Now;
            if (!testing) try { System.IO.File.WriteAllLines(MutePath, m); } catch { }
        }
    }

    void HushTick(DateTime now, bool here, bool playing)
    {
        hushArmed = ShouldArm(auto, bt == Bt.Ok, here, yielded, mine != null && mine.AnyInEar, mine == null ? 9999 : (now - mine.At).TotalSeconds, mine != null && mine.OnCall);
        if (!playing && (now - lastSound).TotalSeconds > 3) hushNotAgain = false;
        if (hushed == null) return;
        bool taking = busyAct || TakePending || (now - takeSentAt).TotalSeconds < 12 || (popup != null && popup.Phase == 1) || here;
        int v = HushVerdict(taking, playing, (now - hushAt).TotalSeconds, takeAfter);
        if (v == 0) return;
        if (v == 2) hushNotAgain = true;
        EndHush(v == 1 ? "it was only a short sound" : "the AirPods aren't coming");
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
