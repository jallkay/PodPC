// Comfort.cs - small things that make a shared pair pleasant to live with:
//   - letting go of the AirPods when this PC isn't using them, if they also belong to more than one other Apple device
//   - each pair's volume on this PC, as you left it
//   - "case battery low" and "charged"
//   - squeeze to mute on calls
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

// ---------------------------------------------------------------- a pair's volume on this PC
// When the AirPods come over, Windows may show the volume they had on the iPhone. This puts back what you last had here,
// and then remembers what you change it to.
sealed class VolumeMemory
{
    public float Last = -1;                                  // -1: never heard here
    DateTime since = DateTime.MinValue; float before = -1, seen = -1; int same; int step;

    // here: the sound is on this PC now. Returns true when there's a new volume to remember.
    public bool Tick(DateTime now, bool here, Func<float> get, Action<float> set)
    {
        if (!here) { since = DateTime.MinValue; return false; }
        if (since == DateTime.MinValue) { since = now; step = 0; seen = -1; same = 0; return false; }
        double t = (now - since).TotalSeconds;
        if (step == 0 && t >= 1.2)
        {
            step = 1; before = get();
            if (before >= 0) Restore(before, set);
        }
        else if (step == 1 && t >= 3.5)
        {
            // once more if the AirPods put their own volume back, but never against a change you made meanwhile
            step = 2; float v = get();
            if (v >= 0 && Math.Abs(v - before) < 0.01f) Restore(v, set);
        }
        else if (step == 2 && t >= 6)
        {
            float v = get(); if (v < 0) return false;
            if (Math.Abs(v - seen) > 0.001f) { seen = v; same = 0; return false; }
            if (++same < 2 || Math.Abs(v - Last) < 0.005f) return false;
            Last = v; return true;
        }
        return false;
    }
    void Restore(float now, Action<float> set) { float to = Target(now, Last); if (to >= 0) set(to); }

    // Going up is held at 75%: what was right for a quiet film isn't a nice surprise in both ears.
    internal static float Target(float now, float last)
    {
        if (last < 0 || Math.Abs(now - last) < 0.02f) return -1;
        float to = last > now ? Math.Min(last, Math.Max(now, 0.75f)) : last;
        return Math.Abs(to - now) < 0.02f ? -1 : to;
    }
}

partial class App
{
    // ------------------------------------------------------------------ sharing with an iPhone AND an iPad (or a Mac)
    // AirPods hold two connections. PodPC keeps one of them so that switching is quick, which is fine with one iPhone: it
    // has the other. With two more Apple devices there is no room left for the second one, and Apple's own switching
    // between them stops (github issue 2). So a pair seen with two or more others is let go once this PC is done with it;
    // it then comes back the ordinary way, a second or two slower.
    int OthersWith(string pair) { return hosts.Values.Count(h => h.With.Contains(pair)); }
    bool Shared { get { return OthersWith(mac) >= 2; } }
    DateTime awaySince = DateTime.MinValue;

    // away: the sound belongs to another device. idle: seconds this PC has had no use for them.
    internal static bool ShouldLetGo(bool shared, bool linked, bool away, bool pinned, bool busy, bool playing, bool call, double idle, double after)
    {
        if (!shared || !linked || busy || playing || call) return false;
        if (!away && pinned) return false;                       // you asked for them here, and they still are
        return idle >= (away ? 20 : after);
    }

    void ShareTick(DateTime now, bool here, bool playing, bool busy)
    {
        if (here || !linkedHere) awaySince = DateTime.MinValue; else if (awaySince == DateTime.MinValue) awaySince = now;
        if (!TwoHost) return;                                     // without two-host mode the ordinary hand-back does this
        var since = lastSound > connectedAt ? lastSound : connectedAt; if (awaySince > since) since = awaySince;
        bool call = micCallApp != null || (now - lastMicCall).TotalSeconds < 30;
        if (!ShouldLetGo(Shared, linkedHere, !here, pinned, busy, playing, call, (now - since).TotalSeconds, releaseAfter > 0 ? releaseAfter : double.MaxValue)) return;
        lastAction = now; lastActionKind = "release:share"; pinned = false;
        Log("letting go of the AirPods: this PC is done with them, and more than one other device uses them");
        string m = mac; Guid c = container; bool mine2 = here;
        Task.Run(() =>
        {
            if (mine2) { MoveOutputOffAirPods(); link.Send(AapPackets.OwnsConnection(false)); }
            Log("let go: " + Native.KsAll(Native.FindBtFilters(m, c), false));
        });
    }

