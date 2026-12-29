// PodMic.cs - the AirPods' microphone as an ordinary Windows microphone, while the music stays in full quality.
//   Windows can only use a Bluetooth microphone by switching the headphones to phone-call mode. Apple devices don't: the
//   AirPods send your voice as compressed audio next to the stereo sound, on the channel PodPC already uses.
//     AapLink (0x58 messages) -> MicCodec (AAC-ELD to sound) -> Resample64To48 -> UsbMicrophone
//   UsbMicrophone is a plain USB microphone (Audio Class 1, 48 kHz, 16 bit, mono) that exists only in software. usbip-win2,
//   which the hand-over already needs, plugs it in; Windows' own usbaudio driver does the rest. It listens on 127.0.0.1 only.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

sealed class UsbMicrophone
{
    public const string BusId = "2-1"; public const int Rate = 48000;
    public event Action<bool> Listening;                 // a program opened (true) or closed the microphone
    public event Action<string> Log;
    public volatile bool Attached, Open; public int Port;
    public long Underruns, PacketsSent, Dropped; public int TargetMs = 65;
    TcpListener server; Thread accept; volatile bool stop; Socket sock; readonly object wlock = new object();
    readonly short[] ring = new short[Rate]; int head, count; readonly object rlock = new object(); bool primed;
    sealed class Urb { public uint Seq; public int[] Len; }
    readonly LinkedList<Urb> urbs = new LinkedList<Urb>(); readonly object ulock = new object();
    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms); [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint ms);
    void Say(string s) { if (Log != null) Log(s); }

    // Asks usbip-win2 to plug this microphone in. Null: it's in.
    static string Ask(string usbip, int port, string args, out int code)
    {
        var p = Process.Start(new ProcessStartInfo(usbip, "-t " + port + " attach " + args + " -r 127.0.0.1 -b " + BusId) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true });
        string o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd(); if (!p.WaitForExit(15000)) { try { p.Kill(); } catch { } code = -1; return "timed out"; }
        code = p.ExitCode; return o.Trim();
    }
    public static void Forget(string usbip, int port) { int c; try { Ask(usbip, port, "--stop", out c); } catch { } }
    public string PlugIn(string usbip, int port, bool old)
    {
        int code; string o;
        if (old) { Start(port); o = Ask(usbip, port, "--once --receive-mode low-latency", out code); return code == 0 ? null : o; }
        // When a microphone goes, usbip-win2 keeps trying to bring it back by itself, and gets in the way of the next one.
        Forget(usbip, port); Start(port); o = "";
        for (int i = 0; i < 6 && !stop; i++)
        {
            o = Ask(usbip, port, "--once --receive-mode low-latency", out code); if (code == 0) return null;
            for (int k = 0; k < 10; k++) { if (Attached) return null; Thread.Sleep(100); }      // its own attempt got here first: just as good
            Forget(usbip, port);
        }
        return o;
    }

    // ---------------------------------------------------------------- what kind of device it is
    static readonly byte[] Device = { 18, 1, 0x00, 0x02, 0, 0, 0, 64, 0x55, 0xF0, 0x0D, 0x50, 0x00, 0x01, 1, 2, 3, 1 };          // F055: the number open-source projects share
    internal static readonly byte[] Config = Join(
        new byte[] { 9, 2, 0, 0, 2, 1, 0, 0x80, 50 },
        new byte[] { 9, 4, 0, 0, 0, 1, 1, 0, 0 },                                    // audio control
        new byte[] { 9, 0x24, 1, 0x00, 0x01, 30, 0, 1, 1 },
        new byte[] { 12, 0x24, 2, 1, 0x01, 0x02, 0, 1, 0, 0, 0, 0 },                  // a microphone, one channel
        new byte[] { 9, 0x24, 3, 3, 0x01, 0x01, 0, 1, 0 },                            // to the PC
        new byte[] { 9, 4, 1, 0, 0, 1, 2, 0, 0 },                                    // streaming: off
        new byte[] { 9, 4, 1, 1, 1, 1, 2, 0, 0 },                                    // streaming: on
        new byte[] { 7, 0x24, 1, 3, 1, 1, 0 },
        new byte[] { 11, 0x24, 2, 1, 1, 2, 16, 1, 0x80, 0xBB, 0 },                    // PCM, 1 channel, 16 bit, 48000
        new byte[] { 9, 5, 0x81, 5, 100, 0, 1, 0, 0 },                                // isochronous, sets its own pace, every ms
        new byte[] { 7, 0x25, 1, 0, 0, 0, 0 });
    static byte[] Join(params byte[][] p) { var m = new MemoryStream(); foreach (var b in p) m.Write(b, 0, b.Length); var a = m.ToArray(); a[2] = (byte)a.Length; a[3] = (byte)(a.Length >> 8); return a; }
    static byte[] Str(string s) { var u = Encoding.Unicode.GetBytes(s); var b = new byte[u.Length + 2]; b[0] = (byte)b.Length; b[1] = 3; Buffer.BlockCopy(u, 0, b, 2, u.Length); return b; }

    byte config, alt;
    // Answers a control request; null: not supported (stall).
    internal byte[] Control(byte[] s)
    {
        int type = s[0], req = s[1], val = s[2] | s[3] << 8, idx = s[4] | s[5] << 8, len = s[6] | s[7] << 8; byte[] r = null;
        if (type == 0x80 && req == 6)
        {
            int kind = val >> 8, n = val & 255;
            if (kind == 1) r = Device; else if (kind == 2) r = Config;
            else if (kind == 3) r = n == 0 ? new byte[] { 4, 3, 9, 4 } : n == 1 ? Str("PodPC") : n == 2 ? Str("AirPods via PodPC") : n == 3 ? Str("PODPCMIC1") : null;
        }
        else if (type == 0x80 && req == 8) r = new[] { config };
        else if ((type == 0x80 || type == 0x81 || type == 0x82) && req == 0) r = new byte[2];
        else if (type == 0x81 && req == 10) r = new[] { idx == 1 ? alt : (byte)0 };
        else if (type == 0 && req == 9) { config = (byte)val; SetAlt(0); r = new byte[0]; }
        else if (type == 1 && req == 11) { if (idx == 1) SetAlt((byte)val); r = new byte[0]; }
        else if ((type & 0x60) == 0 && (req == 1 || req == 3)) r = new byte[0];
        if (r != null && r.Length > len) Array.Resize(ref r, len);
        return r;
    }
    void SetAlt(byte a)
    {
        bool was = alt == 1; alt = a; if (was == (a == 1)) return;
        Open = a == 1; if (Open) lock (rlock) { count = 0; primed = false; }
        var h = Listening; if (h != null) ThreadPool.QueueUserWorkItem(_ => h(a == 1));
    }

    // ---------------------------------------------------------------- the sound waiting to go to Windows
    public void Write(short[] s, int n)
    {
        lock (rlock)
        {
            for (int i = 0; i < n; i++) { ring[(head + count) % ring.Length] = s[i]; if (count < ring.Length) count++; else head = (head + 1) % ring.Length; }
            int max = Rate / 1000 * (TargetMs * 2 + 80); if (count > max) { int cut = count - Rate / 1000 * TargetMs; head = (head + cut) % ring.Length; count -= cut; Dropped += cut; }
        }
    }
    public int WaitingMs { get { lock (rlock) return count / (Rate / 1000); } }
    // One millisecond: 48 samples, or one more or fewer to stay in step with the AirPods' own clock.
    int Take(byte[] to, int at, int room)
    {
        lock (rlock)
        {
            int target = Rate / 1000 * TargetMs; if (!primed && count >= target) primed = true;
            int n = 48; if (primed) { if (count > target + 960) n = 49; else if (count < target - 960) n = 47; }
            if (n * 2 > room) n = room / 2;
            if (!primed || count < n) { if (primed) { Underruns++; primed = false; } Array.Clear(to, at, n * 2); return n * 2; }
            for (int i = 0; i < n; i++) { short v = ring[head]; head = (head + 1) % ring.Length; to[at + i * 2] = (byte)v; to[at + i * 2 + 1] = (byte)(v >> 8); }
            count -= n; return n * 2;
        }
    }

    // ---------------------------------------------------------------- USB/IP
    public void Start(int port)
    {
        Port = port; server = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true }; server.Start();
        accept = new Thread(Serve) { IsBackground = true, Name = "usb-mic" }; accept.Start();
    }
    public void Stop() { stop = true; try { server.Stop(); } catch { } try { if (sock != null) sock.Close(); } catch { } }

    void Serve()
    {
        while (!stop)
        {
            Socket s; try { s = server.AcceptSocket(); } catch { if (stop) return; Thread.Sleep(100); continue; }
            try
            {
                s.NoDelay = true; var h = new byte[8]; s.ReceiveTimeout = 3000; if (!Read(s, h, 8) || Be16(h, 0) != 0x0111) { s.Close(); continue; }
                int code = Be16(h, 2);
                if (code == 0x8005) { var m = new MemoryStream(); Head(m, 5); W32(m, 1); Describe(m, true); s.Send(m.ToArray()); s.Close(); }
                else if (code == 0x8003)
                {
                    var b = new byte[32]; Read(s, b, 32); var m = new MemoryStream();
                    if (Encoding.ASCII.GetString(b).TrimEnd('\0') != BusId || Attached) { W16(m, 0x0111); W16(m, 3); W32(m, 1); s.Send(m.ToArray()); s.Close(); continue; }
                    Head(m, 3); Describe(m, false); s.Send(m.ToArray()); s.ReceiveTimeout = 0; sock = s; Attached = true; Say("microphone plugged in");
                    var t = new Thread(Session) { IsBackground = true, Name = "usb-mic-session" }; t.Start(s);
                }
                else s.Close();
            }
            catch { try { s.Close(); } catch { } }
        }
    }
    static void Head(Stream m, int code) { W16(m, 0x0111); W16(m, code); W32(m, 0); }
    static void Describe(Stream m, bool interfaces)
    {
        var a = new byte[288]; Encoding.ASCII.GetBytes("/sys/devices/podpc/usb2/2-1").CopyTo(a, 0); Encoding.ASCII.GetBytes(BusId).CopyTo(a, 256); m.Write(a, 0, 288);
        W32(m, 2); W32(m, 1); W32(m, 2); W16(m, 0xF055); W16(m, 0x500D); W16(m, 0x0100); m.Write(new byte[] { 0, 0, 0, 1, 1, 2 }, 0, 6);
        if (interfaces) m.Write(new byte[] { 1, 1, 0, 0, 1, 2, 0, 0 }, 0, 8);
    }

    void Session(object o)
    {
        var s = (Socket)o; var h = new byte[48]; bool alive = true; timeBeginPeriod(1);
        var pump = new Thread(() => Pump(s, () => alive)) { IsBackground = true, Name = "usb-mic-sound", Priority = ThreadPriority.Highest }; pump.Start();
        try
        {
            while (Read(s, h, 48))
            {
                uint cmd = (uint)Be32(h, 0), seq = (uint)Be32(h, 4);
                if (cmd == 2)
                {
                    uint which = (uint)Be32(h, 20); bool had = false;
                    lock (ulock) for (var n = urbs.First; n != null; n = n.Next) if (n.Value.Seq == which) { urbs.Remove(n); had = true; break; }
                    var r = new byte[48]; P32(r, 0, 4); P32(r, 4, (int)seq); P32(r, 20, had ? -104 : 0); Send(s, r); continue;
                }
                if (cmd != 1) break;
                bool input = Be32(h, 12) == 1; int ep = Be32(h, 16), len = Be32(h, 24), packets = Be32(h, 32); if (packets < 0 || packets > 1024) packets = 0;
                if (!input && len > 0) { if (len > 65536) break; if (!Read(s, new byte[len], len)) break; }
                if (packets > 0)
                {
                    var d = new byte[packets * 16]; if (!Read(s, d, d.Length)) break;
                    var u = new Urb { Seq = seq, Len = new int[packets] }; for (int i = 0; i < packets; i++) u.Len[i] = Be32(d, i * 16 + 4);
                    lock (ulock) { urbs.AddLast(u); Monitor.Pulse(ulock); } continue;
                }
                var setup = new byte[8]; Buffer.BlockCopy(h, 40, setup, 0, 8); byte[] a = ep == 0 ? Control(setup) : null;
                int dl = a != null && input ? a.Length : 0; var q = new byte[48 + dl]; P32(q, 0, 3); P32(q, 4, (int)seq); P32(q, 20, a == null ? -32 : 0); P32(q, 24, a == null ? 0 : input ? dl : len);
                if (dl > 0) Buffer.BlockCopy(a, 0, q, 48, dl); Send(s, q);
            }
        }
        catch { }
        alive = false; lock (ulock) { urbs.Clear(); Monitor.PulseAll(ulock); } try { s.Close(); } catch { } timeEndPeriod(1);
        Attached = false; SetAlt(0); Say("microphone unplugged");
    }

    // Hands Windows its sound at the pace a real microphone would: a packet a millisecond.
    void Pump(Socket s, Func<bool> alive)
    {
        var w = Stopwatch.StartNew(); double due = 0;
        while (alive())
        {
            Urb u; lock (ulock) { if (urbs.Count == 0) { Monitor.Wait(ulock, 100); if (urbs.Count == 0) continue; } u = urbs.First.Value; }
            double now = w.Elapsed.TotalMilliseconds; if (due < now - 20) due = now; double end = due + u.Len.Length;
            while ((now = w.Elapsed.TotalMilliseconds) < end) Thread.Sleep(end - now > 2 ? (int)(end - now - 1) : 1);
            lock (ulock) { if (urbs.Count == 0 || urbs.First.Value != u) continue; urbs.RemoveFirst(); }
            due = end; int n = u.Len.Length, total = 0, off = 0; var data = new byte[n * 100]; var got = new int[n];
            for (int i = 0; i < n; i++) { got[i] = Take(data, total, Math.Min(100, u.Len[i])); total += got[i]; }
            var r = new byte[48 + total + n * 16]; P32(r, 0, 3); P32(r, 4, (int)u.Seq); P32(r, 24, total); P32(r, 32, n); Buffer.BlockCopy(data, 0, r, 48, total);
            for (int i = 0; i < n; i++) { int b = 48 + total + i * 16; P32(r, b, off); P32(r, b + 4, u.Len[i]); P32(r, b + 8, got[i]); off += u.Len[i]; }
            PacketsSent += n; Send(s, r);
        }
    }
    void Send(Socket s, byte[] b) { lock (wlock) try { int o = 0; while (o < b.Length) o += s.Send(b, o, b.Length - o, SocketFlags.None); } catch { try { s.Close(); } catch { } } }
    static bool Read(Socket s, byte[] b, int n) { int o = 0; while (o < n) { int k = s.Receive(b, o, n - o, SocketFlags.None); if (k <= 0) return false; o += k; } return true; }
    static int Be16(byte[] b, int o) { return b[o] << 8 | b[o + 1]; } static int Be32(byte[] b, int o) { return b[o] << 24 | b[o + 1] << 16 | b[o + 2] << 8 | b[o + 3]; }
    static void P32(byte[] b, int o, int v) { b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v; }
    static void W16(Stream m, int v) { m.WriteByte((byte)(v >> 8)); m.WriteByte((byte)v); } static void W32(Stream m, int v) { W16(m, v >> 16 & 65535); W16(m, v & 65535); }
}

