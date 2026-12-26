// PodPC: Apple's AirPods protocol (AAP, L2CAP PSM 0x1001), spoken through the PodPCProxy service.
//
// The service owns the Bluetooth link; this file is the app's side: a pipe client, a parser for what the
// AirPods report (exact battery, ear state, noise control, who owns the audio, which devices are connected,
// messages relayed from the iPhone), and the smart-routing messages that do Apple's audio handoff.
// Packet layouts are protocol facts documented by the LibrePods project (reverse engineering); the code is ours.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Linq;
using System.Text;
using System.Threading;

// ---------------------------------------------------------------- pipe client
sealed class AapLink
{
    public const string PipeName = "PodPCProxy";
    public event Action<byte[]> Frame;                 // one AAP payload (04 00 04 00 ...)
    public event Action<int, ulong, byte[]> Ble;       // rssi, address, Apple proximity record seen by the controller
    public event Action<byte[]> Mic;                   // microphone messages, only while this client has asked for them ("mic 1")
    public event Action IncomingAcl;
    public event Action<string> Status;                // the raw status line
    public event Action<bool> ServiceUp;               // the pipe connected / dropped
    public event Action<string> Log;

    public volatile bool Up;                           // pipe connected
    public volatile bool AapOpen;                      // the L2CAP channel to the AirPods is open
    public volatile int AclHandle = -1;
    public volatile string Pod;                        // the pair the service speaks to now (12 hex digits; null: an older service)
    public volatile bool PodUp;                        // ... and that pair is linked to this PC
    volatile string want; bool rawOpen; readonly object podLock = new object();
    readonly Queue<byte[]> held = new Queue<byte[]>(); // what a pair the app hasn't turned to yet has said
    public string Want { get { return want; } }
    public volatile string Bluetooth;                 // what the service says about the PC's adapter: ok, moving, down (null: it hasn't said)
    NamedPipeClientStream pipe; StreamWriter writer;
    readonly object wlock = new object();
    Thread thread; volatile bool stop;

    public void Start()
    {
        thread = new Thread(Run) { IsBackground = true, Name = "aap-link" };
        thread.Start();
    }
    public void Stop() { stop = true; try { if (pipe != null) pipe.Dispose(); } catch { } }

