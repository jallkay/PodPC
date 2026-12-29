// MicTests.cs - self-tests for the AirPods microphone (see SelfTest.cs)
using System;
using System.Collections.Generic;
using System.Linq;

partial class App
{
    static void MicTests(Action<string, bool> ok)
    {
        {
            var ps = new PodState { Conn = 7, At = DateTime.Now }; bool call = ps.OnCall; micOursUntil = DateTime.Now.AddSeconds(4).Ticks; bool ours = !ps.OnCall; micOursUntil = 0; ok("our own microphone isn't mistaken for a call on the iPhone", call && ours);
            var rs = new Resample64To48(); var sine = new short[64000]; for (int i = 0; i < 64000; i++) sine[i] = (short)(16000 * Math.Sin(2 * Math.PI * 1000 * i / 64000)); int outN = 0; double worst = 0; short[] o = null;
            var all = new List<short>(); for (int i = 0; i < 64000; i += 480) { var part = new short[480]; Array.Copy(sine, i, part, 0, Math.Min(480, 64000 - i)); o = rs.Run(part, Math.Min(480, 64000 - i)); outN += o.Length; all.AddRange(o); }
            double c = 0, d = 0, e2 = 0; for (int i = 2000; i < 46000; i++) { double q = 2 * Math.PI * 1000 * i / 48000; c += all[i] * Math.Cos(q); d += all[i] * Math.Sin(q); } c *= 2.0 / 44000; d *= 2.0 / 44000; for (int i = 2000; i < 46000; i++) { double q = 2 * Math.PI * 1000 * i / 48000, x = all[i] - c * Math.Cos(q) - d * Math.Sin(q); e2 += x * x; } worst = 20 * Math.Log10(Math.Sqrt(e2 / 44000) / 11314);
            ok("64 to 48 kHz: " + outN + " samples a second, a tone comes out at " + (100 * Math.Sqrt(c * c + d * d) / 16000).ToString("0") + "%, anything else " + worst.ToString("0") + " dB", Math.Abs(outN - 48000) < 3 && Math.Abs(Math.Sqrt(c * c + d * d) / 16000 - 1) < 0.02 && worst < -60);
            // Windows' side of the wire: plug it in, ask what it is, open it, take a second of sound, close it
            var um = new UsbMicrophone(); var opened = new List<bool>(); um.Listening += x => { lock (opened) opened.Add(x); }; um.Start(3299); var cs = new System.Net.Sockets.TcpClient("127.0.0.1", 3299); var ns = cs.GetStream(); ns.ReadTimeout = 4000;
            Func<int, byte[]> rd = n => { var b = new byte[n]; int k = 0; while (k < n) { int g = ns.Read(b, k, n - k); if (g <= 0) throw new Exception("closed"); k += g; } return b; }; Action<byte[], int, int> pi = (b, at, v) => { b[at] = (byte)(v >> 24); b[at + 1] = (byte)(v >> 16); b[at + 2] = (byte)(v >> 8); b[at + 3] = (byte)v; }; Func<byte[], int, int> gi = (b, at) => b[at] << 24 | b[at + 1] << 16 | b[at + 2] << 8 | b[at + 3];
            var im = new byte[40]; im[0] = 1; im[1] = 0x11; im[2] = 0x80; im[3] = 3; System.Text.Encoding.ASCII.GetBytes("2-1").CopyTo(im, 8); ns.Write(im, 0, 40); var ir = rd(320); int sq = 1;
            Func<byte[], bool, byte[]> ctl = (su, input) => { var h = new byte[48]; pi(h, 0, 1); pi(h, 4, sq++); pi(h, 12, input ? 1 : 0); pi(h, 24, su[6] | su[7] << 8); su.CopyTo(h, 40); ns.Write(h, 0, 48); var r = rd(48); if (gi(r, 20) != 0) return null; return input ? rd(gi(r, 24)) : new byte[0]; };
            var cf = ctl(new byte[] { 0x80, 6, 0, 2, 0, 0, 255, 0 }, true); var nm = ctl(new byte[] { 0x80, 6, 2, 3, 9, 4, 255, 0 }, true); bool odd = ctl(new byte[] { 0x80, 6, 0, 6, 0, 0, 10, 0 }, true) == null; ctl(new byte[] { 0, 9, 1, 0, 0, 0, 0, 0 }, false); ctl(new byte[] { 1, 11, 1, 0, 1, 0, 0, 0 }, false);
            var tone = new short[4800]; for (int i = 0; i < 4800; i++) tone[i] = (short)(i % 100 + 1); um.Write(tone, 4800); var sw = System.Diagnostics.Stopwatch.StartNew(); int heard = 0, bytes = 0;
            for (int k = 0; k < 10; k++) { var h = new byte[48 + 160]; pi(h, 0, 1); pi(h, 4, 100 + k); pi(h, 12, 1); pi(h, 16, 1); pi(h, 24, 1000); pi(h, 32, 10); for (int i = 0; i < 10; i++) { pi(h, 48 + i * 16, i * 100); pi(h, 52 + i * 16, 100); } ns.Write(h, 0, h.Length); }
            for (int k = 0; k < 10; k++) { var r = rd(48); int nb = gi(r, 24); var pc = rd(nb); rd(160); bytes += nb; for (int i = 0; i < nb; i += 2) if (pc[i] != 0 || pc[i + 1] != 0) heard++; } double ms = sw.Elapsed.TotalMilliseconds; ctl(new byte[] { 1, 11, 0, 0, 1, 0, 0, 0 }, false); System.Threading.Thread.Sleep(80); bool un = um.Attached; cs.Close(); System.Threading.Thread.Sleep(200); um.Stop();
            string op; lock (opened) op = string.Join(",", opened);
            ok("Windows can use it: " + cf.Length + " bytes of description, \"" + System.Text.Encoding.Unicode.GetString(nm, 2, nm.Length - 2) + "\", 100 ms of sound in " + ms.ToString("0") + " ms, " + heard + " samples, " + op, gi(ir, 4) == 0 && cf.Length == UsbMicrophone.Config.Length && cf[2] == cf.Length && odd && ms > 85 && ms < 180 && bytes > 9300 && bytes < 9900 && heard > 4500 && op == "True,False" && un && !um.Attached);
        }
    }
}
