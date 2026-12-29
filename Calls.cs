// Calls.cs - calls sound clear, and the sound comes back if it goes quiet.
//   Using the AirPods' microphone on Windows switches them to a phone-call mode, with phone quality in both directions. So on a
//   call PodPC leaves that mode off and lets this PC's own microphone do the talking. The AirPods' microphone is used if you
//   ask for it (More options), or if this PC hasn't got another one.
//   Leaving that mode can also leave the AirPods silent: Windows thinks it's playing to them, and they say nothing is
//   (seen on 29 December 2026). When both of those are true for a few seconds, the stereo link is started again.
using System;
using System.Threading;

partial class App
{
    bool micChosen;                                  // you switched the AirPods' microphone on yourself
    volatile bool pcMic = true; DateTime pcMicAt = DateTime.MinValue;
    bool AirPodsMicOnCalls { get { return usbMic == null && !(MicPossible && link != null && link.Up) && WantsAirPodsMic(hfMode, micChosen, pcMic); } }
    internal static bool WantsAirPodsMic(string mode, bool chosen, bool pcHasMic) { return mode == "on" || (mode == "auto" && (chosen || !pcHasMic)); }

    // sense thread: is there another microphone, and is sound really going out to the AirPods?
    object podsMeter; string podsMeterId; DateTime podsHeardAt = DateTime.MinValue;
    void CallSense()
    {
        var now = DateTime.Now;
        if ((now - pcMicAt).TotalSeconds > 5) { pcMicAt = now; pcMic = AudioRouting.OtherMicrophone(container); }
        string ep = podsActive ? podsEp : null;
        if (ep != podsMeterId) { podsMeterId = ep; podsMeter = null; }
        if (ep == null) return;
        try { if (podsMeter == null) podsMeter = AudioRouting.Meter(ep); if (AudioRouting.Peak(podsMeter) > threshold) podsHeardAt = now; }
        catch { podsMeter = null; }
    }

    DateTime silentSince = DateTime.MinValue, stereoAgainAt = DateTime.MinValue; int stereoTries;
    internal Action stereoForTest;
    // Playing into the AirPods, on this PC, while they report no sound at all: they aren't getting it.
    internal static bool SoundIsLost(bool here, bool ready, bool callMode, int source, double heardAgo, double sinceTake)
    { return here && ready && !callMode && source == 0 && heardAgo < 0.8 && sinceTake > 4; }

    void SilentTick(DateTime now, bool here)
    {
        if (aap.AudioSourceType > 0 && here) stereoTries = 0;
        bool lost = TwoHost && !hfBusy && !busyAct && SoundIsLost(here, podsActive, hfIsOn, aap.AudioSourceType, (now - podsHeardAt).TotalSeconds, Math.Min((now - takeSentAt).TotalSeconds, (now - connectedAt).TotalSeconds));
        if (!lost) { if ((now - podsHeardAt).TotalSeconds > 1.5 || aap.AudioSourceType != 0) silentSince = DateTime.MinValue; return; }
        if (silentSince == DateTime.MinValue) silentSince = now;
        if ((now - silentSince).TotalSeconds < 2.5 || stereoTries >= 2 || (now - stereoAgainAt).TotalSeconds < 12) return;
        stereoTries++; stereoAgainAt = now; silentSince = DateTime.MinValue;
        Log("the AirPods aren't getting the sound: starting the stereo link again");
        if (stereoForTest != null) { stereoForTest(); return; }
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                var f = Native.FindBtFilters(mac, container);
                Hush(null); AdoptHush();                        // nothing out loud in the meantime
                string a = Native.KsAll(f, false); Thread.Sleep(900);
                string b = Native.KsAll(f, true); Log("stereo link: off " + a + ", on " + b);
                Thread.Sleep(5000); if (podsActive) EndConnectMute();
            }
            catch (Exception ex) { Log("stereo link: " + ex.Message); }
        });
    }
}