    void Run()
    {
        int quietFails = 0;
        while (!stop)
        {
            try
            {
                // Asynchronous (overlapped) handle: on a synchronous one Windows serialises I/O, so every write waited
                // for the reader's pending read to finish - a take-over sat in the pipe until the next advert came in.
                var p = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                p.Connect(2000);
                pipe = p;
                var r = new StreamReader(p, new UTF8Encoding(false));
                lock (wlock) writer = new StreamWriter(p, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
                Up = true; quietFails = 0;
                Fire(ServiceUp, true);
                SendLine("ping");
                string line;
                while (!stop && (line = r.ReadLine()) != null) Handle(line);
            }
            catch (TimeoutException) { quietFails++; }
            catch (Exception ex) { if (quietFails++ < 3 && Log != null) Log("aap link: " + ex.Message); }
            bool was = Up;
            Up = false; AapOpen = false; AclHandle = -1; Bluetooth = null;
            lock (podLock) { rawOpen = false; PodUp = false; Pod = null; held.Clear(); }
            lock (wlock) writer = null;
            try { if (pipe != null) pipe.Dispose(); } catch { }
            pipe = null;
            if (was) Fire(ServiceUp, false);
            for (int i = 0; i < 30 && !stop; i++) Thread.Sleep(100);   // service not installed/running: retry every ~5 s
        }
    }

    // Only the pair the app has turned to is passed on: the app must never take one pair's battery for another's.
    bool Ours { get { return Pod == null || want == null || Pod == want; } }
    public void SetWant(string mac)
    {
        byte[][] late = null;
        lock (podLock) { want = mac; AapOpen = rawOpen && Ours; if (Ours) { late = held.ToArray(); held.Clear(); } }
        if (Status != null) Status("");
        if (late != null && Frame != null) foreach (var f in late) Frame(f);
    }

    internal void Handle(string line)
    {
        int sp = line.IndexOf(' ');
        string kind = sp < 0 ? line : line.Substring(0, sp), rest = sp < 0 ? "" : line.Substring(sp + 1);
        try
        {
            if (kind == "aap")
            {
                var b = Hex(rest); if (b == null) return;
                lock (podLock) if (!Ours) { if (held.Count >= 200) held.Dequeue(); held.Enqueue(b); return; }
                if (Frame != null) Frame(b);
            }
            else if (kind == "mic") { var b = Hex(rest); if (b != null && Mic != null) Mic(b); }
            else if (kind == "pod")
            {
                lock (podLock) { Pod = rest.Trim(); held.Clear(); rawOpen = false; PodUp = false; AapOpen = false; AclHandle = -1; }
                if (Status != null) Status(rest);
            }
            else if (kind == "ble")
            {
                var f = rest.Split(' ');
                if (f.Length == 3 && Ble != null) { var b = Hex(f[2]); if (b != null) Ble(int.Parse(f[0]), Convert.ToUInt64(f[1], 16), b); }
            }
            else if (kind == "acl-incoming") { if (IncomingAcl != null) IncomingAcl(); }
            else if (kind == "status")
            {
                bool open = false; int h = -1; string bt = null, pod = null;
                foreach (var kv in rest.Split(' '))
                {
                    if (kv.StartsWith("aap=")) open = kv == "aap=1";
                    else if (kv.StartsWith("handle=")) int.TryParse(kv.Substring(7), out h);
                    else if (kv.StartsWith("bt=")) bt = kv.Substring(3);
                    else if (kv.StartsWith("pod=")) pod = kv.Substring(4);
                    else if (kv.StartsWith("err=")) break;      // free text from here on
                }
                lock (podLock) { if (pod != Pod) held.Clear(); Pod = pod; rawOpen = open; PodUp = h >= 0; AapOpen = open && Ours; AclHandle = Ours ? h : -1; Bluetooth = bt; }
                if (Status != null) Status(rest);
            }
            else if (kind == "log")
            {
                // the service's own log has the packet trace; keep only its milestones here
                if (Log != null && rest.IndexOf("[hci ", StringComparison.Ordinal) < 0 && rest.IndexOf("[usbip] EP0", StringComparison.Ordinal) < 0
                    && rest.IndexOf("Bulk OUT", StringComparison.Ordinal) < 0 && rest.IndexOf("[usbip] UNLINK", StringComparison.Ordinal) < 0)
                    Log("service: " + rest);
            }
        }
        catch (Exception ex) { if (Log != null) Log("aap link: bad line (" + ex.Message + ")"); }
    }

    void Fire(Action<bool> a, bool v) { if (a != null) try { a(v); } catch { } }

    public Action<byte[]> Tap;                         // self-test: sees what would be sent
    public bool Send(byte[] aap) { if (Tap != null) { Tap(aap); return true; } return SendLine("send " + Hex(aap)); }
    public bool SendLine(string s)
    {
        lock (wlock)
        {
            if (writer == null) return false;
            try { writer.WriteLine(s); return true; } catch { return false; }
        }
    }

    public static string Hex(byte[] b)
    {
        var sb = new StringBuilder(b.Length * 2);
        foreach (var x in b) sb.Append(x.ToString("X2"));
        return sb.ToString();
    }
    public static byte[] Hex(string s)
    {
        s = s.Replace(" ", "");
        if (s.Length % 2 != 0) return null;
        var b = new byte[s.Length / 2];
        for (int i = 0; i < b.Length; i++) b[i] = Convert.ToByte(s.Substring(i * 2, 2), 16);
        return b;
    }
}

// ---------------------------------------------------------------- what the AirPods report
sealed class AapState
{
    // battery: percent 0-100, -1 unknown
    public int L = -1, R = -1, Case = -1;
    public bool LChg, RChg, CaseChg;
    public DateTime BatteryAt = DateTime.MinValue;
    // ear: 0 in ear, 1 out of ear, 2 in case, -1 unknown (primary/secondary as the AirPods report them)
    public int Primary = -1, Secondary = -1;
    public DateTime EarAt = DateTime.MinValue;
    public int ListeningMode = -1;                     // 1 off, 2 noise cancellation, 3 transparency, 4 adaptive
    public int OwnsConnection = -1;                    // 1 this PC owns the audio route, 0 another device does
    public string AudioSourceMac; public int AudioSourceType = -1;   // 0 none, 1 call, 2 media
    public List<string> Connected = new List<string>();              // other hosts connected to the AirPods
    public Dictionary<string, string> HostKind = new Dictionary<string, string>();   // mac -> iPhone/iPad/Mac (from relayed messages)
    public Dictionary<string, string> HostCalled = new Dictionary<string, string>(); // mac -> the name it introduces itself with
    public readonly Dictionary<int, int> Settings = new Dictionary<int, int>();      // control id -> value, as the AirPods last reported it
    public int Setting(int id) { int v; return Settings.TryGetValue(id, out v) ? v : -1; }
    public int Conversation = -1;                      // 1/2 you're speaking, 3 stopped, 8/9 normal
    public string Name, Model, Firmware;
    public byte[] Irk, EncKey;                         // proximity keys (identity + encrypted BLE battery)

