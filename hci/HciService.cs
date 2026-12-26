// Ported from Gumko/airpods-native-win (MIT), crates/airpods-hci-service/src/main.rs, scm.rs and ipc_server.rs
// (paired-AirPods discovery from crates/airpods-transport/src/pnp.rs; service setup from scripts/service.ps1).
//
// PodPCProxy.exe: the HCI proxy host.
//   --status                          read-only report (adapter, backup, AirPods, usbip-win2, service, self-tests)
//   --selftest                        pure in-memory self-tests
//   --restore-bluetooth [--force]     put the Bluetooth adapter back on its original driver (Administrator)
//   --run-console [--auto-takeover] [--mac XXXXXXXXXXXX]   run the proxy in this console (Ctrl+C restores)
//   --service [--mac ...]             Windows service entry point (SCM only)
//   --install-service [--mac ...]     install + start service "PodPCProxy" (Administrator)
//   --uninstall-service               restore Bluetooth, then delete the service (Administrator)
//
// C# 5 only (csc from .NET Framework 4).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

// ================================================================ logging
// Never blocks the caller (sink callbacks run under the MITM lock): lines are queued and written by one
// background thread to the console, %ProgramData%\PodPC\hci.log and the pipe clients ("log <text>").
public static class HciLog
{
    static readonly object gate = new object();
    static readonly Queue<string[]> queue = new Queue<string[]>();
    static readonly AutoResetEvent kick = new AutoResetEvent(false);
    static readonly ManualResetEvent idle = new ManualResetEvent(true);
    static Thread writer;
    static string filePath;
    static int dropped;
    public static volatile Action<string> Tap;
    public static bool ToConsole = true;

    public static void EnableFile()
    {
        try
        {
            if (!DriverSwap.StateDirTrusted()) return;
            filePath = Path.Combine(DriverSwap.StateDir, "hci.log");
        }
        catch { }
    }

    public static void Info(string msg)
    {
        string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + msg;
        lock (gate)
        {
            if (queue.Count >= 4000) { dropped++; return; }
            queue.Enqueue(new[] { line, msg });
            idle.Reset();
            if (writer == null)
            {
                writer = new Thread(WriterLoop);
                writer.IsBackground = true;
                writer.Name = "hci-log";
                writer.Start();
            }
        }
        kick.Set();
    }

    public static void Flush(int timeoutMs)
    {
        kick.Set();
        idle.WaitOne(timeoutMs);
    }

    static void WriterLoop()
    {
        while (true)
        {
            kick.WaitOne(1000);
            while (true)
            {
                var batch = new List<string[]>();
                int lost;
                lock (gate)
                {
                    while (queue.Count > 0 && batch.Count < 256) batch.Add(queue.Dequeue());
                    lost = dropped;
                    dropped = 0;
                    if (batch.Count == 0) { idle.Set(); break; }
                }
                var sb = new StringBuilder();
                if (lost > 0) sb.Append("(log: dropped " + lost + " lines)\r\n");
                foreach (string[] l in batch) sb.Append(l[0]).Append("\r\n");
                string text = sb.ToString();
                if (ToConsole) { try { Console.Error.Write(text); } catch { } }
                string fp = filePath;
                if (fp != null)
                {
                    try
                    {
                        var fi = new FileInfo(fp);
                        if (fi.Exists && fi.Length > 4 * 1024 * 1024)
                        {
                            string old = fp + ".1";
                            if (File.Exists(old)) File.Delete(old);
                            File.Move(fp, old);
                        }
                        File.AppendAllText(fp, text, Encoding.UTF8);
                    }
                    catch { }
                }
                Action<string> tap = Tap;
                if (tap != null) foreach (string[] l in batch) { try { tap(l[1]); } catch { } }
            }
        }
    }
}

// ================================================================ hex helpers
public static class HciHex
{
    public static string Encode(byte[] b)
    {
        if (b == null) return "";
        var sb = new StringBuilder(b.Length * 2);
        foreach (byte x in b) sb.Append(x.ToString("X2"));
        return sb.ToString();
    }

    // null if not an even-length hex string.
    public static byte[] Decode(string s)
    {
        if (s == null) return null;
        s = s.Trim();
        if (s.Length == 0 || (s.Length & 1) != 0) return null;
        var r = new byte[s.Length / 2];
        for (int i = 0; i < r.Length; i++)
        {
            int hi = Nib(s[2 * i]), lo = Nib(s[2 * i + 1]);
            if (hi < 0 || lo < 0) return null;
            r[i] = (byte)((hi << 4) | lo);
        }
        return r;
    }

    static int Nib(char c)
    {
        if (c >= '0' && c <= '9') return c - '0';
        if (c >= 'A' && c <= 'F') return c - 'A' + 10;
        if (c >= 'a' && c <= 'f') return c - 'a' + 10;
        return -1;
    }
}

// ================================================================ paired AirPods discovery (pnp.rs)
public sealed class AirPodsInfo
{
    public string Name = "AirPods";
    public ulong Address;
    public int ProductId = -1;
    public bool Connected;
    public bool AapService;      // "AAP Server" SDP service (74EC2172-...) enumerated by Windows
    public int Rank;
    public string Mac
    {
        get
        {
            string h = Address.ToString("X12");
            return string.Join(":", Enumerable.Range(0, 6).Select(i => h.Substring(i * 2, 2)));
        }
    }
    public override string ToString()
    {
        return Name + " " + Mac + " pid=" + (ProductId < 0 ? "?" : "0x" + ProductId.ToString("X4"))
            + " aap-sdp=" + (AapService ? "yes" : "no") + " connected=" + (Connected ? "yes" : "no");
    }
}

public static class HciAirPods
{
    const string AapUuid = "74EC2172-0BAD-4D01-8F77-997B2BE0722A";
    static readonly int[] KnownPids = { 0x2002, 0x200F, 0x2013, 0x2019, 0x201B, 0x2036, 0x2030, 0x200E, 0x2014, 0x2024, 0x2027, 0x200A, 0x201F, 0x202D };