    // ------------------------------------------------------------------ volume (sense thread)
    readonly VolumeMemory volume = new VolumeMemory();
    void VolumeTick()
    {
        string ep = podsEp; bool here = ep != null && podsActive && wasConnected && !hfIsOn && AudioRouting.DefaultRender() == ep;
        int gen = pairGen;
        if (volume.Tick(DateTime.Now, here, () => AudioRouting.GetVolume(ep), v => { AudioRouting.SetVolume(ep, v); Log("volume: " + (int)Math.Round(v * 100) + "%, as you last had it here"); }))
            ui.BeginInvoke(new Action(() => { if (gen == pairGen) SaveDevices(); }));
    }

    // ------------------------------------------------------------------ battery news
    readonly bool[] filling = new bool[3]; bool caseLowTold;       // left, right, case: seen charging below 90%
    string BatteryNews(PodState m)
    {
        // the case, when you open it or put one away: that's when you can do something about it
        if (!OverEar && m.Case >= 0)
        {
            if (m.CaseChg || m.Case > 30) caseLowTold = false;
            else if (m.Case <= 20 && m.LidOpen && !caseLowTold) { caseLowTold = true; return "Case battery low \u00B7 " + m.Case + "%"; }
        }
        bool l = Filled(0, m.L, m.LChg), r = !OverEar && Filled(1, m.R, m.RChg), c = !OverEar && Filled(2, m.Case, m.CaseChg);
        if (OverEar) return l ? devName + " charged" : null;
        // together when they finish together; one alone waits for the other
        if ((l || r) && !filling[0] && !filling[1]) return "AirPods charged";
        return c ? "Case charged" : null;
    }
    bool Filled(int i, int pct, bool charging)
    {
        if (pct < 0) return false;
        if (charging && pct < 90) filling[i] = true;
        else if (pct < 90) filling[i] = false;                     // taken off the charger early
        else if (filling[i] && pct >= 100) { filling[i] = false; return true; }
        return false;
    }

    // ------------------------------------------------------------------ squeeze to mute on calls
    // While a call app uses the microphone, single squeezes are reported to this PC instead of being acted on by the
    // AirPods (Apple's "raw gestures" setting, bit 0). Each one mutes or unmutes the microphone Windows gives to calls.
    // Both are put back when the call ends, when the AirPods leave, and when PodPC starts again after being cut off.
    const int RawGestures = 0x39, SingleSqueeze = 5;
    bool squeezeMute; volatile bool squeezeOn; int squeezeWas; string mutedMic; DateTime squeezedAt = DateTime.MinValue;
    string MicMutePath { get { return Path.Combine(dir, "mic-muted.txt"); } }

    void SqueezeTick(DateTime now, bool here)
    {
        bool want = squeezeMute && here && AapFresh && micCallApp != null && micSince != null && (now - micSince.Value).TotalSeconds >= 2;
        if (want == squeezeOn) return;
        if (!want && squeezeMute && here && AapFresh && (now - lastMicCall).TotalSeconds < 3) return;      // the app let go of the mic for a moment
        if (want)
        {
            int v = aap.Setting(RawGestures); squeezeWas = v > 0 ? v : 0;
            link.Send(AapPackets.Control(RawGestures, (byte)(squeezeWas | 1))); squeezeOn = true;
            Log("call: a squeeze mutes the microphone");
        }
        else StopSqueeze("call over");
    }
    void StopSqueeze(string why)
    {
        if (squeezeOn && AapFresh) link.Send(AapPackets.Control(RawGestures, (byte)squeezeWas));
        squeezeOn = false;
        if (mutedMic != null) { SetMic(mutedMic, false); Log("microphone back on (" + why + ")"); }
    }
    void OnSqueeze(int type)
    {
        var now = DateTime.Now;
        if (!squeezeOn || type != SingleSqueeze || (now - squeezedAt).TotalMilliseconds < 350) return;
        squeezedAt = now;
        string mic = mutedMic ?? (testing ? "test" : AudioRouting.DefaultEndpoint(1, 2)); if (mic == null) return;
        bool mute = mutedMic == null;
        SetMic(mic, mute);
        eventMsg = mute ? "Microphone muted" : "Microphone on"; eventUntil = now.AddSeconds(3);
        Log("squeeze: " + eventMsg.ToLowerInvariant());
        RenderPopup(); if (!testing) popup.ShowNear(false, 3);
    }
    void SetMic(string id, bool mute)
    {
        mutedMic = mute ? id : null;
        if (testing) return;
        AudioRouting.SetMute(id, mute);
        try { if (mute) File.WriteAllText(MicMutePath, id); else File.Delete(MicMutePath); } catch { }
    }
    void RestoreMic()          // PodPC was closed while it had the microphone muted
    {
        try { if (File.Exists(MicMutePath)) { AudioRouting.SetMute(File.ReadAllText(MicMutePath), false); File.Delete(MicMutePath); Log("microphone back on (PodPC restarted)"); } } catch { }
    }
}