    public event Action<string> Changed;               // "battery", "ear", "mode", "owns", "source", "devices", "relay", "conversation", "info", "keys", "stem"
    public event Action<string, bool> RelayFromHost;   // sender mac, wants us to give up the route (true) / show nearby UI (false)
    public event Action<int, int> Stem;                // press type, bud

    public bool AnyInEar { get { return Primary == 0 || Secondary == 0; } }
    public int InEarCount { get { return (Primary == 0 ? 1 : 0) + (Secondary == 0 ? 1 : 0); } }

    void Fire(string what) { if (Changed != null) try { Changed(what); } catch { } }

    // Another pair: nothing the last one said applies.
    public void Reset()
    {
        L = R = Case = -1; LChg = RChg = CaseChg = false; BatteryAt = EarAt = DateTime.MinValue; Primary = Secondary = -1;
        ListeningMode = OwnsConnection = AudioSourceType = Conversation = -1; AudioSourceMac = null; Connected = new List<string>();
        Settings.Clear(); Name = Model = Firmware = null; Irk = EncKey = null;
    }

    public void Parse(byte[] p)
    {
        if (p.Length < 6 || p[0] != 0x04 || p[1] != 0x00 || p[2] != 0x04 || p[3] != 0x00) return;
        int op = p[4] | p[5] << 8;
        switch (op)
        {
            case 0x04:      // battery: [6] count, then [component][01][level][status][01]; 02 right, 04 left, 08 case; status 01 charging 02 discharging 04 disconnected
                if (p.Length < 7) return;
                for (int i = 0, o = 7; i < p[6] && o + 4 < p.Length + 1 && o + 3 < p.Length; i++, o += 5)
                {
                    int comp = p[o], lvl = p[o + 2], st = p[o + 3];
                    int v = st == 4 ? -1 : lvl;
                    bool chg = st == 1;
                    if (comp == 4) { L = v; LChg = chg; }
                    else if (comp == 2) { R = v; RChg = chg; }
                    else if (comp == 8) { Case = v; CaseChg = chg; }
                    else if (comp == 1) { L = R = v; LChg = RChg = chg; }      // single-battery models
                }
                BatteryAt = DateTime.Now; Fire("battery"); break;
            case 0x06:      // ear detection: [6] primary, [7] secondary; 00 in ear, 01 out, 02 in case
                if (p.Length < 8) return;
                Primary = p[6]; Secondary = p[7]; EarAt = DateTime.Now; Fire("ear"); break;
            case 0x09:      // control command: [6] id, [7..10] value
                if (p.Length < 8) return;
                Settings[p[6]] = p[7];
                if (p[6] == 0x0D) { ListeningMode = p[7]; Fire("mode"); }
                else if (p[6] == 0x06) { OwnsConnection = p[7] == 1 ? 1 : 0; Fire("owns"); }
                else Fire("setting");
                break;
            case 0x0E:      // audio source: [6..11] mac (reversed), [12] type
                if (p.Length < 13) return;
                AudioSourceMac = Mac(p, 6, true); AudioSourceType = p[12]; Fire("source"); break;
            case 0x2E:      // connected devices: [8] count, then 6-byte mac + 2 info bytes each
                if (p.Length < 9) return;
                var list = new List<string>();
                for (int i = 0, o = 9; i < p[8] && o + 8 <= p.Length; i++, o += 8) list.Add(Mac(p, o, false));
                Connected = list; Fire("devices"); break;
            case 0x11:      // smart routing message relayed from another host: [6..11] sender (reversed), then its message
                if (p.Length < 12) return;
                string sender = Mac(p, 6, true);
                string text = Encoding.ASCII.GetString(p, 12, p.Length - 12);
                if (text.Contains("iPad")) HostKind[sender] = "iPad";
                else if (text.Contains("Mac")) HostKind[sender] = "Mac";
                else if (text.Contains("iPhone")) HostKind[sender] = "iPhone";
                string called = HostNames.From(p, 12, sender); if (called != null) HostCalled[sender] = called;
                if (RelayFromHost != null)
                {
                    if (text.Contains("SetOwnershipToFalse")) RelayFromHost(sender, true);
                    else if (text.Contains("ShowNearbyUI")) RelayFromHost(sender, false);
                }
                Fire("relay"); break;
            case 0x19:      // stem press: [6] type, [7] bud
                if (p.Length >= 8 && Stem != null) Stem(p[6], p[7]);
                Fire("stem"); break;
            case 0x1D:      // device info: NUL-separated strings (name, model number, manufacturer, serials, firmware ...)
                var parts = Encoding.UTF8.GetString(p, 6, p.Length - 6).Split('\0');
                var vals = new List<string>();
                // Length and count bytes sit between the strings, so drop control characters and one-letter leftovers,
                // and find the model number ("A3454") by its shape, not by counting fields.
                foreach (var s in parts)
                {
                    string t = new string(s.Where(c => !char.IsControl(c) && c != '\uFFFD').ToArray()).Trim();
                    if (t.Length > 1) vals.Add(t);
                }
                int mi = vals.FindIndex(v => System.Text.RegularExpressions.Regex.IsMatch(v, @"^A\d{4}$"));
                if (mi >= 0) Model = vals[mi];
                if (mi != 0 && vals.Count > 0) Name = vals[0];
                string fw = vals.Skip(mi + 1).FirstOrDefault(v => System.Text.RegularExpressions.Regex.IsMatch(v, @"^\d+(\.\d+){2,}$|^\d[A-Z]\d+[a-z]?$"));
                if (fw != null) Firmware = fw;
                Fire("info"); break;
            case 0x31:      // proximity keys: [6] count, then [type][?][len][?][key]; type 01 IRK, 04 encryption key
                if (p.Length < 7) return;
                for (int i = 0, o = 7; i < p[6] && o + 4 <= p.Length; i++)
                {
                    int type = p[o], len = p[o + 2];
                    if (o + 4 + len > p.Length) break;
                    var key = new byte[len]; Buffer.BlockCopy(p, o + 4, key, 0, len);
                    if (type == 1) Irk = key; else if (type == 4) EncKey = key;
                    o += 4 + len;
                }
                Fire("keys"); break;
            case 0x4B:      // conversation awareness: 04 00 04 00 4B 00 02 00 01 [level]
                if (p.Length >= 10) { Conversation = p[9]; Fire("conversation"); }
                break;
        }
    }