    [StructLayout(LayoutKind.Sequential)]
    struct BT_SEARCH { public int dwSize, fReturnAuthenticated, fReturnRemembered, fReturnUnknown, fReturnConnected, fIssueInquiry; public byte cTimeoutMultiplier; public IntPtr hRadio; }
    [StructLayout(LayoutKind.Sequential)]
    struct SYSTEMTIME { public ushort a, b, c, d, e, f, g, h; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct BT_DEVICE_INFO
    {
        public int dwSize;
        public ulong Address;
        public uint ulClassofDevice;
        public int fConnected, fRemembered, fAuthenticated;
        public SYSTEMTIME stLastSeen, stLastUsed;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)] public string szName;
    }
    [DllImport("bthprops.cpl", SetLastError = true)] static extern IntPtr BluetoothFindFirstDevice(ref BT_SEARCH p, ref BT_DEVICE_INFO info);
    [DllImport("bthprops.cpl", SetLastError = true)] static extern bool BluetoothFindNextDevice(IntPtr h, ref BT_DEVICE_INFO info);
    [DllImport("bthprops.cpl", SetLastError = true)] static extern bool BluetoothFindDeviceClose(IntPtr h);

    sealed class Agg { public int Pid = -1; public bool Aap; }

    static bool Known(int pid) { return pid >= 0 && KnownPids.Contains(pid); }

    static int RankOf(AirPodsInfo i)
    {
        bool known = Known(i.ProductId);
        bool isAirPods = i.AapService || known || i.Name.IndexOf("airpods", StringComparison.OrdinalIgnoreCase) >= 0;
        return (isAirPods ? 64 : 0) | (i.Connected && i.AapService ? 32 : 0) | (i.AapService ? 16 : 0) | (i.Connected ? 8 : 0)
             | (known ? 4 : 0) | (i.ProductId >= 0 ? 2 : 0) | (i.Address != 0 ? 1 : 0);
    }

    static bool TryParse(string id, out ulong addr, out int pid, out bool aap)
    {
        addr = 0; pid = -1; aap = false;
        string up = id.ToUpperInvariant();
        int v = up.IndexOf("VID&0001004C_PID&", StringComparison.Ordinal);
        if (v < 0) return false;
        string ph = new string(up.Substring(v + 17).TakeWhile(Uri.IsHexDigit).Take(4).ToArray());
        if (ph.Length == 4) pid = int.Parse(ph, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        aap = up.Contains(AapUuid);
        string last = up.Substring(up.LastIndexOf('\\') + 1);
        foreach (string tok in last.Split('&', '_'))
            if (tok.Length == 12 && tok.All(Uri.IsHexDigit)) { addr = ulong.Parse(tok, NumberStyles.HexNumber, CultureInfo.InvariantCulture); break; }
        return true;
    }

    // Read-only. Best candidate first; only devices that look like AirPods.
    public static List<AirPodsInfo> FindAll()
    {
        var byAddr = new Dictionary<ulong, Agg>();
        IntPtr set = DsNative.SetupDiGetClassDevsW(IntPtr.Zero, "BTHENUM", IntPtr.Zero, DsNative.DIGCF_ALLCLASSES | DsNative.DIGCF_PRESENT);
        if (set != DsNative.INVALID)
        {
            IntPtr dev = DsNative.AllocDevInfo();
            try
            {
                for (uint i = 0; ; i++)
                {
                    DsNative.ResetDevInfo(dev);
                    if (!DsNative.SetupDiEnumDeviceInfo(set, i, dev)) break;
                    string id = DsNative.InstanceIdOf(set, dev);
                    ulong addr; int pid; bool aap;
                    if (id == null || !TryParse(id, out addr, out pid, out aap) || addr == 0) continue;
                    Agg g;
                    if (!byAddr.TryGetValue(addr, out g)) { g = new Agg(); byAddr[addr] = g; }
                    if (g.Pid < 0 || (!Known(g.Pid) && Known(pid))) g.Pid = pid;
                    g.Aap |= aap;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(dev);
                DsNative.SetupDiDestroyDeviceInfoList(set);
            }
        }

        var bt = new List<AirPodsInfo>();
        try
        {
            var p = new BT_SEARCH();
            p.dwSize = Marshal.SizeOf(typeof(BT_SEARCH));
            p.fReturnAuthenticated = 1; p.fReturnRemembered = 1; p.fReturnConnected = 1;
            var info = new BT_DEVICE_INFO();
            info.dwSize = Marshal.SizeOf(typeof(BT_DEVICE_INFO));
            IntPtr h = BluetoothFindFirstDevice(ref p, ref info);
            if (h != IntPtr.Zero)
            {
                try
                {
                    do
                    {
                        var d = new AirPodsInfo();
                        d.Name = string.IsNullOrEmpty(info.szName) ? "AirPods" : info.szName;
                        d.Address = info.Address;
                        d.Connected = info.fConnected != 0;
                        bt.Add(d);
                        info = new BT_DEVICE_INFO();
                        info.dwSize = Marshal.SizeOf(typeof(BT_DEVICE_INFO));
                    } while (BluetoothFindNextDevice(h, ref info));
                }
                finally { BluetoothFindDeviceClose(h); }
            }
        }
        catch { }

        var cands = new List<AirPodsInfo>();
        foreach (AirPodsInfo d in bt)
        {
            Agg g;
            if (byAddr.TryGetValue(d.Address, out g)) { d.ProductId = g.Pid; d.AapService = g.Aap; cands.Add(d); }
            else if (d.Name.IndexOf("airpods", StringComparison.OrdinalIgnoreCase) >= 0) cands.Add(d);
        }
        if (cands.Count == 0)
            foreach (var kv in byAddr)
            {
                var d = new AirPodsInfo();
                d.Address = kv.Key; d.ProductId = kv.Value.Pid; d.AapService = kv.Value.Aap;
                cands.Add(d);
            }
        foreach (AirPodsInfo c in cands) c.Rank = RankOf(c);
        return cands.Where(c => (c.Rank & 64) != 0 && c.Address != 0)
                    .Select((c, i) => new { c, i }).OrderByDescending(x => x.c.Rank).ThenBy(x => x.i).Select(x => x.c).ToList();
    }

    // Paired controllers, keyboards and mice that use classic Bluetooth. The link keys only SYSTEM can read also tell
    // (Pairings.AtRisk); this is for setup, which runs as you or as an administrator.
    public static List<string> PairedPeripherals()
    {
        var names = new List<string>();
        try
        {
            var p = new BT_SEARCH(); p.dwSize = Marshal.SizeOf(typeof(BT_SEARCH)); p.fReturnAuthenticated = 1;
            var info = new BT_DEVICE_INFO(); info.dwSize = Marshal.SizeOf(typeof(BT_DEVICE_INFO));
            IntPtr h = BluetoothFindFirstDevice(ref p, ref info);
            if (h == IntPtr.Zero) return names;
            try
            {
                do
                {
                    if (((info.ulClassofDevice >> 8) & 0x1F) == 0x05) names.Add(string.IsNullOrEmpty(info.szName) ? "a Bluetooth device" : info.szName);
                    info = new BT_DEVICE_INFO(); info.dwSize = Marshal.SizeOf(typeof(BT_DEVICE_INFO));
                } while (BluetoothFindNextDevice(h, ref info));
            }
            finally { BluetoothFindDeviceClose(h); }
        }
        catch { }
        return names;
    }

    public static string NormalizeMac(string mac)
    {
        if (mac == null) return null;
        string m = mac.Replace(":", "").Replace("-", "").Trim().ToUpperInvariant();
        if (m.Length != 12 || !m.All(Uri.IsHexDigit)) throw new ArgumentException("--mac must be 12 hex digits, e.g. --mac A1B2C3D4E5F6");
        return m;
    }

    public static AirPodsInfo Select(string mac, out string note)
    {
        note = null;
        List<AirPodsInfo> all = FindAll();
        if (mac != null)
        {
            ulong want = ulong.Parse(NormalizeMac(mac), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            AirPodsInfo m = all.FirstOrDefault(a => a.Address == want);
            if (m != null) return m;
            if (all.Count == 0) throw new InvalidOperationException("AirPods " + mac + " are not paired with this PC (or Bluetooth is off)");
            // The pair chosen at setup is gone, but another one is here. Which one is followed changes as they connect anyway.
            note = "the AirPods chosen at setup aren't paired any more; starting with " + all[0].Mac;
            return all[0];
        }
        if (all.Count == 0) throw new InvalidOperationException("No paired AirPods found in Windows Bluetooth");
        AirPodsInfo best = all[0];
        if (all.Count > 1 && !best.Connected)
            note = "several AirPods are paired and none is connected; using " + best.Mac + " (pass --mac to choose)";
        return best;
    }
}

// ================================================================ named pipe server (ipc_server.rs)
// \\.\pipe\PodPCProxy, UTF-8 lines. Interactive users + SYSTEM + Administrators; remote clients rejected.
// Broadcasts never block: each client has a bounded queue and its own writer thread with a write timeout;
// a client that falls behind is disconnected.
public sealed class HciPipeServer : IHciSink
{
    public const string PipeName = "PodPCProxy";
    const int MaxClients = 16;

    readonly object gate = new object();
    readonly List<HciPipeClient> clients = new List<HciPipeClient>();
    readonly ManualResetEvent stopEv = new ManualResetEvent(false);
    readonly AutoResetEvent statusKick = new AutoResetEvent(false);
    Thread acceptThread, statusThread;
    volatile bool stopping;
    IntPtr sd = IntPtr.Zero, sa = IntPtr.Zero;
    IHciMitm mitm;
    object mitmLock;
    TxWaker waker;
    volatile bool attached;
    volatile string bluetooth = "ok";
    ulong picked;                       // the app's choice, for a proxy that isn't up yet
    volatile HciPipeClient micOwner;    // the one client that has asked for the microphone
    readonly object cacheGate = new object();
    readonly SortedDictionary<int, string> settings = new SortedDictionary<int, string>();
    int lastActive = -2;
    int nextId;

    [StructLayout(LayoutKind.Sequential)] struct SECURITY_ATTRIBUTES { public int nLength; public IntPtr lpSecurityDescriptor; public int bInheritHandle; }
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateNamedPipeW(string name, uint openMode, uint pipeMode, uint maxInst, uint outBuf, uint inBuf, uint timeout, IntPtr sa);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl, uint rev, out IntPtr sd, IntPtr size);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr p);

    public void Start()
    {
        // LocalSystem + Administrators full, interactive desktop users read/write (like ipc_server.rs).
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW("D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGW;;;IU)", 1, out sd, IntPtr.Zero) || sd == IntPtr.Zero)
        {
            HciLog.Info("[pipe] could not build the pipe security descriptor; pipe disabled");
            return;
        }
        var s = new SECURITY_ATTRIBUTES();
        s.nLength = Marshal.SizeOf(typeof(SECURITY_ATTRIBUTES));
        s.lpSecurityDescriptor = sd;
        sa = Marshal.AllocHGlobal(s.nLength);
        Marshal.StructureToPtr(s, sa, false);
        HciLog.Tap = delegate(string m) { Broadcast("log " + Clean(m)); };
        acceptThread = new Thread(AcceptLoop);
        acceptThread.IsBackground = true;
        acceptThread.Name = "pipe-accept";
        acceptThread.Start();
        statusThread = new Thread(StatusLoop);
        statusThread.IsBackground = true;
        statusThread.Name = "pipe-status";
        statusThread.Start();
    }

    public void Stop()
    {
        if (stopping) return;
        Broadcast(BuildStatus("service stopping"));
        Thread.Sleep(100);
        stopping = true;
        HciLog.Tap = null;
        stopEv.Set();
        if (acceptThread != null) acceptThread.Join(2000);
        if (statusThread != null) statusThread.Join(2000);
        HciPipeClient[] all;
        lock (gate) all = clients.ToArray();
        foreach (HciPipeClient c in all) c.Close("server stopping");
        if (sa != IntPtr.Zero) { Marshal.FreeHGlobal(sa); sa = IntPtr.Zero; }
        if (sd != IntPtr.Zero) { LocalFree(sd); sd = IntPtr.Zero; }
    }

    // ---- proxy binding
    public void AttachProxy(IHciMitm m, object l, TxWaker w)
    {
        ulong want;
        lock (gate) { mitm = m; mitmLock = l; waker = w; want = picked; }
        if (want != 0) lock (l) m.Prefer(want);
        statusKick.Set();
    }

    public void DetachProxy()
    {
        lock (gate) { mitm = null; mitmLock = null; waker = null; }
        attached = false;
        lock (cacheGate) settings.Clear();
        statusKick.Set();
    }

    // What the app tells the user: "ok", "moving" (being handed over, reset or handed back) or "down" (not working).
    public void SetBluetooth(string s)
    {
        if (bluetooth == s) return;
        bluetooth = s;
        statusKick.Set();
    }

    public void SetAttached(bool v)
    {
        attached = v;
        if (v) bluetooth = "ok";
        statusKick.Set();
    }

    // ---- IHciSink (called under the MITM lock: enqueue only)
    public void AapFrame(byte[] aap)
    {
        if (aap == null) return;
        if (IsPrivateFrame(aap))
        {
            HciPipeClient o = micOwner;                     // the microphone goes to whoever switched it on, and nobody else
            if (o != null && aap[4] == 0x58) o.Enqueue("mic " + HciHex.Encode(aap));
            return;
        }
        string line = "aap " + HciHex.Encode(aap);
        if (IsSetting(aap)) lock (cacheGate) settings[aap[6]] = line;
        Broadcast(line);
    }

    public void BleProximity(int rssi, ulong address, byte[] appleMfgData)
    {
        Broadcast("ble " + rssi.ToString(CultureInfo.InvariantCulture) + " " + address.ToString("X12") + " " + HciHex.Encode(appleMfgData));
    }

    public void IncomingAcl() { Broadcast("acl-incoming"); }

    // Sent before anything from the new pair, so the app never mixes two pairs up.
    public void PodChanged(ulong address)
    {
        micOwner = null;
        lock (cacheGate) settings.Clear();
        Broadcast("pod " + address.ToString("X12"));
        statusKick.Set();
    }

    public void StatusChanged() { statusKick.Set(); }

    public void Log(string line) { HciLog.Info("[mitm] " + line); }

    // ---- helpers
    // Mic (0x58) and head-tracking (0x17) streams stay off this pipe (privacy; ipc_server.rs only gave them
    // to an exclusive active-console "studio" client, which this protocol does not have).
    static bool IsPrivateFrame(byte[] r)
    {
        return r.Length >= 6 && r[0] == 4 && r[1] == 0 && r[2] == 4 && r[3] == 0 && (r[4] == 0x58 || r[4] == 0x17) && r[5] == 0;
    }

    static bool IsSetting(byte[] r)
    {
        return r.Length >= 7 && r[0] == 4 && r[1] == 0 && r[2] == 4 && r[3] == 0 && r[4] == 0x09 && r[5] == 0;
    }

    public static string Clean(string s)
    {
        if (string.IsNullOrEmpty(s)) return "-";
        s = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return s.Length == 0 ? "-" : (s.Length > 600 ? s.Substring(0, 600) : s);
    }

    public string BuildStatus(string err)
    {
        IHciMitm m; object l;
        lock (gate) { m = mitm; l = mitmLock; }
        if (m == null || l == null)
            return "status aap=0 handle=-1 safe=0 rx=0 tx=0 scan=-1 disc=-1 bt=" + bluetooth + " err=" + Clean(err ?? "proxy not active");
        bool aap, safe; int h, scan, disc; long rx, tx; ulong pod;
        lock (l)
        {
            pod = m.Target;
            aap = m.IsAapOpen; h = m.AclHandle; safe = m.IsSafeMode; rx = m.PacketsRx; tx = m.PacketsTx;
            scan = m.LeScanEnabled; disc = m.LastDisconnectReason;
        }
        string e = err ?? (attached ? null : "proxy starting");
        return "status aap=" + (aap ? 1 : 0) + " handle=" + h + " safe=" + (safe ? 1 : 0)
            + " rx=" + rx.ToString(CultureInfo.InvariantCulture) + " tx=" + tx.ToString(CultureInfo.InvariantCulture)
            + " scan=" + scan + " disc=" + disc + " bt=" + bluetooth + " pod=" + pod.ToString("X12") + " err=" + Clean(e);
    }

    int ActiveHandle()
    {
        IHciMitm m; object l;
        lock (gate) { m = mitm; l = mitmLock; }
        if (m == null || l == null) return -1;
        lock (l) return (m.IsAapOpen && !m.IsSafeMode) ? m.AclHandle : -1;
    }

    public void Broadcast(string line)
    {
        if (stopping) return;
        List<HciPipeClient> slow = null;
        lock (gate)
        {
            foreach (HciPipeClient c in clients)
                if (!c.Enqueue(line)) { if (slow == null) slow = new List<HciPipeClient>(); slow.Add(c); }
        }
        if (slow != null)
        {
            // Close on another thread: never do pipe work on the caller's (possibly MITM-locked) thread.
            ThreadPool.QueueUserWorkItem(delegate { foreach (HciPipeClient c in slow) c.Close("client too slow"); });
        }
    }

    internal void Remove(HciPipeClient c)
    {
        lock (gate) clients.Remove(c);
        if (micOwner == c) ThreadPool.QueueUserWorkItem(delegate { SetMic(c, false); });      // gone without saying so: off
    }

    static readonly byte[] MicOn = { 4, 0, 4, 0, 0x58, 0, 0, 0, 9, 0, 0, 1, 0x82, 0, 0, 0, 4, 0x96, 0 }, MicOff = { 4, 0, 4, 0, 0x58, 0, 0, 0, 2, 0, 3, 1 };

    // One client at a time, and only a program of the person at the screen: not another signed-in user, not a remote session.
    string SetMic(HciPipeClient c, bool on)
    {
        IHciMitm m; object l; TxWaker w;
        lock (gate)
        {
            m = mitm; l = mitmLock; w = waker;
            if (on && micOwner != null && micOwner != c) return "mic: in use by another program";
            if (!on && micOwner != c) return null;
            if (on && !c.AtTheScreen) return "mic: only for the person at the screen";
            if (on && (m == null || l == null)) return "proxy not active";
            micOwner = on ? c : null;
        }
        HciLog.Info("[pipe] AirPods microphone " + (on ? "ON" : "off") + " (client " + c.Id + ")");
        if (m == null || l == null) return null;
        string err; lock (l) err = m.QueueAapPayload(on ? MicOn : MicOff);
        if (err != null && on) { micOwner = null; return err; }
        w.Notify();
        return null;
    }

    void StatusLoop()
    {
        var waits = new WaitHandle[] { statusKick, stopEv };
        while (!stopping)
        {
            try
            {
                if (WaitHandle.WaitAny(waits) == 1) break;
                int act = ActiveHandle();
                if (act < 0) micOwner = null;             // the AirPods left: it has to be asked for again
                if (act != lastActive) { lock (cacheGate) settings.Clear(); lastActive = act; }
                Broadcast(BuildStatus(null));
            }
            catch (Exception e) { HciLog.Info("[pipe] status error: " + e.Message); Thread.Sleep(200); }
        }
    }

    void AcceptLoop()
    {
        bool first = true;
        bool warned = false;
        while (!stopping)
        {
            NamedPipeServerStream stream = null;
            try
            {
                // The first instance uses FILE_FLAG_FIRST_PIPE_INSTANCE so a squatter can't own our name.
                uint open = 0x3 /*DUPLEX*/ | 0x40000000 /*OVERLAPPED*/ | (first ? 0x00080000u /*FIRST_PIPE_INSTANCE*/ : 0u);
                uint mode = 0x0 /*BYTE|READMODE_BYTE|WAIT*/ | 0x8 /*REJECT_REMOTE_CLIENTS*/;
                IntPtr h = CreateNamedPipeW(@"\\.\pipe\" + PipeName, open, mode, 255, 16384, 16384, 0, sa);
                if (h == new IntPtr(-1) || h == IntPtr.Zero)
                {
                    int e = Marshal.GetLastWin32Error();
                    if (!warned) { HciLog.Info("[pipe] cannot create \\\\.\\pipe\\" + PipeName + " (error " + e + "); retrying"); warned = true; }
                    if (stopEv.WaitOne(2000)) break;
                    continue;
                }
                first = false;
                warned = false;
                stream = new NamedPipeServerStream(PipeDirection.InOut, true, false, new SafePipeHandle(h, true));
                IAsyncResult ar = stream.BeginWaitForConnection(null, null);
                int w = WaitHandle.WaitAny(new WaitHandle[] { ar.AsyncWaitHandle, stopEv });
                if (w == 1) { stream.Dispose(); break; }
                stream.EndWaitForConnection(ar);
                HciPipeClient c;
                lock (gate)
                {
                    if (clients.Count >= MaxClients) { stream.Dispose(); continue; }
                    c = new HciPipeClient(this, stream, ++nextId);
                    clients.Add(c);
                }
                stream = null;
                c.Enqueue(BuildStatus(null));
                lock (cacheGate) foreach (string s in settings.Values) c.Enqueue(s);
                c.Start();
            }
            catch (Exception e)
            {
                if (stream != null) { try { stream.Dispose(); } catch { } }
                if (!stopping) { HciLog.Info("[pipe] accept error: " + e.Message); Thread.Sleep(200); }
            }
        }
    }

    internal void HandleLine(HciPipeClient c, string line)
    {
        line = line.Trim();
        if (line.Length == 0) return;
        int sp = line.IndexOf(' ');
        string cmd = (sp < 0 ? line : line.Substring(0, sp)).ToLowerInvariant();
        string arg = sp < 0 ? "" : line.Substring(sp + 1).Trim();
        IHciMitm m; object l; TxWaker w;
        lock (gate) { m = mitm; l = mitmLock; w = waker; }
        switch (cmd)
        {
            case "send":
                {
                    byte[] data = HciHex.Decode(arg);
                    if (data == null || data.Length == 0 || data.Length > 1024) { c.Enqueue(BuildStatus("send: payload must be 1..1024 bytes of hex")); return; }
                    if (IsPrivateFrame(data)) { c.Enqueue(BuildStatus("send: mic/head-tracking streams are not available over this pipe")); return; }
                    if (m == null || l == null) { c.Enqueue(BuildStatus("proxy not active")); return; }
                    string err;
                    var lw = System.Diagnostics.Stopwatch.StartNew();
                    lock (l)
                    {
                        if (lw.ElapsedMilliseconds > 250) HciLog.Info("[pipe] waited " + lw.ElapsedMilliseconds + " ms for the link lock to queue an AAP packet");
                        err = m.QueueAapPayload(data);
                    }
                    if (err != null) { Broadcast(BuildStatus(err)); return; }
                    w.Notify();
                    // Remember non-echoing settings writes (not listening mode 0x0D) for replay to new clients.
                    if (IsSetting(data) && data[6] != 0x0D) lock (cacheGate) settings[data[6]] = "aap " + HciHex.Encode(data);
                    return;
                }
            case "safe":
                {
                    if (arg != "0" && arg != "1") { c.Enqueue(BuildStatus("safe: expected 0 or 1")); return; }
                    if (m == null || l == null) { c.Enqueue(BuildStatus("proxy not active")); return; }
                    lock (l) m.SetSafeMode(arg == "1");
                    w.Notify();
                    HciLog.Info("[pipe] safe mode " + (arg == "1" ? "on" : "off") + " (client " + c.Id + ")");
                    statusKick.Set();
                    return;
                }
            case "ping":
                c.Enqueue(BuildStatus(null));
                return;
            case "target":          // the pair the user picked in the app
                {
                    ulong a;
                    if (arg.Length != 12 || !ulong.TryParse(arg, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out a)) { c.Enqueue(BuildStatus("target: expected 12 hex digits")); return; }
                    List<ulong> all = HciAirPods.FindAll().Select(x => x.Address).ToList();     // paired since the service started, too
                    bool known = all.Contains(a);
                    if (m != null && l != null) lock (l) { m.SetPods(all); known = m.Prefer(a); }
                    else if (all.Count == 0) known = true;         // the adapter is on the move: checked when the proxy is up
                    if (!known) { c.Enqueue(BuildStatus("target: not a pair of AirPods Windows knows")); return; }
                    lock (gate) picked = a;
                    statusKick.Set();
                    return;
                }
            case "mic":             // the microphone over Apple's channel, on or off
                {
                    if (arg != "0" && arg != "1") { c.Enqueue(BuildStatus("mic: expected 0 or 1")); return; }
                    string e = SetMic(c, arg == "1");
                    if (e != null) c.Enqueue(BuildStatus(e));
                    return;
                }
            case "pairing":         // new AirPods are being set up
                {
                    int sec; if (!int.TryParse(arg, NumberStyles.None, CultureInfo.InvariantCulture, out sec) || sec > 120) { c.Enqueue(BuildStatus("pairing: expected 0..120 seconds")); return; }
                    if (m != null && l != null) lock (l) m.Pairing(sec);
                    return;
                }
            case "pods":            // the app noticed that a pair was added or removed
                {
                    List<ulong> all = HciAirPods.FindAll().Select(x => x.Address).ToList();
                    if (all.Count > 0 && m != null && l != null) lock (l) m.SetPods(all);
                    return;
                }
            case "quit-client":
                c.Close("client quit");
                return;
            default:
                c.Enqueue("log unknown command: " + Clean(cmd));
                return;
        }
    }
}

