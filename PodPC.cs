// PodPC - AirPods companion for Windows: tray icon, glass popup with battery,
// one-click / hotkey switching, and automatic iPhone <-> PC switching.
// No driver, no Test Mode, no admin. Built with the C# compiler that ships with Windows (C# 5).
//
//   PodPC.exe [--mac A1B2C3D4E5F6] [--model 2027]   (both optional: found automatically)
//
// Reads:  BLE "proximity pairing" adverts (Apple type 0x07): battery L/R/case, charging,
//         in-ear, lid.  Connection state from the Bluetooth device node.  Which apps are
//         making sound from Core Audio session peak meters.
// Acts:   KSPROPERTY_ONESHOT_RECONNECT / _DISCONNECT on the Windows A2DP driver.
using System;
using System.Text;
using System.Linq;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using WF = System.Windows.Forms;
using SD = System.Drawing;
using GSession = global::Windows.Media.Control.GlobalSystemMediaTransportControlsSession;

// ---------------------------------------------------------------- pod state from adverts
class PodState
{
    public int L = -1, R = -1, Case = -1;           // percent, -1 = unknown
    public bool LChg, RChg, CaseChg, LEar, REar, BothInCase, LidOpen;
    public int LidCount, Rssi;
    public ulong Addr;
    public DateTime At;
    public string Raw;
    public byte[] Bytes;        // the whole advert, for the diagnostics log and "Teach PodPC"
    public bool LeftSrc;
    public bool FromCase;       // the broadcaster is the bud sitting in the open case (not the primary)
    // The primary bud - the one the AirPods' own in-ear reports (AAP) put first - is the broadcaster,
    // unless the broadcaster is the bud in the case: then it is the other one.
    public bool PrimaryLeft { get { return LeftSrc ^ FromCase; } }
    // byte 10 (per LibrePods): what the AirPods' connection to their current source is doing
    public int Conn = -1;
    // One device connected: 04 quiet, 05 playing, 06 call, 07 ringing. Two: 08 quiet, 09 playing; 0C/0D while the second
    // one joins (measured on AirPods Pro 3 by a user, github issue 3). Calls with two devices haven't been seen yet.
    public bool OnCall { get { return (Conn == 0x06 || Conn == 0x07) && !App.OurCall(At); } }
    public bool Music { get { return Conn == 0x05 || Conn == 0x09 || Conn == 0x0D; } }
    public bool TwoDevices { get { return Conn >= 0x08 && Conn <= 0x0F; } }      // so "your iPhone" would be a guess
    public PodState Clone() { return (PodState)MemberwiseClone(); }
    public bool AnyInEar { get { return LEar || REar; } }

    static int Pct(int v) { return v <= 10 ? v * 10 : v < 15 ? 100 : -1; }   // 0xF = unknown

    // Layout per AirPodsDesktop (SpriteOvO) AppleCP.h; index 0 = type byte 0x07.
    public static PodState Parse(byte[] d, int model, int rssi, ulong addr)
    {
        if (d.Length < 11 || d[0] != 0x07 || (d[3] | d[4] << 8) != model) return null;
        var s = new PodState { Rssi = rssi, Addr = addr, At = DateTime.Now, Raw = BitConverter.ToString(d, 5, Math.Min(6, d.Length - 5)), Bytes = (byte[])d.Clone() };
        if (d.Length > 10) s.Conn = d[10];
        bool leftIsBroadcaster = (d[5] & 0x20) != 0;
        s.LeftSrc = leftIsBroadcaster;
        int curr = d[6] & 0xF, anot = d[6] >> 4;
        bool currChg = (d[7] & 0x10) != 0, anotChg = (d[7] & 0x20) != 0;
        // Bit 0x40: the broadcasting bud is in the (open) case while the other is out. Its in-ear bits then
        // describe the other bud first (0x02) and itself second (0x08) - read the other way round, one bud in
        // an ear and one in the case flickers between "left in ear" and "right in ear".
        bool fromCase = (d[5] & 0x40) != 0 && (d[5] & 0x04) == 0;
        s.FromCase = fromCase;
        bool currEar = (d[5] & (fromCase ? 0x08 : 0x02)) != 0, anotEar = (d[5] & (fromCase ? 0x02 : 0x08)) != 0;
        s.L = Pct(leftIsBroadcaster ? curr : anot);
        s.R = Pct(leftIsBroadcaster ? anot : curr);
        s.Case = Pct(d[7] & 0xF);
        s.LChg = leftIsBroadcaster ? currChg : anotChg;
        s.RChg = leftIsBroadcaster ? anotChg : currChg;
        s.CaseChg = (d[7] & 0x40) != 0;
        s.LEar = !s.LChg && (leftIsBroadcaster ? currEar : anotEar);
        s.REar = !s.RChg && (leftIsBroadcaster ? anotEar : currEar);
        s.BothInCase = (d[5] & 0x04) != 0;
        s.LidOpen = (d[8] & 0x08) == 0;
        s.LidCount = d[8] & 0x07;
        return s;
    }
}