    // "AA:BB:CC:DD:EE:FF"
    public static string Mac(byte[] p, int o, bool reversed)
    {
        var sb = new StringBuilder(17);
        for (int i = 0; i < 6; i++)
        {
            if (i > 0) sb.Append(':');
            sb.Append(p[o + (reversed ? 5 - i : i)].ToString("X2"));
        }
        return sb.ToString();
    }
}

// ---------------------------------------------------------------- packets we send
static class AapPackets
{
    static readonly byte[] H = { 0x04, 0x00, 0x04, 0x00 };
    static byte[] Cat(params byte[][] parts)
    {
        int n = 0; foreach (var x in parts) n += x.Length;
        var r = new byte[n]; int o = 0;
        foreach (var x in parts) { Buffer.BlockCopy(x, 0, r, o, x.Length); o += x.Length; }
        return r;
    }
    static byte[] Op(int op) { return new byte[] { (byte)op, (byte)(op >> 8) }; }

    public static byte[] Control(byte id, byte v1) { return Cat(H, Op(0x09), new byte[] { id, v1, 0, 0, 0 }); }
    // 1 off, 2 noise cancellation, 3 transparency, 4 adaptive
    public static byte[] ListeningMode(int mode) { return Control(0x0D, (byte)mode); }
    public static byte[] OwnsConnection(bool own) { return Control(0x06, (byte)(own ? 1 : 0)); }
    // Settings kept in the AirPods themselves, so the iPhone shows the same value: 1 on, 2 off.
    public const int OneBudNoiseControl = 0x1B, PersonalizedVolume = 0x26, Conversation = 0x28, AllowOff = 0x34;
    public static byte[] Switch(int id, bool on) { return Control((byte)id, (byte)(on ? 1 : 2)); }
    public static byte[] RequestProximityKeys() { return Cat(H, Op(0x30), new byte[] { 0x05, 0x00 }); }   // IRK | encryption key
    public static byte[] RequestConnectedDevices() { return Cat(H, Op(0x2D), new byte[] { 0x00, 0x00 }); }