public sealed class HciPipeClient
{
    const int MaxQueuedLines = 2000;
    const int MaxQueuedBytes = 1 << 20;
    const int WriteTimeoutMs = 2000;
    const int MaxLineBytes = 16 * 1024;

    readonly HciPipeServer server;
    readonly NamedPipeServerStream stream;
    readonly Queue<byte[]> queue = new Queue<byte[]>();
    readonly AutoResetEvent kick = new AutoResetEvent(false);
    readonly object qGate = new object();
    int queuedBytes;
    volatile bool closed;
    public readonly int Id;

    public HciPipeClient(HciPipeServer s, NamedPipeServerStream st, int id) { server = s; stream = st; Id = id; }

    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetNamedPipeClientSessionId(SafePipeHandle h, out uint session);
    [DllImport("kernel32.dll")] static extern uint WTSGetActiveConsoleSessionId();
    internal bool AtTheScreen
    {
        get { try { uint s; return GetNamedPipeClientSessionId(stream.SafePipeHandle, out s) && s != 0 && s == WTSGetActiveConsoleSessionId(); } catch { return false; } }
    }

    public void Start()
    {
        var r = new Thread(ReadLoop); r.IsBackground = true; r.Name = "pipe-read-" + Id; r.Start();
        var w = new Thread(WriteLoop); w.IsBackground = true; w.Name = "pipe-write-" + Id; w.Start();
    }

    // false = the client is too far behind (caller closes it).
    public bool Enqueue(string line)
    {
        if (closed) return true;
        byte[] b = Encoding.UTF8.GetBytes(line + "\n");
        lock (qGate)
        {
            if (queue.Count >= MaxQueuedLines || queuedBytes + b.Length > MaxQueuedBytes) return false;
            queue.Enqueue(b);
            queuedBytes += b.Length;
        }
        kick.Set();
        return true;
    }

    public void Close(string why)
    {
        lock (qGate)
        {
            if (closed) return;
            closed = true;
        }
        try { stream.Dispose(); } catch { }
        server.Remove(this);
        kick.Set();
    }

    void WriteLoop()
    {
        try
        {
            while (!closed)
            {
                kick.WaitOne(500);
                while (!closed)
                {
                    byte[] b;
                    lock (qGate)
                    {
                        if (queue.Count == 0) break;
                        b = queue.Dequeue();
                        queuedBytes -= b.Length;
                    }
                    IAsyncResult ar = stream.BeginWrite(b, 0, b.Length, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(WriteTimeoutMs)) { Close("write timeout"); return; }
                    stream.EndWrite(ar);
                }
            }
        }
        catch { Close("write failed"); }
    }

    void ReadLoop()
    {
        var acc = new List<byte>();
        var buf = new byte[4096];
        try
        {
            while (!closed)
            {
                int n = stream.Read(buf, 0, buf.Length);
                if (n <= 0) break;
                for (int i = 0; i < n; i++)
                {
                    if (buf[i] == (byte)'\n')
                    {
                        string line = Encoding.UTF8.GetString(acc.ToArray());
                        acc.Clear();
                        try { server.HandleLine(this, line); }
                        catch (Exception e) { HciLog.Info("[pipe] command error: " + e.Message); }
                        if (closed) return;
                    }
                    else
                    {
                        acc.Add(buf[i]);
                        if (acc.Count > MaxLineBytes) { Close("line too long"); return; }
                    }
                }
            }
        }
        catch { }
        Close("disconnected");
    }
}

// ================================================================ the proxy host (main.rs)
public static class HciProgram
{
    public const string ServiceName = "PodPCProxy";
    public const string ServiceDisplay = "PodPC Bluetooth proxy";
    public const string ExeName = "PodPCProxy.exe";
    const int MaxSupervisorFailures = 3;
    const double HealthySessionSecs = 5;

