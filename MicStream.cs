// MicStream.cs - the AirPods' microphone over Apple's own channel, while the music stays in stereo. NOT A FEATURE YET.
//
//   In an ordinary Bluetooth call the AirPods switch to a mode with phone-quality sound in both directions. Apple devices
//   don't do that: the AirPods send the microphone as compressed audio (AAC-ELD, 480 samples a frame) in AAP messages of
//   type 0x58, next to the stereo music. The message layout is from Gumko/airpods-native-win (MIT).
//   Windows can't decode AAC-ELD (tried on 26 Dec 2026: its AAC decoder refuses the format), so using it for calls needs a
//   decoder and a virtual microphone. This file only records what the AirPods send, to find out whether it's worth it:
//       PodPC.exe --mic-test <file>      10 s, needs the hand-over service and the AirPods connected to this PC
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

static class MicStream
{
    // The compressed frames inside one 0x58 message: a 22-byte head, then [4 bytes][length][data] over and over. Null: damaged.
    public static List<byte[]> Units(byte[] f)
    {
        var res = new List<byte[]>();
        if (f.Length < 8 || f[0] != 4 || f[1] != 0 || f[2] != 4 || f[3] != 0 || f[4] != 0x58 || f[5] != 0 || f[6] != 1 || f[7] != 0) return res;
        if (f.Length < 22) return null;
        for (int o = 22; o < f.Length; )
        {
            if (f.Length - o < 5) return null;
            int n = f[o + 4]; o += 5;
            if (n == 0 || o + n > f.Length) return null;
            var u = new byte[n]; Buffer.BlockCopy(f, o, u, 0, n); res.Add(u); o += n;
        }
        return res;
    }

    // Records for a few seconds. The file has one frame per line, so nothing about it can be listened to without a decoder.
    public static void Record(string file, int seconds)
    {
        var sb = new StringBuilder(); var units = new List<byte[]>(); int messages = 0, bad = 0, other = 0; var t = new System.Diagnostics.Stopwatch(); double first = -1, last = 0;
        var link = new AapLink(); string status = "(none)"; var gate = new object();
        link.Status += s => { if (s != "") status = s; };
        link.Mic += f =>
        {
            lock (gate)
            {
                messages++; var u = Units(f); if (u == null) { bad++; return; } if (u.Count == 0) { other++; if (other <= 5) sb.AppendLine("# " + AapLink.Hex(f)); return; }
                if (first < 0) first = t.Elapsed.TotalSeconds; last = t.Elapsed.TotalSeconds; units.AddRange(u);
            }
        };
        link.Start();
        for (int i = 0; i < 50 && !link.AapOpen; i++) Thread.Sleep(100);
        string result;
        if (!link.Up) result = "The hand-over service isn't running.";
        else if (!link.AapOpen) result = "The AirPods aren't connected to this PC.";
        else
        {
            t.Start(); link.SendLine("mic 1");
            Thread.Sleep(seconds * 1000);
            link.SendLine("mic 0"); Thread.Sleep(400);
            lock (gate)
            {
                double span = last - first;
                result = units.Count == 0 ? "No microphone audio arrived (" + messages + " messages)." : units.Count + " frames in " + span.ToString("0.0") + " s = " + (span > 0 ? (units.Count / span).ToString("0.0") : "?") + " a second"
                    + " (133.3 means 64 kHz, 100 means 48 kHz), " + units.Min(u => u.Length) + "-" + units.Max(u => u.Length) + " bytes each, " + bad + " damaged messages.";
            }
        }
        lock (gate) File.WriteAllText(file, "# " + result + "\r\n# last status: " + System.Text.RegularExpressions.Regex.Replace(status, "pod=[0-9A-F]+", "pod=(hidden)") + "\r\n" + sb + string.Join("\r\n", units.Select(AapLink.Hex)) + "\r\n");
        link.Stop();
    }
}
