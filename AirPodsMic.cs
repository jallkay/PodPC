// AirPodsMic.cs - "Microphone (AirPods via PodPC)" comes and goes with the AirPods, and is on by default.
//   While the AirPods are linked to this PC, the microphone in PodMic.cs is plugged in and made Windows' default. It only
//   listens while a program has it open. Needs the hand-over service (which also brings usbip-win2), AirPods that send their
//   voice this way (Pro 2 and later, 4 and 5, Max 2), and FFmpeg to decode it; without any one of those, calls use this PC's
//   microphone. FFmpeg isn't part of PodPC: it's a separate program, used if it's installed (setup offers it, or: winget install Gyan.FFmpeg.Essentials).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

partial class App
{
    internal const int MicPort = 3241;
    internal static readonly HashSet<int> MicModels = new HashSet<int> { 0x2014, 0x2024, 0x2027, 0x2019, 0x201B, 0x2030, 0x2036, 0x202D };
    static long micOursUntil;                         // the AirPods say "on a call" while their microphone is on: that one is ours
    internal static bool OurCall(DateTime at) { return at.Ticks < Interlocked.Read(ref micOursUntil); }
    UsbMicrophone usbMic; volatile MicCodec micCodec; Resample64To48 micRate; readonly object micGate = new object();
    volatile bool micOpen; long micFrames, micFramesAt; DateTime micAskedAt, micHeardAt, micGoneAt = DateTime.MinValue, micTriedAt = DateTime.MinValue; bool micDefaulted; volatile string micDecoder; DateTime micLookedAt = DateTime.MinValue;
    bool clearMic = true;                             // More options: the AirPods' microphone on calls
    bool MicReady { get { var m = usbMic; return m != null && m.Attached; } }
    bool MicPossible { get { return MicModels.Contains(model) && Decoder != null && Usbip != null; } }