    static volatile bool running = true;
    public static bool Running { get { return running; } }

    static readonly object cleanupGate = new object();
    static bool armed;                 // this process may have changed the adapter's driver
    static string armedInstanceId;
    static bool cleanupDone, cleanupOk;
    static readonly ManualResetEvent cleanupFinished = new ManualResetEvent(false);
    static readonly ManualResetEvent loopIdle = new ManualResetEvent(true);
    static volatile WinUsbHost currentUsb;
    static HciPipeServer pipe;
    public static volatile bool Attached;

    public static void RequestStop(string why)
    {
        if (!running) return;
        running = false;
        HciLog.Info("[main] stop requested: " + why);
    }

    static void SleepWhileRunning(int ms)
    {
        var sw = Stopwatch.StartNew();
        while (running && sw.ElapsedMilliseconds < ms) Thread.Sleep(50);
    }

    // ---------------------------------------------------------------- entry
    public static int Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += OnUnhandled;
        WinUsbHost.Trace = line => HciLog.Info(line);
        try
        {
            if (args.Length == 0) { Usage(); return 0; }
            string mode = args[0].ToLowerInvariant();
            string mac = null;
            int mi = Array.FindIndex(args, a => a.Equals("--mac", StringComparison.OrdinalIgnoreCase));
            if (mi >= 0)
            {
                if (mi + 1 >= args.Length) { Console.Error.WriteLine("--mac needs a value"); return 2; }
                try { mac = HciAirPods.NormalizeMac(args[mi + 1]); }
                catch (Exception e) { Console.Error.WriteLine(e.Message); return 2; }
            }
            bool force = args.Any(a => a.Equals("--force", StringComparison.OrdinalIgnoreCase));
            bool auto = args.Any(a => a.Equals("--auto-takeover", StringComparison.OrdinalIgnoreCase));
            Pairings.AllowClassicHid = args.Any(a => a.Equals("--allow-classic-hid", StringComparison.OrdinalIgnoreCase));
            switch (mode)
            {
                case "--status": return Status(mac);
                case "--selftest": return SelfTests();
                case "--restore-bluetooth": return CmdRestore(force);
                case "--repair-bluetooth": return CmdRepair();
                case "--run-console": return CmdRunConsole(auto, mac);
                case "--service": HciLog.ToConsole = false; return HciScm.Run(mac);
                case "--install-service": return HciServiceSetup.Install(mac);
                case "--allow-classic-hid": return HciServiceSetup.AllowClassicHid();
                case "--uninstall-service": return HciServiceSetup.Uninstall();
                case "--help": case "-h": case "/?": Usage(); return 0;
                default: Console.Error.WriteLine("Unknown argument: " + args[0]); Usage(); return 2;
            }
        }
        finally { HciLog.Flush(3000); }
    }

    static void Usage()
    {
        Console.WriteLine(
            "PodPCProxy - AirPods AAP proxy for the PC's own Bluetooth radio (inbox WinUSB + usbip-win2;\n" +
            "no test signing, no BIOS changes, Secure Boot stays on).\n\n" +
            "  PodPCProxy --status                          read-only report\n" +
            "  PodPCProxy --allow-classic-hid               start even though a Bluetooth controller or keyboard is paired (Admin)\n" +
            "  PodPCProxy --selftest                        in-memory self-tests\n" +
            "  PodPCProxy --restore-bluetooth [--force]     put the Bluetooth adapter back on its own driver (Admin)\n" +
            "  PodPCProxy --repair-bluetooth                remove WinUSB leftovers from the adapter and re-plug it (Admin)\n" +
            "  PodPCProxy --run-console [--auto-takeover] [--mac XXXXXXXXXXXX]\n" +
            "                                               run the proxy here; Ctrl+C restores Bluetooth (Admin)\n" +
            "  PodPCProxy --install-service [--mac ...]     install + start the PodPCProxy service (Admin)\n" +
            "  PodPCProxy --uninstall-service               restore Bluetooth, remove the service (Admin)\n\n" +
            "Safety: scoped USB/IP detach; 3 unclean exits in 10 minutes restore the native driver and refuse;\n" +
            "every exit path (Ctrl+C, service stop, shutdown, crash) restores the original Bluetooth driver.");
    }

    static bool RequireAdmin()
    {
        if (DriverSwap.IsElevated()) return true;
        Console.Error.WriteLine("ERROR: run this from an elevated (Administrator) prompt.");
        return false;
    }

    // ---------------------------------------------------------------- crash safety
    static void OnUnhandled(object sender, UnhandledExceptionEventArgs e)
    {
        try
        {
            HciLog.Info("[main] FATAL unhandled exception: " + e.ExceptionObject);
            RequestStop("unhandled exception");
            loopIdle.WaitOne(5000);            // let the supervisor leave its epoch (no new WinUSB opens)
            Cleanup("unhandled exception");
            WriteServiceError("crash: " + e.ExceptionObject);
        }
        catch { }
        HciLog.Flush(2000);
    }

    // Detach our USB/IP port, close WinUSB, restore the original driver. Idempotent; true when the adapter
    // is verified back on its native driver (or was never touched).
    public static bool Cleanup(string why)
    {
        lock (cleanupGate)
        {
            if (cleanupDone) return cleanupOk;
            RequestStop(why);
            if (pipe != null) { try { pipe.SetBluetooth("moving"); pipe.DetachProxy(); } catch { } }
            WinUsbHost u = currentUsb;
            currentUsb = null;
            if (u != null)
            {
                try { u.AbortAllPipes(); } catch { }
                try { u.Dispose(); } catch { }
            }
            bool ok = true;
            if (armed)
            {
                DriverSwap.DetachAndStopRetries(armedInstanceId);
                Thread.Sleep(200);
                try { HciLog.Info("[main] " + DriverSwap.Restore(false)); }
                catch (Exception e)
                {
                    ok = false;
                    HciLog.Info("[main] RESTORE FAILED: " + e.Message + " -- run PodPCProxy.exe --restore-bluetooth as Administrator");
                }
            }
            cleanupDone = true;
            cleanupOk = ok;
            cleanupFinished.Set();
            return ok;
        }
    }

    internal static void WriteServiceError(string text)
    {
        try
        {
            if (!DriverSwap.StateDirTrusted()) return;
            string f = Path.Combine(DriverSwap.StateDir, "last-service-error.txt");
            if (text == null) { if (File.Exists(f)) File.Delete(f); }
            else File.WriteAllText(f, DateTime.Now.ToString("s", CultureInfo.InvariantCulture) + " " + text, Encoding.UTF8);
        }
        catch { }
    }

    // ---------------------------------------------------------------- console Ctrl handling
    delegate bool ConsoleCtrlDelegate(int type);
    [DllImport("kernel32.dll")] static extern bool SetConsoleCtrlHandler(ConsoleCtrlDelegate h, bool add);
    static ConsoleCtrlDelegate ctrlHandler;   // kept alive for the process lifetime

    static bool OnConsoleCtrl(int type)
    {
        RequestStop(type == 0 ? "Ctrl+C" : type == 1 ? "Ctrl+Break" : "console closing (" + type + ")");
        // Close / logoff / shutdown: the process is killed when we return, so hold it while restoring.
        if (type >= 2) cleanupFinished.WaitOne(4800);
        return true;
    }

    // ---------------------------------------------------------------- modes
    static int CmdRestore(bool force)
    {
        if (!RequireAdmin()) return 1;
        HciLog.EnableFile();
        if (HciServiceSetup.IsRunning())
        {
            Console.WriteLine("Stopping the " + ServiceName + " service (it restores Bluetooth as it stops)...");
            if (!HciServiceSetup.StopIfRunning(120000)) Console.Error.WriteLine("WARNING: the service did not stop in time.");
        }
        bool haveGuard = DriverSwap.AcquireGuard(8000);
        if (!haveGuard)
        {
            if (!force)
            {
                Console.Error.WriteLine("ERROR: a proxy or driver operation is running. Press Ctrl+C in its console, or, if it is hung,");
                Console.Error.WriteLine("       end PodPCProxy.exe in Task Manager and retry (or add --force).");
                return 1;
            }
            Console.Error.WriteLine("WARNING: --force: restoring although another PodPCProxy holds the guard.");
        }
        try
        {
            string m = DriverSwap.Restore(true);
            HciLog.Info("[restore] " + m);
            HciLog.Flush(2000);
            Console.WriteLine("OK: " + m);
            return 0;
        }
        catch (RebootRequiredException e) { Console.Error.WriteLine("RESTART NEEDED: " + e.Message); return 3; }
        catch (Exception e) { Console.Error.WriteLine("ERROR: " + e.Message); return 1; }
        finally { if (haveGuard) DriverSwap.ReleaseGuard(); }
    }

    // For a radio that is on its own driver but that apps can't use (WinUSB's admin-only security left behind).
    static int CmdRepair()
    {
        if (!RequireAdmin()) return 1;
        HciLog.EnableFile();
        if (HciServiceSetup.IsRunning()) { Console.Error.WriteLine("ERROR: stop the " + ServiceName + " service first."); return 1; }
        string why;
        BtAdapter a = DriverSwap.FindPhysicalAdapter(out why);
        if (a == null) { Console.Error.WriteLine("ERROR: " + why); return 1; }
        if (a.IsWinUsb || a.HasNoDriver) { Console.Error.WriteLine("ERROR: the adapter isn't on its own driver; run --restore-bluetooth"); return 1; }
        string m = DriverSwap.CleanAndReplug(a.InstanceId, a.Service, true);
        bool works = DriverSwap.EnsureWorking(a.InstanceId, a.Service, delegate { return true; });
        HciLog.Flush(2000);
        Console.WriteLine((works ? "OK: " : "NOT WORKING: ") + m);
        return works ? 0 : 1;
    }

    static int CmdRunConsole(bool autoTakeover, string mac)
    {
        if (!RequireAdmin()) return 1;
        if (HciServiceSetup.IsRunning())
        {
            Console.Error.WriteLine("ERROR: the " + ServiceName + " service is running and owns the adapter. Stop it first.");
            return 1;
        }
        try { DriverSwap.EnsureStateDir(); }
        catch (Exception e) { Console.Error.WriteLine("ERROR: " + e.Message); return 1; }
        HciLog.EnableFile();
        if (!DriverSwap.AcquireGuard())
        {
            Console.Error.WriteLine("ERROR: another PodPCProxy proxy or driver operation is already running.");
            return 1;
        }
        ctrlHandler = OnConsoleCtrl;
        SetConsoleCtrlHandler(ctrlHandler, true);
        pipe = new HciPipeServer();
        pipe.Start();
        try { return RunProxy(autoTakeover, mac); }
        finally
        {
            pipe.Stop();
            DriverSwap.ReleaseGuard();
            cleanupFinished.Set();
        }
    }

    // Service worker (scm.rs worker): guard, repair a leftover from an unclean stop, wait for the adapter
    // and the AirPods, then run the proxy until SCM stops us.
    internal static int ServiceWorker(string mac, Action onRunning)
    {
        DriverSwap.EnsureStateDir();
        HciLog.EnableFile();
        HciLog.Info("[service] starting (" + Assembly.GetExecutingAssembly().Location + ")");
        if (!DriverSwap.AcquireGuard())
        {
            HciLog.Info("[service] another PodPCProxy (console proxy or restore) is running; service exits");
            onRunning();
            return 0;
        }
        pipe = new HciPipeServer();
        pipe.Start();
        onRunning();
        try
        {
            string why = null, lastWhy = null;
            BtAdapter a = null;
            while (running)
            {
                a = DriverSwap.FindPhysicalAdapter(out why);
                if (a != null) break;
                if (why != lastWhy) { HciLog.Info("[service] waiting for the Bluetooth adapter: " + why); lastWhy = why; }
                SleepWhileRunning(2000);
            }
            if (!running) return 0;

            // A power cut, crash or kill can leave the physical adapter on WinUSB / no driver: repair first.
            DriverBackup b = DriverSwap.LoadBackup();
            if (b != null)
            {
                BtAdapter cur = DriverSwap.ReadAdapter(b.InstanceId);
                // Its own driver failed, or you switched it off: that's for the loop below (or for you), not a re-install.
                if (cur != null && !DriverSwap.IsNative(cur, b.WantService) && !AdapterCare.Broken(cur) && !AdapterCare.SwitchedOff(cur))
                {
                    pipe.SetBluetooth("moving");
                    HciLog.Info("[service] adapter left on " + (cur.Service.Length == 0 ? "no driver" : cur.Service) + " by an unclean stop; restoring");
                    try { HciLog.Info("[service] " + DriverSwap.Restore(false)); }
                    catch (Exception e) { HciLog.Info("[service] restore failed: " + e.Message); WriteServiceError(e.Message); return 1; }
                }
            }

            lastWhy = null;
            int rounds = 0; DateTime nextRound = DateTime.MinValue;
            while (running)
            {
                string note;
                BtAdapter now = DriverSwap.FindPhysicalAdapter(out why);
                if (AdapterCare.Broken(now))
                {
                    if (DateTime.UtcNow >= nextRound)
                    {
                        pipe.SetBluetooth("moving");
                        if (DriverSwap.EnsureWorking(now.InstanceId, now.Service, delegate { return running; }))
                        {
                            DriverSwap.RefreshBluetoothService("adapter reset");
                            nextRound = DateTime.UtcNow + AdapterCare.Pause(1);   // one that keeps failing isn't reset non-stop
                            continue;
                        }
                        if (!running) return 0;
                        rounds++;
                        nextRound = DateTime.UtcNow + AdapterCare.Pause(rounds);
                        HciLog.Info("[adapter] next try in " + AdapterCare.Pause(rounds).TotalMinutes + " min");
                    }
                    pipe.SetBluetooth("down");
                    SleepWhileRunning(3000);
                    continue;
                }
                pipe.SetBluetooth("ok");
                try { HciAirPods.Select(mac, out note); break; }
                catch (Exception e)
                {
                    if (e.Message != lastWhy) { HciLog.Info("[service] waiting for paired AirPods: " + e.Message); lastWhy = e.Message; }
                }
                SleepWhileRunning(3000);
            }
            if (!running) return 0;
            return RunProxy(true, mac);
        }
        finally
        {
            pipe.Stop();
            DriverSwap.ReleaseGuard();
            cleanupFinished.Set();
        }
    }

    // ---------------------------------------------------------------- supervisor (run_console)
    static int RunProxy(bool autoTakeover, string mac)
    {
        string fatal = null;
        var mitmLock = new object();
        var waker = new TxWaker();
        try
        {
            string why;
            BtAdapter adapter = DriverSwap.FindPhysicalAdapter(out why);
            if (adapter == null) throw new InvalidOperationException(why);
            string note;
            AirPodsInfo airpods = HciAirPods.Select(mac, out note);
            if (note != null) HciLog.Info("[main] " + note);
            string usbip = DriverSwap.FindUsbip();
            if (usbip == null) throw new InvalidOperationException("usbip-win2 is not installed (winget install --id vadimgrn.usbip-win2)");
            Version uv = DriverSwap.UsbipVersion(usbip);
            bool lowLatency = DriverSwap.NeedsLowLatency(uv);
            string rm = DriverSwap.CheckReceiveModeSupport(usbip);
            if (rm != null) throw new InvalidOperationException(rm);
            try { TcpListener probe = UsbIpServer.Bind(); probe.Stop(); }
            catch (Exception e) { throw new InvalidOperationException("USB/IP port " + DriverSwap.UsbipPort + " is not available: " + e.Message); }

            HciLog.Info("[main] adapter : " + adapter);
            HciLog.Info("[main] AirPods : " + airpods + (airpods.AapService ? "" : " (warning: no AAP Server SDP record)"));
            HciLog.Info("[main] usbip   : " + usbip + " " + uv + (lowLatency ? " (" + DriverSwap.LowLatencyArgs + ")" : ""));

            List<ulong> allPods = HciAirPods.FindAll().Select(x => x.Address).ToList();     // now: once the adapter moves, Windows shows none
            if (!adapter.IsWinUsb)
            {
                if (!autoTakeover)
                    throw new InvalidOperationException("The adapter is on '" + adapter.Service + "', not WinUSB. Pass --auto-takeover to switch it (nothing was changed).");
                lock (cleanupGate) { armed = true; armedInstanceId = adapter.InstanceId; }
                if (!running) throw new InvalidOperationException("stopped before takeover");
                if (pipe != null) pipe.SetBluetooth("moving");
                HciLog.Info("[main] binding the adapter to inbox winusb.inf ...");
                foreach (AirPodsInfo other in HciAirPods.FindAll())
                    if (other.Connected && other.Address != airpods.Address)
                        try { HciLog.Info("[driver] other AirPods' audio disconnect: " + BtAudio.Disconnect(other.Address)); }
                        catch (Exception e) { HciLog.Info("[driver] other AirPods' audio disconnect skipped: " + e.Message); }
                DriverSwap.TakeOver(adapter, airpods.Address);
                Thread.Sleep(800);
                adapter = DriverSwap.ReadAdapter(adapter.InstanceId) ?? adapter;
            }
            else
            {
                lock (cleanupGate) { armed = true; armedInstanceId = adapter.InstanceId; }
                DriverSwap.RecordStrikeOrTrip(adapter);
            }

            var mitm = new L2capMitm(airpods.Address, pipe);
            mitm.SetPods(allPods);
            if (allPods.Count > 1) HciLog.Info("[main] " + allPods.Count + " pairs of AirPods are paired: following whichever connects");
            mitm.ProtectAtStart(Pairings.AtRisk().Select(d => Convert.ToUInt64(d.Address, 16)));
            mitm.ClaimOnOpen = false;            // the app claims the AirPods over the pipe when the user switches
            mitm.SdpRewrite = SdpDid.Rewrite;    // Apple Device ID on the AirPods link only (no BTHPORT registry change)
            pipe.AttachProxy(mitm, mitmLock, waker);

            fatal = EpochLoop(adapter.InstanceId, usbip, lowLatency, mitm, mitmLock, waker);
        }
        catch (Exception e) { fatal = e.Message; }

        bool restored = Cleanup(fatal == null ? "proxy finished" : "proxy failed");
        if (fatal != null)
        {
            HciLog.Info("[main] ERROR: " + fatal);
            WriteServiceError(fatal);
            return 1;
        }
        if (!restored) { WriteServiceError("Bluetooth restore could not be verified"); return 1; }
        DriverSwap.ClearStrikes();
        WriteServiceError(null);
        HciLog.Info(DriverSwap.Hurry ? "[main] stopped for the shutdown" : "[main] stopped cleanly; Bluetooth is on its native driver");
        return 0;
    }

    sealed class AttachJob
    {
        readonly string exe, instanceId;
        readonly bool lowLatency;
        Thread t;
        public volatile bool Ok, Failed, ReceiveModeRejected;
        public volatile string Error;

        public AttachJob(string exe, bool lowLatency, string instanceId) { this.exe = exe; this.lowLatency = lowLatency; this.instanceId = instanceId; }

        public void Start()
        {
            t = new Thread(Run);
            t.IsBackground = true;
            t.Name = "usbip-attach";
            t.Start();
        }

        public void Join(int ms) { if (t != null) t.Join(ms); }

        void Run()
        {
            try
            {
                SleepWhileRunning(300);
                if (!running) return;
                string args = DriverSwap.AttachArgs(lowLatency);
                HciLog.Info("[usbip] usbip " + args);
                ProcResult r = ProcRunner.Run(exe, args, 15000);
                if (r.Ok)
                {
                    Ok = true;
                    Attached = true;
                    HciLog.Info("[usbip] attach succeeded");
                    if (pipe != null) pipe.SetAttached(true);
                    DriverSwap.DisableVirtualSelectiveSuspend(instanceId);
                    // Let the stack bring the virtual adapter up, then make bthserv re-learn the radio and carry the
                    // LE devices' IDs onto the new adapter's device entries.
                    SleepWhileRunning(6000);
                    if (!running) return;
                    DriverSwap.RefreshBluetoothService("virtual adapter attached");
                    try { Pairings.CarryLeDeviceIds(); } catch (Exception e) { HciLog.Info("[pairings] carry IDs: " + e.Message); }
                    return;
                }
                Error = "usbip attach failed: " + r.Describe();
                // Never retry without the flag: the default zero-copy mode can bugcheck (usbip-win2#209).
                if (lowLatency && DriverSwap.ReceiveModeRejected(r)) ReceiveModeRejected = true;
                Failed = true;
            }
            catch (Exception e) { Error = "usbip attach: " + e.Message; Failed = true; }
        }
    }

    // Polls up to ~6 s after S0ix / USB reset for the adapter to re-enumerate before reopening WinUSB.
    static WinUsbHost OpenWithGrace(string id, bool first, out string err)
    {
        int attempts = first ? 2 : 12;
        err = "WinUSB adapter not ready";
        for (int i = 0; i < attempts; i++)
        {
            if (!running) { err = "stopping"; return null; }
            BtAdapter cur = DriverSwap.ReadAdapter(id);
            if (cur == null) err = "adapter " + id + " not enumerated yet";
            else if (!cur.IsWinUsb) err = "adapter is no longer on WinUSB (now '" + cur.Service + "')";
            else
            {
                try { return WinUsbHost.OpenByInstanceId(id); }
                catch (Exception e) { err = e.Message; }
            }
            if (i + 1 < attempts) SleepWhileRunning(500);
        }
        return null;
    }

    // Returns null on a clean stop, else the fatal reason (the caller restores Bluetooth either way).
    static string EpochLoop(string id, string usbip, bool lowLatency, L2capMitm mitm, object mitmLock, TxWaker waker)
    {
        loopIdle.Reset();
        try
        {
            bool first = true;
            int failures = 0;
            while (running)
            {
                if (!first) DriverSwap.DetachAndStopRetries(id);
                string openErr;
                WinUsbHost usb = OpenWithGrace(id, first, out openErr);
                if (usb == null)
                {
                    if (!running) return null;
                    if (first) return "Initial WinUSB open failed: " + openErr;
                    failures++;
                    HciLog.Info("[watchdog] WinUSB reopen failure " + failures + "/" + MaxSupervisorFailures + ": " + openErr);
                    if (failures >= MaxSupervisorFailures)
                    {
                        DriverSwap.AddStrike();
                        return "WinUSB recovery failed " + failures + "x after S0ix/USB reset: " + openErr;
                    }
                    SleepWhileRunning(1500);
                    continue;
                }
                currentUsb = usb;
                if (!running) return null;
                HciLog.Info(first ? "[main] WinUSB opened" : "[watchdog] WinUSB reopened; re-attaching usbip-win2");
                lock (mitmLock) mitm.ResetLink();
                DriverSwap.DisableVirtualSelectiveSuspend(id);

                TcpListener listener;
                try { listener = UsbIpServer.Bind(); }
                catch (Exception e) { return "USB/IP listener failed: " + e.Message; }

                var att = new AttachJob(usbip, lowLatency, id);
                att.Start();
                EpochOutcome outcome = null;
                string epochErr = null;
                try
                {
                    outcome = UsbIpServer.RunEpoch(listener, usb, mitm, mitmLock, waker, pipe,
                        delegate { return running; }, delegate { return att.Failed; });
                }
                catch (Exception e) { epochErr = "USB/IP epoch error: " + e.Message; HciLog.Info("[main] " + e); }

                // A reconnect queued on an unserviced listener can deadlock usbip detach: close it first.
                try { listener.Stop(); } catch { }
                att.Join(20000);
                Attached = false;
                if (pipe != null) pipe.SetAttached(false);
                currentUsb = null;
                try { usb.AbortAllPipes(); } catch { }
                try { usb.Dispose(); } catch { }
                first = false;

                if (att.ReceiveModeRejected)
                    return "usbip-win2 rejected " + DriverSwap.LowLatencyArgs + "; refusing the default receive mode (bugcheck risk, usbip-win2#209): " + att.Error;
                if (!running || (outcome != null && outcome.Stopped)) return null;

                bool healthy = att.Ok && epochErr == null && outcome != null && outcome.HadImport && outcome.DurationSeconds >= HealthySessionSecs;
                if (healthy)
                {
                    // Modern Standby (S0ix) or a USB reset after a healthy session: reconnect with no strike.
                    failures = 0;
                    HciLog.Info("[watchdog] USB/IP session ended after " + ((double)outcome.DurationSeconds).ToString("0", CultureInfo.InvariantCulture)
                        + " s (device lost: " + outcome.DeviceLost + "); reconnecting");
                    SleepWhileRunning(600);
                    continue;
                }
                failures++;
                string reason = att.Error ?? epochErr ?? "USB/IP session dropped early";
                HciLog.Info("[watchdog] USB/IP epoch failure " + failures + "/" + MaxSupervisorFailures + ": " + reason);
                if (failures >= MaxSupervisorFailures)
                {
                    DriverSwap.AddStrike();
                    return "Supervisor aborted after " + MaxSupervisorFailures + " consecutive USB/IP failures: " + reason;
                }
                SleepWhileRunning(1500);
            }
            return null;
        }
        finally { loopIdle.Set(); }
    }

    // ---------------------------------------------------------------- --status (read-only) / --selftest
    static int Status(string mac)
    {
        Console.WriteLine("=== PodPC HCI proxy status (read-only) ===");
        Console.WriteLine("  Elevated        : " + (DriverSwap.IsElevated() ? "yes" : "no"));
        DriverBackup b = null;
        try
        {
            string berr;
            b = DriverSwap.LoadBackup(out berr);
            List<BtAdapter> radios = DriverSwap.EnumerateUsbRadios(b != null ? b.InstanceId : null);
            if (radios.Count == 0) Console.WriteLine("  USB BT radios   : NONE FOUND");
            foreach (BtAdapter r in radios)
            {
                Console.WriteLine("  USB BT radio    : " + r.FriendlyName + (r.Virtual ? "  [virtual / usbip]" : "  [physical]") + (r.IsInterface ? " [composite function]" : ""));
                Console.WriteLine("    InstanceId    : " + r.InstanceId);
                Console.WriteLine("    HardwareId    : " + r.HardwareId);
                Console.WriteLine("    Driver        : service=" + (r.Service.Length == 0 ? "(none)" : r.Service) + " inf=" + r.Inf + " section=" + r.InfSection);
                Console.WriteLine("    Provider      : " + r.Provider + " " + r.DriverVersion);
                Console.WriteLine("    State         : " + (r.Started ? "started" : "not started") + (r.HasProblem ? ", problem code " + r.Problem : ""));
                Console.WriteLine("    Parents       : " + r.ParentChain);
            }
            string why;
            BtAdapter sel = DriverSwap.FindPhysicalAdapter(out why);
            Console.WriteLine("  Takeover target : " + (sel != null ? sel.InstanceId : "none (" + why + ")"));
            if (b != null)
            {
                long now = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
                int recent = b.Strikes.Count(t => now - t <= DriverSwap.StrikeWindowSecs);
                Console.WriteLine("  Driver backup   : " + DriverSwap.BackupPath);
                Console.WriteLine("    Adapter       : " + b.InstanceId);
                Console.WriteLine("    Original      : service=" + b.WantService + " inf=" + b.OriginalInf + " section=" + b.OriginalInfSection
                    + " (" + b.OriginalProvider + " " + b.OriginalDriverVersion + ")");
                Console.WriteLine("    Strikes       : " + recent + " in the last 10 min (" + b.Strikes.Count + " recorded)");
            }
            else Console.WriteLine("  Driver backup   : " + (berr == "none" ? "none yet (written before the first takeover)" : "INVALID: " + berr));
            if (sel != null)
            {
                try
                {
                    List<string> nodes = DriverSwap.ProbeWinUsbNodes(sel);
                    bool vm = nodes.Any(n => n.StartsWith(@"USB\MS_COMP_VMREDIR ", StringComparison.OrdinalIgnoreCase));
                    Console.WriteLine("  winusb.inf      : " + nodes.Count + " nodes, USB\\MS_COMP_VMREDIR " + (vm ? "available" : "MISSING"));
                }
                catch (Exception e) { Console.WriteLine("  winusb.inf      : probe failed: " + e.Message); }
            }
        }
        catch (Exception e) { Console.WriteLine("  Adapter scan    : failed: " + e.Message); }

        try
        {
            List<AirPodsInfo> pods = HciAirPods.FindAll();
            if (pods.Count == 0) Console.WriteLine("  Paired AirPods  : NONE FOUND");
            string note = null;
            AirPodsInfo chosen = null;
            try { chosen = HciAirPods.Select(mac, out note); } catch (Exception e) { note = e.Message; }
            foreach (AirPodsInfo p in pods)
                Console.WriteLine("  Paired AirPods  : " + p + (chosen != null && chosen.Address == p.Address ? "   <- proxy target" : ""));
            if (note != null) Console.WriteLine("    Note          : " + note);
        }
        catch (Exception e) { Console.WriteLine("  AirPods scan    : failed: " + e.Message); }

        string usbip = DriverSwap.FindUsbip();
        if (usbip == null) Console.WriteLine("  usbip-win2      : NOT INSTALLED (winget install --id vadimgrn.usbip-win2)");
        else
        {
            Version v = DriverSwap.UsbipVersion(usbip);
            Console.WriteLine("  usbip-win2      : " + usbip + " " + v + (DriverSwap.NeedsLowLatency(v) ? " -> attach uses " + DriverSwap.LowLatencyArgs : ""));
        }
        Console.WriteLine("  Service         : " + HciServiceSetup.Describe());
        Console.WriteLine("  Proxy guard     : " + (DriverSwap.GuardBusy() ? "HELD (proxy or driver operation running)" : "free"));
        Console.WriteLine("  State folder    : " + DriverSwap.StateDir + (Directory.Exists(DriverSwap.StateDir)
            ? (DriverSwap.CheckTrusted(DriverSwap.StateDir, true) == null ? " (trusted)" : " (UNTRUSTED: " + DriverSwap.CheckTrusted(DriverSwap.StateDir, true) + ")")
            : " (not created yet)"));
        Console.WriteLine("  Self-tests      : " + SelfTestSummary());
        return 0;
    }

    static string Run(string name, Func<string> t)
    {
        string r;
        try { r = t(); } catch (Exception e) { r = "FAIL: " + e.Message; }
        return name + "=" + r;
    }

    static string SelfTestSummary()
    {
        return string.Join(", ", new[]
        {
            Run("DriverSwap", DriverSwap.SelfTest),
            Run("AdapterCare", AdapterCare.SelfTest),
            Run("Shutdown", DriverSwap.ShutdownSelfTest),
            Run("ServiceCommand", HciServiceSetup.SelfTest),
            Run("Pipe", PipeSelfTest),
            Run("SdpDid", SdpDid.SelfTest),
            Run("Pairings", Pairings.SelfTest),
            Run("L2capMitm", L2capMitm.SelfTest),
        });
    }

    static int SelfTests()
    {
        string s = SelfTestSummary();
        Console.WriteLine(s);
        bool allOk = s.Split(new[] { ", " }, StringSplitOptions.None).All(x => x.EndsWith("=ok", StringComparison.OrdinalIgnoreCase));
        return allOk ? 0 : 1;
    }

    static string PipeSelfTest()
    {
        byte[] d = HciHex.Decode("04000400090D02");
        if (d == null || d.Length != 7 || d[6] != 2) return "FAIL: hex decode";
        if (HciHex.Decode("0") != null || HciHex.Decode("zz") != null || HciHex.Decode("") != null) return "FAIL: bad hex accepted";
        if (HciHex.Encode(new byte[] { 0x0A, 0xFF }) != "0AFF") return "FAIL: hex encode";
        if (HciPipeServer.Clean("a\r\nb") != "a  b" || HciPipeServer.Clean(null) != "-") return "FAIL: clean";
        var s = new HciPipeServer();
        string st = s.BuildStatus(null);
        if (st != "status aap=0 handle=-1 safe=0 rx=0 tx=0 scan=-1 disc=-1 bt=ok err=proxy not active") return "FAIL: status line '" + st + "'";
        s.SetBluetooth("down");
        if (!s.BuildStatus(null).Contains(" bt=down err=")) return "FAIL: adapter state not in the status line";
        s.SetAttached(true);
        if (!s.BuildStatus(null).Contains(" bt=ok err=")) return "FAIL: adapter state after attaching";
        var mt = new L2capMitm(0xA1B2C3D4E5F6UL, s); mt.SetPods(new[] { 0x0C0000000003UL });
        s.AttachProxy(mt, new object(), new TxWaker());
        if (!s.BuildStatus(null).Contains(" bt=ok pod=A1B2C3D4E5F6 err=")) return "FAIL: which pair, in the status line: " + s.BuildStatus(null);
        s.HandleLine(null, "target 0C0000000003");        // known since before the adapter moved, though Windows doesn't show it now
        s.AapFrame(new byte[] { 4, 0, 4, 0, 0x58, 0, 1, 0 });        // nobody has asked: goes nowhere (and doesn't throw)
        if (!s.BuildStatus(null).Contains(" pod=0C0000000003 err=")) return "FAIL: picking a pair: " + s.BuildStatus(null);
        return "ok";
    }
}