// 64 kHz to 48 kHz: three out for every four in, through a low-pass filter.
sealed class Resample64To48
{
    const int Taps = 96; static readonly double[] F = Make(); readonly double[] hist = new double[Taps / 3 + 4]; int phase; readonly List<short> res = new List<short>();
    static double[] Make() { var f = new double[Taps]; double sum = 0; for (int i = 0; i < Taps; i++) { double x = i - (Taps - 1) / 2.0, c = 0.92 / 4; f[i] = (x == 0 ? 2 * c : Math.Sin(2 * Math.PI * c * x) / (Math.PI * x)) * (0.42 - 0.5 * Math.Cos(2 * Math.PI * i / (Taps - 1)) + 0.08 * Math.Cos(4 * Math.PI * i / (Taps - 1))); sum += f[i]; } for (int i = 0; i < Taps; i++) f[i] *= 3 / sum; return f; }
    public short[] Run(short[] s, int n)
    {
        res.Clear();
        for (int i = 0; i < n; i++)
        {
            Array.Copy(hist, 0, hist, 1, hist.Length - 1); hist[0] = s[i];
            for (; phase < 3; phase += 4) { double v = 0; for (int k = 0, t = phase; t < Taps; k++, t += 3) v += hist[k] * F[t]; res.Add((short)Math.Max(-32768, Math.Min(32767, Math.Round(v)))); }
            phase -= 3;
        }
        return res.ToArray();
    }
}