    static string Usbip { get { string p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "USBip\\usbip.exe"); return File.Exists(p) ? p : null; } }
    // An FFmpeg that's on this PC: next to PodPC, on the path, or from winget.
    string Decoder
    {
        get
        {
            if (micDecoder != null || (DateTime.Now - micLookedAt).TotalSeconds < 60) return micDecoder; micLookedAt = DateTime.Now;      // it may be installed while PodPC runs
            try
            {
                var places = new List<string> { dir }; places.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'));
                micDecoder = places.Where(d => d.Trim() != "").Select(d => { try { return Path.Combine(d.Trim(), "ffmpeg.exe"); } catch { return ""; } }).FirstOrDefault(f => f != "" && File.Exists(f) && new FileInfo(f).Length > 0);
                foreach (string w in new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft\\WinGet\\Packages"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WinGet\\Packages") })
                    if (micDecoder == null && Directory.Exists(w)) micDecoder = Directory.GetDirectories(w, "Gyan.FFmpeg*").SelectMany(d => Directory.GetFiles(d, "ffmpeg.exe", SearchOption.AllDirectories)).FirstOrDefault();
            }
            catch { }
            return micDecoder;
        }
    }

    // What should happen to the microphone now: 1 plug in, -1 unplug, 0 leave it. It stays for a while after the AirPods go, so a short gap in the link doesn't end a call.
    internal static int MicPlug(bool wanted, bool possible, bool linked, bool plugged, bool open, double goneFor)
    {
        if (!wanted || !possible) return plugged ? -1 : 0;
        if (linked) return plugged ? 0 : 1;
        return plugged && goneFor > (open ? 60 : 8) ? -1 : 0;
    }

    void MicTick(DateTime now)
    {
        if (testing) return;
        bool linked = link != null && link.AapOpen && linkedHere && bt == Bt.Ok;
        if (linked) micGoneAt = DateTime.MinValue; else if (micGoneAt == DateTime.MinValue) micGoneAt = now;
        int d = MicPlug(clearMic, MicPossible, linked, usbMic != null, micOpen, micGoneAt == DateTime.MinValue ? 0 : (now - micGoneAt).TotalSeconds);
        if (d == 1 && (now - micTriedAt).TotalSeconds > 20) { micTriedAt = now; PlugMic(); }
        else if (d == -1) UnplugMic("the AirPods left");
        if (micOpen)
        {
            Interlocked.Exchange(ref micOursUntil, now.AddSeconds(4).Ticks);
            // the service or the AirPods came back, or the voice stopped arriving: ask again
            if (linked && (now - micHeardAt).TotalSeconds > 2.5 && (now - micAskedAt).TotalSeconds > 2.5) { micAskedAt = now; link.SendLine("mic 1"); Log("AirPods microphone: asking again"); }
            if (auto && linked && TwoHost && aap.OwnsConnection == 0 && !busyAct && (now - takeSentAt).TotalSeconds > 20 && (now - releaseSentAt).TotalSeconds > 8 && mine != null && mine.AnyInEar) { Log("a call is using the AirPods microphone: bringing the sound here too"); Act(true, "auto"); }
        }
    }

    void PlugMic()
    {
        var m = new UsbMicrophone(); usbMic = m; micDefaulted = false;
        m.Listening += on => MicListening(m, on);
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                m.Start(MicPort);
                var p = Process.Start(new ProcessStartInfo(Usbip, "-t " + MicPort + " attach --once --receive-mode low-latency -r 127.0.0.1 -b " + UsbMicrophone.BusId) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true });
                string o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd(); p.WaitForExit(15000);
                if (p.ExitCode != 0) { Log("AirPods microphone: couldn't plug it in: " + o.Trim()); m.Stop(); if (usbMic == m) usbMic = null; return; }
                for (int i = 0; i < 40 && usbMic == m; i++)
                {
                    string id = AudioRouting.CaptureNamed("via PodPC");
                    if (id != null) { for (int r = 0; r < 3; r++) AudioRouting.SetDefaultRole(id, r); micDefaulted = true; Log("AirPods microphone ready, with full sound"); return; }
                    Thread.Sleep(250);
                }
                Log("AirPods microphone: Windows didn't show it");
            }
            catch (Exception ex) { Log("AirPods microphone: " + ex.Message); try { m.Stop(); } catch { } if (usbMic == m) usbMic = null; }
        });
    }

    void UnplugMic(string why)
    {
        var m = usbMic; if (m == null) return; usbMic = null;
        if (micOpen) MicListening(m, false);
        m.Stop(); if (why != "") Log("AirPods microphone unplugged: " + why);
    }

    void OnMicFrame(byte[] f)
    {
        var u = MicStream.Units(f); if (u == null || u.Count == 0) return;
        micHeardAt = DateTime.Now; micFrames += u.Count; var c = micCodec; if (c != null) foreach (var x in u) c.Frame(x);
    }

    void MicListening(UsbMicrophone m, bool on)
    {
        lock (micGate)
        {
            if (on == micOpen) return;
            if (on)
            {
                var rate = new Resample64To48(); var c = new MicCodec();
                c.Sound += (s, n) => { var r = rate.Run(s, n); m.Write(r, r.Length); };
                c.Start(Decoder); micCodec = c; micFramesAt = micFrames; micAskedAt = micHeardAt = DateTime.Now; micOpen = true; m.Underruns = 0;
                Interlocked.Exchange(ref micOursUntil, DateTime.Now.AddSeconds(4).Ticks); link.SendLine("mic 1"); Log("AirPods microphone on");
            }
            else
            {
                micOpen = false; link.SendLine("mic 0"); var c = micCodec; micCodec = null; if (c != null) c.Stop();
                Log("AirPods microphone off after " + (DateTime.Now - micAskedAt).TotalSeconds.ToString("0") + " s: " + (micFrames - micFramesAt) + " pieces, " + m.Underruns + " gaps");
            }
        }
    }
}