// ================================================================ Windows service host (scm.rs)
// Own P/Invoke host (instead of ServiceBase) so we can accept PRESHUTDOWN: on shutdown/restart the
// adapter is put back on its native driver before Windows goes down, so the next boot starts clean.
static class HciScm
{
    delegate void ServiceMainProc(int argc, IntPtr argv);
    delegate int HandlerExProc(int control, int eventType, IntPtr data, IntPtr ctx);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct TableEntry
    {
        public string Name;
        [MarshalAs(UnmanagedType.FunctionPtr)] public ServiceMainProc Proc;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct SERVICE_STATUS { public int Type, State, Accepted, Win32Exit, SpecificExit, CheckPoint, WaitHint; }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool StartServiceCtrlDispatcherW([In] TableEntry[] table);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr RegisterServiceCtrlHandlerExW(string name, HandlerExProc h, IntPtr ctx);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool SetServiceStatus(IntPtr h, ref SERVICE_STATUS s);

    const int START_PENDING = 2, STOP_PENDING = 3, RUNNING = 4, STOPPED = 1;
    const int ACCEPT_STOP = 0x1, ACCEPT_PRESHUTDOWN = 0x100;

    static ServiceMainProc mainProc = ServiceMain;     // kept alive
    static HandlerExProc handlerProc = Handler;
    static IntPtr statusHandle;
    static string mac;
    static volatile bool stopRequested, initialized;
    static volatile int exitCode;

    public static int Run(string macArg)
    {
        mac = macArg;
        var table = new TableEntry[2];
        table[0].Name = HciProgram.ServiceName;
        table[0].Proc = mainProc;
        if (!StartServiceCtrlDispatcherW(table))
        {
            Console.Error.WriteLine("--service is only for the Windows service manager (error " + Marshal.GetLastWin32Error() + ").");
            return 1;
        }
        return exitCode;
    }

    static void Report(int state, int checkpoint, bool failed)
    {
        var s = new SERVICE_STATUS();
        s.Type = 0x10;   // SERVICE_WIN32_OWN_PROCESS
        s.State = state;
        s.Accepted = state == RUNNING ? (ACCEPT_STOP | ACCEPT_PRESHUTDOWN) : 0;
        s.Win32Exit = failed ? 1066 : 0;          // ERROR_SERVICE_SPECIFIC_ERROR
        s.SpecificExit = failed ? 1 : 0;
        bool pending = state == START_PENDING || state == STOP_PENDING;
        s.CheckPoint = pending ? checkpoint : 0;
        s.WaitHint = pending ? 30000 : 0;
        SetServiceStatus(statusHandle, ref s);
    }

    static int Handler(int control, int eventType, IntPtr data, IntPtr ctx)
    {
        switch (control)
        {
            case 1:    // STOP
            case 5:    // SHUTDOWN
            case 15:   // PRESHUTDOWN
                stopRequested = true;
                if (control != 1) DriverSwap.Hurry = true;
                HciProgram.RequestStop(control == 1 ? "service stop" : "system shutdown");
                return 0;
            case 4:    // INTERROGATE
                return 0;
            default:
                return 120;   // ERROR_CALL_NOT_IMPLEMENTED
        }
    }

    // Only this thread reports status, including during the driver rollback.
    static void ServiceMain(int argc, IntPtr argv)
    {
        statusHandle = RegisterServiceCtrlHandlerExW(HciProgram.ServiceName, handlerProc, IntPtr.Zero);
        if (statusHandle == IntPtr.Zero) return;
        Report(START_PENDING, 1, false);
        var worker = new Thread(Worker);
        worker.Name = "service-worker";
        worker.Start();
        int checkpoint = 1, last = START_PENDING;
        var tick = Stopwatch.StartNew();
        Stopwatch shutdown = null;
        while (!worker.Join(200))
        {
            if (DriverSwap.Hurry && shutdown == null) shutdown = Stopwatch.StartNew();
            if (shutdown != null && shutdown.ElapsedMilliseconds > DriverSwap.ShutdownLimitMs)
            {
                HciLog.Info("[service] not finished after " + DriverSwap.ShutdownLimitMs / 1000 + " s; letting Windows shut down, the next start puts Bluetooth right");
                break;
            }
            int state = stopRequested ? STOP_PENDING : initialized ? RUNNING : START_PENDING;
            if (state != last || (state != RUNNING && tick.ElapsedMilliseconds >= 1000))
            {
                checkpoint = state != last ? 1 : checkpoint + 1;
                Report(state, checkpoint, false);
                last = state;
                tick.Restart();
            }
        }
        HciLog.Info("[service] stopped (exit " + exitCode + ")");
        HciLog.Flush(2000);
        Report(STOPPED, 0, exitCode != 0);
    }

    static void Worker()
    {
        try { exitCode = HciProgram.ServiceWorker(mac, delegate { initialized = true; }); }
        catch (Exception e)
        {
            HciLog.Info("[service] worker error: " + e);
            HciProgram.Cleanup("service worker error");
            HciProgram.WriteServiceError(e.Message);
            exitCode = 1;
        }
    }
}

// ================================================================ install / uninstall (service.ps1)
static class HciServiceSetup
{
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr OpenSCManagerW(string machine, string db, uint access);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr OpenServiceW(IntPtr scm, string name, uint access);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateServiceW(IntPtr scm, string name, string display, uint access, uint type, uint start, uint error,
        string path, string group, IntPtr tag, string deps, string user, string pwd);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool ChangeServiceConfigW(IntPtr svc, uint type, uint start, uint error, string path, string group, IntPtr tag,
        string deps, string user, string pwd, string display);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool ChangeServiceConfig2W(IntPtr svc, uint level, IntPtr info);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool DeleteService(IntPtr svc);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool CloseServiceHandle(IntPtr h);