// AAC-ELD to sound. For now with a separate FFmpeg program.
sealed class MicCodec
{
    public event Action<short[], int> Sound; Process p; Stream to; public long Frames; int skip;
    // FFmpeg reads Matroska from a pipe: a head that says what the sound is, then a small block for every frame.
    static byte[] El(string id, params byte[][] parts)
    {
        var m = new MemoryStream(); foreach (var b in parts) m.Write(b, 0, b.Length); var d = m.ToArray(); m = new MemoryStream();
        for (int i = 0; i < id.Length; i += 2) m.WriteByte(Convert.ToByte(id.Substring(i, 2), 16));
        if (d.Length < 127) m.WriteByte((byte)(0x80 | d.Length)); else { m.WriteByte((byte)(0x40 | d.Length >> 8)); m.WriteByte((byte)d.Length); }
        m.Write(d, 0, d.Length); return m.ToArray();
    }
    static byte[] B(params byte[] b) { return b; }
    static readonly byte[] Open = { 1, 255, 255, 255, 255, 255, 255, 255 };          // "until it ends"
    internal static byte[] MkvHead()
    {
        var m = new MemoryStream(); Action<byte[]> w = b => m.Write(b, 0, b.Length);
        w(El("1A45DFA3", El("4286", B(1)), El("42F7", B(1)), El("42F2", B(4)), El("42F3", B(8)), El("4282", Encoding.ASCII.GetBytes("matroska")), El("4287", B(4)), El("4285", B(2))));
        w(B(0x18, 0x53, 0x80, 0x67)); w(Open); w(El("1549A966", El("2AD7B1", B(1, 0x86, 0xA0))));
        w(El("1654AE6B", El("AE", El("D7", B(1)), El("73C5", B(1)), El("83", B(2)), El("86", Encoding.ASCII.GetBytes("A_AAC")), El("63A2", B(0xF8, 0xE6, 0x30, 0)), El("E1", El("B5", B(0x47, 0x3B, 0x80, 0)), El("9F", B(1))))));
        return m.ToArray();
    }
    internal static byte[] MkvFrame(long n, byte[] f)
    {
        var m = new MemoryStream(); int k = (int)(n % 400), at = k * 50; long c = n * 100;
        if (k == 0) { m.Write(B(0x1F, 0x43, 0xB6, 0x75), 0, 4); m.Write(Open, 0, 8); var e = El("E7", B((byte)(c >> 24), (byte)(c >> 16), (byte)(c >> 8), (byte)c)); m.Write(e, 0, e.Length); }
        var d = El("A3", B(0x81, (byte)(at >> 8), (byte)at, 0x80), f); m.Write(d, 0, d.Length); return m.ToArray();
    }
    public void Start(string ffmpeg)
    {
        skip = 480 * 3;
        p = Process.Start(new ProcessStartInfo(ffmpeg, "-hide_banner -loglevel quiet -fflags nobuffer -flags low_delay -probesize 32 -analyzeduration 0 -threads 1 -f matroska -i pipe:0 -f s16le -ac 1 -flush_packets 1 pipe:1") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true });
        to = p.StandardInput.BaseStream; var hd = MkvHead(); to.Write(hd, 0, hd.Length); to.Flush(); var o = p.StandardOutput.BaseStream;
        new Thread(() =>
        {
            var b = new byte[4096]; int have = 0;
            try { while (true) { int n = o.Read(b, have, b.Length - have); if (n <= 0) break; have += n; int c = have / 2; var s = new short[c]; Buffer.BlockCopy(b, 0, s, 0, c * 2); if ((have & 1) != 0) b[0] = b[have - 1]; have &= 1; for (int i = 0; i < c && skip > 0; i++, skip--) s[i] = 0; if (Sound != null) Sound(s, c); } } catch { }
        }) { IsBackground = true, Name = "mic-decoder", Priority = ThreadPriority.AboveNormal }.Start();
    }
    // Does this FFmpeg understand the AirPods' format? Forty frames of silence should come back as sound. Null: yes.
    public static string Check(string ffmpeg)
    {
        long got = 0; int loud = 0; var c = new MicCodec(); c.Sound += (s, n) => { for (int i = 0; i < n; i++) if (Math.Abs((int)s[i]) > 8) loud++; Interlocked.Add(ref got, n); };
        try { c.Start(ffmpeg); for (int i = 0; i < 40; i++) c.Frame(new byte[70]); for (int i = 0; i < 100 && Interlocked.Read(ref got) < 36 * 480; i++) Thread.Sleep(100); }
        catch (Exception ex) { return ex.Message; } finally { c.Stop(); }
        return got < 36 * 480 ? "only " + got + " samples came back" : loud > 0 ? "silence came back as noise" : null;
    }
    public void Frame(byte[] f) { try { var l = MkvFrame(Frames, f); to.Write(l, 0, l.Length); to.Flush(); Frames++; } catch { } }
    public void Stop() { try { to.Close(); } catch { } try { if (!p.WaitForExit(500)) p.Kill(); } catch { } }
}