// ---------------------------------------------------------------- Windows plumbing
static class Native
{
    // --- device node (is it connected? friendly name)
    [StructLayout(LayoutKind.Sequential)] public struct DEVPROPKEY { public Guid fmtid; public uint pid; }
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Locate_DevNodeW(out uint inst, string id, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_DevNode_PropertyW(uint inst, ref DEVPROPKEY key, out uint type, byte[] buf, ref uint size, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_ID_List_SizeW(out uint len, string filter, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_ID_ListW(string filter, char[] buf, uint len, uint flags);

    public static uint FindDevNode(string mac)
    {
        uint len; if (CM_Get_Device_ID_List_SizeW(out len, "BTHENUM", 1) != 0) return 0;
        var buf = new char[len];
        if (CM_Get_Device_ID_ListW("BTHENUM", buf, len, 1) != 0) return 0;
        foreach (var id in new string(buf).Split('\0'))
            if (id.StartsWith("BTHENUM\\DEV_" + mac, StringComparison.OrdinalIgnoreCase))
            {
                uint inst; if (CM_Locate_DevNodeW(out inst, id, 0) == 0) return inst;
            }
        return 0;
    }
    static byte[] Prop(uint inst, Guid g, uint pid)
    {
        var k = new DEVPROPKEY { fmtid = g, pid = pid };
        uint type, size = 512; var b = new byte[512];
        return CM_Get_DevNode_PropertyW(inst, ref k, out type, b, ref size, 0) == 0 ? b : null;
    }
    // Paired Apple audio devices: (MAC, model) from the stereo-audio service devnodes,
    // e.g. BTHENUM\{0000110B-...}_VID&0001004C_PID&2027\8&...&A1B2C3D4E5F6_C00000000
    public static List<KeyValuePair<string, int>> FindAirPods()
    {
        var found = new List<KeyValuePair<string, int>>();
        uint len; if (CM_Get_Device_ID_List_SizeW(out len, "BTHENUM", 1) != 0) return found;
        var buf = new char[len];
        if (CM_Get_Device_ID_ListW("BTHENUM", buf, len, 1) != 0) return found;
        var rx = new System.Text.RegularExpressions.Regex(@"^BTHENUM\\\{0000110B-0000-1000-8000-00805F9B34FB\}_VID&0001004C_PID&([0-9A-F]{4})\\.*&([0-9A-F]{12})_C", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        foreach (var id in new string(buf).Split('\0'))
        {
            var m = rx.Match(id);
            if (m.Success) found.Add(new KeyValuePair<string, int>(m.Groups[2].Value.ToUpperInvariant(), Convert.ToInt32(m.Groups[1].Value, 16)));
        }
        return found;
    }

    // --mac, else mac= in settings.txt, else the connected (or first) paired AirPods
    public static string ResolveMac(string[] args, string dir, out int model)
    {
        model = 0;
        int i = Array.IndexOf(args, "--mac");
        if (i >= 0 && i + 1 < args.Length) return args[i + 1].Replace(":", "").ToUpperInvariant();
        try
        {
            foreach (var line in System.IO.File.ReadAllLines(System.IO.Path.Combine(dir, "settings.txt")))
                if (line.StartsWith("mac=") && line.Length > 4) return line.Substring(4).Trim().ToUpperInvariant();
        }
        catch { }
        var all = FindAirPods();
        foreach (var a in all) { uint dn = FindDevNode(a.Key); if (dn != 0 && IsConnected(dn)) { model = a.Value; return a.Key; } }
        if (all.Count > 0) { model = all[0].Value; return all[0].Key; }
        return "";
    }

    public static Guid ContainerId(uint inst)
    {
        var b = Prop(inst, new Guid("8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C"), 2);
        if (b == null) return Guid.Empty;
        var g = new byte[16]; Array.Copy(b, g, 16); return new Guid(g);
    }
    public static bool IsConnected(uint inst)
    {
        var b = Prop(inst, new Guid("83DA6326-97A6-4088-9453-A1923F573B29"), 15);
        return b != null && b[0] != 0;
    }
    // the name Windows shows, e.g. "Sam's AirPods Max" (DEVPKEY_Device_FriendlyName)
    public static string FriendlyName(uint inst)
    {
        var b = Prop(inst, new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14);
        if (b == null) return null;
        string s = System.Text.Encoding.Unicode.GetString(b);
        int z = s.IndexOf('\0'); return z >= 0 ? s.Substring(0, z) : s;
    }

    // --- KS property on the A2DP filter (connect / disconnect)
    [StructLayout(LayoutKind.Sequential)] struct KSPROPERTY { public Guid Set; public int Id; public int Flags; }
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr tmpl);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(IntPtr h, uint code, ref KSPROPERTY inBuf, int inLen, IntPtr outBuf, int outLen, out int ret, IntPtr ov);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_Interface_List_SizeW(out uint len, ref Guid cls, string devid, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_Interface_ListW(ref Guid cls, string devid, char[] buf, uint len, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_Interface_PropertyW(string iface, ref DEVPROPKEY key, out uint type, byte[] buf, ref uint size, uint flags);

    // Every Bluetooth audio KS filter belonging to the AirPods: the stereo (A2DP) one and, when
    // hands-free is on, the call (HFP) one. Found natively (no pnputil, works in any language),
    // matched by device container so the HFP filter is found even though its path has no address.
    public static List<string> FindBtFilters(string mac, Guid container)
    {
        var res = new List<string>();
        var cls = new Guid("6994AD04-93EF-11D0-A3CC-00A0C9223196");          // KSCATEGORY_AUDIO
        uint len; if (CM_Get_Device_Interface_List_SizeW(out len, ref cls, null, 0) != 0 || len < 2) return res;
        var buf = new char[len];
        if (CM_Get_Device_Interface_ListW(ref cls, null, buf, len, 0) != 0) return res;
        foreach (var path in new string(buf).Split('\0'))
        {
            string low = path.ToLowerInvariant();
            if (!(low.Contains("bthenum#") || low.Contains("bthhfenum#") || low.Contains("bthleenum#"))) continue;
            bool mine = mac != "" && path.ToUpperInvariant().Contains(mac);
            if (!mine && container != Guid.Empty)
            {
                var k = new DEVPROPKEY { fmtid = new Guid("78C34FC8-104A-4ACA-9EA4-524D52996E57"), pid = 256 };   // InstanceId
                uint type, size = 1024; var b = new byte[1024];
                if (CM_Get_Device_Interface_PropertyW(path, ref k, out type, b, ref size, 0) == 0)
                {
                    string inst = Encoding.Unicode.GetString(b, 0, (int)size).TrimEnd('\0');
                    uint dn; if (CM_Locate_DevNodeW(out dn, inst, 0) == 0) mine = ContainerId(dn) == container;
                }
            }
            if (!mine) continue;
            if (low.Contains("bthenum#") && low.Contains("{0000110b-") && !low.EndsWith("\\src")) continue;   // A2DP: the SRC filter
            res.Add(path);
        }
        return res;
    }
    public static string FindA2dpFilter(string mac)
    {
        foreach (var p in FindBtFilters(mac, Guid.Empty)) if (p.ToLowerInvariant().Contains("{0000110b-")) return p;
        return null;
    }
    // Sends connect/disconnect to every filter; succeeds if any accepts.
    public static string KsAll(List<string> paths, bool connect)
    {
        if (paths == null || paths.Count == 0) return "no Bluetooth audio filter";
        int ok = 0; string last = "";
        foreach (var p in paths) { string r = Ks(p, connect); if (r == "ok") ok++; else last = r; }
        return ok > 0 ? "ok" + (paths.Count > 1 ? " (" + ok + "/" + paths.Count + " filters)" : "") : last;
    }
    public static string Ks(string path, bool connect)
    {
        if (path == null) return "no A2DP interface";
        IntPtr h = CreateFileW(path, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (h == new IntPtr(-1)) return "open error " + Marshal.GetLastWin32Error();
        var p = new KSPROPERTY { Set = new Guid("7FA06C40-B8F6-4C7E-8556-E8C33A12E54D"), Id = connect ? 0 : 1, Flags = 1 };
        int ret; bool ok = DeviceIoControl(h, 0x002F0003, ref p, Marshal.SizeOf(p), IntPtr.Zero, 0, out ret, IntPtr.Zero);
        int err = Marshal.GetLastWin32Error(); CloseHandle(h);
        return ok ? "ok" : "ioctl error " + err;
    }

    // --- DWM glass
    [StructLayout(LayoutKind.Sequential)] struct MARGINS { public int l, r, t, b; }
    [DllImport("dwmapi.dll")] static extern int DwmExtendFrameIntoClientArea(IntPtr h, ref MARGINS m);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int val, int size);
    public static void Glass(IntPtr h)
    {
        var m = new MARGINS { l = -1, r = -1, t = -1, b = -1 };
        DwmExtendFrameIntoClientArea(h, ref m);
        int dark = 1; DwmSetWindowAttribute(h, 20, ref dark, 4);       // immersive dark mode
        int round = 2; DwmSetWindowAttribute(h, 33, ref round, 4);     // rounded corners
        int acrylic = 3; DwmSetWindowAttribute(h, 38, ref acrylic, 4); // DWMSBT_TRANSIENTWINDOW (acrylic)
    }
    [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int i);
    [DllImport("user32.dll")] public static extern int SetWindowLong(IntPtr h, int i, int v);
    [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
}

// --- Core Audio: which apps are producing sound right now
static class AudioActivity
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumeratorCo { }
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator { int EnumAudioEndpoints(int flow, int mask, out IMMDeviceCollection c); }
    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceCollection { int GetCount(out int n); int Item(int i, out IMMDevice d); }
    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice { int Activate(ref Guid iid, int ctx, IntPtr prm, [MarshalAs(UnmanagedType.IUnknown)] out object o); }
    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionManager2
    {
        int GetAudioSessionControl(IntPtr a, int b, out IntPtr c);
        int GetSimpleAudioVolume(IntPtr a, int b, out IntPtr c);
        int GetSessionEnumerator(out IAudioSessionEnumerator e);
    }
    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionEnumerator { int GetCount(out int n); int GetSession(int i, out IAudioSessionControl2 s); }
    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionControl2
    {
        int GetState(out int s); int GetDisplayName(out IntPtr s); int SetDisplayName(string s, ref Guid g);
        int GetIconPath(out IntPtr s); int SetIconPath(string s, ref Guid g); int GetGroupingParam(out Guid g);
        int SetGroupingParam(ref Guid g, ref Guid c); int RegisterAudioSessionNotification(IntPtr n);
        int UnregisterAudioSessionNotification(IntPtr n);
        int GetSessionIdentifier(out IntPtr s); int GetSessionInstanceIdentifier(out IntPtr s);
        int GetProcessId(out int pid);
        [PreserveSig] int IsSystemSoundsSession();
    }
    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioMeterInformation { int GetPeakValue(out float p); }
    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISimpleAudioVolume { int SetMasterVolume(float v, IntPtr ctx); int GetMasterVolume(out float v); }

    // ---- turn everything down while you're talking, then back (Conversation Awareness). Works on each app's own
    // volume, like the mixer, so the volume you set stays where it is. An app whose volume you change meanwhile
    // is left alone. The old levels are on disk while it lasts, in case PodPC is closed half-way.
    class Ducked { public ISimpleAudioVolume V; public string Id; public float From, To; }
    static List<Ducked> ducked; static readonly object duckLock = new object();
    public static bool IsDucked { get { return ducked != null; } }

    static string TakeString(IntPtr p) { if (p == IntPtr.Zero) return ""; string s = Marshal.PtrToStringUni(p); Marshal.FreeCoTaskMem(p); return s; }

    static IEnumerable<IAudioSessionControl2> Sessions()
    {
        RefreshManagers();
        foreach (var m in managers)
        {
            IAudioSessionEnumerator se; int sc;
            try { m.GetSessionEnumerator(out se); se.GetCount(out sc); } catch { continue; }
            for (int j = 0; j < sc; j++) { IAudioSessionControl2 s = null; try { se.GetSession(j, out s); } catch { } if (s != null) yield return s; }
        }
    }

    static void Fade(List<Ducked> list, bool down)
    {
        for (int step = 1; step <= 8; step++)
        {
            foreach (var d in list)
                try { float a = down ? d.From : d.To, b = down ? d.To : d.From; d.V.SetMasterVolume(a + (b - a) * step / 8f, IntPtr.Zero); } catch { }
            System.Threading.Thread.Sleep(down ? 25 : 60);
        }
    }

    public static int Duck(float factor, string file)
    {
        lock (duckLock)
        {
            if (ducked != null) return 0;
            var list = new List<Ducked>(); int self = System.Diagnostics.Process.GetCurrentProcess().Id;
            foreach (var s in Sessions())
                try
                {
                    int st, pid; s.GetState(out st); s.GetProcessId(out pid);
                    if (st != 1 || pid == self) continue;
                    IntPtr ip; s.GetSessionIdentifier(out ip);
                    var v = (ISimpleAudioVolume)s; float now; v.GetMasterVolume(out now);
                    if (now > 0.01f) list.Add(new Ducked { V = v, Id = TakeString(ip), From = now, To = now * factor });
                }
                catch { }
            ducked = list;
            try { System.IO.File.WriteAllLines(file, list.ConvertAll(d => d.From.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) + "|" + d.Id).ToArray()); } catch { }
            Fade(list, true);
            return list.Count;
        }
    }

    public static void Unduck(string file)
    {
        lock (duckLock)
        {
            if (ducked == null) return;
            var back = new List<Ducked>();
            foreach (var d in ducked) try { float now; d.V.GetMasterVolume(out now); if (Math.Abs(now - d.To) < 0.02f) back.Add(d); } catch { }
            Fade(back, false);
            ducked = null;
            try { System.IO.File.Delete(file); } catch { }
        }
    }

    // PodPC was closed while things were turned down: put the levels back.
    public static void RestoreDucked(string file)
    {
        try
        {
            if (!System.IO.File.Exists(file)) return;
            var was = new Dictionary<string, float>();
            foreach (var l in System.IO.File.ReadAllLines(file))
            { int i = l.IndexOf('|'); if (i > 0) was[l.Substring(i + 1)] = float.Parse(l.Substring(0, i), System.Globalization.CultureInfo.InvariantCulture); }
            foreach (var s in Sessions())
                try { IntPtr ip; s.GetSessionIdentifier(out ip); float v; if (was.TryGetValue(TakeString(ip), out v)) ((ISimpleAudioVolume)s).SetMasterVolume(v, IntPtr.Zero); } catch { }
            System.IO.File.Delete(file);
        }
        catch { }
    }

    static IMMDeviceEnumerator en;
    static readonly Dictionary<int, string> names = new Dictionary<int, string>();
    static List<IAudioSessionManager2> managers = new List<IAudioSessionManager2>();
    static DateTime managersAt = DateTime.MinValue;
    public static HashSet<string> Ignore = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "audiodg", "ShellExperienceHost", "SystemSettings", "Teams", "ms-teams", "Discord", "steamwebhelper" };

    static void RefreshManagers()
    {
        if (en == null) en = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")));
        var list = new List<IAudioSessionManager2>();
        IMMDeviceCollection col; en.EnumAudioEndpoints(0, 1, out col);
        int n; col.GetCount(out n);
        for (int i = 0; i < n; i++)
        {
            try
            {
                IMMDevice d; col.Item(i, out d);
                object o; var iid = typeof(IAudioSessionManager2).GUID;
                d.Activate(ref iid, 23, IntPtr.Zero, out o);
                list.Add((IAudioSessionManager2)o);
            }
            catch { }
        }
        managers = list; managersAt = DateTime.Now;
    }

    // Which apps have an open microphone stream right now? (active capture sessions)
    static List<IAudioSessionManager2> capManagers = new List<IAudioSessionManager2>();
    static DateTime capAt = DateTime.MinValue;
    public static List<string> MicUsers()
    {
        if ((DateTime.Now - capAt).TotalSeconds > 5)
        {
            if (en == null) en = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")));
            var list = new List<IAudioSessionManager2>();
            IMMDeviceCollection col; en.EnumAudioEndpoints(1, 1, out col);
            int n; col.GetCount(out n);
            for (int i = 0; i < n; i++)
            {
                try { IMMDevice d; col.Item(i, out d); object o; var iid = typeof(IAudioSessionManager2).GUID; d.Activate(ref iid, 23, IntPtr.Zero, out o); list.Add((IAudioSessionManager2)o); }
                catch { }
            }
            capManagers = list; capAt = DateTime.Now;
        }
        var users = new List<string>();
        foreach (var m in capManagers)
        {
            try
            {
                IAudioSessionEnumerator se; m.GetSessionEnumerator(out se);
                int sc; se.GetCount(out sc);
                for (int j = 0; j < sc; j++)
                {
                    IAudioSessionControl2 s; se.GetSession(j, out s);
                    int st; s.GetState(out st);
                    if (st != 1) continue;
                    int pid; s.GetProcessId(out pid);
                    string name;
                    if (!names.TryGetValue(pid, out name))
                    {
                        try { name = System.Diagnostics.Process.GetProcessById(pid).ProcessName; } catch { name = "?"; }
                        names[pid] = name;
                    }
                    if (!users.Contains(name)) users.Add(name);
                }
            }
            catch { capAt = DateTime.MinValue; }
        }
        return users;
    }

    // Returns the name of a process that is audibly playing, or null.
    public static string Playing(float threshold)
    {
        if ((DateTime.Now - managersAt).TotalSeconds > 5) RefreshManagers();
        foreach (var m in managers)
        {
            try
            {
                IAudioSessionEnumerator se; m.GetSessionEnumerator(out se);
                int sc; se.GetCount(out sc);
                for (int j = 0; j < sc; j++)
                {
                    IAudioSessionControl2 s; se.GetSession(j, out s);
                    int st; s.GetState(out st);
                    if (st != 1 || s.IsSystemSoundsSession() == 0) continue;
                    float pk = 0; try { ((IAudioMeterInformation)s).GetPeakValue(out pk); } catch { }
                    if (pk < threshold) continue;
                    int pid; s.GetProcessId(out pid);
                    string name;
                    if (!names.TryGetValue(pid, out name))
                    {
                        try { name = System.Diagnostics.Process.GetProcessById(pid).ProcessName; } catch { name = "?"; }
                        names[pid] = name;
                    }
                    if (!Ignore.Contains(name)) return name;
                }
            }
            catch { managersAt = DateTime.MinValue; }
        }
        return null;
    }
}

// ---------------------------------------------------------------- app + switching logic
partial class App
{
    // settings
    string mac = ""; int model = 0;
    bool auto = true, earPause = true; double releaseAfter = 60, unsolicitedRelease = 20, takeAfter = 1.5;
    int minRssi = -72; float threshold = 0.001f;
    string dir = AppDomain.CurrentDomain.BaseDirectory;

    // state
    PodState mine; int lastCase = -1;
    string eventMsg; DateTime eventUntil = DateTime.MinValue;
    readonly Dictionary<ulong, string> diagLast = new Dictionary<ulong, string>();
    string traySig; DateTime started = DateTime.MinValue;
    bool replay; System.Text.StringBuilder replayOut = new System.Text.StringBuilder();
    volatile uint devNode; string devName = "AirPods"; DateTime rebindChecked = DateTime.MinValue;
    bool wasConnected, yielded, pinned, unsolicited, busyAct; volatile bool holding;
    DateTime audioReadyAt = DateTime.MinValue;
    DateTime? soundSince; DateTime lastSound = DateTime.Now, lastAction = DateTime.MinValue, connectedAt = DateTime.MinValue, lastLidPopup = DateTime.MinValue;
    string lastActionKind = "";

    // sound routing / media
    Guid container; volatile string podsEp; volatile bool podsActive, pcAudible;
    List<string> connectMuted; int connectMuteGen; readonly object muteLock = new object();
    readonly object audioLock = new object();
    List<GSession> handoffPaused, resumeOnConnect, earPaused; DateTime handoffAt = DateTime.MinValue, earPausedAt, resumeSetAt; int earPausedCount;
    DispatcherTimer phaseTimer;

    // hands-free (AirPods mic): "auto" = only during calls, "on" = always, "off" = never
    string hfMode = "auto";
    volatile string micCallApp; volatile bool hfIsOn, hfKnown;
    DateTime? micSince; DateTime lastMicCall = DateTime.MinValue, hfActionAt = DateTime.MinValue;
    bool hfBusy, hfAutoOn, hfWorked = true; string hfApp;
    DateTime callSkipLogged = DateTime.MinValue;
    bool trayBattery;
    string earPauseMode = "one"; DateTime selfMediaUntil = DateTime.MinValue; DateTime hfPolled = DateTime.MinValue;

    // identity + per-bud state
    readonly PodState[] own = new PodState[2];          // latest advert sent by the left [0] / right [1] bud
    readonly Dictionary<ulong, DateTime> myAddrs = new Dictionary<ulong, DateTime>();
    byte[] fpIrk, fpEnc;
    int fpL = -1, fpR = -1, fpC = -1; DateTime fpCAt = DateTime.MinValue; DateTime fpAt = DateTime.MinValue;

    Popup popup; WF.NotifyIcon tray; global::Windows.Devices.Bluetooth.Advertisement.BluetoothLEAdvertisementWatcher watcher;
    Dispatcher ui;

    static readonly Dictionary<int, string> Models = new Dictionary<int, string> {
        {0x2027,"AirPods Pro 3"},{0x2030,"AirPods 5"},{0x2036,"AirPods 5"},{0x2024,"AirPods Pro 2"},{0x2014,"AirPods Pro 2"},{0x200E,"AirPods Pro"},
        {0x2019,"AirPods 4"},{0x201B,"AirPods 4"},{0x2013,"AirPods 3"},{0x200F,"AirPods 2"},{0x2002,"AirPods"},
        {0x200A,"AirPods Max"},{0x201F,"AirPods Max"},{0x202D,"AirPods Max 2"} };
    // Over-ear: one battery, "on head" instead of in ear, a Smart Case instead of a charging case.
    // 0x202D (AirPods Max 2) is from community lists, not yet seen on real hardware: the model is also
    // recognised by its name, by the model number the AirPods report (AAP), or with form=overear in settings.
    static readonly HashSet<int> OverEarModels = new HashSet<int> { 0x200A, 0x201F, 0x202D };
    static readonly HashSet<string> OverEarModelNumbers = new HashSet<string> { "A2096", "A3184", "A3454" };
    internal static bool OverEar;
    string colour = "", form = "";
    // learned from "Teach PodPC" (byte index : bit mask), e.g. "5:02"; empty = the usual AirPods bits
    string wornBit = "", smartCaseBit = "";

    [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);
    static void Cli(string verb)
    {
        AttachConsole(-1);
        var o = new System.IO.StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
        o.WriteLine();
        if (verb == "help" || verb == "?")
        {
            o.WriteLine("PodPC connect     bring the AirPods to this PC");
            o.WriteLine("PodPC disconnect  give them back");
            o.WriteLine("PodPC toggle      either, like the popup button");
            o.WriteLine("PodPC status      what they're doing now");
            o.WriteLine("PodPC anc | transparency | adaptive | off");
            o.WriteLine("                       noise control (needs the PodPC Bluetooth service)");
            return;
        }
        string dir = AppDomain.CurrentDomain.BaseDirectory;
        if (verb == "status")
        {
            string p = System.IO.Path.Combine(dir, "status.txt");
            o.Write(System.IO.File.Exists(p) ? System.IO.File.ReadAllText(p) : "PodPC isn't running\r\n");
            return;
        }
        System.Threading.EventWaitHandle ev;
        if (!System.Threading.EventWaitHandle.TryOpenExisting("Local\\PodPC." + verb, out ev))
        { o.WriteLine("PodPC isn't running"); Environment.ExitCode = 1; return; }
        ev.Set();
        o.WriteLine(verb == "disconnect" ? "Giving the AirPods back" : verb == "connect" ? "Bringing the AirPods to this PC" : verb == "toggle" ? "Switching" : "Noise control: " + verb);
    }

    [STAThread]
    static void Main(string[] args)
    {
        if (Array.IndexOf(args, "--bench") >= 0)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (int k = 0; k < 20; k++) AudioActivity.Playing(0.001f);
            double tA = sw.Elapsed.TotalMilliseconds / 20; sw.Restart();
            int bm; uint dn = Native.FindDevNode(Native.ResolveMac(args, AppDomain.CurrentDomain.BaseDirectory, out bm));
            for (int k = 0; k < 200; k++) Native.IsConnected(dn);
            double tC = sw.Elapsed.TotalMilliseconds / 200;
            System.IO.File.WriteAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "bench.txt"),
                "Playing(): " + tA.ToString("0.00") + " ms\r\nIsConnected(): " + tC.ToString("0.000") + " ms\r\n");
            return;
        }
        if (Array.IndexOf(args, "--audiotest") >= 0)
        {
            var sb = new System.Text.StringBuilder();
            int tm; string tmac = Native.ResolveMac(args, AppDomain.CurrentDomain.BaseDirectory, out tm);
            uint dn = Native.FindDevNode(tmac);
            var cid = Native.ContainerId(dn);
            sb.AppendLine("connected: " + Native.IsConnected(dn) + "  container: " + cid);
            foreach (var f in Native.FindBtFilters(tmac, cid)) sb.AppendLine("bluetooth audio filter: " + f);
            sb.AppendLine("AirPods stereo output (active): " + (AudioRouting.FindA2dp(cid) ?? "none"));
            sb.AppendLine("AirPods stereo output (any state): " + (AudioRouting.FindA2dp(cid, 0xF) ?? "none"));
            sb.AppendLine("default output: " + AudioRouting.DefaultRender());
            foreach (var id in AudioRouting.ActiveRender()) sb.AppendLine("active output: " + id + " muted=" + AudioRouting.IsMuted(id));
            sb.AppendLine("media playing: " + MediaCtl.AnythingPlaying() + " | " + MediaCtl.Describe());
            string anyMic; string callMic = MicUse.CallAppInUse(out anyMic);
            sb.AppendLine("mic in use by: " + (anyMic ?? "nothing") + "  | call app: " + (callMic ?? "none"));
            sb.AppendLine("hands-free: " + (HandsFree.IsOn(tmac) ? "on" : "off"));
            string hr, hc; AudioRouting.FindHandsFree(cid, out hr, out hc);
            sb.AppendLine("AirPods call output: " + (hr ?? "none") + "  mic: " + (hc ?? "none"));
            sb.AppendLine("default mic: " + AudioRouting.DefaultEndpoint(1, 1) + "  comms output: " + AudioRouting.DefaultEndpoint(0, 2));
            System.IO.File.WriteAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "audiotest.txt"), sb.ToString());
            return;
        }
        int pv = Array.IndexOf(args, "--preview-popup");   // debug: render the popup in sample states to PNGs
        if (pv >= 0) { Popup.Previews(args[pv + 1]); return; }
        int aw = Array.IndexOf(args, "--artwork");           // debug: a sheet with every drawing
        if (aw >= 0) { Popup.ArtworkSheet(args[aw + 1]); return; }
        int dp = Array.IndexOf(args, "--devices-preview");   // debug: this PC's Known devices page, from the settings in a folder, to a PNG
        if (dp >= 0) { DevicesPreview(args[dp + 1], args[dp + 2]); return; }
        int uc = Array.IndexOf(args, "--update-check");     // debug: one real check, what came back and how long it took
        if (uc >= 0)
        {
            long ms; string at; try { at = AskForLatest(out ms); } catch (Exception ex) { at = "failed: " + ex.Message; ms = -1; }
            System.IO.File.WriteAllText(args[uc + 1], "latest: " + at + "\r\ntook " + ms + " ms\r\nnewer than " + Mine + ": " + (NewerThan(at, Mine) ?? "no") + "\r\nnewer than 0.10: " + (NewerThan(at, new Version(0, 10)) ?? "no") + "\r\n");
            return;
        }
        int mt = Array.IndexOf(args, "--mic-test");         // debug: records 10 s of what the AirPods' microphone sends (see MicStream.cs)
        if (mt >= 0) { MicStream.Record(args[mt + 1], 10); return; }
        int my = Array.IndexOf(args, "--mic-cycle");         // debug: plugs the microphone in and out: <log> <times> <seconds between> [old]
        if (my >= 0)
        {
            string us = Usbip; int times = int.Parse(args[my + 2]); double pause = double.Parse(args[my + 3], System.Globalization.CultureInfo.InvariantCulture);
            for (int i = 0; i < times; i++)
            {
                var m = new UsbMicrophone(); var w = System.Diagnostics.Stopwatch.StartNew(); string no = m.PlugIn(us, MicPort, args.Length > my + 4); long plugged = w.ElapsedMilliseconds; string id = null;
                while (no == null && id == null && w.ElapsedMilliseconds < 8000) { id = AudioRouting.CaptureNamed("via PodPC"); if (id == null) System.Threading.Thread.Sleep(50); }
                System.IO.File.AppendAllText(args[my + 1], (i + 1) + ": " + (no ?? "in after " + plugged + " ms, usable after " + (id == null ? "never" : w.ElapsedMilliseconds + " ms")) + "\r\n");
                System.Threading.Thread.Sleep(1500); m.Stop(); if (args.Length <= my + 4) UsbMicrophone.Forget(us, MicPort); System.Threading.Thread.Sleep((int)(pause * 1000));
            }
            return;
        }
        int dc = Array.IndexOf(args, "--decoder-check");     // debug: which FFmpeg would be used, and whether it can decode the AirPods' voice
        if (dc >= 0) { var d0 = new App().Decoder; System.IO.File.WriteAllText(args[dc + 1], d0 == null ? "none" : (MicCodec.Check(d0) ?? "works") + "\r\n" + System.IO.Path.GetFileName(d0)); return; }
        int fu = Array.IndexOf(args, "--find-unpaired");     // debug: 12 s of looking for devices that can be paired, nothing is paired
        if (fu >= 0)
        {
            var got = FindUnpaired(12, null); var known = FindUnpaired(3, null, true);
            System.IO.File.WriteAllLines(args[fu + 1], new[] { got.Count + " found" }.Concat(got.Select(u => "name " + (u.Name == "" ? "none" : "yes") + ", address " + (u.Mac == "" ? "none" : "yes") + ", major class " + u.Major)).Concat(new[] { "already paired: " + known.Count + ", with a name " + known.Count(u => u.Name != "") + ", AirPods by name " + known.Count(u => u.Name.IndexOf("AirPods", StringComparison.OrdinalIgnoreCase) >= 0) + ", audio " + known.Count(u => u.Major == 4) + ", address " + known.Count(u => u.Mac.Length == 12) }));
            return;
        }
        int se = Array.IndexOf(args, "--selftest");
        if (se >= 0) { Environment.ExitCode = RunSelfTest(args[se + 1]); return; }
        if (Array.IndexOf(args, "--teach-test") >= 0)   // debug: Teach PodPC's analysis on made-up adverts
        {
            var t = new TeachSession(); var rnd = new Random(1);
            Func<byte, byte, byte[]> adv = (st, lid) => { var d = new byte[27]; d[0] = 7; d[1] = 0x19; d[3] = 0x2D; d[4] = 0x20; d[5] = st; d[6] = 0xF8; d[8] = (byte)(lid | rnd.Next(8)); for (int k = 11; k < 27; k++) d[k] = (byte)rnd.Next(256); return d; };
            // worn = byte 5 bit 0x02; Smart Case = byte 8 bit 0x10; noise in the lid counter and the encrypted tail
            t.Step = 0; for (int i = 0; i < 6; i++) t.Add(new PodState { Bytes = adv(0x22, 0x00) });
            t.Step = 1; for (int i = 0; i < 6; i++) t.Add(new PodState { Bytes = adv(0x20, 0x00) });
            t.Step = 2; for (int i = 0; i < 4; i++) t.Add(new PodState { Bytes = adv(0x20, 0x10) });
            System.IO.File.WriteAllText(args[Array.IndexOf(args, "--teach-test") + 1], t.Analyse(true) + "\r\nworn=" + t.Worn + " case=" + t.SmartCase + "\r\n");
            return;
        }
        int rt = Array.IndexOf(args, "--report-test");  // debug: build a report from this folder's logs into the given folder
        if (rt >= 0)
        {
            var a1 = new App(); a1.LoadSettings();
            System.IO.File.WriteAllText(args[rt + 2], a1.CreateReport("test report", args[rt + 1]));
            return;
        }
        int ri = Array.IndexOf(args, "--replay");      // debug: run recorded adverts through the event logic
        if (ri >= 0)
        {
            var a0 = new App { replay = true };
            int fi = Array.IndexOf(args, "--fp");
            if (fi >= 0)
            {
                var fp = args[fi + 1].Split(','); a0.fpL = int.Parse(fp[0]); a0.fpR = int.Parse(fp[1]); a0.fpAt = DateTime.Today;
                if (fp.Length > 2) { a0.fpC = int.Parse(fp[2]); a0.fpCAt = DateTime.Today; }
            }
            int rm = Array.IndexOf(args, "--model");          // e.g. --model 202D replays as AirPods Max 2
            a0.model = rm >= 0 ? Convert.ToInt32(args[rm + 1], 16) : 0x2027;
            OverEar = OverEarModels.Contains(a0.model);
            foreach (var line in System.IO.File.ReadAllLines(args[ri + 1]))
            {
                var p = line.Split(' ');
                if (p.Length < 6 || p[2] != "rssi" || p[4] != "raw") continue;
                var raw = p[5].Split('-');
                var d = new byte[27]; d[0] = 0x07; d[1] = 0x19; d[3] = (byte)(a0.model & 0xFF); d[4] = (byte)(a0.model >> 8);
                for (int k = 0; k < Math.Min(6, raw.Length); k++) d[5 + k] = Convert.ToByte(raw[k], 16);
                var st = PodState.Parse(d, a0.model, int.Parse(p[3]), Convert.ToUInt64(p[1], 16));
                st.At = DateTime.Today + TimeSpan.Parse(p[0]);
                a0.OnAdvert(st);
            }
            System.IO.File.WriteAllText(args[ri + 2], a0.replayOut.ToString());
            return;
        }
        string verb = args.Length > 0 ? args[0].TrimStart('-', '/').ToLowerInvariant() : "";
        if (verb == "connect" || verb == "disconnect" || verb == "toggle" || verb == "status" || verb == "help" || verb == "?" || ModeVerbs.ContainsKey(verb))
        { Cli(verb); return; }
        bool created; var mutex = new System.Threading.Mutex(true, "Local\\PodPC", out created);
        if (!created)
        {
            // already running: show its card, or clicking PodPC in the Start menu would seem to do nothing
            System.Threading.EventWaitHandle ev; if (System.Threading.EventWaitHandle.TryOpenExisting("Local\\PodPC.show", out ev)) ev.Set();
            return;
        }
        var a = new App();
        for (int i = 0; i + 1 < args.Length; i++)
        {
            if (args[i] == "--mac") a.mac = args[i + 1].Replace(":", "").ToUpperInvariant();
            if (args[i] == "--model") a.model = Convert.ToInt32(args[i + 1], 16);
        }
        var wpf = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        wpf.DispatcherUnhandledException += (s, e) => { a.Log("ui error: " + e.Exception.Message); e.Handled = true; };
        a.Start();
        if (Array.IndexOf(args, "--show") >= 0)
        {
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
            t.Tick += delegate { t.Stop(); a.RenderPopup(); a.popup.ShowNear(false, 30); };
            t.Start();
        }
        int si = Array.IndexOf(args, "--snapshot");   // debug: save a picture of the popup
        if (si >= 0 && si + 1 < args.Length)
        {
            string file = args[si + 1];
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4.5) };
            int ph = Array.IndexOf(args, "--phase");
            if (ph >= 0)
            {
                var t2 = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.3) };
                t2.Tick += delegate { t2.Stop(); a.popup.SetPhase(1); if (args[ph + 1] == "2") a.popup.SetPhase(2); };
                t2.Start();
            }
            t.Tick += delegate { t.Stop(); try { a.popup.SaveSnapshot(file); a.Log("snapshot " + file); } catch (Exception ex) { a.Log("snapshot failed: " + ex); } };
            t.Start();
        }
        wpf.Run();
        GC.KeepAlive(mutex);
    }

    static readonly object logLock = new object();
    void Log(string m)
    {
        if (testing) return;
        lock (logLock) try
        {
            string p = System.IO.Path.Combine(dir, "podpc.log");
            if (System.IO.File.Exists(p) && new System.IO.FileInfo(p).Length > 1000000) System.IO.File.Delete(p);
            System.IO.File.AppendAllText(p, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + m + Environment.NewLine);
        }
        catch { }
    }

    // user-added apps in ignore=, kept when the file is rewritten
    readonly List<string> ignored = new List<string>(); string keysFor = "";
    void LoadSettings()
    {
        string[] lines;
        try { lines = System.IO.File.ReadAllLines(System.IO.Path.Combine(dir, "settings.txt")); } catch { return; }
        // One bad line must not cost the others.
        foreach (var line in lines) try { LoadSetting(line); } catch { Log("settings: couldn't read \"" + line.Split('=')[0] + "\""); }
        if (keysFor != "" && keysFor != (pairOwner != "" ? pairOwner : keysFor)) fpIrk = fpEnc = null;     // the saved keys belong to another pair
        SortOutPairs();
    }
    void LoadSetting(string line)
    {
                var kv = line.Split(new[] { '=' }, 2); if (kv.Length < 2 || line.StartsWith("#")) return;
                string k = kv[0].Trim(), v = kv[1].Trim();
                if (k == "auto") auto = v == "1";
                else if (k == "mac" && mac == "") mac = v.Replace(":", "").ToUpperInvariant();
                else if (k == "model" && model == 0 && v != "") model = Convert.ToInt32(v, 16);
                else if (k == "release_after") releaseAfter = double.Parse(v, System.Globalization.CultureInfo.InvariantCulture);
                else if (k == "ignore") { foreach (var x in v.Split(',')) if (x.Trim() != "") { AudioActivity.Ignore.Add(x.Trim()); ignored.Add(x.Trim()); } }
                else if (k == "min_rssi") minRssi = int.Parse(v, System.Globalization.CultureInfo.InvariantCulture);
                else if (k == "keys_for") keysFor = v;
                else if (k == "pair") pairOwner = v;
                else if (k == "squeeze_mute") squeezeMute = v == "1";
                else if (k == "pop_ups") popUps = v == "1";
                else if (k == "updates" && v != "") updates = v == "1" ? 1 : 0;
                else if (k == "updates_asked") updatesAsked = int.Parse(v);
                else if (k == "updates_told") updateTold = v;
                else if (k == "updates_checked" && v != "") updateCheckedAt = DateTime.ParseExact(v, "yyyyMMddHHmm", System.Globalization.CultureInfo.InvariantCulture);
                else if (k == "not_new") foreach (var x in v.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)) newSilenced.Add(Convert.ToInt32(x, 16));
                else if (k == "colour_for") colourFor = v;
                else if (k == "ear_pause") earPause = v == "1";
                else if (k == "ear_pause_mode" && (v == "one" || v == "both")) earPauseMode = v;
                else if (k == "tray_battery") trayBattery = v == "1";
                else if (k == "smart") smartSaved = v == "1";
                else if (k == "smart_next" && v != "") smartPending = v == "1";
                else if (k == "smart_was") { var sw = v.Split(','); smartWasMode = int.Parse(sw[0]); smartWasVolume = int.Parse(sw[1]); }
                else if (k == "handoff_name" && v.Length > 0) handoffName = v;
                else if (k == "colour" || k == "color") colour = v;
                else if (k == "form") form = v.ToLowerInvariant();
                else if (k == "worn_bit") wornBit = v;
                else if (k == "smart_case_bit") smartCaseBit = v;
                else if (k == "report_dir") reportDir = v;
                else if (k == "keys")
                    UnprotectKeys(v, out fpIrk, out fpEnc);
                else if (k == "quiet_speakers") quietSpeakers = v != "0";
                else if (k == "clear_mic") clearMic = v != "0";
                else if (k == "airpods_mic") micChosen = v == "1";
                else if (k == "hands_free" && (v == "auto" || v == "on" || v == "off")) hfMode = v;
                else if (k == "call_apps") MicUse.CallApps = v.ToLowerInvariant().Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                else if (k == "fingerprint")
                {
                    var p = v.Split(',');
                    fpL = int.Parse(p[0]); fpR = int.Parse(p[1]);
                    if (p.Length > 3) { fpC = int.Parse(p[3]); fpCAt = DateTime.Now; }
                    fpAt = DateTime.ParseExact(p[2], "yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture);
                }
    }
    void SaveSettings()
    {
        if (testing) return;
        try
        {
            System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "settings.txt"),
                "mac=" + mac + "\r\npair=" + mac + "\r\nmodel=" + model.ToString("X4") + "\r\nauto=" + (auto ? "1" : "0") + "\r\nrelease_after=" + releaseAfter.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                (ignored.Count > 0 ? "\r\nignore=" + string.Join(",", ignored) : "") +
                "\r\nmin_rssi=" + minRssi.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\r\near_pause=" + (earPause ? "1" : "0") + "\r\near_pause_mode=" + earPauseMode + "\r\ntray_battery=" + (trayBattery ? "1" : "0") + "\r\nhands_free=" + hfMode + "\r\nquiet_speakers=" + (quietSpeakers ? "1" : "0") + "\r\nclear_mic=" + (clearMic ? "1" : "0") + "\r\nairpods_mic=" + (micChosen ? "1" : "0") +
                "\r\nsmart=" + (smartSaved ? "1" : "0") + "\r\nsmart_next=" + (smartPending == null ? "" : smartPending.Value ? "1" : "0") + "\r\nsmart_was=" + smartWasMode + "," + smartWasVolume +
                "\r\ncall_apps=" + string.Join(",", MicUse.CallApps) +
                "\r\nfingerprint=" + fpL + "," + fpR + "," + fpAt.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture) + "," + fpC + "\r\nhandoff_name=" + handoffName + KeysLine() +
                "\r\ncolour=" + colour + "\r\nform=" + form + "\r\nworn_bit=" + wornBit + "\r\nsmart_case_bit=" + smartCaseBit + "\r\nreport_dir=" + reportDir + "\r\nsqueeze_mute=" + (squeezeMute ? "1" : "0") + "\r\npop_ups=" + (popUps ? "1" : "0") + "\r\nupdates=" + (updates < 0 ? "" : updates.ToString()) + "\r\nupdates_asked=" + updatesAsked + "\r\nupdates_told=" + updateTold +
                "\r\nupdates_checked=" + (updateCheckedAt == DateTime.MinValue ? "" : updateCheckedAt.ToString("yyyyMMddHHmm", System.Globalization.CultureInfo.InvariantCulture)) + "\r\nnot_new=" + string.Join(",", newSilenced.Select(x => x.ToString("X4"))) +
                "\r\n# colour: red (PRODUCT RED), midnight, starlight, blue, purple, orange, silver, spacegray, skyblue, green, pink. form=overear for headphones" +
                "\r\n# ignore=Spotify,chrome\r\n");
        }
        catch { }
        SaveDevices();
    }

    void Start()
    {
        ui = Dispatcher.CurrentDispatcher; started = DateTime.Now;
        LoadSettings();
        if (mac == "")
        {
            int dm; mac = Native.ResolveMac(new string[0], dir, out dm);
            if (model == 0) model = dm;
            Log(mac == "" ? "no paired AirPods found" : "using paired AirPods " + mac);
            if (mac != "") SaveSettings();
        }
        if (model == 0) model = 0x2027;
        if (mac != "") BindPair();
        if (mac != "" && !Models.ContainsKey(model))
            Log("UNKNOWN MODEL " + model.ToString("X4") + " (\"" + Current.WinName + "\"): please send a diagnostics report so it can be added");
        wasConnected = devNode != 0 && Native.IsConnected(devNode);
        Log("start " + (mac == "" ? "without AirPods" : ModelName(Current)) + " " + mac + " devnode=" + devNode + " connected=" + wasConnected + (pairs.Count > 1 ? ", " + pairs.Count + " pairs known" : ""));
        Task.Run(() => { var f = Native.FindBtFilters(mac, container); Log("audio filters: " + (f.Count == 0 ? "NOT FOUND" : string.Join(" | ", f))); });
        RestoreMutes(); RestoreMic(); Task.Run(() => AudioActivity.RestoreDucked(DuckPath));
        AudioRouting.StateChanged += (id, st) => System.Threading.ThreadPool.QueueUserWorkItem(_ => OnEndpoint(id, st));
        try { AudioRouting.Listen(); } catch (Exception ex) { Log("audio notifications: " + ex.Message); }
        System.Threading.ThreadPool.QueueUserWorkItem(_ => { MediaCtl.AnythingPlaying(); OnEndpoint(null, 1); });

        popup = new Popup(); popup.SetModel(model);
        if (OverEar) popup.SetOverEar(true, Current != null ? ColourOf(Current) : colour);
        popup.ModeClicked += md => SetListeningMode(md);
        popup.PrimaryClicked += () => Toggle(true); popup.LinkClicked += pc => PickLink(pc);
        popup.AutoSwitched += on => { auto = on; autoUnset = false; SaveSettings(); Log("auto-switch " + (auto ? "on" : "off")); RenderPopup(); RefreshTray(); };
        popup.SmartSwitched += on => SetSmart(on);
        popup.ReportClicked += () => { popup.FadeOut(); ShowReport(); };
        popup.TeachClicked += () => { popup.FadeOut(); ShowTeach(); };
        popup.CanTeach = OverEar || !Models.ContainsKey(model);
        popup.DevicesOpened += ShowDevices; popup.DeviceUsed += UseDevice; popup.DeviceRenamed += RenameDevice;
        popup.DeviceRecoloured += RecolourDevice; popup.DeviceRemoved += RemoveDevice; popup.AllowClicked += AllowController;
        popup.PopUps = popUps; popup.OptionSwitched += SetOption;
        popup.NewAccepted += SetUpNew; popup.NewWanted += SetUpByHand; popup.NewRefused += DismissNew;
        popup.Dismissed += () => { if (newFlashing && popup.OfferingNew) newQuietUntil = DateTime.Now.AddMinutes(3); lidHold = false; eventUntil = DateTime.MinValue; };
        var h = new WindowInteropHelper(popup).EnsureHandle();
        try { StartAap(); } catch (Exception ex) { Log("AAP start: " + ex.Message); }
        try { InitDiagnostics(); } catch (Exception ex) { Log("diagnostics start: " + ex.Message); }
        // Ctrl+Alt+A : take / give back
        if (Native.RegisterHotKey(h, 1, 0x0002 | 0x0001 | 0x4000, 0x41))
            HwndSource.FromHwnd(h).AddHook((IntPtr hw, int msg, IntPtr wp, IntPtr lp, ref bool handled) =>
            { if (msg == 0x0312 && wp.ToInt32() == 1) { Toggle(true); handled = true; } return IntPtr.Zero; });
        else Log("hotkey Ctrl+Alt+A unavailable");
        // Ctrl+Alt+N : next noise control mode
        if (Native.RegisterHotKey(h, 2, 0x0002 | 0x0001 | 0x4000, 0x4E))
            HwndSource.FromHwnd(h).AddHook((IntPtr hw, int msg, IntPtr wp, IntPtr lp, ref bool handled) =>
            { if (msg == 0x0312 && wp.ToInt32() == 2) { NextMode(); handled = true; } return IntPtr.Zero; });
        else Log("hotkey Ctrl+Alt+N unavailable");

        BuildTray();

        StartWatcher(); StartUpdates(); StartHush();
        foreach (var verb in new[] { "connect", "disconnect", "toggle", "anc", "transparency", "adaptive", "off", "reload-name", "show" })
        {
            string v = verb;
            var ev = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.AutoReset, "Local\\PodPC." + v);
            System.Threading.ThreadPool.RegisterWaitForSingleObject(ev, (st, to) => ui.BeginInvoke(new Action(() =>
            {
                if (v == "show") { RenderPopup(); popup.ShowNear(true, 10); return; }        // PodPC opened again from the Start menu
                Log("command line: " + v);
                if (v == "reload-name")
                {
                    try
                    {
                        foreach (var line in System.IO.File.ReadAllLines(System.IO.Path.Combine(dir, "settings.txt")))
                            if (line.StartsWith("handoff_name=") && line.Length > 13) handoffName = line.Substring(13).Trim();
                    }
                    catch { }
                    Log("hand-over name is now \"" + handoffName + "\"");
                    return;
                }
                if (ModeVerbs.ContainsKey(v)) { if (!AapFresh) Log("noise control needs the PodPC Bluetooth service"); else SetListeningMode(ModeVerbs[v]); return; }
                bool c = Connected;
                if (v == "toggle" || (v == "connect" && !c) || (v == "disconnect" && c)) Toggle(true);
            })), null, -1, false);
        }

        // Connection state + "is the PC playing?" are polled on a worker thread so the UI thread
        // (and the popup's animations) never wait on Core Audio or the device manager.
        var sense = new System.Threading.Thread(() =>
        {
            while (true)
            {
                bool c = false; string p = null; int gen = pairGen;
                try { c = devNode != 0 && Native.IsConnected(devNode); p = AudioActivity.Playing(threshold); pcAudible = p != null; }
                catch (Exception ex) { Log("sense: " + ex.Message); }
                try { string any; micCallApp = MicUse.CallAppInUse(out any); micAnyApp = any; } catch { }
                try { AimSense(); } catch (Exception ex) { Log("aim: " + ex.Message); }
                try { CallSense(); } catch (Exception ex) { Log("calls: " + ex.Message); }
                try { if (gen == pairGen) VolumeTick(); } catch (Exception ex) { Log("volume: " + ex.Message); }
                try { KeepAwake(); } catch (Exception ex) { Log("keep awake: " + ex.Message); }
                try { var ep0 = earPaused; if (ep0 != null) MediaCtl.DropUserChanged(ep0); var hp0 = handoffPaused; if (hp0 != null) MediaCtl.DropUserChanged(hp0); } catch { }
                if ((DateTime.Now - rebindChecked).TotalSeconds > 4)
                {
                    rebindChecked = DateTime.Now;
                    try { CheckRebind(); } catch (Exception ex) { Log("rebind: " + ex.Message); }
                    try { LookForPairs(); } catch (Exception ex) { Log("pairs: " + ex.Message); }
                }
                if ((DateTime.Now - hfPolled).TotalSeconds > 2)
                {
                    hfPolled = DateTime.Now;
                    try { if (mac != "") { hfIsOn = HandsFree.IsOn(mac); hfKnown = gen == pairGen; } } catch { }
                }
                bool cc = c; string pp = p;
                ui.BeginInvoke(new Action(() => { try { if (gen == pairGen) Tick(cc, pp); } catch (Exception ex) { Log("tick: " + ex.Message); } }));
                System.Threading.Thread.Sleep(300);
            }
        }) { IsBackground = true, Name = "sense" };
        sense.SetApartmentState(System.Threading.ApartmentState.MTA);
        sense.Start();
        RefreshTray();
    }

    // ---- the Bluetooth adapter can change under us (the PodPCProxy proxy swaps the physical adapter for a
    // virtual one and back; a dock or dongle can do the same). Each adapter gives the AirPods their own device
    // entries, so the device node, its container and this PC's address are looked up again whenever the
    // AirPods' present device entry or the radio's address changes. Runs on the sense thread.
    string radioSeen;
    void CheckRebind()
    {
        if (mac == "") return;
        int gen = pairGen; string m = mac;
        uint now = Native.FindDevNode(m);
        string n; string addr = Radio.Address(out n);
        NoteRadio(addr != null);
        bool devChanged = now != 0 && now != devNode;
        bool radioChanged = addr != null && addr != radioSeen && radioSeen != null;
        if (addr != null) radioSeen = addr;
        if (!devChanged && !radioChanged && !(addr != null && selfMac == null)) return;
        Guid c = now != 0 ? Native.ContainerId(now) : container;
        var f = Native.FindBtFilters(m, c);
        ui.BeginInvoke(new Action(() =>
        {
            if (gen != pairGen) return;          // about the pair before
            devNode = now != 0 ? now : devNode; container = c;
            if (addr != null) selfMac = addr;
            Log("Bluetooth adapter changed: AirPods re-found (devnode=" + devNode + ", audio filters " + (f.Count == 0 ? "NOT FOUND" : "found") +
                ", this PC's address " + (selfMac == null ? "unknown" : "known") + ")");
            RestartWatcher();
            RefreshTray(); if (popup.IsVisible) RenderPopup();
        }));
    }

    // ---- adverts: follow *your* AirPods and turn changes into events
    // They broadcast only about once a second, so every advert counts: events fire on the first one.
    // Other people's AirPods are kept out by identity: same random address, or (after Apple's
    // periodic address change) the same battery levels at a similar signal strength.
    static bool Near(int a, int b) { return a < 0 || b < 0 || Math.Abs(a - b) <= 10; }

    // where a bud is: 0 = out, 1 = in ear, 2 = in case
    internal static int Loc(PodState s, bool left)
    {
        bool ear = left ? s.LEar : s.REar, chg = left ? s.LChg : s.RChg;
        int batt = left ? s.L : s.R, other = left ? s.R : s.L;
        if (OverEar) return ear ? 1 : s.BothInCase ? 2 : 0;     // charging doesn't put headphones anywhere
        if (ear) return 1;
        if (s.BothInCase || chg || (batt < 0 && other >= 0)) return 2;
        return 0;
    }

    static string Change(string side, int from, int to)
    {
        if (OverEar)
        {
            if (to == 1) return "On your head";
            if (to == 2) return "In Smart Case";
            return from == 2 ? "Out of Smart Case" : "Off your head";
        }
        bool both = side == "Both";
        if (to == 1) return both ? "Both in ear" : side + " in ear";
        string who = both ? "Both" : side;
        if (to == 2) return who + " in case";
        return from == 2 ? who + " out of case" : who + " out of ear";
    }

    // Is this advert from *your* AirPods? Apple changes the address every ~15 minutes and each bud
    // has its own, so they're recognised by battery levels, which change slowly.
    bool IsMine(PodState s, DateTime now)
    {
        DateTime seen;
        if (myAddrs.TryGetValue(s.Addr, out seen) && (now - seen).TotalMinutes < 20) return true;
        double age = (now - fpAt).TotalMinutes;
        if ((fpL >= 0 || fpR >= 0) && age < 240)
        {
            int tol = age < 45 ? 10 : 20, matched = 0;
            if (s.L >= 0 && fpL >= 0) { if (Math.Abs(s.L - fpL) > tol) return false; matched++; }
            if (s.R >= 0 && fpR >= 0) { if (Math.Abs(s.R - fpR) > tol) return false; matched++; }
            // the case too (your second pair can have the same bud levels but a different case)
            if (s.Case >= 0 && fpC >= 0 && (now - fpCAt).TotalMinutes < 45 && !s.CaseChg && Math.Abs(s.Case - fpC) > 10) return false;
            return matched > 0 && s.Rssi >= (age < 45 ? -72 : -62);
        }
        // nothing learned yet: learn from a case opened right next to the PC. AirPods Max have no case:
        // learn from headphones that are awake and right next to the PC instead.
        if (OverEar) return Math.Max(s.L, s.R) >= 0 && s.Rssi >= -58;
        return s.Case >= 0 && s.Rssi >= -58;
    }

    void Learn(PodState s, DateTime now)
    {
        myAddrs[s.Addr] = now;
        bool changed = (s.L >= 0 && s.L != fpL) || (s.R >= 0 && s.R != fpR) || (now - fpAt).TotalMinutes > 10;
        if (s.Case >= 0) { if (s.Case != fpC) changed = true; fpC = s.Case; fpCAt = now; }
        if (s.L >= 0) fpL = s.L;
        if (s.R >= 0) fpR = s.R;
        fpAt = now;
        if (changed && !replay) SaveSettings();
    }

    // Recover from a wrong or outdated fingerprint (batteries changed while out of sight, or the
    // first pick was someone else's AirPods):
    //  - for 10 s after your AirPods connect to this PC, the strongest nearby pair is taken as yours
    //    (they're in your ears; same idea as MagicPods' 10-second check)
    //  - when yours haven't been heard for 20 s, a case opened right next to the PC is taken as yours
    //  - a complete report 10 dB stronger than the pair we're following replaces it (AirPodsDesktop)
    DateTime anchorUntil = DateTime.MinValue;
    bool Reanchor(PodState s, DateTime now)
    {
        if (s.L < 0 && s.R < 0) return false;
        bool stale = mine == null || (now - mine.At).TotalSeconds > 20;
        string why = null;
        if (now < anchorUntil && s.Rssi >= -62 && (stale || s.Rssi >= mine.Rssi + 6)) why = "strongest pair after connecting";
        else if (stale && (OverEar ? s.L >= 0 : s.Case >= 0) && s.Rssi >= -55) why = OverEar ? "headphones right next to the PC" : "case opened next to the PC";
        else if (!stale && s.L >= 0 && s.R >= 0 && s.Rssi >= mine.Rssi + 10 && s.Rssi >= -50) why = "much closer complete report";
        if (why == null) return false;
        Log("re-learned your AirPods: " + why + " (L" + s.L + " R" + s.R + ", rssi " + s.Rssi + ")");
        myAddrs.Clear();
        return true;
    }

    // Two pairs with the same battery levels nearby (e.g. your second set in its case) both pass the
    // fingerprint. Physical consistency tells them apart: while the bud we're following keeps
    // broadcasting, another device can't claim that bud is somewhere else, and a "both in case"
    // report can't be right while the other bud we're following says it's in your ear.
    string KeysLine() { string k = ProtectKeys(fpIrk, fpEnc); return k == null ? "" : "\r\nkeys_for=" + mac + "\r\nkeys=" + k; }

    // Once the AirPods have given us their identity key (over the hand-over service) there's nothing to guess:
    // the changing address they broadcast can be checked against it. 1 = yours, 0 = someone else's, -1 = no key.
    // The low half of the address is a hash of the high half under the key (Bluetooth's "ah" function).
    readonly Dictionary<ulong, int> keyChecked = new Dictionary<ulong, int>(); byte[] keyCheckedWith; bool keyHit;
    int KeyCheck(ulong addr)
    {
        if (fpIrk == null || fpIrk.Length != 16) return -1;
        if (keyCheckedWith != fpIrk || keyChecked.Count > 2000) { keyChecked.Clear(); keyCheckedWith = fpIrk; }
        int r; if (keyChecked.TryGetValue(addr, out r)) return r;
        return keyChecked[addr] = ResolvesTo(fpIrk, addr) ? 1 : 0;
    }
    // key as the AirPods send it (least significant byte first)
    static bool ResolvesTo(byte[] key, ulong addr)
    {
        var k = (byte[])key.Clone(); Array.Reverse(k);
        var b = new byte[16]; b[13] = (byte)(addr >> 40); b[14] = (byte)(addr >> 32); b[15] = (byte)(addr >> 24);
        using (var aes = System.Security.Cryptography.Aes.Create())
        {
            aes.Mode = System.Security.Cryptography.CipherMode.ECB; aes.Padding = System.Security.Cryptography.PaddingMode.None; aes.Key = k;
            using (var e = aes.CreateEncryptor())
            {
                var o = e.TransformFinalBlock(b, 0, 16);
                return (ulong)(o[13] << 16 | o[14] << 8 | o[15]) == (addr & 0xFFFFFF);
            }
        }
    }

    bool Conflicts(PodState s, DateTime now)
    {
        int side = s.LeftSrc ? 0 : 1;
        var inc = own[side];
        if (inc != null && inc.Addr != s.Addr && (now - inc.At).TotalSeconds < 4
            && Loc(inc, side == 0) != Loc(s, side == 0) && s.Rssi < inc.Rssi + 10) return Reject(s, now, "disagrees with the bud we're following");
        var o = own[1 - side];
        if (o != null && o.Addr != s.Addr && (now - o.At).TotalSeconds < 4 && s.BothInCase && Loc(o, side == 1) == 1
            && s.Rssi < o.Rssi + 10) return Reject(s, now, "says the in-ear bud is in its case");
        return false;
    }
    Dictionary<ulong, DateTime> rejectLogged = new Dictionary<ulong, DateTime>();
    bool Reject(PodState s, DateTime now, string why)
    {
        myAddrs.Remove(s.Addr);
        DateTime t;
        if (!rejectLogged.TryGetValue(s.Addr, out t) || (now - t).TotalMinutes > 5)
        {
            rejectLogged[s.Addr] = now;
            Log("ignoring other AirPods " + s.Addr.ToString("X12") + " (rssi " + s.Rssi + "): " + why);
            if (replay) replayOut.AppendLine(now.ToString("HH:mm:ss.fff") + "  (ignored " + s.Addr.ToString("X12") + ": " + why + ")");
        }
        return true;
    }

    DateTime phaseSince = DateTime.MinValue;
    bool lidHold; DateTime lidHoldSince = DateTime.MinValue;
    int[] lowWarned = { 101, 101 };
    string LowBattery(PodState m)
    {
        string res = null;
        for (int side = 0; side < (OverEar ? 1 : 2); side++)
        {
            int pct = side == 0 ? m.L : m.R; bool chg = side == 0 ? m.LChg : m.RChg, ear = side == 0 ? m.LEar : m.REar;
            if (pct < 0) continue;
            if (chg || pct > 25) { lowWarned[side] = 101; continue; }
            int level = pct <= 10 ? 10 : pct <= 20 ? 20 : 101;
            if (ear && level < lowWarned[side])
            {
                lowWarned[side] = level;
                if (res == null) res = OverEar ? devName + " battery low · " + pct + "%" : (side == 0 ? "Left" : "Right") + " AirPod battery low · " + pct + "%";
                else res = "AirPods battery low · L " + m.L + "% R " + m.R + "%";
            }
        }
        return res;
    }

    static int InEar(PodState s) { return (Loc(s, true) == 1 ? 1 : 0) + (Loc(s, false) == 1 ? 1 : 0); }

    void OnAdvert(PodState s)
    {
        if (!replay) Diag(s);
        if (OverEar) NormaliseOverEar(s);
        var now = s.At;
        DateTime seenAt;
        bool tracked = myAddrs.TryGetValue(s.Addr, out seenAt) && (now - seenAt).TotalMinutes < 20;
        // signal floor, except for buds we're already following (a weak packet from them still counts)
        if (s.Rssi < minRssi && !tracked) return;
        int id = KeyCheck(s.Addr);
        if (id == 1 && !keyHit)
        {
            keyHit = true;                       // the key works: from now on nothing else is followed
            Log("recognised your AirPods by their own key");
            myAddrs.Clear(); own[0] = own[1] = null;
            if (mine != null && KeyCheck(mine.Addr) != 1) mine = null;
        }
        if (id == 0 && keyHit) return;
        // no key yet, or an old one (the AirPods were reset): battery levels and distance, as before
        if (id != 1 && !IsMine(s, now) && !Reanchor(s, now)) return;
        if (id != 1 && Conflicts(s, now)) return;
        Learn(s, now);
        if (teach != null) teach.Add(s);

        // When the buds are apart (one in the case, one out) each broadcasts, and each one's view of
        // the *other* bud is stale. Trust every bud about itself.
        int side = s.LeftSrc ? 0 : 1;
        own[side] = s;
        var m = s.Clone();
        var o = own[1 - side];
        if (o != null && o.Addr != s.Addr && (now - o.At).TotalSeconds < 3.5)
        {
            if (side == 0) { m.R = o.R; m.RChg = o.RChg; m.REar = o.REar; }
            else { m.L = o.L; m.LChg = o.LChg; m.LEar = o.LEar; }
            if (Loc(o, side == 1) != 2) m.BothInCase = false;
        }

        if (AapFresh && aap.Primary >= 0 && (now - aap.EarAt).TotalMinutes < 30)
        {
            // Map AAP's primary/secondary by the primary bud, not by whichever bud's advert arrived last: with one
            // bud in the case both broadcast, and following the broadcaster swapped left and right every advert.
            bool pl = s.PrimaryLeft;
            int al = pl ? aap.Primary : aap.Secondary, ar = pl ? aap.Secondary : aap.Primary;
            if (OverEar) { m.LEar = m.REar = aap.Primary == 0 || aap.Secondary == 0; m.BothInCase = aap.Primary == 2; }
            else { m.LEar = al == 0; m.REar = ar == 0; m.BothInCase = al == 2 && ar == 2; }
        }
        var prev = mine;
        bool fresh = prev != null && (now - prev.At).TotalSeconds < 8;
        mine = m;
        if (m.Case >= 0) lastCase = m.Case;

        string msg = null;
        int l = Loc(m, true), r = Loc(m, false);
        bool caseOpenNow = l == 2 && r == 2 && m.LidOpen && m.Rssi >= -66 && (now - started).TotalSeconds > 5;
        if (!fresh)
        {
            // adverts (re)start when the case opens; AirPods Max start when they leave the Smart Case or wake up
            if (caseOpenNow) msg = "Case open";
            else if (OverEar && (now - started).TotalSeconds > 5 && m.Rssi >= -66 && l != 2) msg = l == 1 ? "On your head" : "Ready";
        }
        else if (caseOpenNow && !prev.LidOpen && Loc(prev, true) == 2 && Loc(prev, false) == 2
                 && (now - lidHoldSince).TotalSeconds > 10) msg = "Case open";
        else
        {
            int pl = Loc(prev, true), pr = Loc(prev, false);
            string ml = l != pl ? Change("Left", pl, l) : null, mr = r != pr ? Change("Right", pr, r) : null;
            if (ml != null && mr != null) msg = (l == r && pl == pr) ? Change("Both", pl, l) : ml + " \u00B7 " + mr;
            else msg = ml ?? mr;
            if (msg != null) EarPause(InEar(prev), InEar(m), now);
        }
        // Like an iPhone: the card stays up while the case is open (up to 90 s) and goes when it closes
        // or a bud comes out.
        bool wasHeld = lidHold;
        lidHold = (msg == "Case open" || lidHold) && l == 2 && r == 2 && m.LidOpen && (now - lidHoldSince).TotalSeconds < 90;
        if (msg == "Case open") lidHoldSince = now;
        if (lidHold) eventUntil = now.AddSeconds(2);
        if (wasHeld && !lidHold && msg == null && !replay && popup.IsVisible) popup.HideIn(m.LidOpen ? 4.5 : 1.2);

        // Low battery, like the iPhone's banner: at 20% and 10%, while the bud is in use
        string low = msg == null || msg == "Case open" ? LowBattery(m) ?? BatteryNews(m) : null;      // only use up the warning when it can be shown
        if (msg == "Case open" && low != null) msg = low;
        if (msg == null && low != null) msg = low;

        if (msg != null && (m.Rssi >= -66 || wasConnected))
        {
            eventMsg = msg; eventUntil = now.AddSeconds(lidHold ? 2 : msg == low ? 6 : 4.5);
            Log("event: " + msg + " (rssi " + m.Rssi + ", " + s.Raw + ")");
            mEvents++;
            if (replay) { replayOut.AppendLine(now.ToString("HH:mm:ss.fff") + "  " + msg); return; }
            RenderPopup(); popup.ShowNear(false, lidHold ? 90 : msg == low ? 6 : 4.5);
        }
        else if (!replay && popup.IsVisible) RenderPopup();
        RefreshTray();
    }

    // Like on an iPhone or Mac: take an AirPod out while the PC is playing through them and it pauses;
    // put it back and it resumes. Policy "one": pause when either comes out, resume when they're
    // all back. Policy "both": pause only when both are out, resume when one goes back in.
    // Only what *we* paused is resumed, and not if you've pressed play/pause yourself since.
    void EarPause(int before, int after, DateTime now)
    {
        if (!earPause || !wasConnected || replay) return;
        bool pause = earPauseMode == "both" ? (after == 0 && before > 0) : (after < before);
        bool resume = earPauseMode == "both" ? (after > 0 && before == 0) : (after > before && after >= earPausedCount);
        if (pause && earPaused == null)
        {
            var ep = podsEp;
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                if (ep == null || AudioRouting.DefaultRender() != ep) return;   // only if sound is going to the AirPods
                string names; var p = MediaCtl.PausePlaying(out names);
                if (p.Count == 0) return;
                selfMediaUntil = DateTime.Now.AddSeconds(2);
                Log("AirPod out of ear: paused " + names);
                ui.BeginInvoke(new Action(() => { earPaused = p; earPausedAt = now; earPausedCount = before; }));
            });
        }
        else if (resume && earPaused != null)
        {
            var p = earPaused; earPaused = null;
            if ((now - earPausedAt).TotalMinutes < 5)
                System.Threading.ThreadPool.QueueUserWorkItem(_ =>
                {
                    int n = MediaCtl.ResumeIfStillPaused(p);
                    selfMediaUntil = DateTime.Now.AddSeconds(2);
                    Log("AirPod back in ear: " + (n > 0 ? "resumed " + n : "nothing to resume (you'd changed it)"));
                });
        }
    }

    // ---- sound output follows the AirPods (runs on worker threads)
    void OnEndpoint(string id, int state)
    {
        lock (audioLock)
        {
            try
            {
                if (state == 1) RouteMic();
                if (state == 1)
                {
                    string ep = AudioRouting.FindA2dp(container);
                    if (ep == null || (id != null && id != ep)) return;
                    bool was = podsActive;
                    podsEp = ep; podsActive = true;
                    if (TwoHost && aap.OwnsConnection == 0) return;
                    if (AudioRouting.DefaultRender() != ep)
                    {
                        string cur = AudioRouting.DefaultRender(); if (cur != null) prevDefault = cur;
                        Log("sound output -> AirPods" + (AudioRouting.SetDefault(ep) ? "" : " FAILED"));
                    }
                    EndConnectMute();
                    if (!was) ui.BeginInvoke(new Action(() => { audioReadyAt = DateTime.Now; if (popup.Phase == 1) SetConnPhase(2); double since = (DateTime.Now - connectedAt).TotalSeconds; Log("AirPods audio ready" + (since < 120 ? " (" + (int)since + " s after connecting)" : "")); RefreshTray(); RenderPopup(); if (popup.IsVisible) popup.ShowNear(false, 4); }));
                    var r = resumeOnConnect; resumeOnConnect = null;
                    if (r != null && r.Count > 0 && (DateTime.Now - resumeSetAt).TotalSeconds < 40)
                    {
                        System.Threading.Thread.Sleep(600);     // let players move to the new output first
                        selfMediaUntil = DateTime.Now.AddSeconds(4);
                        MediaCtl.Resume(r); Log("resumed on AirPods");
                        // AirPods sometimes pause right after connecting (LibrePods sees the same): nudge once more
                        System.Threading.Thread.Sleep(1500);
                        if (MediaCtl.ResumeIfStillPaused(r) > 0) Log("resumed again (AirPods paused it on connect)");
                    }
                }
                else if (id != null && id == podsEp && podsActive)
                {
                    podsActive = false;
                    // still connected (e.g. switching to the call profile) is not "left"
                    if (devNode != 0 && Native.IsConnected(devNode)) { System.Threading.Thread.Sleep(1500); if (Native.IsConnected(devNode)) return; }
                    Away("AirPods left this PC");
                }
            }
            catch (Exception ex) { Log("sound routing: " + ex.Message); }
        }
    }

    // AirPods mic present (hands-free on and connected): make it the default mic, and the
    // AirPods' call output the default for calls (music stays on the stereo output).
    void RouteMic()
    {
        string hr, hc; AudioRouting.FindHandsFree(container, out hr, out hc);
        if (hc == null) return;
        bool changed = false;
        if (AudioRouting.DefaultEndpoint(1, 2) != hc || AudioRouting.DefaultEndpoint(1, 1) != hc)
        { for (int role = 0; role < 3; role++) AudioRouting.SetDefaultRole(hc, role); changed = true; }
        if (hr != null && AudioRouting.DefaultEndpoint(0, 2) != hr) { AudioRouting.SetDefaultRole(hr, 2); changed = true; }
        if (!changed) return;
        Log("mic -> AirPods");
        ui.BeginInvoke(new Action(() =>
        {
            eventMsg = "AirPods mic on" + (hfApp != null ? " \u00B7 " + hfApp : ""); eventUntil = DateTime.Now.AddSeconds(4);
            RenderPopup(); popup.ShowNear(false, 4); RefreshTray();
        }));
    }

    // Hands-free costs ~20 s on every connect, so it's only switched on while a call app uses the mic.
    void HandsFreeTick(DateTime now, bool connected)
    {
        string app = micCallApp;
        if (app != null) { if (micSince == null) micSince = now; lastMicCall = now; } else micSince = null;
        bool call = micSince != null && (now - micSince.Value).TotalSeconds >= 2;
        bool want = hfMode == "on" ||
                    (hfMode == "auto" && AirPodsMicOnCalls && ((call && connected) || (hfAutoOn && (now - lastMicCall).TotalSeconds < 30)));
        if (!hfKnown || hfBusy || want == hfIsOn || (now - hfActionAt).TotalSeconds < (hfWorked ? 5 : 20)) return;   // back off only after a switch that failed
        hfBusy = true; hfActionAt = now;
        if (want) hfApp = app;
        Log("hands-free " + (want ? "on (" + (app ?? hfMode) + " using the mic)" : "off (call over)"));
        if (want && connected)
        {
            eventMsg = "Switching to AirPods mic\u2026"; eventUntil = now.AddSeconds(25);
            RenderPopup(); popup.ShowNear(false, 6);
        }
        bool on = want;
        System.Threading.ThreadPool.QueueUserWorkItem(_ =>
        {
            string how = "error";
            try { how = HandsFree.Switch(on, mac, dir); } catch (Exception ex) { how = ex.Message; }
            System.Threading.Thread.Sleep(1500);
            bool now2 = false; try { now2 = HandsFree.IsOn(mac); } catch { }
            hfIsOn = now2;
            ui.BeginInvoke(new Action(() =>
            {
                hfBusy = false; hfWorked = now2 == on; hfAutoOn = on && now2 && hfMode == "auto";
                Log("hands-free switched via " + how + ": now " + (now2 ? "on" : "off"));
                if (on && !now2) { eventMsg = "Couldn't switch on the AirPods mic"; eventUntil = DateTime.Now.AddSeconds(5); RenderPopup(); popup.ShowNear(false, 5); }
                RefreshTray();
            }));
        });
    }

    // The AirPods are going / have gone: stop anything leaking out of the laptop speakers.
    void Away(string why)
    {
        bool playing = pcAudible || MediaCtl.AnythingPlaying();
        if (!playing) return;
        MuteBriefly();
        string names; var p = MediaCtl.PausePlaying(out names);
        Log(why + ": paused " + (names == "" ? "nothing (no media controls)" : names));
        if (p.Count == 0) return;
        ui.BeginInvoke(new Action(() =>
        {
            handoffPaused = p; handoffAt = DateTime.Now; earPaused = null;
            RenderPopup(); popup.ShowNear(false, 8);
        }));
    }

    // Between "connected" and the AirPods' stereo output appearing there are ~1-8 s in which Windows
    // would still play through the speakers. Keep them muted for that window (max 35 s).
    void BeginConnectMute()
    {
        int gen;
        lock (muteLock)
        {
            if (connectMuted != null || podsActive) return;
            var muted = hushed ?? new List<string>(); hushed = null;        // speakers that were hushed at the first sound stay so
            foreach (var id in AudioRouting.ActiveRender())
                if (id != podsEp && !AudioRouting.IsMuted(id)) { AudioRouting.SetMute(id, true); muted.Add(id); }
            connectMuted = muted;
            gen = ++connectMuteGen;
            try { System.IO.File.WriteAllLines(MutePath, muted); } catch { }
            Log("speakers muted until the AirPods' audio is ready (" + muted.Count + ")");
        }
        // Only this mute's own timer may end it: an earlier attempt's timer must not cut a later one short.
        System.Threading.ThreadPool.QueueUserWorkItem(_ =>
        {
            System.Threading.Thread.Sleep(35000);
            lock (muteLock) if (connectMuted == null || connectMuteGen != gen) return;
            Log("AirPods audio didn't come up within 35 s; speakers back on");
            EndConnectMute();
            ui.BeginInvoke(new Action(() =>
            {
                if (popup.Phase != 1) return;
                SetConnPhase(0);
                eventMsg = "AirPods sound didn't come through · try again"; eventUntil = DateTime.Now.AddSeconds(5);
                RenderPopup(); popup.ShowNear(false, 5);
            }));
            resumeOnConnect = null;            // stays paused: it was meant for your ears
        });
    }
    void EndConnectMute()
    {
        lock (muteLock)
        {
            if (connectMuted == null) return;
            foreach (var id in connectMuted) Mute(id, false);
            if (connectMuted.Count > 0) Log("speakers unmuted");
            connectMuted = null;
            try { System.IO.File.Delete(MutePath); } catch { }
        }
    }

    string MutePath { get { return System.IO.Path.Combine(dir, "muted.txt"); } }
    void MuteBriefly()
    {
        var muted = new List<string>();
        foreach (var id in AudioRouting.ActiveRender())
            if (id != podsEp && !AudioRouting.IsMuted(id)) { AudioRouting.SetMute(id, true); muted.Add(id); }
        if (muted.Count == 0) return;
        try { System.IO.File.WriteAllLines(MutePath, muted); } catch { }
        System.Threading.ThreadPool.QueueUserWorkItem(_ =>
        {
            System.Threading.Thread.Sleep(1500);
            foreach (var id in muted) AudioRouting.SetMute(id, false);
            try { System.IO.File.Delete(MutePath); } catch { }
        });
    }
    void RestoreMutes()     // in case the app was closed mid-way
    {
        try
        {
            if (!System.IO.File.Exists(MutePath)) return;
            foreach (var id in System.IO.File.ReadAllLines(MutePath)) AudioRouting.SetMute(id, false);
            System.IO.File.Delete(MutePath);
        }
        catch { }
    }

    // raw advert changes from nearby AirPods of this model, for troubleshooting
    void Diag(PodState s)
    {
        if (s.Rssi < -72) return;
        string prev; diagLast.TryGetValue(s.Addr, out prev);
        if (prev == s.Raw) return;
        diagLast[s.Addr] = s.Raw;
        try
        {
            string p = System.IO.Path.Combine(dir, "podpc-diag.log");
            if (System.IO.File.Exists(p) && new System.IO.FileInfo(p).Length > 2000000) System.IO.File.Delete(p);
            System.IO.File.AppendAllText(p, DateTime.Now.ToString("HH:mm:ss.fff") + " " + s.Addr.ToString("X12") + " rssi " + s.Rssi
                + " raw " + s.Raw + "  L" + s.L + (s.LEar ? " ear" : "") + (s.LChg ? " chg" : "") + " R" + s.R + (s.REar ? " ear" : "") + (s.RChg ? " chg" : "")
                + " case" + s.Case + (s.BothInCase ? " both-in-case" : "") + (s.LidOpen ? " lid-open" : " lid-closed")
                + " loc " + Loc(s, true) + "/" + Loc(s, false) + " conn " + (s.Conn < 0 ? "?" : s.Conn.ToString("X2")) + (s.Bytes != null && s.Bytes[2] != 0x01 ? " kind " + s.Bytes[2].ToString("X2") : "") + (mine != null && mine.Addr == s.Addr ? " *mine" : "")
                + ((OverEar || !Models.ContainsKey(model)) && s.Bytes != null ? " full " + BitConverter.ToString(s.Bytes, 0, Math.Min(s.Bytes.Length, 16)) : "") + Environment.NewLine);
        }
        catch { }
    }

    bool linkedHere;   // Windows' Bluetooth link to the AirPods is up (in two-host mode, even while the iPhone plays)
    bool Connected { get { return devNode != 0 && Native.IsConnected(devNode) && (!TwoHost || aap.OwnsConnection == 1); } }

    void Tick(bool connected, string proc)
    {
        var now = DateTime.Now;
        linkedHere = connected; AloneTick(now);
        if (TwoHost) connected = connected && aap.OwnsConnection == 1;
        if (bt != Bt.Ok) connected = false;      // Windows goes on saying "connected" for a while after the adapter has gone
        HandsFreeTick(now, connected);
        MicTick(now); SilentTick(now, connected);
        SqueezeTick(now, connected);
        HushTick(now, connected, proc != null || soundSince != null);      // a video that starts with a moment's silence isn't a ping
        KeysTick(now);
        if (AudioActivity.IsDucked && duckUntil != DateTime.MinValue && (!connected || now > duckUntil)) StopDucking();
        if (lidHold && mine != null && (now - mine.At).TotalSeconds > 3) { lidHold = false; popup.HideIn(1.2); }
        // Switching never got as far as connecting (the iPhone is holding on to them, or they're out of range)
        if (popup.Phase == 1 && bt != Bt.Ok)       // not a failed connection: the card says Bluetooth is getting ready, or what's wrong
        {
            System.Threading.ThreadPool.QueueUserWorkItem(_ => EndConnectMute()); SetConnPhase(0);
            RenderPopup();
        }
        if (popup.Phase == 1 && !connected && (now - phaseSince).TotalSeconds > 15)
        {
            Log("connect didn't happen within 15 s");
            EndConnectMute(); SetConnPhase(0);
            eventMsg = "Couldn't connect · try again"; eventUntil = now.AddSeconds(5);
            RenderPopup(); popup.ShowNear(false, 5);
        }
        if (handoffPaused != null && (connected || (now - handoffAt).TotalMinutes > 10)) { handoffPaused = null; if (popup.IsVisible) RenderPopup(); }

        if (proc != null && now < selfMediaUntil) proc = null;            // sound we resumed ourselves
        if (proc != null)
        {
            if (soundSince == null)
            {
                soundSince = now;
                if ((now - lastSound).TotalSeconds > 3) yielded = false;
                Log("PC sound started (" + proc + ")");
            }
            lastSound = now;
        }
        else if (soundSince != null && (now - lastSound).TotalSeconds > 1.5)
        {
            soundSince = null; Log("PC went quiet");
        }

        if (connected != wasConnected)
        {
            wasConnected = connected;
            bool gave = !connected && (now - quietGaveAt).TotalSeconds < 5;      // let go because it went quiet here: no card for that
            bool ours = gave || (now - lastAction).TotalSeconds < 10;
            if (connected)
            {
                connectedAt = now;
                unsolicited = !ours && soundSince == null;
                Log("AirPods connected to PC" + (unsolicited ? " (on their own)" : ""));
                anchorUntil = now.AddSeconds(10);
                if (!podsActive && !TwoHost) { System.Threading.ThreadPool.QueueUserWorkItem(_ => BeginConnectMute()); SetConnPhase(1); }
                if (quickBack) { quickBack = false; RefreshTray(); if (popup.IsVisible) RenderPopup(); } else Notify(true);      // back after a pause: no card
            }
            else
            {
                pinned = false;
                if (connectMuted != null) System.Threading.ThreadPool.QueueUserWorkItem(_ => EndConnectMute());
                resumeOnConnect = null;
                SetConnPhase(0);
                if (podsActive && !TwoHost) { var ep = podsEp; System.Threading.ThreadPool.QueueUserWorkItem(_ => OnEndpoint(ep, 4)); }   // backup for a missed notification
                if (soundSince != null && !ours && bt == Bt.Ok) { yielded = true; Log("taken by another device while PC was playing; holding off"); }
                Log("AirPods left the PC");
                if (gave) { RefreshTray(); if (popup.IsVisible) RenderPopup(); } else Notify(false);
            }
        }

        if (connected && !podsActive && proc != null && resumeOnConnect == null && !holding && (now - connectedAt).TotalSeconds < 35)
        {
            holding = true;
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                string n; var p = MediaCtl.PausePlaying(out n);
                if (p.Count > 0) Log("paused " + n + ": AirPods' audio not ready yet");
                holding = false;
            });
        }
        bool busy = busyAct || (now - lastAction).TotalSeconds < 8;
        bool podsFresh = mine != null && (now - mine.At).TotalSeconds < 10;
        QuietTick(now, connected, proc != null || soundSince != null, busy || busyAct || popup.Phase == 1);
        ShareTick(now, connected, proc != null || soundSince != null, busy || busyAct || popup.Phase == 1);
        if (auto && !connected && !busy && !yielded && soundSince != null && podsFresh && mine.OnCall
            && (now - soundSince.Value).TotalSeconds >= takeAfter && (now - callSkipLogged).TotalSeconds > 30)
        { Log("not taking the AirPods: your iPhone is on a call"); callSkipLogged = now; }
        if (auto && bt == Bt.Ok && !connected && !busy && !yielded && soundSince != null
            && StillPlaying((now - soundSince.Value).TotalSeconds, (now - lastSound).TotalSeconds, TakeDelay(now)) && podsFresh && mine.AnyInEar && !mine.OnCall)
        {
            Log("auto take (" + proc + ", rssi " + mine.Rssi + ")");
            Act(true, "auto");
        }
        else if (auto && connected && !busy && !pinned && !TwoHost && soundSince == null && (podsActive || (now - connectedAt).TotalSeconds > 45)
                 && micCallApp == null && (now - lastMicCall).TotalSeconds > 30)
        {
            var since = lastSound > connectedAt ? lastSound : connectedAt;
            if (audioReadyAt > since) since = audioReadyAt;
            double limit = unsolicited ? unsolicitedRelease : releaseAfter;
            // A hand-back that didn't take (the link is wedged, or Windows ignores the disconnect) is retried
            // twice, then left alone until the AirPods connect afresh - never every few seconds forever.
            if (connectedAt != handbackFor) { handbackFor = connectedAt; handbackTries = 0; }
            if (limit > 0 && (now - since).TotalSeconds >= limit && handbackTries < 3 && (now - lastHandback).TotalSeconds > 8)
            {
                handbackTries++; lastHandback = now;
                Log("PC silent " + (int)(now - since).TotalSeconds + "s, handing back" + (handbackTries > 1 ? " (try " + handbackTries + "/3)" : ""));
                if (handbackTries == 3) Log("hand-back hasn't taken effect; not retrying until the AirPods reconnect");
                Act(false, "auto");
            }
        }
    }

    void Toggle(bool byUser)
    {
        if (popup.Phase == 1) return;              // already connecting
        if (bt == Bt.Off && byUser) TurnOnBluetooth();
        if (bt != Bt.Ok && !Connected) { RenderPopup(); popup.ShowNear(true); return; }   // the card says why
        if (mine != null && mine.OnCall && (DateTime.Now - mine.At).TotalSeconds < 10) Log("taking the AirPods during an iPhone call (you asked)");
        bool connected = Connected;
        if (mac == "") return;
        if (!connected && autoUnset) { autoUnset = false; auto = true; SaveSettings(); Log("first use on this PC: these come over by themselves from now on"); }
        if (!connected) { pinned = true; SetConnPhase(1); }   // you asked for it: no auto hand-back until you give them back
        if (!connected) handoffPaused = null;
        Act(!connected, byUser ? "manual" : "auto");
        RenderPopup(); popup.ShowNear(true);
    }

    // Windows' BLE scanner. When the radio goes away and comes back (the PodPC service moving the adapter,
    // sleep, driver updates) the old watcher object can't scan again, so each restart makes a new one.
    int watcherFails; DateTime watcherLogAt = DateTime.MinValue; string watcherLastErr;
    // A watcher can also go deaf without stopping: when the Bluetooth service restarts under it (the PodPC
    // service does that after moving the adapter) it keeps saying "Started" and never delivers again. So one
    // that has heard nothing for 30 s is replaced, and any change of adapter replaces it at once.
    DateTime watcherHeardAt = DateTime.Now, watcherStartedAt = DateTime.Now; DispatcherTimer watcherCheck; int deafRestarts;
    void CheckWatcherAlive()
    {
        var now = DateTime.Now;
        if (quitting || watcher == null) return;
        if ((now - watcherHeardAt).TotalSeconds < 30 || (now - watcherStartedAt).TotalSeconds < 30) return;
        deafRestarts++;
        if (deafRestarts <= 3 || deafRestarts % 20 == 0) Log("BLE watcher heard nothing for 30 s: starting a fresh one");
        RestartWatcher();
    }
    void RestartWatcher()
    {
        var old = watcher; watcher = null;
        if (old != null) try { old.Stop(); } catch { }
        StartWatcher();
    }
    void StartWatcher()
    {
        watcherStartedAt = DateTime.Now;
        if (watcherCheck == null)
        {
            watcherCheck = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            watcherCheck.Tick += delegate { CheckWatcherAlive(); };
            watcherCheck.Start();
        }
        var w = new global::Windows.Devices.Bluetooth.Advertisement.BluetoothLEAdvertisementWatcher();
        w.ScanningMode = global::Windows.Devices.Bluetooth.Advertisement.BluetoothLEScanningMode.Active;
        // Let Windows drop everything except Apple "proximity pairing" adverts before they reach .NET:
        // a busy room delivers ~50 adverts/s and marshalling each one costs real CPU.
        var dw = new global::Windows.Storage.Streams.DataWriter();
        dw.WriteByte(0x07); dw.WriteByte(0x19);
        w.AdvertisementFilter.Advertisement.ManufacturerData.Add(
            new global::Windows.Devices.Bluetooth.Advertisement.BluetoothLEManufacturerData(0x004C, dw.DetachBuffer()));
        w.Received += (s, e) =>
        {
            watcherFails = 0;
            watcherHeardAt = DateTime.Now;
            if (deafRestarts > 0) { int n = deafRestarts; deafRestarts = 0; if (n >= 1) ui.BeginInvoke(new Action(() => Log("BLE watcher hearing adverts again"))); }
            bool piped = (DateTime.Now - pipeBleAt).TotalSeconds < 5;      // the PodPC service is delivering these
            foreach (var md in e.Advertisement.ManufacturerData)
            {
                if (md.CompanyId != 0x004C) continue;
                var b = new byte[md.Data.Length];
                global::Windows.Storage.Streams.DataReader.FromBuffer(md.Data).ReadBytes(b);
                int rs = e.RawSignalStrengthInDBm; ulong from = e.BluetoothAddress;
                // ... except those of AirPods whose light is flashing, which look different and don't get through there
                if (piped && !(MaybeNew(b, rs) && Flashing(b))) continue;
                if (Interesting(b) || MaybeNew(b, rs)) ui.BeginInvoke(new Action(() => OnRawAdvert(b, rs, from)));
            }
        };
        w.Stopped += (s, e) => ui.BeginInvoke(new Action(() =>
        {
            if (w != watcher) return;             // an old one
            if (quitting) return;
            watcherFails++;
            string err = e.Error.ToString();
            if (err != watcherLastErr || (DateTime.Now - watcherLogAt).TotalMinutes >= 5)
            { Log("BLE watcher stopped (" + err + "), restarting"); watcherLastErr = err; watcherLogAt = DateTime.Now; }
            // 3 s, then back off to 30 s while the radio stays unavailable
            double wait = Math.Min(30, 3 * Math.Max(1, watcherFails - 2));
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(wait) };
            t.Tick += delegate { t.Stop(); if (w == watcher) StartWatcher(); };
            t.Start();
        }));
        watcher = w;
        try { w.Start(); }
        catch (Exception ex)
        {
            Log("BLE start failed: " + ex.Message + "; retrying in 10 s");
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
            t.Tick += delegate { t.Stop(); if (w == watcher) StartWatcher(); };
            t.Start();
        }
    }
    bool quitting;
    DateTime handbackFor = DateTime.MinValue, lastHandback = DateTime.MinValue; int handbackTries;

    void Act(bool connect, string why)
    {
        if (busyAct) return;
        lastAction = DateTime.Now; lastActionKind = (connect ? "take" : "release") + ":" + why;
        if (!connect) pinned = false;
        if (connect ? HandoffTake(why) : HandoffRelease()) return;
        busyAct = true;
        Task.Run(() =>
        {
            var filters = Native.FindBtFilters(mac, container);
            if (!connect) Away("sending AirPods back");
            if (connect) BeginConnectMute();
            if (connect && why != "auto")
            {
                string n0; var p0 = MediaCtl.PausePlaying(out n0);
                if (p0.Count > 0) Log("paused " + n0 + " while connecting");
            }
            if (connect && why == "auto" && resumeOnConnect == null)
            {
                // hold what's playing while the AirPods come over, then carry on in them
                string n; var p = MediaCtl.PausePlaying(out n);
                if (p.Count > 0) { resumeOnConnect = p; resumeSetAt = DateTime.Now; }
            }
            string r = Native.KsAll(filters, connect);
            if (r.StartsWith("ok")) r = "ok";
            if (connect && r != "ok") { EndConnectMute(); ui.BeginInvoke(new Action(() => SetConnPhase(0))); }
            var held = resumeOnConnect;
            if (connect && held != null)
                System.Threading.ThreadPool.QueueUserWorkItem(_ =>
                {
                    System.Threading.Thread.Sleep(r == "ok" ? 36000 : 0);
                    if (resumeOnConnect == held)
                    {
                        resumeOnConnect = null; selfMediaUntil = DateTime.Now.AddSeconds(3);
                        // never out loud: what was waiting for the AirPods stays paused
                        ui.BeginInvoke(new Action(() => { yielded = true; eventMsg = "Your AirPods didn't come over \u00B7 paused"; eventUntil = DateTime.Now.AddSeconds(6); RenderPopup(); popup.ShowNear(false, 6); }));
                        Log("AirPods didn't come over; left paused");
                    }
                });
            ui.BeginInvoke(new Action(() => { busyAct = false; lastAction = DateTime.Now; Log((connect ? "connect" : "disconnect") + " (" + why + "): " + r); }));
        });
    }

    // progress ring while connecting -> tick "Ready" for 3 s -> normal button
    void SetConnPhase(int p)
    {
        if (popup == null) return;
        MetricPhase(p);
        popup.SetPhase(p);
        phaseSince = DateTime.Now;
        if (phaseTimer != null) phaseTimer.Stop();
        if (p == 1) { RenderPopup(); popup.ShowNear(true); }
        if (p == 2)
        {
            RenderPopup(); popup.ShowNear(false, 4);
            phaseTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            phaseTimer.Tick += delegate { phaseTimer.Stop(); if (popup.Phase == 2) { popup.SetPhase(0); RenderPopup(); } };
            phaseTimer.Start();
        }
    }

    void Notify(bool connected)
    {
        RefreshTray(); RenderPopup(); popup.ShowNear(false);
    }

    // ---- UI
    void Status(out string text, out Color dot)
    {
        var now = DateTime.Now;
        bool connected = wasConnected;
        bool fresh = mine != null && (now - mine.At).TotalSeconds < 30;
        if (busyAct) { text = lastActionKind.StartsWith("take") ? "Connecting to this PC\u2026" : "Handing back\u2026"; dot = Color.FromRgb(255, 204, 0); return; }
        if (bt != Bt.Ok && !connected)
        {
            text = bt == Bt.Preparing ? "Getting Bluetooth ready\u2026" : bt == Bt.Off ? "Bluetooth is off" : "Bluetooth isn't working";
            dot = bt == Bt.Preparing ? Color.FromRgb(255, 204, 0) : bt == Bt.Off ? Color.FromRgb(142, 142, 147) : Color.FromRgb(255, 159, 10);
            return;
        }
        string other = TwoHost && linkedHere && OtherHost() != null ? HostName(OtherHost()) : fresh && mine.TwoDevices ? "another device" : "your iPhone";
        string where = connected ? "on this PC" : (fresh && mine.AnyInEar ? "on " + other : "");
        if (now < eventUntil && eventMsg != null)
        {
            text = eventMsg + (where != "" && !eventMsg.StartsWith("Moved to ") ? " \u00B7 " + where : "");
            dot = connected ? Color.FromRgb(52, 199, 89) : fresh && mine.AnyInEar ? Color.FromRgb(0, 122, 255) : Color.FromRgb(142, 142, 147);
            return;
        }
        if (connected && !podsActive) { text = "Connecting audio\u2026"; dot = Color.FromRgb(255, 204, 0); return; }
        if (connected) { text = (TwoHost ? "Playing on this PC" : "Connected to this PC") + (hfIsOn ? " \u00B7 mic on" : "") + (pinned ? " \u00B7 held" : ""); dot = Color.FromRgb(52, 199, 89); return; }
        if (TwoHost && linkedHere) { text = "On " + HostName(OtherHost()) + " \u00B7 ready here too"; dot = Color.FromRgb(0, 122, 255); return; }
        if (handoffPaused != null) { text = "Paused \u00B7 AirPods left this PC"; dot = Color.FromRgb(255, 159, 10); return; }
        if (mac == "") { text = "Pair AirPods in Windows' Bluetooth settings"; dot = Color.FromRgb(142, 142, 147); return; }
        if (!fresh) { text = "Not nearby"; dot = Color.FromRgb(142, 142, 147); return; }
        if (mine.BothInCase) { text = OverEar ? "In Smart Case" : mine.LidOpen ? "In case \u00B7 lid open" : "In case"; dot = Color.FromRgb(142, 142, 147); return; }
        if (mine.OnCall) { text = "On a call on your iPhone"; dot = Color.FromRgb(52, 199, 89); return; }
        if (mine.AnyInEar) { text = (mine.Music ? "Playing on " : "On ") + other + (hushed != null ? " \u00B7 PC speakers off" : ""); dot = Color.FromRgb(0, 122, 255); return; }
        text = OverEar ? "Nearby, not being worn" : "Nearby, not in ear"; dot = Color.FromRgb(142, 142, 147);
    }

    bool popUps = true;
    void SetOption(string key, bool on)
    {
        if (key == "popups") popUps = on;
        else if (key == "pause") earPause = on;
        else if (key == "mic") { hfMode = on ? "auto" : "off"; micChosen = on; clearMic = on; hfActionAt = DateTime.MinValue; }
        else if (key == "quiet") quietSpeakers = on;
        else if (key == "squeeze") { squeezeMute = on; if (!on) StopSqueeze("switched off"); }
        else if (key == "tray") { trayBattery = on; traySig = null; }
        else if (key == "updates") { SetUpdates(on); return; }
        Log("option " + key + " " + (on ? "on" : "off")); SaveSettings(); RefreshTray(); RenderPopup();
    }

    void RenderPopup()
    {
        string text; Color dot; Status(out text, out dot);
        bool fresh = mine != null && (DateTime.Now - mine.At).TotalSeconds < 120;
        var shown = WithAapBattery(fresh ? mine : null);
        popup.Render(devName, text, dot, shown, shown != null && shown.Case >= 0 ? shown.Case : lastCase, wasConnected, auto, "Ctrl + Alt + A to switch");
        popup.SetModes(ModesShown, aap.ListeningMode, OffOk, AdaptiveOk);
        ShowLinks();
        CheckHeldBack();
        popup.SetSettings(auto, SmartOn, SmartState == 2 && heldBackBy != null ? 3 : SmartState);
        popup.SetNotes(autoUnset && !auto ? "Off until you've used these on this PC once." : null, heldBackBy, string.Join(", ", pairs.Where(x => x.Paired || x.Mac == mac).Select(TitleOf)));
        string h = TwoHost || linkedHere ? OtherHost() : null; HostDevice hd;
        popup.PrimaryLabel = h != null && Connected && hosts.TryGetValue(h, out hd) && (hd.Name != "" || hd.Kind != "") ? "Send back to " + (hd.Name != "" ? hd.Name : hd.Kind) : bt == Bt.Off && !Connected ? "Turn on Bluetooth" : null;
        popup.SetQuiet(quietSpeakers); popup.MicClear = MicPossible && link != null && link.Up; popup.MicNeedsFFmpeg = link != null && link.Up && MicModels.Contains(model) && Usbip != null && Decoder == null; popup.SetOptions(popUps, earPause, popup.MicClear ? clearMic : AirPodsMicOnCalls, squeezeMute, trayBattery, updates == 1, serviceUp);
        if (popup.DevicesShown) ShowDevices();
    }

    void BuildTray()
    {
        tray = new WF.NotifyIcon { Visible = true };
        var menu = new WF.ContextMenuStrip();
        // Kept short on purpose: the two settings are on the card, and the rarely needed ones in settings.txt.
        var move = new WF.ToolStripMenuItem("Use on this PC");
        move.Click += (s, e) => Toggle(true);
        menu.Items.Add(move);
        var nc = new WF.ToolStripMenuItem("Noise control");
        string[] ncLabels = { "Off", "Noise Cancellation", "Transparency", "Adaptive" };
        for (int i = 0; i < 4; i++)
        {
            int mode = i + 1;
            var it = new WF.ToolStripMenuItem(ncLabels[i]);
            it.Click += (s, e) => SetListeningMode(mode);
            nc.DropDownItems.Add(it);
        }
        menu.Items.Add(nc);
        var which = new WF.ToolStripMenuItem("AirPods");
        menu.Items.Add(which);
        menu.Items.Add(new WF.ToolStripSeparator());
        menu.Items.Add("Settings\u2026", null, (s, e) => { RenderPopup(); popup.ShowSettings(); });
        menu.Items.Add("Report a problem\u2026", null, (s, e) => ShowReport());
        menu.Items.Add(new WF.ToolStripSeparator());
        menu.Items.Add("Quit", null, (s, e) => { quitting = true; tray.Visible = false; StopSqueeze("PodPC closed"); UnplugMic(""); EndHush("PodPC closed"); EndConnectMute(); if (AudioActivity.IsDucked) AudioActivity.Unduck(DuckPath); try { watcher.Stop(); } catch { } Application.Current.Shutdown(); });
        menu.Opening += (s, e) =>
        {
            move.Text = Connected ? popup.PrimaryLabel ?? "Send back to iPhone" : "Use on this PC";
            nc.Visible = ModesShown;
            var here = pairs.Where(x => x.Paired).ToList();
            which.Visible = here.Count > 1;             // one pair: nothing to choose
            which.DropDownItems.Clear();
            foreach (var pr in here)
            {
                string id = pr.Mac;
                which.DropDownItems.Add(new WF.ToolStripMenuItem(TitleOf(pr).Replace("&", "&&"), null, (s2, e2) => UseDevice(id)) { Checked = id == mac });
            }
            for (int i = 0; i < 4; i++)
            {
                var it = (WF.ToolStripMenuItem)nc.DropDownItems[i];
                it.Checked = aap.ListeningMode == i + 1;
                it.Visible = i == 0 ? OffOk : i == 3 ? AdaptiveOk : true;
            }
        };
        tray.ContextMenuStrip = menu;
        tray.MouseClick += (s, e) =>
        {
            if (e.Button != WF.MouseButtons.Left) return;
            if (popup.IsVisible && popup.Opacity > 0.5) popup.FadeOut(); else { RenderPopup(); popup.ShowNear(true); }
        };
    }

    SD.Icon lastIcon;
    void RefreshTray()
    {
        if (tray == null) return;
        string text; Color dot; Status(out text, out dot);
        string batt = "";
        if (mine != null && (DateTime.Now - mine.At).TotalSeconds < 120)
            batt = OverEar ? "\nBattery " + (Math.Max(mine.L, mine.R) >= 0 ? Math.Max(mine.L, mine.R) + "%" : "-")
                : "\nL " + (mine.L >= 0 ? mine.L + "%" : "-") + "  R " + (mine.R >= 0 ? mine.R + "%" : "-") + "  Case " + (lastCase >= 0 ? lastCase + "%" : "-");
        string tip = devName + "\n" + text + batt;
        int lowest = -1;
        if (mine != null && (DateTime.Now - mine.At).TotalSeconds < 120)
            foreach (var v in new[] { mine.LEar || !mine.REar ? mine.L : -1, mine.REar || !mine.LEar ? mine.R : -1 })
                if (v >= 0 && (lowest < 0 || v < lowest)) lowest = v;
        string sig = tip + dot + auto + trayBattery + lowest;
        if (sig == traySig) return;
        traySig = sig;
        try { System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "status.txt"), tip.Replace("\u00B7", "-").Replace("\n", "\r\n") + "\r\n"); } catch { }
        tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
        var bmp = new SD.Bitmap(32, 32);
        using (var g = SD.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SD.Drawing2D.SmoothingMode.AntiAlias;
            var w = new SD.SolidBrush(SD.Color.FromArgb(auto ? 255 : 150, 245, 245, 247));
            if (trayBattery && lowest >= 0)
            {
                // the lowest bud's battery, like the iPhone's Batteries widget; red at 20% or less
                g.TextRenderingHint = SD.Text.TextRenderingHint.AntiAliasGridFit;
                string num = lowest >= 100 ? "99" : lowest.ToString();
                using (var f = new SD.Font("Segoe UI", num.Length > 1 ? 17f : 20f, SD.FontStyle.Bold, SD.GraphicsUnit.Pixel))
                {
                    var br = lowest <= 20 ? (SD.Brush)new SD.SolidBrush(SD.Color.FromArgb(255, 69, 58)) : w;
                    var sz = g.MeasureString(num, f);
                    g.DrawString(num, f, br, (32 - sz.Width) / 2f - 2, 1);
                }
            }
            else
            {
                // two buds
                g.FillEllipse(w, 3, 5, 12, 11); g.FillRectangle(w, 11, 12, 4, 14);
                g.FillEllipse(w, 17, 5, 12, 11); g.FillRectangle(w, 17, 12, 4, 14);
            }
            var c = SD.Color.FromArgb(dot.R, dot.G, dot.B);
            g.FillEllipse(new SD.SolidBrush(SD.Color.FromArgb(30, 30, 30)), 19, 19, 13, 13);
            g.FillEllipse(new SD.SolidBrush(c), 21, 21, 9, 9);
        }
        var icon = SD.Icon.FromHandle(bmp.GetHicon());
        tray.Icon = icon;
        if (lastIcon != null) DestroyIcon(lastIcon.Handle);
        lastIcon = icon;
    }
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
}