    [StructLayout(LayoutKind.Sequential)] struct SC_ACTION { public int Type; public uint Delay; }
    [StructLayout(LayoutKind.Sequential)] struct FAILURE_ACTIONS { public uint ResetPeriod; public IntPtr RebootMsg, Command; public uint Count; public IntPtr Actions; }
    [StructLayout(LayoutKind.Sequential)] struct TRIGGER_DATA { public uint Type; public uint Size; public IntPtr Data; }
    [StructLayout(LayoutKind.Sequential)] struct TRIGGER { public uint Type, Action; public IntPtr Subtype; public uint DataCount; public IntPtr Data; }
    [StructLayout(LayoutKind.Sequential)] struct TRIGGER_INFO { public uint Count; public IntPtr Triggers; public IntPtr Reserved; }

    const uint SC_MANAGER_ALL_ACCESS = 0xF003F, SERVICE_ALL_ACCESS = 0xF01FF, SERVICE_NO_CHANGE = 0xFFFFFFFF;
    const uint SERVICE_AUTO_START = 2, SERVICE_DEMAND_START = 3;
    // winusb.inf's USB\MS_COMP_VMREDIR registers this device interface (see winusb.inf VMREDIR.HW.AddReg).
    static readonly Guid VmRedirInterface = new Guid("92EC86E3-6F40-4BE2-9FFC-E3A0542073EC");

