// Ported from Gumko/airpods-native-win (MIT), crates/airpods-hci-service/src/watchdog.rs
// (plus scripts/service.ps1, scripts/EMERGENCY-RESTORE-BLUETOOTH.ps1, scripts/aap-proxy-common.ps1).
//
// Moves the physical USB Bluetooth radio between its own driver (e.g. Intel, service BTHUSB) and Windows'
// inbox, Microsoft-signed winusb.inf (section USB\MS_COMP_VMREDIR), and back. Nothing here needs test
// signing, Secure Boot changes or BIOS settings, and every change is reversible:
//   - the original driver (service, INF, section, provider, version) is written durably BEFORE any change,
//   - any error during a takeover rolls straight back to the original driver,
//   - restore tries the original INF, then Windows' best driver, then NULL driver + best driver, then
//     pnputil remove/rescan, and only reports success once the original service is running again.
//
// C# 5 only (csc from .NET Framework 4).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

// One USB Bluetooth radio as Windows sees it right now.
public sealed class BtAdapter
{
    public string InstanceId = "";
    public string HardwareId = "";
    public string FriendlyName = "";
    public string Service = "";
    public string Inf = "";
    public string InfSection = "";
    public string Provider = "";
    public string DriverVersion = "";
    public Guid ClassGuid = Guid.Empty;
    public uint DevInst;
    public bool Started;
    public bool HasProblem;
    public uint Problem;
    public bool NeedRestart;      // DN_NEED_RESTART: a new driver is installed but the old one is still loaded (open handles)
    public bool Virtual;          // a usbip-win2 (or other software) USB device, not the real radio
    public bool IsRadio;          // compatible ID USB\Class_E0&SubClass_01&Prot_01
    public bool IsInterface;      // &MI_xx: one function of a composite device (not supported)
    public string ParentChain = "";

    public bool IsWinUsb { get { return Service.Equals("WINUSB", StringComparison.OrdinalIgnoreCase); } }
    public bool HasNoDriver { get { return Service.Length == 0; } }

    public override string ToString()
    {
        return FriendlyName + " [" + InstanceId + "] service=" + (Service.Length == 0 ? "(none)" : Service)
            + " inf=" + (Inf.Length == 0 ? "(none)" : Inf) + (Provider.Length > 0 ? " (" + Provider + ")" : "")
            + (Started ? " started" : " not-started") + (HasProblem ? " problem=" + Problem : "")
            + (Virtual ? " VIRTUAL" : "");
    }
}

// Saved before the first driver change; plain "key=value" lines.
public sealed class DriverBackup
{
    public string InstanceId = "";
    public string HardwareId = "";
    public string FriendlyName = "";
    public string OriginalService = "";
    public string OriginalInf = "";
    public string OriginalInfSection = "";
    public string OriginalProvider = "";
    public string OriginalDriverVersion = "";
    public long Created;
    public List<long> Strikes = new List<long>();

    public string WantService { get { return OriginalService.Length > 0 ? OriginalService : "BTHUSB"; } }
}

public sealed class RebootRequiredException : Exception
{
    public RebootRequiredException(string m) : base(m) { }
}

public sealed class ProcResult
{
    public int ExitCode = -1;
    public string StdOut = "";
    public string StdErr = "";
    public bool TimedOut;
    public string StartError;
    public bool Ok { get { return StartError == null && !TimedOut && ExitCode == 0; } }
    public string Text { get { return (StdOut + " " + StdErr).Trim(); } }
    public string Describe()
    {
        if (StartError != null) return "could not start: " + StartError;
        if (TimedOut) return "timed out";
        return "exit " + ExitCode + (Text.Length > 0 ? ": " + OneLine(Text) : "");
    }
    public static string OneLine(string s)
    {
        s = Regex.Replace(s ?? "", @"\s+", " ").Trim();
        return s.Length > 400 ? s.Substring(0, 400) + "..." : s;
    }
}

public static class DriverSwap
{
    // ---------------------------------------------------------------- constants
    public const string UsbipHost = "127.0.0.1";
    public const int UsbipPort = 3240;
    public const string UsbipBusId = "1-1";
    public const int MaxStrikes = 3;
    public const long StrikeWindowSecs = 10 * 60;
    public const string GuardName = @"Global\PodPCProxy";
    const string BtCompatId = @"USB\Class_E0&SubClass_01&Prot_01";
    static readonly Regex InstanceIdRx = new Regex(@"^USB\\VID_([0-9A-F]{4})&PID_([0-9A-F]{4})(?:&[A-Z0-9_]+)*\\[A-Z0-9_&.\-]+$", RegexOptions.IgnoreCase);
    static readonly Regex InfNameRx = new Regex(@"^[A-Za-z0-9_\-]+\.inf$");
    // usbip-win2 0.9.8.x zero-copy receive can bugcheck (PFN_LIST_CORRUPT, vadimgrn/usbip-win2#209).
    static readonly Version LowLatencyFrom = new Version(0, 9, 8, 0);
    public const string LowLatencyArgs = "--receive-mode low-latency";

    // ---------------------------------------------------------------- state directory / backup file
    public static string StateDir
    {
        get
        {
            string pd = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            if (string.IsNullOrEmpty(pd)) pd = @"C:\ProgramData";
            return Path.Combine(pd, "PodPC");
        }
    }
    public static string BackupPath { get { return Path.Combine(StateDir, "bt_driver_backup.txt"); } }

