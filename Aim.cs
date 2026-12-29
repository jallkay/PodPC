// Aim.cs - pausing for a chat, and never a sound from the speakers.
//   The AirPods stay linked to this PC when the iPhone may have the sound. As long as you're wearing them, Windows' output then
//   stays on them too: press play, and the sound goes to the AirPods, which start playing it as soon as PodPC has asked for the
//   route. It used to go back to the speakers at every pause (29 December 2026: "what was that?"), and had to be muted,
//   paused, moved and resumed at every play.
//   When the AirPods aren't linked to this PC but are worn next to it, the speakers are muted beforehand (see Hush.cs).
using System;

partial class App
{
    volatile bool aimed; DateTime notAimedSince = DateTime.MinValue, aimAt = DateTime.MinValue, wornAt = DateTime.MinValue; volatile bool quickBack;
    internal Func<string> outputForTest; internal Action<bool> aimForTest;

    // Should this PC's sound be on the AirPods while another device has the route?
    internal static bool ShouldAim(bool auto, bool linked, bool ready, bool yielded, bool worn) { return auto && linked && ready && !yielded && worn; }
    bool AimNow(DateTime now)
    {
        if (mine != null && mine.AnyInEar && (now - mine.At).TotalSeconds < 15) wornAt = now;
        return ShouldAim(auto && bt == Bt.Ok, TwoHost && linkedHere, podsActive && podsEp != null, yielded, (now - wornAt).TotalSeconds < 2.5);      // a bud taken out for a moment changes nothing
    }

    // sense thread
    void AimSense()
    {
        var now = DateTime.Now; bool want = AimNow(now);
        if (!TwoHost || aap.OwnsConnection != 0) { aimed = false; notAimedSince = DateTime.MinValue; return; }      // the sound is here, or there's only one device
        if (want) notAimedSince = DateTime.MinValue; else if (notAimedSince == DateTime.MinValue) notAimedSince = now;
        if ((now - aimAt).TotalMilliseconds < 400) return; aimAt = now;
        string ep = podsEp, cur = outputForTest != null ? outputForTest() : AudioRouting.DefaultRender(); bool on = ep != null && cur == ep;
        if (want && !on && ep != null)
        {
            if (cur != null) prevDefault = cur;
            if (aimForTest != null) aimForTest(true); else { AudioRouting.SetDefault(ep); Log("sound output stays on the AirPods while you're wearing them"); }
            on = true;
        }
        else if (!want && on && (now - notAimedSince).TotalSeconds > 1) { if (aimForTest != null) aimForTest(false); else MoveOutputOffAirPods(); on = false; }
        aimed = want && on;
    }
}