    public static string InstallDir
    {
        get
        {
            string pf = Environment.GetEnvironmentVariable("ProgramW6432");
            if (string.IsNullOrEmpty(pf)) pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            return Path.Combine(pf, "PodPC");
        }
    }
    public static string InstalledExe { get { return Path.Combine(InstallDir, HciProgram.ExeName); } }

    static string ImagePath()
    {
        try
        {
            using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + HciProgram.ServiceName, false))
                return k == null ? null : (k.GetValue("ImagePath") as string ?? "");
        }
        catch { return null; }
    }

    static ServiceController Controller()
    {
        try
        {
            var sc = new ServiceController(HciProgram.ServiceName);
            var st = sc.Status;   // throws when not installed
            return sc;
        }
        catch { return null; }
    }

    public static bool IsRunning()
    {
        ServiceController sc = Controller();
        if (sc == null) return false;
        using (sc) return sc.Status != ServiceControllerStatus.Stopped;
    }

    // Read-only.
    public static string Describe()
    {
        ServiceController sc = Controller();
        if (sc == null) return "not installed";
        using (sc) return sc.Status + " (" + ImagePath() + ")";
    }

    public static bool StopIfRunning(int timeoutMs)
    {
        ServiceController sc = Controller();
        if (sc == null) return true;
        using (sc)
        {
            try
            {
                sc.Refresh();
                if (sc.Status == ServiceControllerStatus.Stopped) return true;
                if (sc.Status == ServiceControllerStatus.StartPending)
                    try { sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(60)); } catch { }
                sc.Refresh();
                if (sc.Status == ServiceControllerStatus.Running) sc.Stop();
                sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromMilliseconds(timeoutMs));
                return true;
            }
            catch (Exception e) { Console.Error.WriteLine("Stopping the service: " + e.Message); return false; }
        }
    }

    public const int NeedsAllow = 3;      // exit code of --install-service: a controller or keyboard is paired, and nobody has said that's fine
    static string ServiceCommand(string mac, bool allowHid)
    {
        return "\"" + InstalledExe + "\" --service" + (mac != null ? " --mac " + mac : "") + (allowHid ? " --allow-classic-hid" : "");
    }
    static bool HasAllow(string img) { return img != null && img.IndexOf(" --allow-classic-hid", StringComparison.OrdinalIgnoreCase) >= 0; }
    static string MacIn(string img)
    {
        var m = System.Text.RegularExpressions.Regex.Match(img ?? "", @" --mac ([0-9A-Fa-f]{12})\b");
        return m.Success ? m.Groups[1].Value.ToUpperInvariant() : null;
    }

    // Paired controllers, keyboards and mice, as far as this account may know: the keys that settle it are readable by the
    // service (SYSTEM) only, not even by an administrator.
    static List<string> Peripherals()
    {
        var names = HciAirPods.PairedPeripherals();
        try { names.AddRange(Pairings.AtRisk().Select(d => d.Name ?? d.Address)); }
        catch (System.Security.SecurityException) { }
        catch (UnauthorizedAccessException) { }
        return names.Distinct().ToList();
    }

    // The app's "allow" button: same service, same AirPods, and from now on it starts with a controller paired.
    public static int AllowClassicHid()
    {
        string img = ImagePath();
        if (img == null) { Console.Error.WriteLine("ERROR: the service isn't installed."); return 1; }
        Pairings.AllowClassicHid = true;
        return Install(MacIn(img));
    }

    public static string SelfTest()
    {
        string a = ServiceCommand("A1B2C3D4E5F6", true), b = ServiceCommand("A1B2C3D4E5F6", false), c = ServiceCommand(null, true);
        if (!a.EndsWith("\" --service --mac A1B2C3D4E5F6 --allow-classic-hid") || !HasAllow(a) || MacIn(a) != "A1B2C3D4E5F6") return "FAIL: allowed (" + a + ")";
        if (!b.EndsWith("\" --service --mac A1B2C3D4E5F6") || HasAllow(b) || MacIn(b) != "A1B2C3D4E5F6") return "FAIL: not allowed (" + b + ")";
        if (!c.EndsWith("\" --service --allow-classic-hid") || MacIn(c) != null || HasAllow(null) || MacIn(null) != null) return "FAIL: no address (" + c + ")";
        try { Peripherals(); } catch (Exception e) { return "FAIL: looking for controllers without the right to read the keys: " + e.Message; }
        return "ok";
    }

    static bool IsOurs(string img)
    {
        return img != null && img.IndexOf(HciProgram.ExeName, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    public static int Install(string mac)
    {
        if (!DriverSwap.IsElevated()) { Console.Error.WriteLine("ERROR: run as Administrator."); return 1; }
        string img = ImagePath();
        if (img != null && img.IndexOf(InstalledExe, StringComparison.OrdinalIgnoreCase) < 0)
        {
            Console.Error.WriteLine("ERROR: another service named " + HciProgram.ServiceName + " exists (" + img + "); not touching it.");
            return 1;
        }
        // Said yes before (at setup, or in the app): still yes after an update.
        if (HasAllow(img)) Pairings.AllowClassicHid = true;
        if (!Pairings.AllowClassicHid)
        {
            List<string> hid = Peripherals();
            if (hid.Count > 0)
            {
                Console.Error.WriteLine("HID: " + string.Join(", ", hid));
                Console.Error.WriteLine("Not installed: Windows may forget these when the proxy starts if they're switched off. Nothing was changed. Add --allow-classic-hid to go ahead.");
                return NeedsAllow;
            }
        }
        // The same proxy from before the PodPC rename would hold the adapter under another name and guard.
        if (System.ServiceProcess.ServiceController.GetServices().Any(s => s.ServiceName.Equals("AirPodsBarHci", StringComparison.OrdinalIgnoreCase)))
        {
            Console.Error.WriteLine("ERROR: the old AirPodsBarHci service is still installed. Remove it first (it restores Bluetooth):");
            Console.Error.WriteLine("       \"C:\\Program Files\\AirPodsBar\\AirPodsHci.exe\" --uninstall-service   (or just run PodPCSetup.exe)");
            return 1;
        }
        if (DriverSwap.FindUsbip() == null)
        {
            Console.Error.WriteLine("ERROR: install usbip-win2 first: winget install --id vadimgrn.usbip-win2");
            return 1;
        }
        if (!StopIfRunning(120000)) return 1;
        if (!DriverSwap.AcquireGuard(15000))
        {
            Console.Error.WriteLine("ERROR: a console proxy is running. Press Ctrl+C in its window first.");
            return 1;
        }
        DriverSwap.ReleaseGuard();

        // A SYSTEM service must run from a folder normal users cannot write to.
        try
        {
            if (!Directory.Exists(InstallDir)) Directory.CreateDirectory(InstallDir);
            string bad = DriverSwap.CheckTrusted(InstallDir, true);
            if (bad != null) { Console.Error.WriteLine("ERROR: untrusted install folder: " + bad); return 1; }
            string self = Assembly.GetExecutingAssembly().Location;
            if (!string.Equals(Path.GetFullPath(self), Path.GetFullPath(InstalledExe), StringComparison.OrdinalIgnoreCase))
                File.Copy(self, InstalledExe, true);
            DriverSwap.EnsureStateDir();
        }
        catch (Exception e) { Console.Error.WriteLine("ERROR: " + e.Message); return 1; }

        string bin = ServiceCommand(mac, Pairings.AllowClassicHid);
        string why;
        BtAdapter adapter = DriverSwap.FindPhysicalAdapter(out why);
        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_ALL_ACCESS);
        if (scm == IntPtr.Zero) { Console.Error.WriteLine("ERROR: OpenSCManager failed (" + Marshal.GetLastWin32Error() + ")"); return 1; }
        try
        {
            IntPtr svc = OpenServiceW(scm, HciProgram.ServiceName, SERVICE_ALL_ACCESS);
            if (svc == IntPtr.Zero)
            {
                svc = CreateServiceW(scm, HciProgram.ServiceName, HciProgram.ServiceDisplay, SERVICE_ALL_ACCESS, 0x10, SERVICE_AUTO_START, 1,
                    bin, null, IntPtr.Zero, null, null, null);
                if (svc == IntPtr.Zero) { Console.Error.WriteLine("ERROR: CreateService failed (" + Marshal.GetLastWin32Error() + ")"); return 1; }
            }
            else if (!ChangeServiceConfigW(svc, SERVICE_NO_CHANGE, SERVICE_AUTO_START, SERVICE_NO_CHANGE, bin, null, IntPtr.Zero, null, null, null, HciProgram.ServiceDisplay))
            {
                Console.Error.WriteLine("ERROR: ChangeServiceConfig failed (" + Marshal.GetLastWin32Error() + ")");
                CloseServiceHandle(svc);
                return 1;
            }
            try
            {
                Config2String(svc, 1, "Lets PodPC talk to AirPods (AAP) through the PC's own Bluetooth radio using inbox WinUSB + usbip-win2. "
                    + "Stopping it restores the original Bluetooth driver.");
                Config2Int(svc, 3, 1);          // SERVICE_CONFIG_DELAYED_AUTO_START_INFO
                SetFailureActions(svc, "\"" + InstalledExe + "\" --restore-bluetooth");
                Config2Int(svc, 4, 0);          // SERVICE_CONFIG_FAILURE_ACTIONS_FLAG: actions on crash only
                Config2Int(svc, 7, 60000);      // SERVICE_CONFIG_PRESHUTDOWN_INFO: time to restore Bluetooth
                if (adapter != null)
                {
                    ushort vid, pid;
                    if (DriverSwap.ParseVidPid(adapter.InstanceId, out vid, out pid))
                        SetTrigger(svc, @"USB\VID_" + vid.ToString("X4") + "&PID_" + pid.ToString("X4"));
                }
            }
            finally { CloseServiceHandle(svc); }
        }
        catch (Exception e) { Console.Error.WriteLine("ERROR: " + e.Message); return 1; }
        finally { CloseServiceHandle(scm); }

        Console.WriteLine("Installed " + HciProgram.ServiceName + ": " + bin);
        Console.WriteLine("Starting the service (the Bluetooth adapter switches to WinUSB; devices reconnect in a few seconds)...");
        try
        {
            using (var sc = new ServiceController(HciProgram.ServiceName))
            {
                sc.Start();
                sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(60));
                Thread.Sleep(3000);
                sc.Refresh();
                if (sc.Status != ServiceControllerStatus.Running) throw new InvalidOperationException("the service stopped during startup");
            }
            Console.WriteLine("OK: service running. Status: PodPCProxy.exe --status; log: " + Path.Combine(DriverSwap.StateDir, "hci.log"));
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("ERROR: " + e.Message + " -- setting the service to manual start and restoring Bluetooth.");
            SetStartType(SERVICE_DEMAND_START);
            StopIfRunning(120000);
            if (DriverSwap.AcquireGuard(30000))
            {
                try { Console.WriteLine(DriverSwap.Restore(false)); }
                catch (Exception r) { Console.Error.WriteLine("RESTORE ERROR: " + r.Message + " -- run PodPCProxy.exe --restore-bluetooth"); }
                finally { DriverSwap.ReleaseGuard(); }
            }
            return 1;
        }
    }

    public static int Uninstall()
    {
        if (!DriverSwap.IsElevated()) { Console.Error.WriteLine("ERROR: run as Administrator."); return 1; }
        string img = ImagePath();
        if (img != null && !IsOurs(img))
        {
            Console.Error.WriteLine("ERROR: the service " + HciProgram.ServiceName + " is not ours (" + img + "); not touching it.");
            return 1;
        }
        if (img != null)
        {
            SetStartType(SERVICE_DEMAND_START);   // never auto-start again, even if the restore below fails
            Console.WriteLine("Stopping the service (it restores Bluetooth as it stops)...");
            if (!StopIfRunning(120000)) return 1;
        }
        if (!DriverSwap.AcquireGuard(30000))
        {
            Console.Error.WriteLine("ERROR: a proxy is still running (console?). Stop it, then retry.");
            return 1;
        }
        try
        {
            string m = DriverSwap.Restore(false);
            Console.WriteLine("Bluetooth: " + m);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("ERROR: Bluetooth could not be verified (" + e.Message + "). The service was NOT removed (set to manual start).");
            Console.Error.WriteLine("       Run PodPCProxy.exe --restore-bluetooth, then --uninstall-service again.");
            return 1;
        }
        finally { DriverSwap.ReleaseGuard(); }

        if (img != null)
        {
            IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_ALL_ACCESS);
            if (scm == IntPtr.Zero) { Console.Error.WriteLine("ERROR: OpenSCManager failed"); return 1; }
            try
            {
                IntPtr svc = OpenServiceW(scm, HciProgram.ServiceName, SERVICE_ALL_ACCESS);
                if (svc == IntPtr.Zero) { Console.Error.WriteLine("ERROR: OpenService failed (" + Marshal.GetLastWin32Error() + ")"); return 1; }
                try
                {
                    if (!DeleteService(svc)) { Console.Error.WriteLine("ERROR: DeleteService failed (" + Marshal.GetLastWin32Error() + ")"); return 1; }
                }
                finally { CloseServiceHandle(svc); }
            }
            finally { CloseServiceHandle(scm); }
            Console.WriteLine("Removed service " + HciProgram.ServiceName + ".");
        }
        Console.WriteLine("Left in place: " + InstallDir + " (program) and " + DriverSwap.StateDir + " (driver backup, log). Delete them if you like.");
        return 0;
    }

    static void SetStartType(uint start)
    {
        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_ALL_ACCESS);
        if (scm == IntPtr.Zero) return;
        try
        {
            IntPtr svc = OpenServiceW(scm, HciProgram.ServiceName, SERVICE_ALL_ACCESS);
            if (svc == IntPtr.Zero) return;
            try
            {
                ChangeServiceConfigW(svc, SERVICE_NO_CHANGE, start, SERVICE_NO_CHANGE, null, null, IntPtr.Zero, null, null, null, null);
                if (start != SERVICE_AUTO_START) Config2Int(svc, 3, 0);
            }
            catch { }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    static void Config2Int(IntPtr svc, uint level, int value)
    {
        IntPtr p = Marshal.AllocHGlobal(8);
        try
        {
            Marshal.WriteInt64(p, 0);
            Marshal.WriteInt32(p, value);
            if (!ChangeServiceConfig2W(svc, level, p)) throw new InvalidOperationException("ChangeServiceConfig2(" + level + ") failed (" + Marshal.GetLastWin32Error() + ")");
        }
        finally { Marshal.FreeHGlobal(p); }
    }

    static void Config2String(IntPtr svc, uint level, string value)
    {
        IntPtr s = Marshal.StringToHGlobalUni(value);
        IntPtr p = Marshal.AllocHGlobal(IntPtr.Size);
        try
        {
            Marshal.WriteIntPtr(p, s);
            ChangeServiceConfig2W(svc, level, p);
        }
        finally { Marshal.FreeHGlobal(p); Marshal.FreeHGlobal(s); }
    }

    // restart (4 s) / restart (12 s) / run "--restore-bluetooth" (4 s); counter resets after 10 minutes.
    static void SetFailureActions(IntPtr svc, string command)
    {
        var acts = new[] { new SC_ACTION { Type = 1, Delay = 4000 }, new SC_ACTION { Type = 1, Delay = 12000 }, new SC_ACTION { Type = 3, Delay = 4000 } };
        int asz = Marshal.SizeOf(typeof(SC_ACTION));
        IntPtr pa = Marshal.AllocHGlobal(asz * acts.Length);
        IntPtr cmd = Marshal.StringToHGlobalUni(command);
        IntPtr fa = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(FAILURE_ACTIONS)));
        try
        {
            for (int i = 0; i < acts.Length; i++) Marshal.StructureToPtr(acts[i], new IntPtr(pa.ToInt64() + i * asz), false);
            var f = new FAILURE_ACTIONS { ResetPeriod = 600, RebootMsg = IntPtr.Zero, Command = cmd, Count = (uint)acts.Length, Actions = pa };
            Marshal.StructureToPtr(f, fa, false);
            if (!ChangeServiceConfig2W(svc, 2, fa)) throw new InvalidOperationException("setting failure actions failed (" + Marshal.GetLastWin32Error() + ")");
        }
        finally { Marshal.FreeHGlobal(fa); Marshal.FreeHGlobal(cmd); Marshal.FreeHGlobal(pa); }
    }

    // Start the service as soon as this adapter shows up on WinUSB (only after an unclean stop, e.g. a
    // power cut): Bluetooth is repaired within seconds of boot instead of after the delayed auto-start.
    static void SetTrigger(IntPtr svc, string hardwareId)
    {
        byte[] data = Encoding.Unicode.GetBytes(hardwareId + "\0");
        IntPtr pGuid = Marshal.AllocHGlobal(16);
        IntPtr pData = Marshal.AllocHGlobal(data.Length);
        IntPtr pItem = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(TRIGGER_DATA)));
        IntPtr pTrig = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(TRIGGER)));
        IntPtr pInfo = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(TRIGGER_INFO)));
        try
        {
            Marshal.Copy(VmRedirInterface.ToByteArray(), 0, pGuid, 16);
            Marshal.Copy(data, 0, pData, data.Length);
            Marshal.StructureToPtr(new TRIGGER_DATA { Type = 2 /*STRING*/, Size = (uint)data.Length, Data = pData }, pItem, false);
            Marshal.StructureToPtr(new TRIGGER { Type = 1 /*DEVICE_INTERFACE_ARRIVAL*/, Action = 1 /*START*/, Subtype = pGuid, DataCount = 1, Data = pItem }, pTrig, false);
            Marshal.StructureToPtr(new TRIGGER_INFO { Count = 1, Triggers = pTrig, Reserved = IntPtr.Zero }, pInfo, false);
            if (!ChangeServiceConfig2W(svc, 8, pInfo))
                Console.Error.WriteLine("WARNING: could not set the WinUSB arrival trigger (" + Marshal.GetLastWin32Error() + "); delayed auto-start still applies.");
        }
        finally
        {
            Marshal.FreeHGlobal(pInfo); Marshal.FreeHGlobal(pTrig); Marshal.FreeHGlobal(pItem); Marshal.FreeHGlobal(pData); Marshal.FreeHGlobal(pGuid);
        }
    }
}