    public static bool IsElevated()
    {
        try
        {
            using (var id = WindowsIdentity.GetCurrent())
                return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    // Owner must be SYSTEM or Administrators and the path must not be a link: a privileged service must
    // never read or write through something a normal user controls (same rule as service.ps1).
    public static string CheckTrusted(string path, bool isDir)
    {
        try
        {
            FileAttributes a = File.GetAttributes(path);
            if ((a & FileAttributes.ReparsePoint) != 0) return path + " is a link/junction";
            FileSystemSecurity sec = isDir ? (FileSystemSecurity)Directory.GetAccessControl(path, AccessControlSections.Owner)
                                           : (FileSystemSecurity)File.GetAccessControl(path, AccessControlSections.Owner);
            var owner = sec.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            if (owner == null) return path + " has no owner";
            if (owner.Value != "S-1-5-18" && owner.Value != "S-1-5-32-544")
                return path + " is owned by " + owner.Value + " (expected SYSTEM or Administrators)";
            return null;
        }
        catch (Exception e) { return path + ": " + e.Message; }
    }

    // Creates/hardens %ProgramData%\PodPC: SYSTEM + Administrators full, Users read (protected DACL).
    public static void EnsureStateDir()
    {
        string dir = StateDir;
        const string sddl = "D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;FRFX;;;BU)";
        if (!Directory.Exists(dir))
        {
            var ds = new DirectorySecurity();
            ds.SetSecurityDescriptorSddlForm(sddl, AccessControlSections.Access);
            Directory.CreateDirectory(dir, ds);
        }
        string bad = CheckTrusted(dir, true);
        if (bad != null)
            throw new InvalidOperationException("Untrusted state folder: " + bad + ". Delete " + dir + " as Administrator and retry.");
        var cur = Directory.GetAccessControl(dir, AccessControlSections.Access);
        cur.SetSecurityDescriptorSddlForm(sddl, AccessControlSections.Access);
        Directory.SetAccessControl(dir, cur);
        if (File.Exists(BackupPath))
        {
            string b = CheckTrusted(BackupPath, false);
            if (b != null) throw new InvalidOperationException("Untrusted state file: " + b);
        }
    }

    public static bool StateDirTrusted()
    {
        return Directory.Exists(StateDir) && CheckTrusted(StateDir, true) == null;
    }

    // Read-only.
    public static DriverBackup LoadBackup()
    {
        string err;
        return LoadBackup(out err);
    }

    public static DriverBackup LoadBackup(out string error)
    {
        error = null;
        string path = BackupPath;
        if (!File.Exists(path)) { error = "none"; return null; }
        string[] lines;
        try { lines = File.ReadAllLines(path, Encoding.UTF8); }
        catch (Exception e) { error = "unreadable: " + e.Message; return null; }
        var b = new DriverBackup();
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("#")) continue;
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            string k = line.Substring(0, eq).Trim().ToLowerInvariant();
            string v = line.Substring(eq + 1).Trim();
            switch (k)
            {
                case "instance_id": b.InstanceId = v; break;
                case "hardware_id": b.HardwareId = v; break;
                case "friendly_name": b.FriendlyName = v; break;
                case "original_service": b.OriginalService = v; break;
                case "original_inf": b.OriginalInf = v; break;
                case "original_inf_section": b.OriginalInfSection = v; break;
                case "original_provider": b.OriginalProvider = v; break;
                case "original_driver_version": b.OriginalDriverVersion = v; break;
                case "created": long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out b.Created); break;
                case "strikes":
                    foreach (string s in v.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        long t;
                        if (long.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out t)) b.Strikes.Add(t);
                    }
                    break;
            }
        }
        if (!InstanceIdRx.IsMatch(b.InstanceId)) { error = "invalid instance_id '" + b.InstanceId + "'"; return null; }
        return b;
    }

    static string Clean(string v) { return (v ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim(); }

    // Durable write: temp file with write-through + flush, then an atomic write-through rename, so a power
    // cut leaves either the old or the new backup, never a torn one.
    public static void SaveBackup(DriverBackup b)
    {
        EnsureStateDir();
        var sb = new StringBuilder();
        sb.Append("# PodPC HCI proxy: original Bluetooth driver (written before any driver change)\r\n");
        sb.Append("version=1\r\n");
        sb.Append("instance_id=").Append(Clean(b.InstanceId)).Append("\r\n");
        sb.Append("hardware_id=").Append(Clean(b.HardwareId)).Append("\r\n");
        sb.Append("friendly_name=").Append(Clean(b.FriendlyName)).Append("\r\n");
        sb.Append("original_service=").Append(Clean(b.OriginalService)).Append("\r\n");
        sb.Append("original_inf=").Append(Clean(b.OriginalInf)).Append("\r\n");
        sb.Append("original_inf_section=").Append(Clean(b.OriginalInfSection)).Append("\r\n");
        sb.Append("original_provider=").Append(Clean(b.OriginalProvider)).Append("\r\n");
        sb.Append("original_driver_version=").Append(Clean(b.OriginalDriverVersion)).Append("\r\n");
        sb.Append("created=").Append(b.Created.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        sb.Append("strikes=").Append(string.Join(",", b.Strikes.Select(t => t.ToString(CultureInfo.InvariantCulture)))).Append("\r\n");
        byte[] data = new UTF8Encoding(false).GetBytes(sb.ToString());
        string tmp = BackupPath + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            fs.Write(data, 0, data.Length);
            fs.Flush(true);
        }
        if (!DsNative.MoveFileExW(tmp, BackupPath, DsNative.MOVEFILE_REPLACE_EXISTING | DsNative.MOVEFILE_WRITE_THROUGH))
            throw new IOException("Could not write " + BackupPath + " (error " + Marshal.GetLastWin32Error() + ")");
    }

    static long Now() { return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds; }

    static void FillOriginal(DriverBackup b, BtAdapter a)
    {
        b.InstanceId = a.InstanceId;
        b.HardwareId = a.HardwareId;
        b.FriendlyName = a.FriendlyName;
        b.OriginalService = a.Service;
        b.OriginalInf = a.Inf;
        b.OriginalInfSection = a.InfSection;
        b.OriginalProvider = a.Provider;
        b.OriginalDriverVersion = a.DriverVersion;
    }

    // Records an arming strike before taking over the adapter. Three unclean exits within 10 minutes
    // restore the native driver and refuse the takeover.
    public static DriverBackup RecordStrikeOrTrip(BtAdapter a)
    {
        long now = Now();
        DriverBackup b = LoadBackup();
        bool onNative = !a.IsWinUsb && !a.HasNoDriver;
        if (b == null || !b.InstanceId.Equals(a.InstanceId, StringComparison.OrdinalIgnoreCase))
        {
            if (!onNative)
                throw new InvalidOperationException("The adapter is on " + (a.HasNoDriver ? "no driver" : "WinUSB")
                    + " but there is no saved original driver for it. Run --restore-bluetooth first.");
            b = new DriverBackup();
            b.Created = now;
            FillOriginal(b, a);
        }
        else if (onNative)
        {
            // The native driver may have been updated since the last run: remember what is there now.
            List<long> keep = b.Strikes;
            long created = b.Created;
            FillOriginal(b, a);
            b.Strikes = keep;
            b.Created = created;
        }
        b.Strikes = b.Strikes.Where(t => t <= now + 60 && now - t <= StrikeWindowSecs).ToList();
        if (b.Strikes.Count >= MaxStrikes)
        {
            SaveBackup(b);
            string msg;
            try { msg = Restore(false); }
            catch (Exception e) { throw new InvalidOperationException("3-strike watchdog tripped and the rollback failed: " + e.Message); }
            throw new InvalidOperationException("3-strike watchdog tripped (" + b.Strikes.Count + " unclean exits in 10 min). "
                + msg + ". Refusing to take the adapter; try again in 10 minutes.");
        }
        b.Strikes.Add(now);
        SaveBackup(b);
        return b;
    }

    public static void AddStrike()
    {
        try
        {
            DriverBackup b = LoadBackup();
            if (b == null) return;
            b.Strikes.Add(Now());
            SaveBackup(b);
        }
        catch (Exception e) { HciLog.Info("[watchdog] could not record strike: " + e.Message); }
    }

    // Clean shutdown: the session ended normally and the native driver is back.
    public static void ClearStrikes()
    {
        try
        {
            DriverBackup b = LoadBackup();
            if (b == null || b.Strikes.Count == 0) return;
            b.Strikes.Clear();
            SaveBackup(b);
        }
        catch (Exception e) { HciLog.Info("[watchdog] could not clear strikes: " + e.Message); }
    }

    // ---------------------------------------------------------------- one-at-a-time guard
    static Mutex guard;

    // Existence-based like the Rust guard: the name vanishes when the holder exits, even if it crashed.
    public static bool AcquireGuard()
    {
        if (guard != null) return true;
        try
        {
            bool created;
            var m = new Mutex(false, GuardName, out created);
            if (!created) { m.Dispose(); return false; }
            guard = m;
            return true;
        }
        catch (UnauthorizedAccessException) { return false; }
    }

    public static bool AcquireGuard(int waitMs)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            if (AcquireGuard()) return true;
            if (sw.ElapsedMilliseconds >= waitMs) return false;
            Thread.Sleep(250);
        }
    }

    public static void ReleaseGuard()
    {
        if (guard == null) return;
        try { guard.Dispose(); } catch { }
        guard = null;
    }

    // Read-only check for --status.
    public static bool GuardBusy()
    {
        if (guard != null) return true;
        Mutex m;
        try
        {
            if (Mutex.TryOpenExisting(GuardName, MutexRights.Synchronize, out m)) { m.Dispose(); return true; }
            return false;
        }
        catch (UnauthorizedAccessException) { return true; }
    }

    // ---------------------------------------------------------------- discovery (read-only)
    public static List<BtAdapter> EnumerateUsbRadios(string alsoInstanceId)
    {
        var list = new List<BtAdapter>();
        IntPtr set = DsNative.SetupDiGetClassDevsW(IntPtr.Zero, "USB", IntPtr.Zero, DsNative.DIGCF_ALLCLASSES | DsNative.DIGCF_PRESENT);
        if (set == DsNative.INVALID) return list;
        IntPtr dev = DsNative.AllocDevInfo();
        try
        {
            for (uint i = 0; ; i++)
            {
                DsNative.ResetDevInfo(dev);
                if (!DsNative.SetupDiEnumDeviceInfo(set, i, dev)) break;
                string id = DsNative.InstanceIdOf(set, dev);
                if (id == null || !id.StartsWith(@"USB\VID_", StringComparison.OrdinalIgnoreCase)) continue;
                List<string> compat = DsNative.RegMulti(set, dev, DsNative.SPDRP_COMPATIBLEIDS);
                bool radio = compat.Any(c => c.Equals(BtCompatId, StringComparison.OrdinalIgnoreCase));
                bool wanted = alsoInstanceId != null && id.Equals(alsoInstanceId, StringComparison.OrdinalIgnoreCase);
                if (!radio && !wanted) continue;
                BtAdapter a = DsNative.Describe(set, dev, id);
                a.IsRadio = radio;
                list.Add(a);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(dev);
            DsNative.SetupDiDestroyDeviceInfoList(set);
        }
        return list;
    }

    // The present device with this instance ID, or null.
    public static BtAdapter ReadAdapter(string instanceId)
    {
        IntPtr set = DsNative.SetupDiCreateDeviceInfoList(IntPtr.Zero, IntPtr.Zero);
        if (set == DsNative.INVALID) return null;
        IntPtr dev = DsNative.AllocDevInfo();
        try
        {
            if (!DsNative.SetupDiOpenDeviceInfoW(set, instanceId, IntPtr.Zero, 0, dev)) return null;
            uint st, pr;
            uint dn = (uint)Marshal.ReadInt32(dev, DsNative.DevInstOffset);
            if (DsNative.CM_Get_DevNode_Status(out st, out pr, dn, 0) != 0) return null;   // not present
            BtAdapter a = DsNative.Describe(set, dev, instanceId);
            List<string> compat = DsNative.RegMulti(set, dev, DsNative.SPDRP_COMPATIBLEIDS);
            a.IsRadio = compat.Any(c => c.Equals(BtCompatId, StringComparison.OrdinalIgnoreCase));
            return a;
        }
        finally
        {
            Marshal.FreeHGlobal(dev);
            DsNative.SetupDiDestroyDeviceInfoList(set);
        }
    }

    // The real (non-virtual, non-composite) USB Bluetooth radio to use. Prefers the one in the backup.
    public static BtAdapter FindPhysicalAdapter(out string why)
    {
        why = null;
        DriverBackup b = LoadBackup();
        List<BtAdapter> all = EnumerateUsbRadios(b != null ? b.InstanceId : null);
        if (b != null)
        {
            BtAdapter saved = all.FirstOrDefault(a => a.InstanceId.Equals(b.InstanceId, StringComparison.OrdinalIgnoreCase));
            if (saved != null) return saved;
        }
        List<BtAdapter> phys = all.Where(a => !a.Virtual && !a.IsInterface).ToList();
        if (phys.Count == 1) return phys[0];
        if (phys.Count == 0)
        {
            why = all.Any(a => a.IsInterface)
                ? "the only USB Bluetooth radio is one function of a composite USB device (not supported)"
                : "no USB Bluetooth radio found (USB\\VID_...&PID_..., class E0/01/01)";
            return null;
        }
        why = "several USB Bluetooth radios found (" + string.Join("; ", phys.Select(a => a.InstanceId)) + "); not supported";
        return null;
    }

    public static bool IsNative(BtAdapter a, string wantService)
    {
        if (a == null || !a.Started || a.HasProblem || a.NeedRestart) return false;
        if (wantService == null) return !a.IsWinUsb && !a.HasNoDriver;
        return a.Service.Equals(wantService, StringComparison.OrdinalIgnoreCase);
    }

    public static bool ParseVidPid(string instanceId, out ushort vid, out ushort pid)
    {
        vid = 0; pid = 0;
        Match m = Regex.Match(instanceId ?? "", @"^USB\\VID_([0-9A-F]{4})&PID_([0-9A-F]{4})", RegexOptions.IgnoreCase);
        if (!m.Success) return false;
        vid = ushort.Parse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        pid = ushort.Parse(m.Groups[2].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return true;
    }

    // ---------------------------------------------------------------- inbox winusb.inf
    public static string WinUsbInfPath
    {
        get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF", "winusb.inf"); }
    }

    // Read-only: lists the driver nodes winusb.inf offers (what the takeover will pick from).
    // Builds an in-memory driver list only; no driver, device or registry state changes.
    public static List<string> ProbeWinUsbNodes(BtAdapter a)
    {
        var res = new List<string>();
        if (!File.Exists(WinUsbInfPath)) throw new FileNotFoundException(WinUsbInfPath + " is missing");
        using (DevSet ds = DevSet.Open(a.InstanceId))
        {
            var p = DsNative.NewInstallParams();
            if (!DsNative.SetupDiGetDeviceInstallParamsW(ds.Set, IntPtr.Zero, ref p)) throw DsNative.Err("SetupDiGetDeviceInstallParams(set)");
            p.Flags |= DsNative.DI_ENUMSINGLEINF;
            p.FlagsEx |= DsNative.DI_FLAGSEX_ALLOWEXCLUDEDDRVS;
            p.DriverPath = WinUsbInfPath;
            if (!DsNative.SetupDiSetDeviceInstallParamsW(ds.Set, IntPtr.Zero, ref p)) throw DsNative.Err("SetupDiSetDeviceInstallParams(set)");
            if (!DsNative.SetupDiBuildDriverInfoList(ds.Set, IntPtr.Zero, DsNative.SPDIT_CLASSDRIVER)) throw DsNative.Err("SetupDiBuildDriverInfoList(set, winusb.inf)");
            try
            {
                foreach (DrvNode n in DsNative.EnumNodes(ds.Set, IntPtr.Zero, DsNative.SPDIT_CLASSDRIVER))
                    res.Add(n.HardwareId + " -> " + n.Description);
            }
            finally { DsNative.SetupDiDestroyDriverInfoList(ds.Set, IntPtr.Zero, DsNative.SPDIT_CLASSDRIVER); }
        }
        return res;
    }

    static bool InstallNullDriver(string instanceId)
    {
        using (DevSet ds = DevSet.Open(instanceId))
        {
            int reboot;
            if (!DsNative.DiInstallDevice(IntPtr.Zero, ds.Set, ds.Dev, IntPtr.Zero, DsNative.DIIDFLAG_INSTALLNULLDRIVER, out reboot))
                throw DsNative.Err("DiInstallDevice(NULL driver)");
            return reboot != 0;
        }
    }

    // Windows ranks the driver store and installs the best match (the vendor driver for this hardware ID).
    static bool InstallBestDriver(string instanceId)
    {
        using (DevSet ds = DevSet.Open(instanceId))
        {
            int reboot;
            if (!DsNative.DiInstallDevice(IntPtr.Zero, ds.Set, ds.Dev, IntPtr.Zero, 0, out reboot))
                throw DsNative.Err("DiInstallDevice(best driver)");
            return reboot != 0;
        }
    }

    // Installs a node from one INF only. classList: winusb.inf (cross-class, after the NULL driver), picking
    // the first of wantHwIds; otherwise the compatible list of that INF (the original vendor INF), preferring
    // the original section, else Windows' best pick from that INF.
    static bool InstallFromInf(string instanceId, string infPath, bool classList, string[] wantHwIds, string wantSection)
    {
        using (DevSet ds = DevSet.Open(instanceId))
        {
            uint type = classList ? DsNative.SPDIT_CLASSDRIVER : DsNative.SPDIT_COMPATDRIVER;
            var p = DsNative.NewInstallParams();
            if (!DsNative.SetupDiGetDeviceInstallParamsW(ds.Set, ds.Dev, ref p)) throw DsNative.Err("SetupDiGetDeviceInstallParams");
            p.Flags |= DsNative.DI_ENUMSINGLEINF;
            p.FlagsEx |= DsNative.DI_FLAGSEX_ALLOWEXCLUDEDDRVS;
            p.DriverPath = infPath;
            if (!DsNative.SetupDiSetDeviceInstallParamsW(ds.Set, ds.Dev, ref p)) throw DsNative.Err("SetupDiSetDeviceInstallParams");
            if (!DsNative.SetupDiBuildDriverInfoList(ds.Set, ds.Dev, type)) throw DsNative.Err("SetupDiBuildDriverInfoList(" + Path.GetFileName(infPath) + ")");
            try
            {
                List<DrvNode> nodes = DsNative.EnumNodes(ds.Set, ds.Dev, type);
                DrvNode chosen = null;
                if (wantHwIds != null)
                {
                    foreach (string want in wantHwIds)
                    {
                        string w = want;
                        chosen = nodes.FirstOrDefault(n => n.HardwareId.Equals(w, StringComparison.OrdinalIgnoreCase));
                        if (chosen != null) break;
                    }
                }
                else
                {
                    if (!string.IsNullOrEmpty(wantSection))
                        chosen = nodes.FirstOrDefault(n => n.Section.Equals(wantSection, StringComparison.OrdinalIgnoreCase));
                    if (chosen == null && nodes.Count > 0)
                    {
                        if (DsNative.SetupDiSelectBestCompatDrv(ds.Set, ds.Dev))
                        {
                            IntPtr sel = Marshal.AllocHGlobal(DsNative.DrvInfoSize);
                            try
                            {
                                DsNative.ResetDrvInfo(sel);
                                if (DsNative.SetupDiGetSelectedDriverW(ds.Set, ds.Dev, sel)) chosen = DrvNode.FromBuffer(sel);
                            }
                            finally { Marshal.FreeHGlobal(sel); }
                        }
                        if (chosen == null) chosen = nodes[0];
                    }
                }
                if (chosen == null)
                    throw new InvalidOperationException(Path.GetFileName(infPath) + " offers no matching driver node for " + instanceId);
                IntPtr drv = chosen.ToBuffer();
                try
                {
                    int reboot;
                    if (!DsNative.DiInstallDevice(IntPtr.Zero, ds.Set, ds.Dev, drv, 0, out reboot))
                        throw DsNative.Err("DiInstallDevice(" + Path.GetFileName(infPath) + " " + chosen.HardwareId + ")");
                    return reboot != 0;
                }
                finally { Marshal.FreeHGlobal(drv); }
            }
            finally { DsNative.SetupDiDestroyDriverInfoList(ds.Set, ds.Dev, type); }
        }
    }

    // Waits for the device to come back started on the wanted service (null = any native service).
    static BtAdapter WaitForService(string instanceId, string wantService, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            BtAdapter a = ReadAdapter(instanceId);
            if (IsNative(a, wantService)) return a;
            if (sw.ElapsedMilliseconds >= timeoutMs) return null;
            Thread.Sleep(300);
        }
    }

    static BtAdapter WaitForWinUsb(string instanceId, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            BtAdapter a = ReadAdapter(instanceId);
            if (a != null && a.IsWinUsb && a.Started && !a.HasProblem) return a;
            if (sw.ElapsedMilliseconds >= timeoutMs) return null;
            Thread.Sleep(300);
        }
    }

    // ---------------------------------------------------------------- takeover
    // Binds ONLY the given physical adapter to Microsoft's inbox winusb.inf (USB\MS_COMP_VMREDIR).
    // On any error the original driver is restored before this throws.
    public static void TakeOver(BtAdapter a, ulong airpodsAddress)
    {
        if (a.IsWinUsb) { HciLog.Info("[driver] adapter already on WinUSB"); return; }
        if (!InstanceIdRx.IsMatch(a.InstanceId)) throw new InvalidOperationException("Unexpected adapter instance ID " + a.InstanceId);
        if (a.Virtual || a.IsInterface) throw new InvalidOperationException("Refusing to take a virtual or composite-function device");
        if (a.HasNoDriver) throw new InvalidOperationException("The adapter has no driver; run --restore-bluetooth first");

        // 0. Read-only preflight: no classic HID device Windows could unpair (unless allowed), and winusb.inf must
        //    offer the node we will install. Nothing changed yet.
        Pairings.Preflight();
        List<string> nodes = ProbeWinUsbNodes(a);
        if (!nodes.Any(n => n.StartsWith(@"USB\MS_COMP_VMREDIR ", StringComparison.OrdinalIgnoreCase)
                         || n.StartsWith(@"USB\MS_COMP_WINUSB ", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Inbox winusb.inf does not offer USB\\MS_COMP_VMREDIR; nothing was changed");

        // 1. Let audio go cleanly so nothing holds Bluetooth handles (avoids a PnP veto / reboot request).
        try
        {
            string r = BtAudio.Disconnect(airpodsAddress);
            HciLog.Info("[driver] AirPods audio disconnect: " + r);
        }
        catch (Exception e) { HciLog.Info("[driver] AirPods audio disconnect skipped: " + e.Message); }
        Thread.Sleep(700);

        // 2. Durable backup + strike BEFORE touching the driver.
        RecordStrikeOrTrip(a);
        HciLog.Info("[driver] saved original driver: service=" + a.Service + " inf=" + a.Inf + " (" + a.Provider + " " + a.DriverVersion + ")");
        Pairings.Snapshot();

        try
        {
            // 3. NULL driver clears the Bluetooth setup class so the cross-class WinUSB node can be bound.
            HciLog.Info("[driver] installing NULL driver on " + a.InstanceId);
            if (InstallNullDriver(a.InstanceId))
            {
                // Something (an app's Bluetooth handle, the audio service ...) keeps the old driver loaded, so Windows
                // wants a restart. Instead, re-plug the adapter's USB port in software: every handle gets a surprise
                // removal, and the adapter comes back with no driver, ready for WinUSB.
                HciLog.Info("[driver] Bluetooth driver still in use; re-plugging the adapter's USB port so Windows releases it");
                ReplugAndWait(a.InstanceId, delegate(BtAdapter c) { return c.HasNoDriver && !c.NeedRestart; }, "come back without its driver");
            }
            Thread.Sleep(500);

            // 4. Inbox winusb.inf, USB\MS_COMP_VMREDIR (falls back to USB\MS_COMP_WINUSB).
            HciLog.Info("[driver] installing inbox winusb.inf (USB\\MS_COMP_VMREDIR)");
            if (InstallFromInf(a.InstanceId, WinUsbInfPath, true, new[] { @"USB\MS_COMP_VMREDIR", @"USB\MS_COMP_WINUSB" }, null))
            {
                HciLog.Info("[driver] WinUSB installed but not started (adapter in use); re-plugging the USB port");
                ReplugAndWait(a.InstanceId, delegate(BtAdapter c) { return c.IsWinUsb && c.Started && !c.NeedRestart; }, "start on WinUSB");
            }

            // 5. Verify.
            BtAdapter now = WaitForWinUsb(a.InstanceId, 10000);
            if (now == null)
            {
                BtAdapter cur = ReadAdapter(a.InstanceId);
                throw new InvalidOperationException("adapter did not start on WinUSB (" + (cur == null ? "absent" : cur.ToString()) + ")");
            }
            HciLog.Info("[driver] adapter is on WinUSB: " + now);
        }
        catch (Exception e)
        {
            HciLog.Info("[driver] takeover failed: " + e.Message + " -- rolling back now");
            string rb;
            try { rb = Restore(false); }
            catch (Exception r)
            {
                throw new InvalidOperationException("WinUSB takeover failed (" + e.Message + ") AND the rollback failed (" + r.Message
                    + "). Run PodPCProxy.exe --restore-bluetooth as Administrator.");
            }
            throw new InvalidOperationException("WinUSB takeover failed (" + e.Message + "); " + rb);
        }
    }

    delegate bool AdapterTest(BtAdapter a);

    // Software re-plug of the adapter's hub port, then waits (max 20 s) for the adapter to pass the test.
    static void ReplugAndWait(string instanceId, AdapterTest ok, string what)
    {
        string err;
        if (!UsbPort.Cycle(instanceId, out err))
            throw new InvalidOperationException("Windows wanted a restart and re-plugging the USB port failed (" + err + ")");
        var sw = Stopwatch.StartNew();
        BtAdapter c = null;
        while (sw.ElapsedMilliseconds < 20000)
        {
            Thread.Sleep(400);
            c = ReadAdapter(instanceId);
            if (c != null && ok(c)) { HciLog.Info("[driver] re-plugged: " + c); return; }
        }
        throw new InvalidOperationException("after re-plugging, the adapter did not " + what + " (" + (c == null ? "absent" : c.ToString()) + ")");
    }

    // ---------------------------------------------------------------- restore
    // Puts the saved adapter back on its original driver and verifies it. allowNoBackup: also repair a
    // physical Bluetooth radio left on WinUSB / no driver when no backup exists (explicit user action only).
    public static string Restore(bool allowNoBackup)
    {
        string why;
        DriverBackup b = LoadBackup(out why);
        if (b == null)
        {
            if (why != "none") HciLog.Info("[restore] backup " + why);
            if (!allowNoBackup) return "No saved driver backup; nothing to restore";
            return RestoreWithoutBackup();
        }
        string id = b.InstanceId;
        string want = b.WantService;
        BtAdapter cur = ReadAdapter(id);
        if (cur == null)
            throw new InvalidOperationException("The saved Bluetooth adapter " + id + " is not present (unplugged or disabled?). Nothing was changed.");
        if (IsNative(cur, want))
            return "Bluetooth adapter is on its native driver (" + cur.Service + ", " + cur.Inf + ")";
        if (!(cur.IsWinUsb || cur.HasNoDriver || cur.Service.Equals(want, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("The saved adapter now uses driver '" + cur.Service + "', which this tool did not install. Leaving it unchanged.");

        HciLog.Info("[restore] restoring " + id + " to " + want + " / " + b.OriginalInf + " (now: " + cur + ")");
        DetachAndStopRetries(id);
        Thread.Sleep(300);
        try { Pairings.RestoreRemovedDuringSession(); } catch (Exception e) { HciLog.Info("[pairings] restore failed: " + e.Message); }
        var errors = new List<string>();
        BtAdapter ok;

        if (Hurry) return HandBackAtShutdown(id, want);
        // 1. The exact original INF, if it is still in the driver store.
        string orig = OriginalInfPath(b.OriginalInf);
        if (orig != null)
        {
            string section = b.OriginalInfSection;
            ok = TryStep("original INF " + b.OriginalInf, id, want, errors, delegate { return InstallFromInf(id, orig, false, null, section); });
            if (ok != null) return Restored(ok, b);
        }
        if (Hurry) return HandBackAtShutdown(id, want);
        // 2. Windows' best-ranked driver for this hardware.
        ok = TryStep("best PnP driver", id, want, errors, delegate { return InstallBestDriver(id); });
        if (ok != null) return Restored(ok, b);
        // 3. NULL driver first (clears the USBDevice class), then the best driver.
        ok = TryStep("NULL driver + best PnP driver", id, want, errors, delegate
        {
            BtAdapter c = ReadAdapter(id);
            if (c != null && !c.HasNoDriver) InstallNullDriver(id);
            Thread.Sleep(500);
            return InstallBestDriver(id);
        });
        if (ok != null) return Restored(ok, b);
        // 4. pnputil: remove the device node and rescan (Windows reinstalls the best driver).
        string pnputil = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "pnputil.exe");
        HciLog.Info("[restore] trying pnputil /remove-device + /scan-devices");
        ProcResult r1 = ProcRunner.Run(pnputil, "/remove-device \"" + id + "\"", 60000);
        if (!r1.Ok) errors.Add("pnputil /remove-device " + r1.Describe());
        ProcResult r2 = ProcRunner.Run(pnputil, "/scan-devices", 60000);
        if (!r2.Ok) errors.Add("pnputil /scan-devices " + r2.Describe());
        ok = WaitForService(id, want, 20000);
        if (ok != null) return Restored(ok, b);
        if (errors.Any(e => e.Contains("restart")))
            throw new RebootRequiredException("Windows needs a restart to finish restoring the Bluetooth driver (" + string.Join("; ", errors) + ")");
        throw new InvalidOperationException("Could not verify " + want + " on " + id + " after every restore method: " + string.Join("; ", errors));
    }

    delegate bool InstallStep();

    static BtAdapter TryStep(string name, string id, string want, List<string> errors, InstallStep step)
    {
        try
        {
            HciLog.Info("[restore] trying " + name);
            bool reboot = step();
            BtAdapter a = WaitForService(id, want, 12000);
            if (a != null) return a;
            BtAdapter pending = ReadAdapter(id);
            if (reboot || (pending != null && pending.NeedRestart))
            {
                // installed but the old driver is still loaded: re-plug instead of asking for a restart
                string err;
                HciLog.Info("[restore] " + name + " needs the adapter released; re-plugging its USB port");
                if (UsbPort.Cycle(id, out err)) { a = WaitForService(id, want, 20000); if (a != null) return a; }
                else HciLog.Info("[restore] re-plug failed: " + err);
            }
            BtAdapter cur = ReadAdapter(id);
            errors.Add(name + ": " + (reboot ? "Windows asked for a restart; " : "") + "now " + (cur == null ? "absent" : cur.ToString()));
        }
        catch (Exception e) { errors.Add(name + ": " + e.Message); }
        HciLog.Info("[restore] " + errors[errors.Count - 1]);
        return null;
    }

    // Windows is shutting down: hand the adapter back and leave it at that.
    public static volatile bool Hurry;
    // The longest a shutdown ever waits for us. Whatever isn't done by then is repaired at the next start.
    public const int ShutdownLimitMs = 20000;

    // Once a shutdown has begun, Windows refuses driver installs (0xE0000223) but takes 76-96 s to say so. Removing
    // the device and looking for it again needs no install: Windows puts its own driver back in 2-3 s.
    static string HandBackAtShutdown(string id, string want)
    {
        string pnputil = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "pnputil.exe");
        HciLog.Info("[restore] Windows is shutting down: removing the device and scanning, no driver install");
        return HandBack(
            delegate { ProcResult r = ProcRunner.Run(pnputil, "/remove-device \"" + id + "\"", 5000); return r.Ok ? null : r.Describe(); },
            delegate { ProcResult r = ProcRunner.Run(pnputil, "/scan-devices", 4000); return r.Ok ? null : r.Describe(); },
            delegate { return WaitForService(id, want, 4000) != null; });
    }

    // Never throws for an adapter that isn't back yet: the next start finds it on WinUSB and repairs it.
    internal static string HandBack(Func<string> remove, Func<string> scan, Func<bool> back)
    {
        const string Later = "; it will be put right at the next start";
        string e = remove();
        if (e != null) return "Bluetooth adapter not handed back (" + e + ")" + Later;
        e = scan();
        if (back()) return "Bluetooth adapter handed back to Windows for the shutdown";
        return "Bluetooth adapter removed but not started again yet" + (e == null ? "" : " (" + e + ")") + Later;
    }

    public static string ShutdownSelfTest()
    {
        var did = new List<string>();
        Func<string> rm = delegate { did.Add("remove"); return null; }, rmBad = delegate { did.Add("remove"); return "busy"; };
        Func<string> scan = delegate { did.Add("scan"); return null; }, scanBad = delegate { did.Add("scan"); return "timed out"; };
        string s = HandBack(rm, scan, delegate { return true; });
        if (!s.Contains("handed back to Windows") || string.Join(",", did) != "remove,scan") return "FAIL: normal shutdown (" + s + ")";
        did.Clear();
        s = HandBack(rmBad, scan, delegate { return true; });
        if (!s.Contains("busy") || !s.Contains("next start") || string.Join(",", did) != "remove") return "FAIL: device in use (" + s + ")";
        s = HandBack(rm, scanBad, delegate { return true; });
        if (!s.Contains("handed back to Windows")) return "FAIL: slow scan, adapter back (" + s + ")";
        s = HandBack(rm, scanBad, delegate { return false; });
        if (!s.Contains("timed out") || !s.Contains("next start")) return "FAIL: adapter not back (" + s + ")";
        // a wait gives up as soon as the shutdown starts, and only then
        int polls = 0;
        if (!WaitUnlessHurried(delegate { return ++polls == 3; }, 5000, delegate { return false; }) || polls != 3) return "FAIL: normal wait";
        polls = 0;
        if (WaitUnlessHurried(delegate { polls++; return false; }, 60000, delegate { return polls >= 2; }) || polls != 2) return "FAIL: wait went on during a shutdown";
        if (WaitUnlessHurried(delegate { return false; }, 300, delegate { return false; })) return "FAIL: wait without end";
        return "ok";
    }

    static bool WaitUnlessHurried(Func<bool> done, int ms, Func<bool> hurry)
    {
        var sw = Stopwatch.StartNew();
        while (!hurry())
        {
            if (done()) return true;
            if (sw.ElapsedMilliseconds >= ms) return false;
            Thread.Sleep(100);
        }
        return false;
    }

    static void WaitForStatus(System.ServiceProcess.ServiceController sc, System.ServiceProcess.ServiceControllerStatus want)
    {
        if (WaitUnlessHurried(delegate { sc.Refresh(); return sc.Status == want; }, 20000, delegate { return Hurry; })) return;
        throw new InvalidOperationException(Hurry ? "Windows is shutting down" : "still " + sc.Status + " after 20 s");
    }

    // Waits until the adapter works and stays working, resetting it if it fails. False = it still doesn't work.
    public static bool EnsureWorking(string id, string want, Func<bool> keepGoing)
    {
        var c = new AdapterCare();
        c.Read = delegate { return ReadAdapter(id); };
        c.Replug = delegate { string err; return UsbPort.Cycle(id, out err) ? null : err; };
        c.Restart = delegate
        {
            string pnputil = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "pnputil.exe");
            ProcResult r = ProcRunner.Run(pnputil, "/restart-device \"" + id + "\"", 20000);
            return r.Ok ? null : r.Describe();
        };
        c.KeepGoing = keepGoing;
        c.Log = delegate(string s) { HciLog.Info("[adapter] " + s); };
        return c.Run(want);
    }

    static string Restored(BtAdapter a, DriverBackup b)
    {
        try { CleanAndReplug(a.InstanceId, b.WantService, false); }
        catch (Exception e) { HciLog.Info("[restore] cleanup after restore: " + e.Message); }
        bool works = Hurry || EnsureWorking(a.InstanceId, b.WantService, delegate { return !Hurry; });
        RefreshBluetoothService("adapter restored");
        string msg = "Restored native Bluetooth driver for " + a.FriendlyName + " (" + a.Service + ", " + a.Inf + ")";
        if (b.OriginalInf.Length > 0 && !a.Inf.Equals(b.OriginalInf, StringComparison.OrdinalIgnoreCase))
            msg += "; note: original INF was " + b.OriginalInf;
        if (!works && !Hurry) msg += "; but the adapter isn't working yet";
        HciLog.Info("[restore] " + msg);
        return msg;
    }

    // winusb.inf's USB\MS_COMP_VMREDIR section leaves two settings on the device that outlive the driver:
    //   Security "D:P(A;;GA;;;BA)(A;;GA;;;SY)"  - only Administrators/SYSTEM may open it, so after the native
    //       driver is back, apps running as the user can't see the Bluetooth radio (Radios API: "Disabled");
    //   Device Parameters\DeviceInterfaceGUIDs {92EC86E3-...}.
    // Both are removed, then the port is re-plugged: the USB device object keeps the old security until it is
    // created again, which only a (software) re-plug does.
    public const string WinUsbVmRedirSecurity = "D:P(A;;GA;;;BA)(A;;GA;;;SY)";
    public static string CleanAndReplug(string id, string want, bool always)
    {
        var done = new List<string>();
        string sds = DevProps.GetSecuritySds(id);
        if (sds != null && sds.Replace(" ", "").Equals(WinUsbVmRedirSecurity, StringComparison.OrdinalIgnoreCase))
        {
            string r = DevProps.ClearSecurity(id);
            done.Add("removed WinUSB's admin-only device security (" + r + ")");
        }
        using (RegistryKey dp = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\" + id + @"\Device Parameters", true))
        {
            var g = dp == null ? null : dp.GetValue("DeviceInterfaceGUIDs") as string[];
            if (g != null && g.Any(x => x.IndexOf("92EC86E3", StringComparison.OrdinalIgnoreCase) >= 0))
            { dp.DeleteValue("DeviceInterfaceGUIDs", false); done.Add("removed WinUSB's interface GUID"); }
        }
        if (done.Count == 0 && !always) return "no WinUSB leftovers";
        string err;
        if (!UsbPort.Cycle(id, out err)) { done.Add("re-plug failed: " + err); }
        else
        {
            BtAdapter ok = WaitForService(id, want, 20000);
            done.Add(ok != null ? "re-plugged, adapter back on " + ok.Service : "re-plugged, but the adapter has not started yet");
        }
        string msg = string.Join("; ", done);
        HciLog.Info("[restore] " + msg);
        return msg;
    }

    // The Bluetooth Support Service (bthserv, LocalService) learns the radio once. If it last looked while the
    // adapter was unusable to it (gone, on WinUSB, or still carrying WinUSB's admin-only security), Windows'
    // own LE scanning and the Radios API stay broken ("Aborted" / "Disabled") until it is restarted. So it is
    // restarted after every adapter change, along with the dependent services that were running.
    public static void RefreshBluetoothService(string why)
    {
        if (Hurry) return;
        try
        {
            using (var sc = new System.ServiceProcess.ServiceController("bthserv"))
            {
                var deps = sc.DependentServices.Where(d => d.Status == System.ServiceProcess.ServiceControllerStatus.Running)
                             .Select(d => d.ServiceName).ToList();
                if (sc.Status != System.ServiceProcess.ServiceControllerStatus.Stopped)
                {
                    sc.Stop();
                    WaitForStatus(sc, System.ServiceProcess.ServiceControllerStatus.Stopped);
                }
                sc.Start();
                WaitForStatus(sc, System.ServiceProcess.ServiceControllerStatus.Running);
                foreach (string d in deps)
                    try { using (var dc = new System.ServiceProcess.ServiceController(d)) if (dc.Status == System.ServiceProcess.ServiceControllerStatus.Stopped) dc.Start(); }
                    catch (Exception e) { HciLog.Info("[bthserv] could not restart " + d + ": " + e.Message); }
                HciLog.Info("[bthserv] restarted (" + why + ")" + (deps.Count > 0 ? ", with " + string.Join(", ", deps) : ""));
            }
        }
        catch (Exception e) { HciLog.Info("[bthserv] restart failed (" + why + "): " + e.Message); }
    }

    static string OriginalInfPath(string inf)
    {
        if (string.IsNullOrEmpty(inf) || !InfNameRx.IsMatch(inf)) return null;
        if (inf.Equals("winusb.inf", StringComparison.OrdinalIgnoreCase)) return null;
        string p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF", inf);
        return File.Exists(p) ? p : null;
    }

    static string RestoreWithoutBackup()
    {
        List<BtAdapter> radios = EnumerateUsbRadios(null);
        List<BtAdapter> stuck = radios.Where(a => !a.Virtual && !a.IsInterface && (a.IsWinUsb || a.HasNoDriver)).ToList();
        if (stuck.Count == 0)
        {
            BtAdapter p = radios.FirstOrDefault(a => !a.Virtual && !a.IsInterface);
            return p == null ? "No USB Bluetooth radio found; nothing to restore" : "Bluetooth adapter is on its native driver (" + p.Service + ")";
        }
        var msgs = new List<string>();
        foreach (BtAdapter a in stuck)
        {
            string id = a.InstanceId;
            HciLog.Info("[restore] no backup; repairing Bluetooth radio " + a);
            DetachAndStopRetries(id);
            var errors = new List<string>();
            BtAdapter ok = TryStep("best PnP driver", id, null, errors, delegate { return InstallBestDriver(id); });
            if (ok == null)
                ok = TryStep("NULL driver + best PnP driver", id, null, errors, delegate
                {
                    BtAdapter c = ReadAdapter(id);
                    if (c != null && !c.HasNoDriver) InstallNullDriver(id);
                    Thread.Sleep(500);
                    return InstallBestDriver(id);
                });
            if (ok == null) throw new InvalidOperationException("Could not restore " + id + ": " + string.Join("; ", errors));
            msgs.Add("Restored " + ok.FriendlyName + " (" + ok.Service + ", " + ok.Inf + ")");
        }
        return string.Join("; ", msgs);
    }

    // ---------------------------------------------------------------- selective suspend (virtual adapter only)
    // Clears cached USB selective-suspend flags on the usbip-win2 instances of the adapter
    // (HKLM\SYSTEM\CurrentControlSet\Enum\USB\VID_xxxx&PID_yyyy\<child>\Device Parameters), leaving the
    // physical instance(s) untouched. Existing keys only; nothing is created.
    public static void DisableVirtualSelectiveSuspend(string physicalInstanceId)
    {
        ushort vid, pid;
        if (!ParseVidPid(physicalInstanceId, out vid, out pid)) return;
        string parent = @"SYSTEM\CurrentControlSet\Enum\USB\VID_" + vid.ToString("X4") + "&PID_" + pid.ToString("X4");
        string physTail = physicalInstanceId.Substring(physicalInstanceId.LastIndexOf('\\') + 1);
        var presentPhysical = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (BtAdapter a in EnumerateUsbRadios(null))
            if (!a.Virtual) presentPhysical.Add(a.InstanceId.Substring(a.InstanceId.LastIndexOf('\\') + 1));
        try
        {
            using (RegistryKey pk = Registry.LocalMachine.OpenSubKey(parent, false))
            {
                if (pk == null) return;
                foreach (string child in pk.GetSubKeyNames())
                {
                    if (child.Equals(physTail, StringComparison.OrdinalIgnoreCase) || presentPhysical.Contains(child)) continue;
                    try
                    {
                        using (RegistryKey dp = Registry.LocalMachine.OpenSubKey(parent + "\\" + child + "\\Device Parameters", true))
                        {
                            if (dp == null) continue;
                            foreach (string v in new[] { "DeviceSelectiveSuspended", "SelectiveSuspendEnabled", "EnhancedPowerManagementEnabled", "AllowIdleIrpInD3" })
                                dp.SetValue(v, 0, RegistryValueKind.DWord);
                        }
                    }
                    catch { }
                }
            }
        }
        catch { }
    }

    // ---------------------------------------------------------------- usbip-win2
    // Only the protected install locations: a SYSTEM service must not run a usbip.exe found on PATH.
    public static string FindUsbip()
    {
        var c = new List<string>();
        string pf = Environment.GetEnvironmentVariable("ProgramW6432");
        if (string.IsNullOrEmpty(pf)) pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrEmpty(pf)) c.Add(Path.Combine(pf, @"USBip\usbip.exe"));
        c.Add(@"C:\Program Files\USBip\usbip.exe");
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (!string.IsNullOrEmpty(pf86)) c.Add(Path.Combine(pf86, @"USBip\usbip.exe"));
        foreach (string p in c) if (File.Exists(p)) return p;
        return null;
    }

    // 0.0.0.0 when unknown.
    public static Version UsbipVersion(string exe)
    {
        try
        {
            FileVersionInfo v = FileVersionInfo.GetVersionInfo(exe);
            return new Version(v.FileMajorPart, v.FileMinorPart, v.FileBuildPart, v.FilePrivatePart);
        }
        catch { return new Version(0, 0, 0, 0); }
    }

    // >= 0.9.8.0 (or unknown: fail safe) must always attach with --receive-mode low-latency.
    public static bool NeedsLowLatency(Version v)
    {
        if (v == null || v == new Version(0, 0, 0, 0)) return true;
        return v >= LowLatencyFrom;
    }

    public static string AttachArgs(bool lowLatency)
    {
        return "attach --once -r " + UsbipHost + " -b " + UsbipBusId + (lowLatency ? " " + LowLatencyArgs : "");
    }

    // Did usbip reject the receive-mode option (rather than fail for another reason)?
    public static bool ReceiveModeRejected(ProcResult r)
    {
        if (r == null || r.Ok || r.StartError != null || r.TimedOut) return false;
        string t = r.Text.ToLowerInvariant();
        return t.Contains("receive-mode") || t.Contains("low-latency") || t.Contains("not expected")
            || t.Contains("unrecognized") || t.Contains("unknown option") || t.Contains("invalid option")
            || t.Contains("could not be matched");
    }

    // Preflight (runs only "usbip attach --help"): the CLI must advertise --receive-mode when we need it.
    public static string CheckReceiveModeSupport(string exe)
    {
        Version v = UsbipVersion(exe);
        if (!NeedsLowLatency(v)) return null;
        ProcResult r = ProcRunner.Run(exe, "attach --help", 10000);
        if (r.StartError != null || r.TimedOut) return "could not run usbip attach --help (" + r.Describe() + ")";
        if (r.Text.IndexOf("receive-mode", StringComparison.OrdinalIgnoreCase) < 0)
            return "usbip-win2 " + v + " does not list --receive-mode; refusing to attach in the default zero-copy mode (bugcheck risk, usbip-win2#209)";
        return null;
    }

    public static string AdapterUsbId(string instanceId)
    {
        ushort vid, pid;
        if (!ParseVidPid(instanceId, out vid, out pid)) return null;
        return "(" + vid.ToString("x4") + ":" + pid.ToString("x4") + ")";
    }

    // usbip-win2 assigns hub ports dynamically (1..255). Match both the exact exported bus and the radio's
    // VID:PID within one 'usbip port' record. Returns -1 when absent; throws when invalid or ambiguous.
    public static int ParseProxyPort(string listing, string instanceId)
    {
        string id = AdapterUsbId(instanceId);
        if (id == null) throw new InvalidOperationException("Invalid Bluetooth USB instance ID");
        string endpoint = "-> usbip://" + UsbipHost + ":" + UsbipPort + "/" + UsbipBusId;
        int port = -1, found = -1;
        bool matchesId = false;
        foreach (string raw in (listing ?? "").Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith("Port ", StringComparison.Ordinal))
            {
                matchesId = false;
                port = -1;
                string header = line.Substring(5);
                int colon = header.IndexOf(':');
                byte p;
                if (colon > 0 && byte.TryParse(header.Substring(0, colon), NumberStyles.None, CultureInfo.InvariantCulture, out p) && p != 0)
                    port = p;
            }
            else if (line.StartsWith("-> usbip://", StringComparison.Ordinal))
            {
                if (line == endpoint && matchesId)
                {
                    if (port < 0) throw new InvalidOperationException("Invalid USB/IP proxy port number");
                    if (found >= 0) throw new InvalidOperationException("Ambiguous USB/IP proxy ports, refusing to detach");
                    found = port;
                }
                port = -1;
                matchesId = false;
            }
            else
            {
                string[] parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 0 && parts[parts.Length - 1].Equals(id, StringComparison.OrdinalIgnoreCase)) matchesId = true;
            }
        }
        return found;
    }

    // Detaches only our own virtual adapter, then cancels usbip-win2's automatic re-attach attempts.
    // Never throws: a USB/IP problem must not block driver recovery.
    public static void DetachAndStopRetries(string instanceId)
    {
        string exe = FindUsbip();
        if (exe == null) return;
        try
        {
            DetachOnce(exe, instanceId);
            // After an attach, usbip-win2 retries lost connections by itself (--once only covers the first
            // attach). Cancel those so nothing re-imports the adapter behind our back.
            ProcResult s = ProcRunner.Run(exe, "attach -r " + UsbipHost + " -b " + UsbipBusId + " --stop", 10000);
            if (!s.Ok) HciLog.Info("[usbip] stop retries: " + s.Describe() + " (ignored)");
            DetachOnce(exe, instanceId);
        }
        catch (Exception e) { HciLog.Info("[usbip] detach warning: " + e.Message); }
    }

    static void DetachOnce(string exe, string instanceId)
    {
        ProcResult r = ProcRunner.Run(exe, "port", 10000);
        if (!r.Ok) { HciLog.Info("[usbip] port listing failed: " + r.Describe()); return; }
        int port;
        try { port = ParseProxyPort(r.StdOut, instanceId); }
        catch (Exception e) { HciLog.Info("[usbip] " + e.Message); return; }
        if (port < 1) return;
        ProcResult d = ProcRunner.Run(exe, "detach -p " + port.ToString(CultureInfo.InvariantCulture), 15000);
        HciLog.Info("[usbip] detach port " + port + ": " + (d.Ok ? "ok" : d.Describe()));
    }

    // Pure-function self-test of the USB/IP port parser (same cases as the Rust tests) and the
    // receive-mode version gate.
    public static string SelfTest()
    {
        const string radio = @"USB\VID_2C7C&PID_0130\example";
        string record = "Port 08: device in use at Full Speed(12Mbps)\r\n" +
                        "       Quectel Wireless Solutions Co., Ltd. : unknown product (2c7c:0130)\r\n" +
                        "         -> usbip://127.0.0.1:3240/1-1\r\n" +
                        "         -> remote bus/dev: 001/001\r\n";
        string unrelated = (record.Replace("127.0.0.1", "127.0.0.10") + record.Replace("3240", "3241")
                          + record.Replace("1-1", "1-10") + record.Replace("0130", "0131")).Replace("08:", "01:");
        try
        {
            if (ParseProxyPort(unrelated, radio) != -1) return "FAIL: matched an unrelated record";
            if (ParseProxyPort(unrelated + record, radio) != 8) return "FAIL: missed the matching record";
            if (ParseProxyPort("Imported USB devices\r\n", radio) != -1) return "FAIL: empty listing";
        }
        catch (Exception e) { return "FAIL: " + e.Message; }
        foreach (string bad in new[] { "0", "256", "malformed" })
        {
            bool threw = false;
            try { ParseProxyPort(record.Replace("08:", bad + ":"), radio); } catch { threw = true; }
            if (!threw) return "FAIL: accepted port '" + bad + "'";
        }
        bool amb = false;
        try { ParseProxyPort(record + record, radio); } catch { amb = true; }
        if (!amb) return "FAIL: accepted ambiguous ports";
        bool badId = false;
        try { ParseProxyPort(record, "not a USB ID"); } catch { badId = true; }
        if (!badId) return "FAIL: accepted a bad instance ID";
        if (!NeedsLowLatency(new Version(0, 9, 8, 0)) || !NeedsLowLatency(new Version(0, 9, 9, 1)) || NeedsLowLatency(new Version(0, 9, 7, 6))
            || !NeedsLowLatency(new Version(0, 0, 0, 0)))
            return "FAIL: receive-mode version gate";
        if (!AttachArgs(true).EndsWith(" --receive-mode low-latency")) return "FAIL: attach args";
        var rej = new ProcResult();
        rej.ExitCode = 1;
        rej.StdErr = "The following argument was not expected: --receive-mode";
        if (!ReceiveModeRejected(rej)) return "FAIL: receive-mode rejection not detected";
        return "ok";
    }
}