    // Smart routing relay (opcode 0x10): [target mac, reversed][length u16 LE][message]. The message is
    // 0x01 followed by an OPACK dictionary (Apple's compact binary format).
    static byte[] Relay(string targetMac, byte[] message)
    {
        var mac = MacBytes(targetMac); Array.Reverse(mac);
        return Cat(H, Op(0x10), mac, new byte[] { (byte)message.Length, (byte)(message.Length >> 8) }, message);
    }

    // We take the audio route: tell the other host (the iPhone) to give it up. This is what makes the
    // iPhone show "Moved to ..." (message layout as documented by the LibrePods project's protocol notes).
    public static byte[] HijackRequest(string targetMac)
    {
        var o = new Opack();
        o.Raw(0x01); o.Dict(5);
        o.Str("localscore"); o.Raw(0x30, 0x64);                              // 100
        o.Str("reason"); o.Str("Hijackv2");
        o.Str("audioRoutingScore"); o.Raw(0x31, 0x2D, 0x01);                 // 301
        o.Str("audioRoutingSetOwnershipToFalse"); o.Raw(0x01);              // true
        o.Str("remotescore"); o.Raw(0xA5);                                   // back-reference, as Apple sends it
        return Relay(targetMac, o.ToArray());
    }

    // Asks the other host to show its "nearby" UI for the move (the ShowNearbyUI message the LibrePods project documents).
    public static byte[] ShowNearbyUI(string targetMac)
    {
        var o = new Opack();
        o.Raw(0x01); o.Dict(6);
        o.Str("SmartRoutingKeyShowNearbyUI"); o.Raw(0x01);
        o.Str("localscore"); o.Raw(0x31, 0x2D, 0x01);
        o.Str("reason"); o.Str("hijackv2");
        o.Str("audioRoutingScore"); o.Raw(0xA2);
        o.Str("audioRoutingSetOwnershipToFalse"); o.Raw(0x01);
        o.Str("remotescore"); o.Raw(0xA2);
        return Relay(targetMac, o.ToArray());
    }

    // What we are playing: tells the other host this PC is a streaming source (well-formed OPACK).
    public static byte[] MediaInformation(string targetMac, string selfMac, string selfName, bool streaming)
    {
        var o = new Opack();
        o.Raw(0x01); o.Dict(5);
        o.Str("PlayingApp"); o.Str("com.apple.Music");
        o.Str("HostStreamingState"); o.Str(streaming ? "YES" : "NO");
        o.Str("btAddress"); o.Str(selfMac);
        o.Str("btName"); o.Str(selfName);
        o.Str("otherDeviceAudioCategory"); o.Raw(0x31, 0x2D, 0x01);
        return Relay(targetMac, o.ToArray());
    }

    // Sent to a host that has just connected to the AirPods: who we are (LibrePods' "media information new device").
    public static byte[] MediaInformationNewDevice(string targetMac, string selfMac, string selfName)
    {
        var o = new Opack();
        o.Raw(0x01); o.Dict(5);
        o.Str("playingApp"); o.Str("NA");
        o.Str("hostStreamingState"); o.Str("NO");
        o.Str("btAddress"); o.Str(selfMac);
        o.Str("btName"); o.Str(selfName);
        o.Str("otherDeviceAudioCategory"); o.Raw(0x30, 0x64);
        return Relay(targetMac, o.ToArray());
    }