// ---------------------------------------------------------------- bounded process execution
public static class ProcRunner
{
    // Runs a utility with a hard timeout, draining stdout/stderr while waiting (a full pipe must never
    // block driver recovery). Kills the process on timeout.
    public static ProcResult Run(string exe, string args, int timeoutMs)
    {
        var res = new ProcResult();
        Process p = null;
        try
        {
            var psi = new ProcessStartInfo(exe, args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.RedirectStandardInput = true;
            psi.WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.System);
            p = Process.Start(psi);
            try { p.StandardInput.Close(); } catch { }
            var o = p.StandardOutput.ReadToEndAsync();
            var e = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs))
            {
                res.TimedOut = true;
                try { p.Kill(); } catch { }
                try { p.WaitForExit(3000); } catch { }
            }
            else
            {
                try { res.ExitCode = p.ExitCode; } catch { }
            }
            try { if (o.Wait(2000)) res.StdOut = o.Result ?? ""; } catch { }
            try { if (e.Wait(2000)) res.StdErr = e.Result ?? ""; } catch { }
        }
        catch (Exception ex) { res.StartError = ex.Message; }
        finally { if (p != null) { try { p.Dispose(); } catch { } } }
        return res;
    }
}

// ---------------------------------------------------------------- AirPods audio (KS), from PodPC.cs
// Disconnects the AirPods' Bluetooth audio cleanly (KSPROPSETID_BtAudio {7FA06C40-...}, id 1) so the audio
// stack lets go of the Bluetooth handles before the driver switch.
public static class BtAudio
{
    [StructLayout(LayoutKind.Sequential)] struct DEVPROPKEY { public Guid fmtid; public uint pid; }
    [StructLayout(LayoutKind.Sequential)] struct KSPROPERTY { public Guid Set; public int Id; public int Flags; }
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Locate_DevNodeW(out uint inst, string id, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_DevNode_PropertyW(uint inst, ref DEVPROPKEY key, out uint type, byte[] buf, ref uint size, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_ID_List_SizeW(out uint len, string filter, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_ID_ListW(string filter, char[] buf, uint len, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_Interface_List_SizeW(out uint len, ref Guid cls, string devid, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_Interface_ListW(ref Guid cls, string devid, char[] buf, uint len, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_Interface_PropertyW(string iface, ref DEVPROPKEY key, out uint type, byte[] buf, ref uint size, uint flags);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr tmpl);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(IntPtr h, uint code, ref KSPROPERTY inBuf, int inLen, IntPtr outBuf, int outLen, out int ret, IntPtr ov);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

    static uint FindDevNode(string mac)
    {
        uint len;
        if (CM_Get_Device_ID_List_SizeW(out len, "BTHENUM", 1) != 0) return 0;
        var buf = new char[len];
        if (CM_Get_Device_ID_ListW("BTHENUM", buf, len, 1) != 0) return 0;
        foreach (var id in new string(buf).Split('\0'))
            if (id.StartsWith("BTHENUM\\DEV_" + mac, StringComparison.OrdinalIgnoreCase))
            {
                uint inst;
                if (CM_Locate_DevNodeW(out inst, id, 0) == 0) return inst;
            }
        return 0;
    }

    static Guid ContainerId(uint inst)
    {
        var k = new DEVPROPKEY { fmtid = new Guid("8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C"), pid = 2 };
        uint type, size = 512;
        var b = new byte[512];
        if (CM_Get_DevNode_PropertyW(inst, ref k, out type, b, ref size, 0) != 0) return Guid.Empty;
        var g = new byte[16];
        Array.Copy(b, g, 16);
        return new Guid(g);
    }

    static List<string> FindBtFilters(string mac, Guid container)
    {
        var res = new List<string>();
        var cls = new Guid("6994AD04-93EF-11D0-A3CC-00A0C9223196");   // KSCATEGORY_AUDIO
        uint len;
        if (CM_Get_Device_Interface_List_SizeW(out len, ref cls, null, 0) != 0 || len < 2) return res;
        var buf = new char[len];
        if (CM_Get_Device_Interface_ListW(ref cls, null, buf, len, 0) != 0) return res;
        foreach (var path in new string(buf).Split('\0'))
        {
            string low = path.ToLowerInvariant();
            if (!(low.Contains("bthenum#") || low.Contains("bthhfenum#") || low.Contains("bthleenum#"))) continue;
            bool mine = mac != "" && path.ToUpperInvariant().Contains(mac);
            if (!mine && container != Guid.Empty)
            {
                var k = new DEVPROPKEY { fmtid = new Guid("78C34FC8-104A-4ACA-9EA4-524D52996E57"), pid = 256 };
                uint type, size = 1024;
                var b = new byte[1024];
                if (CM_Get_Device_Interface_PropertyW(path, ref k, out type, b, ref size, 0) == 0)
                {
                    string inst = Encoding.Unicode.GetString(b, 0, (int)size).TrimEnd('\0');
                    uint dn;
                    if (CM_Locate_DevNodeW(out dn, inst, 0) == 0) mine = ContainerId(dn) == container;
                }
            }
            if (!mine) continue;
            if (low.Contains("bthenum#") && low.Contains("{0000110b-") && !low.EndsWith("\\src")) continue;
            res.Add(path);
        }
        return res;
    }

    static string Ks(string path)
    {
        IntPtr h = CreateFileW(path, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (h == new IntPtr(-1)) return "open error " + Marshal.GetLastWin32Error();
        var p = new KSPROPERTY { Set = new Guid("7FA06C40-B8F6-4C7E-8556-E8C33A12E54D"), Id = 1, Flags = 1 };   // disconnect, SET
        int ret;
        bool ok = DeviceIoControl(h, 0x002F0003, ref p, Marshal.SizeOf(p), IntPtr.Zero, 0, out ret, IntPtr.Zero);
        int err = Marshal.GetLastWin32Error();
        CloseHandle(h);
        return ok ? "ok" : "ioctl error " + err;
    }

    public static string Disconnect(ulong address)
    {
        if (address == 0) return "no AirPods address";
        string mac = address.ToString("X12");
        uint dn = FindDevNode(mac);
        List<string> paths = FindBtFilters(mac, dn != 0 ? ContainerId(dn) : Guid.Empty);
        if (paths.Count == 0) return "no Bluetooth audio filter (audio not connected)";
        int ok = 0;
        string last = "";
        foreach (var p in paths) { string r = Ks(p); if (r == "ok") ok++; else last = r; }
        return ok > 0 ? "ok (" + ok + "/" + paths.Count + " filters)" : last;
    }
}

// ---------------------------------------------------------------- SetupAPI / cfgmgr32 plumbing
sealed class DrvNode
{
    public byte[] Raw;                 // the SP_DRVINFO_DATA_V2_W bytes
    public string HardwareId = "";
    public string Description = "";
    public string Section = "";
    public string Inf = "";

    public static DrvNode FromBuffer(IntPtr p)
    {
        var n = new DrvNode();
        n.Raw = new byte[DsNative.DrvInfoSize];
        Marshal.Copy(p, n.Raw, 0, n.Raw.Length);
        var d = (DsNative.SP_DRVINFO_DATA_V2)Marshal.PtrToStructure(p, typeof(DsNative.SP_DRVINFO_DATA_V2));
        n.Description = d.Description ?? "";
        return n;
    }

    public IntPtr ToBuffer()
    {
        IntPtr p = Marshal.AllocHGlobal(Raw.Length);
        Marshal.Copy(Raw, 0, p, Raw.Length);
        return p;
    }
}

sealed class DevSet : IDisposable
{
    public IntPtr Set = DsNative.INVALID;
    public IntPtr Dev = IntPtr.Zero;

    public static DevSet Open(string instanceId)
    {
        var ds = new DevSet();
        ds.Set = DsNative.SetupDiCreateDeviceInfoList(IntPtr.Zero, IntPtr.Zero);
        if (ds.Set == DsNative.INVALID) throw DsNative.Err("SetupDiCreateDeviceInfoList");
        ds.Dev = DsNative.AllocDevInfo();
        if (!DsNative.SetupDiOpenDeviceInfoW(ds.Set, instanceId, IntPtr.Zero, 0, ds.Dev))
        {
            Exception e = DsNative.Err("SetupDiOpenDeviceInfo(" + instanceId + ")");
            ds.Dispose();
            throw e;
        }
        return ds;
    }

    public void Dispose()
    {
        if (Dev != IntPtr.Zero) { Marshal.FreeHGlobal(Dev); Dev = IntPtr.Zero; }
        if (Set != DsNative.INVALID) { DsNative.SetupDiDestroyDeviceInfoList(Set); Set = DsNative.INVALID; }
    }
}

static class DsNative
{
    public static readonly IntPtr INVALID = new IntPtr(-1);
    public const uint DIGCF_PRESENT = 0x2, DIGCF_ALLCLASSES = 0x4;
    public const uint SPDRP_DEVICEDESC = 0x0, SPDRP_HARDWAREID = 0x1, SPDRP_COMPATIBLEIDS = 0x2, SPDRP_SERVICE = 0x4, SPDRP_FRIENDLYNAME = 0xC;
    public const uint DI_ENUMSINGLEINF = 0x00010000, DI_FLAGSEX_ALLOWEXCLUDEDDRVS = 0x00000800;
    public const uint SPDIT_CLASSDRIVER = 1, SPDIT_COMPATDRIVER = 2;
    public const uint DIIDFLAG_INSTALLNULLDRIVER = 0x4;
    public const uint DN_STARTED = 0x8, DN_HAS_PROBLEM = 0x400;
    public const uint MOVEFILE_REPLACE_EXISTING = 0x1, MOVEFILE_WRITE_THROUGH = 0x8;

    [StructLayout(LayoutKind.Sequential)]
    public struct SP_DEVINFO_DATA { public uint cbSize; public Guid ClassGuid; public uint DevInst; public IntPtr Reserved; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct SP_DEVINSTALL_PARAMS
    {
        public uint cbSize, Flags, FlagsEx;
        public IntPtr hwndParent, InstallMsgHandler, InstallMsgHandlerContext, FileQueue, ClassInstallReserved;
        public uint Reserved;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DriverPath;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct SP_DRVINFO_DATA_V2
    {
        public uint cbSize, DriverType;
        public IntPtr Reserved;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Description;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string MfgName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string ProviderName;
        public uint DateLow, DateHigh;
        public ulong DriverVersion;
    }

    // Fixed part of SP_DRVINFO_DETAIL_DATA_W; HardwareID is a variable-length multi-sz at the end.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct SP_DRVINFO_DETAIL_HDR
    {
        public uint cbSize, InfDateLow, InfDateHigh, CompatIDsOffset, CompatIDsLength;
        public IntPtr Reserved;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string SectionName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string InfFileName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string DrvDescription;
        public char HardwareID;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DEVPROPKEY { public Guid fmtid; public uint pid; }

    public static readonly int DevInfoSize = Marshal.SizeOf(typeof(SP_DEVINFO_DATA));
    public static readonly int DevInstOffset = (int)Marshal.OffsetOf(typeof(SP_DEVINFO_DATA), "DevInst");
    public static readonly int ClassGuidOffset = (int)Marshal.OffsetOf(typeof(SP_DEVINFO_DATA), "ClassGuid");
    public static readonly int DrvInfoSize = Marshal.SizeOf(typeof(SP_DRVINFO_DATA_V2));
    public static readonly int DetailSize = Marshal.SizeOf(typeof(SP_DRVINFO_DETAIL_HDR));
    static readonly int DetailHwOffset = (int)Marshal.OffsetOf(typeof(SP_DRVINFO_DETAIL_HDR), "HardwareID");
    static readonly int DetailSectionOffset = (int)Marshal.OffsetOf(typeof(SP_DRVINFO_DETAIL_HDR), "SectionName");
    static readonly int DetailInfOffset = (int)Marshal.OffsetOf(typeof(SP_DRVINFO_DETAIL_HDR), "InfFileName");

    static readonly Guid DriverPkeyFmt = new Guid("a8b865dd-2e3d-4094-ad97-e593a70c75d6");   // DEVPKEY_Device_Driver*

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr SetupDiGetClassDevsW(IntPtr classGuid, string enumerator, IntPtr hwnd, uint flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    public static extern IntPtr SetupDiCreateDeviceInfoList(IntPtr classGuid, IntPtr hwnd);
    [DllImport("setupapi.dll", SetLastError = true)]
    public static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("setupapi.dll", SetLastError = true)]
    public static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint idx, IntPtr dev);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool SetupDiOpenDeviceInfoW(IntPtr set, string instanceId, IntPtr hwnd, uint flags, IntPtr dev);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool SetupDiGetDeviceInstanceIdW(IntPtr set, IntPtr dev, StringBuilder buf, int size, out int req);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool SetupDiGetDeviceRegistryPropertyW(IntPtr set, IntPtr dev, uint prop, out uint regType, byte[] buf, uint size, out uint req);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool SetupDiGetDevicePropertyW(IntPtr set, IntPtr dev, ref DEVPROPKEY key, out uint type, byte[] buf, uint size, out uint req, uint flags);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool SetupDiGetDeviceInstallParamsW(IntPtr set, IntPtr dev, ref SP_DEVINSTALL_PARAMS p);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool SetupDiSetDeviceInstallParamsW(IntPtr set, IntPtr dev, ref SP_DEVINSTALL_PARAMS p);
    [DllImport("setupapi.dll", SetLastError = true)]
    public static extern bool SetupDiBuildDriverInfoList(IntPtr set, IntPtr dev, uint type);
    [DllImport("setupapi.dll", SetLastError = true)]
    public static extern bool SetupDiDestroyDriverInfoList(IntPtr set, IntPtr dev, uint type);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool SetupDiEnumDriverInfoW(IntPtr set, IntPtr dev, uint type, uint idx, IntPtr drv);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool SetupDiGetDriverInfoDetailW(IntPtr set, IntPtr dev, IntPtr drv, IntPtr detail, uint size, out uint req);
    [DllImport("setupapi.dll", SetLastError = true)]
    public static extern bool SetupDiSelectBestCompatDrv(IntPtr set, IntPtr dev);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool SetupDiGetSelectedDriverW(IntPtr set, IntPtr dev, IntPtr drv);
    [DllImport("newdev.dll", SetLastError = true)]
    public static extern bool DiInstallDevice(IntPtr hwnd, IntPtr set, IntPtr dev, IntPtr drv, uint flags, out int needReboot);
    [DllImport("cfgmgr32.dll")]
    public static extern int CM_Get_DevNode_Status(out uint status, out uint problem, uint devInst, uint flags);
    [DllImport("cfgmgr32.dll")]
    static extern int CM_Get_Parent(out uint parent, uint devInst, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Get_Device_IDW(uint devInst, char[] buf, int len, uint flags);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool MoveFileExW(string from, string to, uint flags);

    public static Exception Err(string what)
    {
        int e = Marshal.GetLastWin32Error();
        return new InvalidOperationException(what + " failed: " + new System.ComponentModel.Win32Exception(e).Message + " (0x" + e.ToString("X8") + ")");
    }

    public static IntPtr AllocDevInfo()
    {
        IntPtr p = Marshal.AllocHGlobal(DevInfoSize);
        ResetDevInfo(p);
        return p;
    }

    public static void ResetDevInfo(IntPtr p)
    {
        for (int i = 0; i < DevInfoSize; i++) Marshal.WriteByte(p, i, 0);
        Marshal.WriteInt32(p, 0, DevInfoSize);
    }

    public static void ResetDrvInfo(IntPtr p)
    {
        for (int i = 0; i < DrvInfoSize; i++) Marshal.WriteByte(p, i, 0);
        Marshal.WriteInt32(p, 0, DrvInfoSize);
    }

    public static SP_DEVINSTALL_PARAMS NewInstallParams()
    {
        var p = new SP_DEVINSTALL_PARAMS();
        p.cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVINSTALL_PARAMS));
        p.DriverPath = "";
        return p;
    }

    public static string InstanceIdOf(IntPtr set, IntPtr dev)
    {
        var sb = new StringBuilder(1024);
        int req;
        return SetupDiGetDeviceInstanceIdW(set, dev, sb, sb.Capacity, out req) ? sb.ToString() : null;
    }

    static byte[] RegRaw(IntPtr set, IntPtr dev, uint prop)
    {
        uint type, req;
        var buf = new byte[4096];
        if (!SetupDiGetDeviceRegistryPropertyW(set, dev, prop, out type, buf, (uint)buf.Length, out req)) return null;
        var r = new byte[Math.Min(req, (uint)buf.Length)];
        Array.Copy(buf, r, r.Length);
        return r;
    }

    public static string RegString(IntPtr set, IntPtr dev, uint prop)
    {
        byte[] b = RegRaw(set, dev, prop);
        if (b == null) return "";
        string s = Encoding.Unicode.GetString(b);
        int z = s.IndexOf('\0');
        return (z >= 0 ? s.Substring(0, z) : s).Trim();
    }

    public static List<string> RegMulti(IntPtr set, IntPtr dev, uint prop)
    {
        byte[] b = RegRaw(set, dev, prop);
        if (b == null) return new List<string>();
        return Encoding.Unicode.GetString(b).Split('\0').Where(s => s.Length > 0).ToList();
    }

    static string PropString(IntPtr set, IntPtr dev, uint pid)
    {
        var key = new DEVPROPKEY { fmtid = DriverPkeyFmt, pid = pid };
        uint type, req;
        var buf = new byte[2048];
        if (!SetupDiGetDevicePropertyW(set, dev, ref key, out type, buf, (uint)buf.Length, out req, 0)) return "";
        if (type != 0x12) return "";   // DEVPROP_TYPE_STRING
        return Encoding.Unicode.GetString(buf, 0, (int)Math.Min(req, (uint)buf.Length)).TrimEnd('\0').Trim();
    }

    static string DevIdOf(uint devInst)
    {
        var buf = new char[512];
        if (CM_Get_Device_IDW(devInst, buf, buf.Length, 0) != 0) return null;
        string s = new string(buf);
        int z = s.IndexOf('\0');
        return z >= 0 ? s.Substring(0, z) : s;
    }

    // A device is physical when its ancestry reaches the root through ROOT\ACPI_HAL (real hardware);
    // usbip-win2's virtual host controller is a software (ROOT\..., SWD\...) device. Unknown = virtual,
    // so a failed walk can only make us refuse, never pick the wrong device.
    static bool IsVirtual(uint devInst, out string chain)
    {
        var ids = new List<string>();
        uint cur = devInst;
        for (int i = 0; i < 32; i++)
        {
            uint parent;
            if (CM_Get_Parent(out parent, cur, 0) != 0) break;
            string pid = DevIdOf(parent);
            if (pid == null) break;
            ids.Add(pid);
            cur = parent;
        }
        chain = string.Join(" < ", ids);
        if (ids.Count < 2 || !ids[ids.Count - 1].Equals(@"HTREE\ROOT\0", StringComparison.OrdinalIgnoreCase)) return true;
        if (ids.Any(x => x.IndexOf("USBIP", StringComparison.OrdinalIgnoreCase) >= 0)) return true;
        return !ids[ids.Count - 2].StartsWith(@"ROOT\ACPI_HAL\", StringComparison.OrdinalIgnoreCase);
    }

    public static BtAdapter Describe(IntPtr set, IntPtr dev, string id)
    {
        var a = new BtAdapter();
        a.InstanceId = id;
        List<string> hw = RegMulti(set, dev, SPDRP_HARDWAREID);
        a.HardwareId = hw.Count > 0 ? hw[0] : id;
        a.FriendlyName = RegString(set, dev, SPDRP_FRIENDLYNAME);
        if (a.FriendlyName.Length == 0) a.FriendlyName = RegString(set, dev, SPDRP_DEVICEDESC);
        if (a.FriendlyName.Length == 0) a.FriendlyName = "USB Bluetooth adapter";
        a.Service = RegString(set, dev, SPDRP_SERVICE);
        a.Inf = PropString(set, dev, 5);           // DEVPKEY_Device_DriverInfPath
        a.InfSection = PropString(set, dev, 6);    // DEVPKEY_Device_DriverInfSection
        a.Provider = PropString(set, dev, 9);      // DEVPKEY_Device_DriverProvider
        a.DriverVersion = PropString(set, dev, 3); // DEVPKEY_Device_DriverVersion
        var g = new byte[16];
        Marshal.Copy(new IntPtr(dev.ToInt64() + ClassGuidOffset), g, 0, 16);
        a.ClassGuid = new Guid(g);
        a.DevInst = (uint)Marshal.ReadInt32(dev, DevInstOffset);
        uint st, pr;
        if (CM_Get_DevNode_Status(out st, out pr, a.DevInst, 0) == 0)
        {
            a.Started = (st & DN_STARTED) != 0;
            a.HasProblem = (st & DN_HAS_PROBLEM) != 0;
            a.Problem = pr;
            a.NeedRestart = (st & 0x00000100) != 0;
        }
        string chain;
        a.Virtual = IsVirtual(a.DevInst, out chain);
        a.ParentChain = chain;
        a.IsInterface = id.IndexOf("&MI_", StringComparison.OrdinalIgnoreCase) >= 0;
        return a;
    }

    public static List<DrvNode> EnumNodes(IntPtr set, IntPtr dev, uint type)
    {
        var res = new List<DrvNode>();
        IntPtr drv = Marshal.AllocHGlobal(DrvInfoSize);
        int detailBytes = 16384;
        IntPtr detail = Marshal.AllocHGlobal(detailBytes);
        try
        {
            for (uint i = 0; ; i++)
            {
                ResetDrvInfo(drv);
                if (!SetupDiEnumDriverInfoW(set, dev, type, i, drv)) break;
                DrvNode n = DrvNode.FromBuffer(drv);
                for (int k = 0; k < DetailSize; k++) Marshal.WriteByte(detail, k, 0);
                Marshal.WriteInt32(detail, 0, DetailSize);
                uint req;
                bool ok = SetupDiGetDriverInfoDetailW(set, dev, drv, detail, (uint)detailBytes, out req);
                if (ok || Marshal.GetLastWin32Error() == 122)
                {
                    n.HardwareId = (Marshal.PtrToStringUni(new IntPtr(detail.ToInt64() + DetailHwOffset)) ?? "").Trim();
                    n.Section = (Marshal.PtrToStringUni(new IntPtr(detail.ToInt64() + DetailSectionOffset)) ?? "").Trim();
                    n.Inf = (Marshal.PtrToStringUni(new IntPtr(detail.ToInt64() + DetailInfOffset)) ?? "").Trim();
                }
                res.Add(n);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(drv);
            Marshal.FreeHGlobal(detail);
        }
        return res;
    }
}


// Software re-plug of one USB device: IOCTL_USB_HUB_CYCLE_PORT on its parent hub. Windows surprise-removes the
// device (every open handle is invalidated) and enumerates it again, as if it had been unplugged and plugged in.
static class UsbPort
{
    static readonly Guid HubInterface = new Guid("f18a0e88-c30c-11d0-8815-00a0c906bed8");   // GUID_DEVINTERFACE_USB_HUB
    const uint IOCTL_USB_HUB_CYCLE_PORT = 0x00220444;
    const uint CM_DRP_ADDRESS = 0x1D;

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Locate_DevNodeW(out uint inst, string id, uint flags);
    [DllImport("cfgmgr32.dll")] static extern int CM_Get_Parent(out uint parent, uint inst, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_IDW(uint inst, char[] buf, int len, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_DevNode_Registry_PropertyW(uint inst, uint prop, out uint type, ref uint buf, ref uint len, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_Interface_List_SizeW(out uint len, ref Guid cls, string devid, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_Interface_ListW(ref Guid cls, string devid, char[] buf, uint len, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr tmpl);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(IntPtr h, uint code, uint[] inBuf, int inLen, uint[] outBuf, int outLen, out int ret, IntPtr ov);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

    public static bool Cycle(string instanceId, out string error)
    {
        error = null;
        uint dev, hub;
        if (instanceId.IndexOf("&MI_", StringComparison.OrdinalIgnoreCase) >= 0) { error = "composite device function"; return false; }
        if (CM_Locate_DevNodeW(out dev, instanceId, 0) != 0) { error = "adapter not present"; return false; }
        if (CM_Get_Parent(out hub, dev, 0) != 0) { error = "no parent hub"; return false; }
        uint port = 0, len = 4, type;
        if (CM_Get_DevNode_Registry_PropertyW(dev, CM_DRP_ADDRESS, out type, ref port, ref len, 0) != 0 || port == 0) { error = "hub port unknown"; return false; }
        var idb = new char[400];
        if (CM_Get_Device_IDW(hub, idb, idb.Length, 0) != 0) { error = "hub id unknown"; return false; }
        string hubId = new string(idb).TrimEnd('\0');
        if (!hubId.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase)) { error = "parent is not a USB hub (" + hubId + ")"; return false; }
        Guid g = HubInterface; uint n;
        if (CM_Get_Device_Interface_List_SizeW(out n, ref g, hubId, 0) != 0 || n < 2) { error = "hub interface not found"; return false; }
        var buf = new char[n];
        if (CM_Get_Device_Interface_ListW(ref g, hubId, buf, n, 0) != 0) { error = "hub interface list failed"; return false; }
        foreach (string path in new string(buf).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries))
        {
            IntPtr h = CreateFileW(path, 0x40000000 /* GENERIC_WRITE */, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (h == new IntPtr(-1)) { error = "open hub: Win32 " + Marshal.GetLastWin32Error(); continue; }
            try
            {
                var io = new uint[] { port, 0 };   // USB_CYCLE_PORT_PARAMS { ConnectionIndex, StatusReturned }
                int ret;
                bool ok = DeviceIoControl(h, IOCTL_USB_HUB_CYCLE_PORT, io, 8, io, 8, out ret, IntPtr.Zero);
                HciLog.Info("[driver] cycle port " + port + " on " + hubId + ": " + (ok ? "ok" : "Win32 " + Marshal.GetLastWin32Error()));
                if (ok) { error = null; return true; }
                error = "cycle port: Win32 " + Marshal.GetLastWin32Error();
            }
            finally { CloseHandle(h); }
        }
        return false;
    }
}


// Device security property (SPDRP_SECURITY_SDS) via SetupAPI.
static class DevProps
{
    [StructLayout(LayoutKind.Sequential)] struct SP_DEVINFO_DATA { public uint cbSize; public Guid ClassGuid; public uint DevInst; public IntPtr Reserved; }
    [DllImport("setupapi.dll", SetLastError = true)] static extern IntPtr SetupDiCreateDeviceInfoList(IntPtr g, IntPtr h);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool SetupDiOpenDeviceInfoW(IntPtr set, string id, IntPtr h, uint f, ref SP_DEVINFO_DATA d);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool SetupDiGetDeviceRegistryPropertyW(IntPtr set, ref SP_DEVINFO_DATA d, uint prop, out uint type, byte[] buf, uint size, out uint need);
    [DllImport("setupapi.dll", SetLastError = true)] static extern bool SetupDiSetDeviceRegistryPropertyW(IntPtr set, ref SP_DEVINFO_DATA d, uint prop, byte[] buf, uint len);
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    const uint SPDRP_SECURITY_SDS = 0x18;

    static T With<T>(string id, Func<IntPtr, SP_DEVINFO_DATA, T> f, T fail)
    {
        IntPtr set = SetupDiCreateDeviceInfoList(IntPtr.Zero, IntPtr.Zero);
        if (set == new IntPtr(-1)) return fail;
        try
        {
            var d = new SP_DEVINFO_DATA(); d.cbSize = (uint)Marshal.SizeOf(d);
            if (!SetupDiOpenDeviceInfoW(set, id, IntPtr.Zero, 0, ref d)) return fail;
            return f(set, d);
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    public static string GetSecuritySds(string id)
    {
        return With(id, (set, d) =>
        {
            uint type, need; var buf = new byte[1024];
            if (!SetupDiGetDeviceRegistryPropertyW(set, ref d, SPDRP_SECURITY_SDS, out type, buf, (uint)buf.Length, out need)) return null;
            return Encoding.Unicode.GetString(buf, 0, (int)need).TrimEnd('\0');
        }, null);
    }

    public static string ClearSecurity(string id)
    {
        return With(id, (set, d) =>
            SetupDiSetDeviceRegistryPropertyW(set, ref d, SPDRP_SECURITY_SDS, null, 0) ? "ok" : "error " + Marshal.GetLastWin32Error(), "not found");
    }
}