    // "Add TiPi device" (two-host mode) for a host that has just connected.
    public static byte[] AddTiPi(string targetMac, string selfMac, string selfName)
    {
        var o = new Opack();
        o.Raw(0x01); o.Dict(5);
        o.Str("idleTime"); o.Raw(0x08);                                       // 0
        o.Str("newTipi"); o.Raw(0x01);                                        // true
        o.Str("btAddress"); o.Str(selfMac);
        o.Str("btName"); o.Str(selfName);
        o.Str("nearbyAudioScore"); o.Raw(0x0E);                               // 6
        return Relay(targetMac, o.ToArray());
    }

    // The other host's banner was tapped ("move back"): we give the route up.
    public static byte[] HijackReversed(string targetMac)
    {
        var o = new Opack();
        o.Raw(0x01); o.Dict(3);
        o.Str("audioRoutingSetOwnershipToFalse"); o.Raw(0x01);
        o.Str("audioRoutingShowReverseUI"); o.Raw(0x01);
        o.Str("reason"); o.Str("ReverseBannerTapped");
        return Relay(targetMac, o.ToArray());
    }

    public static byte[] MacBytes(string mac)
    {
        var s = mac.Replace(":", "").Replace("-", "");
        var b = new byte[6];
        for (int i = 0; i < 6; i++) b[i] = Convert.ToByte(s.Substring(i * 2, 2), 16);
        return b;
    }
}

// Minimal OPACK writer: short strings (0x40 + length, up to 31 bytes), dictionaries (0xE0 + count),
// and raw bytes for values we copy as Apple sends them.
sealed class Opack
{
    readonly MemoryStream m = new MemoryStream();
    public void Raw(params byte[] b) { m.Write(b, 0, b.Length); }
    public void Dict(int n) { m.WriteByte((byte)(0xE0 + n)); }
    public void Str(string s)
    {
        var b = Encoding.UTF8.GetBytes(s);
        if (b.Length <= 0x1F) m.WriteByte((byte)(0x40 + b.Length));
        else { m.WriteByte(0x61); m.WriteByte((byte)b.Length); }          // 1-byte length form
        m.Write(b, 0, b.Length);
    }
    public void RawStr(string s) { var b = Encoding.UTF8.GetBytes(s); m.Write(b, 0, b.Length); }
    public byte[] ToArray() { return m.ToArray(); }
}

// ---------------------------------------------------------------- this PC's Bluetooth address
static class Radio
{
    [StructLayout(LayoutKind.Sequential)] struct BLUETOOTH_FIND_RADIO_PARAMS { public int dwSize; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct BLUETOOTH_RADIO_INFO
    {
        public int dwSize; public ulong address;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)] public string szName;
        public uint ulClassofDevice; public ushort lmpSubversion; public ushort manufacturer;
    }
    [DllImport("bthprops.cpl", SetLastError = true)] static extern IntPtr BluetoothFindFirstRadio(ref BLUETOOTH_FIND_RADIO_PARAMS p, out IntPtr radio);
    [DllImport("bthprops.cpl")] static extern bool BluetoothFindRadioClose(IntPtr find);
    [DllImport("bthprops.cpl")] static extern int BluetoothGetRadioInfo(IntPtr radio, ref BLUETOOTH_RADIO_INFO info);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

    // "AA:BB:CC:DD:EE:FF", or null if there's no radio
    public static string Address(out string name)
    {
        name = null;
        var p = new BLUETOOTH_FIND_RADIO_PARAMS { dwSize = Marshal.SizeOf(typeof(BLUETOOTH_FIND_RADIO_PARAMS)) };
        IntPtr radio; IntPtr f = BluetoothFindFirstRadio(ref p, out radio);
        if (f == IntPtr.Zero) return null;
        try
        {
            var info = new BLUETOOTH_RADIO_INFO { dwSize = Marshal.SizeOf(typeof(BLUETOOTH_RADIO_INFO)) };
            if (BluetoothGetRadioInfo(radio, ref info) != 0) return null;
            name = info.szName;
            var sb = new StringBuilder();
            for (int i = 5; i >= 0; i--) { if (i < 5) sb.Append(':'); sb.Append(((info.address >> (8 * i)) & 0xFF).ToString("X2")); }
            return sb.ToString();
        }
        finally { CloseHandle(radio); BluetoothFindRadioClose(f); }
    }
}
