// PodPCSetup.exe: one-click installer and uninstaller for PodPC.
//
// Built by build-setup.cmd with the C# compiler that ships with Windows. It installs the files it finds next to
// it. The download people get is a standard Inno Setup package (podpc.iss) that unpacks those files to a
// temporary folder, runs this, and passes its exit code on.
//
// What it does, and where:
//   Always, as you (no admin):
//     - copies PodPC.exe and hfp.exe to %USERPROFILE%\.airpods-autoswitch\app (the same place
//       install-startup.ps1 used, so existing settings are kept on upgrade)
//     - Start menu shortcut, optional "start when I sign in" shortcut
//     - an entry in Settings > Apps > Installed apps, for uninstalling
//   Only when you tick an option that needs it, after one UAC prompt (the setup re-runs itself elevated):
//     - "AirPods microphone for calls": hfp.exe copied to C:\Program Files\PodPC and two on-demand
//       scheduled tasks (\PodPC\HandsFree On/Off) that run it for you with admin rights. The exe they
//       run lives in Program Files, which normal programs cannot change.
//     - "Mac-style hand-over": installs usbip-win2 with winget if it is missing, then installs the
//       PodPCProxy service from C:\Program Files\PodPC (PodPCProxy.exe --install-service).
//
// Uninstall (Settings > Apps, or PodPCSetup.exe --uninstall) reverses all of it. The service's own
// uninstaller restores the original Bluetooth driver first. usbip-win2 is left installed: it is someone
// else's software and may be used by other things.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Management;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("PodPC Setup")]
[assembly: AssemblyProduct("PodPC")]
[assembly: AssemblyCompany("jallkay")]
[assembly: AssemblyDescription("Open source: https://github.com/jallkay/PodPC")]
[assembly: AssemblyCopyright("MIT License")]
[assembly: AssemblyVersion("0.14.3.0")]

static class SetupInfo
{
    public const string Version = "0.14.3";
    public const string Product = "PodPC";
    public const string Publisher = "jallkay";
    public const string Url = "https://github.com/jallkay/PodPC";
    public const string ServiceName = "PodPCProxy";
    public const string HfpTaskOn = @"\PodPC\HandsFree On";
    public const string HfpTaskOff = @"\PodPC\HandsFree Off";
    public const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\PodPC";

    public static string AppDir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), @".airpods-autoswitch\app"); } }
    public static string AppExe { get { return Path.Combine(AppDir, "PodPC.exe"); } }
    public static string SetupCopy { get { return Path.Combine(AppDir, "PodPCSetup.exe"); } }
    public static string StartupLink { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "PodPC.lnk"); } }
    public static string StartMenuLink { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "PodPC.lnk"); } }

    public static string ProgramFilesDir
    {
        get
        {
            string pf = Environment.GetEnvironmentVariable("ProgramW6432");
            if (string.IsNullOrEmpty(pf)) pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            return Path.Combine(pf, "PodPC");
        }
    }
    public static string AdminLog { get { return Path.Combine(ProgramFilesDir, "setup-admin.log"); } }

    // Before December 2026 the project was called AirPodsBar. Setup removes the old pieces when it finds them.
    public const string OldServiceName = "AirPodsBarHci";
    public static readonly string[] OldTasks = { @"\AirPodsBar\HandsFree On", @"\AirPodsBar\HandsFree Off" };
    public static string OldProgramFilesDir { get { return Path.Combine(Path.GetDirectoryName(ProgramFilesDir), "AirPodsBar"); } }
    public static string OldStartupLink { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "AirPods.lnk"); } }
}

// ------------------------------------------------------------------ what is on this PC
class PairedPods
{
    public string Mac, Model, Name, Colour;
    public bool IsMax { get { return Model == "200A" || Model == "201F" || Model == "202D" || Name.IndexOf("Max", StringComparison.OrdinalIgnoreCase) >= 0; } }
    public override string ToString() { return Name; }
}

static class Probe
{
    static readonly Regex PodsRx = new Regex(
        @"^BTHENUM\\\{0000110B-0000-1000-8000-00805F9B34FB\}_VID&0001004C_PID&([0-9A-F]{4})\\.*&([0-9A-F]{12})_C",
        RegexOptions.IgnoreCase);

    // AirPods (and Beats) paired with Windows: their A2DP sink, vendor 0x004C.
    public static List<PairedPods> FindAirPods()
    {
        var list = new List<PairedPods>();
        try
        {
            using (var s = new ManagementObjectSearcher("SELECT DeviceID, Name FROM Win32_PnPEntity WHERE DeviceID LIKE 'BTHENUM%'"))
                foreach (ManagementObject o in s.Get())
                {
                    string id = (o["DeviceID"] as string) ?? "";
                    Match m = PodsRx.Match(id);
                    if (!m.Success) continue;
                    string mac = m.Groups[2].Value.ToUpperInvariant();
                    if (list.Any(p => p.Mac == mac)) continue;
                    string name = (o["Name"] as string) ?? "AirPods";
                    list.Add(new PairedPods { Mac = mac, Model = m.Groups[1].Value.ToUpperInvariant(), Name = name });
                }
        }
        catch { }
        return list;
    }

    // Paired controllers, keyboards and mice that use classic Bluetooth: Windows can forget one that's switched off
    // when the hand-over service starts, so setup asks first.
    [StructLayout(LayoutKind.Sequential)]
    struct BT_SEARCH { public int dwSize, fReturnAuthenticated, fReturnRemembered, fReturnUnknown, fReturnConnected, fIssueInquiry; public byte cTimeoutMultiplier; public IntPtr hRadio; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct BT_DEVICE_INFO
    {
        public int dwSize; public ulong Address; public uint ulClassofDevice; public int fConnected, fRemembered, fAuthenticated;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public ushort[] times;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)] public string szName;
    }
    [DllImport("bthprops.cpl", SetLastError = true)] static extern IntPtr BluetoothFindFirstDevice(ref BT_SEARCH p, ref BT_DEVICE_INFO info);
    [DllImport("bthprops.cpl", SetLastError = true)] static extern bool BluetoothFindNextDevice(IntPtr h, ref BT_DEVICE_INFO info);
    [DllImport("bthprops.cpl", SetLastError = true)] static extern bool BluetoothFindDeviceClose(IntPtr h);
    public static List<string> ClassicPeripherals()
    {
        var names = new List<string>();
        try
        {
            var p = new BT_SEARCH { dwSize = Marshal.SizeOf(typeof(BT_SEARCH)), fReturnAuthenticated = 1 };
            var info = new BT_DEVICE_INFO { dwSize = Marshal.SizeOf(typeof(BT_DEVICE_INFO)), times = new ushort[16] };
            IntPtr h = BluetoothFindFirstDevice(ref p, ref info);
            if (h == IntPtr.Zero) return names;
            try
            {
                do
                {
                    if (((info.ulClassofDevice >> 8) & 0x1F) == 0x05) names.Add(string.IsNullOrEmpty(info.szName) ? "Bluetooth device" : info.szName);
                    info = new BT_DEVICE_INFO { dwSize = Marshal.SizeOf(typeof(BT_DEVICE_INFO)), times = new ushort[16] };
                } while (BluetoothFindNextDevice(h, ref info));
            }
            finally { BluetoothFindDeviceClose(h); }
        }
        catch { }
        return names;
    }

    // Already said yes: an update doesn't ask again.
    public static bool PeripheralsAllowed()
    {
        try
        {
            using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + SetupInfo.ServiceName))
                return k != null && ((k.GetValue("ImagePath") as string) ?? "").IndexOf(" --allow-classic-hid", StringComparison.OrdinalIgnoreCase) >= 0;
        }
        catch { return false; }
    }

    // The USB Bluetooth radio, for the "is this tested?" note. Null when there is no USB radio.
    public static string BluetoothVendor(out bool tested, out bool isUsb)
    {
        tested = false; isUsb = false;
        try
        {
            using (var s = new ManagementObjectSearcher("SELECT DeviceID, Name FROM Win32_PnPEntity WHERE PNPClass = 'Bluetooth'"))
                foreach (ManagementObject o in s.Get())
                {
                    string id = (o["DeviceID"] as string) ?? "";
                    Match m = Regex.Match(id, @"^USB\\VID_([0-9A-F]{4})&PID_([0-9A-F]{4})", RegexOptions.IgnoreCase);
                    if (!m.Success) continue;
                    isUsb = true;
                    string vid = m.Groups[1].Value.ToUpperInvariant();
                    if (vid == "8087") { tested = true; return "Intel"; }
                    if (vid == "0BDA") return "Realtek";
                    if (vid == "0E8D") return "MediaTek";
                    if (vid == "0CF3" || vid == "0489" || vid == "04CA" || vid == "13D3") return "Qualcomm/Atheros";
                    return "USB adapter " + vid + ":" + m.Groups[2].Value.ToUpperInvariant();
                }
        }
        catch { }
        return null;
    }

    public static bool ServiceInstalled() { return ServiceExists(SetupInfo.ServiceName); }

    public static bool ServiceExists(string name)
    {
        try { return ServiceController.GetServices().Any(s => s.ServiceName.Equals(name, StringComparison.OrdinalIgnoreCase)); }
        catch { return false; }
    }

    // Anything left from the AirPodsBar days that needs admin rights to remove.
    public static bool OldInstall()
    {
        return ServiceExists(SetupInfo.OldServiceName) || SetupInfo.OldTasks.Any(TaskExists) || Directory.Exists(SetupInfo.OldProgramFilesDir);
    }

    public static bool TaskExists(string name)
    {
        try { return Run.Quiet("schtasks.exe", "/query /tn \"" + name + "\"") == 0; }
        catch { return false; }
    }
}

// ------------------------------------------------------------------ helpers
// FFmpeg decodes the AirPods' microphone. It isn't part of PodPC: winget gets it from its own makers, for this user only.
static class FFmpeg
{
    const string Id = "Gyan.FFmpeg.Essentials";
    static readonly string[] Models = { "2014", "2024", "2027", "2019", "201B", "2030", "2036", "202D" };      // the same list as in AirPodsMic.cs
    public static bool Helps(string model) { return Array.IndexOf(Models, (model ?? "").ToUpperInvariant()) >= 0; }
    public static bool Present()
    {
        try
        {
            foreach (string d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
                try { if (d.Trim() != "" && File.Exists(Path.Combine(d.Trim(), "ffmpeg.exe"))) return true; } catch { }
            foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + "\\Microsoft\\WinGet\\Packages", Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) + "\\WinGet\\Packages" })
                if (Directory.Exists(root) && Directory.GetDirectories(root, "Gyan.FFmpeg*").Any(d => Directory.GetFiles(d, "ffmpeg.exe", SearchOption.AllDirectories).Length > 0)) return true;
        }
        catch { }
        return false;
    }
    // null: it's there now; otherwise what went wrong
    public static string Get()
    {
        if (Present()) return null;
        string o; int r;
        try { r = Run.Capture("winget.exe", "install --id " + Id + " --exact --silent --accept-package-agreements --accept-source-agreements --disable-interactivity", out o, 900000); }
        catch (Exception e) { o = e.Message; r = -2; }
        if (Present()) return null;
        var lines = o.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 3 && !l.Contains("\u2588") && !l.Contains("\u2592")).ToArray();
        return "winget " + r + ": " + string.Join(" ", lines.Skip(Math.Max(0, lines.Length - 3)));
    }
}

static class Run
{
    public static int Quiet(string exe, string args)
    {
        string ignored;
        return Capture(exe, args, out ignored, 60000);
    }

    public static int Capture(string exe, string args, out string output, int timeoutMs)
    {
        var psi = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        var sb = new StringBuilder();
        using (var p = new Process { StartInfo = psi })
        {
            p.OutputDataReceived += (s, e) => { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
            p.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
            p.Start(); p.BeginOutputReadLine(); p.BeginErrorReadLine();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } output = sb + "(timed out)"; return -1; }
            p.WaitForExit();
            output = sb.ToString();
            return p.ExitCode;
        }
    }

    // Copies one of the files that came with this setup into place.
    public static void Extract(string name, string path)
    {
        string from = Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location), name);
        if (!File.Exists(from)) throw new InvalidOperationException(name + " is missing. Please run the downloaded PodPCSetup.exe again.");
        if (string.Equals(Path.GetFullPath(from), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)) return;
        string tmp = path + ".new";
        File.Copy(from, tmp, true);
        if (File.Exists(path)) File.Delete(path);
        File.Move(tmp, path);
    }

    public static void Shortcut(string link, string target, string args, string workDir, string description)
    {
        Type t = Type.GetTypeFromProgID("WScript.Shell");
        dynamic shell = Activator.CreateInstance(t);
        dynamic sc = shell.CreateShortcut(link);
        sc.TargetPath = target;
        sc.Arguments = args;
        sc.WorkingDirectory = workDir;
        sc.Description = description;
        sc.IconLocation = target + ",0";
        sc.Save();
    }

    public static void StopApp()
    {
        foreach (string name in new[] { "PodPC", "AirPodsBar" })
            foreach (var p in Process.GetProcessesByName(name))
                try { p.Kill(); p.WaitForExit(5000); } catch { }
    }

    // Runs this setup elevated with the given arguments; returns its exit code, or null if the UAC prompt was declined.
    public static int? Elevated(string args)
    {
        var psi = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, args) { UseShellExecute = true, Verb = "runas" };
        try
        {
            using (var p = Process.Start(psi)) { p.WaitForExit(); return p.ExitCode; }
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            if (e.NativeErrorCode == 1223) return null;   // ERROR_CANCELLED: the user said no
            throw;
        }
    }

    public static string AdminLogTail(int lines)
    {
        try
        {
            var all = File.ReadAllLines(SetupInfo.AdminLog);
            return string.Join("\r\n", all.Skip(Math.Max(0, all.Length - lines)));
        }
        catch { return "(no log)"; }
    }
}

// ------------------------------------------------------------------ the elevated half
static class AdminTasks
{
    static StreamWriter log;

    static void Log(string s)
    {
        if (log != null) { log.WriteLine(DateTime.Now.ToString("HH:mm:ss") + "  " + s); log.Flush(); }
    }

    static bool IsElevated()
    {
        using (var id = WindowsIdentity.GetCurrent()) return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    static string Arg(string[] args, string name)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    public static int Execute(string[] args)
    {
        if (!IsElevated()) return 5;
        try
        {
            Directory.CreateDirectory(SetupInfo.ProgramFilesDir);   // inherits Program Files' ACL: only admins can write
            log = new StreamWriter(SetupInfo.AdminLog, true, Encoding.UTF8);
            Log("---- PodPCSetup " + SetupInfo.Version + " " + string.Join(" ", args));
            string mac = Arg(args, "--mac");
            if (mac != null && !Regex.IsMatch(mac, "^[0-9A-F]{12}$")) { Log("bad --mac"); return 2; }

            int m = MigrateOld();
            if (m != 0) return m;
            if (Array.IndexOf(args, "--admin-uninstall") >= 0) return Uninstall();

            if (Array.IndexOf(args, "--handsfree") >= 0)
            {
                string sid = Arg(args, "--sid");
                if (sid == null || !Regex.IsMatch(sid, @"^S-1-5-21-[0-9-]+$")) { Log("hands-free needs --sid"); return 2; }
                int r = HandsFree(sid);
                if (r != 0) return r;
            }
            if (Array.IndexOf(args, "--proxy") >= 0)
            {
                int r = Proxy(mac, Array.IndexOf(args, "--allow-hid") >= 0);
                if (r != 0) return r;
            }
            Log("done");
            return 0;
        }
        catch (Exception e) { Log("ERROR: " + e); return 1; }
        finally { if (log != null) log.Dispose(); }
    }

    // "active": hfp.exe looks up which pair PodPC is using at that moment, so the tasks work for every pair.
    static int HandsFree(string sid)
    {
        string hfp = Path.Combine(SetupInfo.ProgramFilesDir, "hfp.exe");
        Run.Extract("hfp.exe", hfp);
        foreach (string state in new[] { "On", "Off" })
        {
            string xml =
"<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
"<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
"  <RegistrationInfo><Description>Lets PodPC switch the AirPods microphone (hands-free) " + state.ToLowerInvariant() + ". Runs only when PodPC asks.</Description></RegistrationInfo>\r\n" +
"  <Principals><Principal id=\"Author\"><UserId>" + sid + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>\r\n" +
"  <Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>" +
"<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><ExecutionTimeLimit>PT1M</ExecutionTimeLimit><StartWhenAvailable>true</StartWhenAvailable></Settings>\r\n" +
"  <Actions Context=\"Author\"><Exec><Command>\"" + hfp + "\"</Command><Arguments>" + state.ToLowerInvariant() + " active</Arguments></Exec></Actions>\r\n" +
"</Task>\r\n";
            string file = Path.Combine(SetupInfo.ProgramFilesDir, "task-" + state + ".xml");
            File.WriteAllText(file, xml, Encoding.Unicode);
            string outp;
            int r = Run.Capture("schtasks.exe", "/create /f /tn \"\\PodPC\\HandsFree " + state + "\" /xml \"" + file + "\"", out outp, 60000);
            try { File.Delete(file); } catch { }
            Log("schtasks HandsFree " + state + " -> " + r + " " + outp.Trim());
            if (r != 0) return 10;
        }
        return 0;
    }

    static string FindUsbip()
    {
        foreach (string pf in new[] { Environment.GetEnvironmentVariable("ProgramW6432"), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                                      Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
        {
            if (string.IsNullOrEmpty(pf)) continue;
            string p = Path.Combine(pf, @"USBip\usbip.exe");
            if (File.Exists(p)) return p;
        }
        return null;
    }

    static int Proxy(string mac, bool allowHid)
    {
        if (FindUsbip() == null)
        {
            Log("usbip-win2 not found; installing with winget");
            string outp;
            int r;
            try
            {
                r = Run.Capture("winget.exe", "install --id vadimgrn.usbip-win2 --exact --silent --accept-package-agreements --accept-source-agreements --disable-interactivity",
                                out outp, 600000);
            }
            catch (Exception e) { outp = e.Message; r = -2; }
            Log("winget -> " + r + "\r\n" + outp.Trim());
            if (FindUsbip() == null) { Log("usbip-win2 is still missing"); return 20; }
        }

        // Extract next to the installed copy and let the service's own installer stop the old service and copy it into place.
        string fresh = Path.Combine(SetupInfo.ProgramFilesDir, "PodPCProxy.setup.exe");
        Run.Extract("PodPCProxy.exe", fresh);
        string o2;
        int rc = Run.Capture(fresh, "--install-service" + (mac != null ? " --mac " + mac : "") + (allowHid ? " --allow-classic-hid" : ""), out o2, 300000);
        Log("PodPCProxy --install-service -> " + rc + "\r\n" + o2.Trim());
        try { File.Delete(fresh); } catch { }
        return rc == 0 ? 0 : rc == 3 ? 22 : 21;
    }

    // Removes the AirPodsBar-era service, tasks and Program Files folder. The old service must go first:
    // it holds the Bluetooth adapter under a name the new one doesn't know, and its uninstaller restores the driver.
    static int MigrateOld()
    {
        if (Probe.ServiceExists(SetupInfo.OldServiceName))
        {
            string old = Path.Combine(SetupInfo.OldProgramFilesDir, "AirPodsHci.exe");
            if (!File.Exists(old)) { Log("old service installed but " + old + " is missing"); return 40; }
            string outp;
            int r = Run.Capture(old, "--uninstall-service", out outp, 300000);
            Log("old AirPodsHci --uninstall-service -> " + r + "\r\n" + outp.Trim());
            if (r != 0 || Probe.ServiceExists(SetupInfo.OldServiceName)) return 41;
        }
        foreach (string t in SetupInfo.OldTasks)
            if (Probe.TaskExists(t)) Log("delete old task " + t + " -> " + Run.Quiet("schtasks.exe", "/delete /f /tn \"" + t + "\""));
        Run.Quiet("schtasks.exe", "/delete /f /tn \"\\AirPodsBar\"");
        if (Directory.Exists(SetupInfo.OldProgramFilesDir))
        {
            try { Directory.Delete(SetupInfo.OldProgramFilesDir, true); Log("removed " + SetupInfo.OldProgramFilesDir); }
            catch (Exception e) { Log("could not remove " + SetupInfo.OldProgramFilesDir + ": " + e.Message); }
        }
        return 0;
    }

    static int Uninstall()
    {
        int rc = 0;
        string hci = Path.Combine(SetupInfo.ProgramFilesDir, "PodPCProxy.exe");
        if (Probe.ServiceInstalled())
        {
            if (!File.Exists(hci)) { Log("service installed but " + hci + " is missing"); return 30; }
            string outp;
            int r = Run.Capture(hci, "--uninstall-service", out outp, 300000);
            Log("PodPCProxy --uninstall-service -> " + r + "\r\n" + outp.Trim());
            if (r != 0) return 31;   // keep the files: the restore tool is in there
        }
        foreach (string t in new[] { SetupInfo.HfpTaskOn, SetupInfo.HfpTaskOff })
            if (Probe.TaskExists(t)) Log("delete task " + t + " -> " + Run.Quiet("schtasks.exe", "/delete /f /tn \"" + t + "\""));
        Run.Quiet("schtasks.exe", "/delete /f /tn \"\\PodPC\"");   // the empty folder, if Windows lets us

        foreach (string f in new[] { "PodPCProxy.exe", "hfp.exe" })
        {
            string p = Path.Combine(SetupInfo.ProgramFilesDir, f);
            try { if (File.Exists(p)) File.Delete(p); }
            catch (Exception e) { Log("could not delete " + p + ": " + e.Message); rc = 32; }
        }
        Log("admin uninstall done (" + rc + ")");
        return rc;
    }
}

// ------------------------------------------------------------------ the window
class SetupForm : Form
{
    readonly Label podsLabel = new Label(), btLabel = new Label(), status = new Label();
    readonly ComboBox podsBox = new ComboBox(), colourBox = new ComboBox();
    readonly CheckBox voice = new CheckBox { Checked = true }; bool ffmpegHere;      // the AirPods' microphone with full sound
    static readonly string[] Colours = { "(PRODUCT)RED", "Midnight", "Starlight", "Blue", "Purple", "Orange", "Silver", "Space Gray", "Sky Blue", "Green", "Pink" };
    readonly LinkLabel pairLink = new LinkLabel();
    readonly CheckBox startup = new CheckBox(), mic = new CheckBox(), proxy = new CheckBox();
    readonly Label proxyNote = new Label();
    readonly Button install = new Button(), close = new Button();
    List<PairedPods> pods = new List<PairedPods>();
    bool serviceInstalled, busy, oldInstall;

    static readonly Font Body = new Font("Segoe UI", 10f);
    static readonly Font Small = new Font("Segoe UI", 9f);

    public SetupForm()
    {
        Text = "PodPC " + SetupInfo.Version + " setup";
        FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.White; Font = Body;
        SuspendLayout();      // until every control is in: Windows Forms only scales the ones that are there when it does
        AutoScaleMode = AutoScaleMode.Dpi; AutoScaleDimensions = new SizeF(96f, 96f);
        ClientSize = new Size(560, 556);
        try { Icon = Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location); } catch { }

        int x = 28, w = 504, y = 24;
        Add(new Label { Text = "PodPC", Font = new Font("Segoe UI Semibold", 20f), AutoSize = true, Location = new Point(x - 2, y) });
        y += 46;
        Add(new Label { Text = "AirPods that switch between your iPhone and this PC, like on a Mac.", ForeColor = Color.FromArgb(90, 90, 100), AutoSize = true, Location = new Point(x, y) });
        y += 44;

        podsLabel.Font = pairLink.Font = status.Font = Body;      // a label that only inherits the window's font gets scaled twice
        podsLabel.SetBounds(x, y, 410, 22); Add(podsLabel); y += 26;
        podsBox.SetBounds(x, y, 300, 26); podsBox.DropDownStyle = ComboBoxStyle.DropDownList; Add(podsBox);
        pairLink.SetBounds(x, y + 2, w, 22); pairLink.Text = "Open Bluetooth settings to pair them, then check again";
        pairLink.LinkClicked += delegate { try { Process.Start("ms-settings:bluetooth"); } catch { } };
        Add(pairLink);
        // AirPods Max: which colour, so the popup draws them right
        colourBox.SetBounds(x + 312, y, 150, 26); colourBox.DropDownStyle = ComboBoxStyle.DropDownList;
        colourBox.Items.AddRange(Colours); colourBox.SelectedIndex = 0; colourBox.Visible = false; Add(colourBox);
        podsBox.SelectedIndexChanged += delegate { var sel = podsBox.SelectedItem as PairedPods; colourBox.Visible = sel != null && sel.IsMax; };
        var again = new LinkLabel { Text = "Check again", AutoSize = true, Location = new Point(x + 420, y - 22) };
        again.LinkClicked += delegate { Detect(); };
        Add(again);
        y += 44;

        startup.Text = "Start PodPC when I sign in"; startup.Checked = true; startup.SetBounds(x, y, w, 26); Add(startup); y += 32;
        mic.Text = "Keep full sound quality on calls (Teams, Zoom, Discord...)"; mic.Checked = true; mic.SetBounds(x, y, w, 26); Add(mic); y += 32;
        proxy.Text = "Mac-style hand-over: \u201CMoved to Mac\u201D, noise control, faster switching";
        proxy.SetBounds(x, y, w, 26); Add(proxy); y += 28;
        proxyNote.SetBounds(x + 20, y, w - 20, 74); proxyNote.Font = Small; proxyNote.ForeColor = Color.FromArgb(95, 95, 105); Add(proxyNote); y += 80;
        btLabel.SetBounds(x + 20, y, w - 20, 20); btLabel.Font = Small; Add(btLabel); y += 28;
        voice.SetBounds(x + 20, y, w - 20, 26); Add(voice); y += 34;
        podsBox.SelectedIndexChanged += delegate { UpdateNotes(); };

        status.SetBounds(x, y, w, 64); status.ForeColor = Color.FromArgb(40, 40, 48); Add(status);

        close.Text = "Cancel"; close.SetBounds(560 - 28 - 110, 556 - 24 - 34, 110, 34); close.Click += delegate { if (!busy) Close(); }; Add(close);
        install.Text = "Install"; install.SetBounds(560 - 28 - 110 - 10 - 130, 556 - 24 - 34, 130, 34); install.Click += delegate { Start(); }; Add(install);
        AcceptButton = install; CancelButton = close;

        mic.CheckedChanged += delegate { UpdateNotes(); };
        proxy.CheckedChanged += delegate { UpdateNotes(); };
        Detect();
        ResumeLayout(false); PerformLayout();
    }

    void Add(Control c) { Controls.Add(c); }

    void Detect()
    {
        pods = Probe.FindAirPods();
        oldInstall = Probe.OldInstall();
        podsBox.Items.Clear();
        foreach (var p in pods) podsBox.Items.Add(p);
        if (pods.Count > 0)
        {
            podsLabel.Text = pods.Count == 1 ? "Your AirPods:" : "Start with which AirPods? PodPC works with all " + pods.Count + ".";
            string used = Installer.CurrentMac();       // updating: start on the pair that's already in use
            int at = used == null ? -1 : pods.FindIndex(x => x.Mac == used);
            podsBox.SelectedIndex = Math.Max(0, at); podsBox.Visible = true; pairLink.Visible = false;
        }
        else
        {
            podsLabel.Text = "No AirPods are paired with this PC yet.";
            podsBox.Visible = false; pairLink.Visible = true;
        }

        ffmpegHere = FFmpeg.Present();
        serviceInstalled = Probe.ServiceInstalled() || Probe.ServiceExists(SetupInfo.OldServiceName);
        bool tested, usb;
        string vendor = Probe.BluetoothVendor(out tested, out usb);
        if (serviceInstalled)
        {
            proxy.Checked = true;
            btLabel.Text = "Already installed on this PC: setup will update it.";
            btLabel.ForeColor = Color.FromArgb(40, 130, 60);
        }
        else if (!usb)
        {
            proxy.Checked = false; proxy.Enabled = false;
            btLabel.Text = "Not available: this PC's Bluetooth adapter isn't a USB device.";
            btLabel.ForeColor = Color.FromArgb(150, 90, 0);
        }
        else
        {
            proxy.Checked = tested;
            btLabel.Text = "Your Bluetooth: " + vendor + (tested ? " (tested)" : " (not tested yet: please report how it goes)");
            btLabel.ForeColor = tested ? Color.FromArgb(40, 130, 60) : Color.FromArgb(150, 90, 0);
        }
        install.Enabled = pods.Count > 0;
        if (pods.Count == 0) status.Text = "Pair your AirPods with Windows first: open the case next to the PC, hold the button on the back until the light flashes white, and add them in Bluetooth settings.";
        else status.Text = "";
        UpdateNotes();
    }

    void UpdateNotes()
    {
        proxyNote.Text = "Runs your Bluetooth adapter through a small local proxy so Windows can talk to the AirPods in Apple's own protocol. "
            + "Installs usbip-win2 (open source) and a Windows service. Its drivers are signed by Microsoft, so no Test Mode. Uninstalling puts your original Bluetooth driver back.";
        var sel = podsBox.SelectedItem as PairedPods;
        voice.Visible = sel == null || FFmpeg.Helps(sel.Model); voice.Enabled = !busy && proxy.Checked && proxy.Enabled;
        voice.Text = ffmpegHere ? "AirPods microphone with full sound on calls" : "AirPods microphone with full sound on calls (gets FFmpeg, free, about 115 MB)";
        bool admin = mic.Checked || proxy.Checked || oldInstall;
        install.Text = admin ? "Install\u2026" : "Install";
        if (!busy && pods.Count > 0)
            status.Text = admin ? "Windows will ask for permission once, for the options that change system settings." : "";
    }

    void Say(string s) { if (InvokeRequired) BeginInvoke(new Action<string>(Say), s); else status.Text = s; }

    void Start()
    {
        if (busy || pods.Count == 0) return;
        var p = (PairedPods)podsBox.SelectedItem;
        if (p.IsMax) p.Colour = ((string)colourBox.SelectedItem).ToLowerInvariant().Replace("(product)", "").Replace(" ", "");
        bool wantStartup = startup.Checked, wantMic = mic.Checked, wantProxy = proxy.Checked && proxy.Enabled, allowHid = false, wantVoice = voice.Checked && voice.Visible;
        if (wantProxy && !Probe.PeripheralsAllowed())
        {
            var hid = Probe.ClassicPeripherals();
            if (hid.Count > 0)
            {
                var a = MessageBox.Show(this, "Also paired over Bluetooth: " + string.Join(", ", hid.Distinct()) + ".\r\n\r\n"
                    + "Switch " + (hid.Count == 1 ? "it" : "them") + " on now, and leave " + (hid.Count == 1 ? "it" : "them") + " on until setup has finished. "
                    + "If " + (hid.Count == 1 ? "it's" : "they're") + " off when the hand-over starts, Windows may forget the pairing, and you'd have to pair again.\r\n\r\n"
                    + "Yes: go ahead with the hand-over.\r\nNo: install PodPC without it.",
                    "PodPC setup", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Information);
                if (a == DialogResult.Cancel) return;
                if (a == DialogResult.Yes) allowHid = true; else wantProxy = false;
            }
        }
        busy = true; install.Enabled = false; close.Enabled = false;
        foreach (Control c in Controls) if (c is CheckBox || c is ComboBox || c is LinkLabel) c.Enabled = false;
        UseWaitCursor = true;

        new Thread(() =>
        {
            var done = new List<string>(); var problems = new List<string>();
            try
            {
                // Permission first: if an upgrade from AirPodsBar is declined or its service won't go, the old
                // app and service must stay together, because the new app can't talk to the old service.
                if (wantMic || wantProxy || oldInstall)
                {
                    Say(wantProxy ? "Setting up Mac-style hand-over. Your Bluetooth devices will reconnect in a few seconds\u2026" : "Setting up sound for calls\u2026");
                    string sid;
                    using (var id = WindowsIdentity.GetCurrent()) sid = id.User.Value;
                    string a = "--admin --mac " + p.Mac + " --sid " + sid + (wantMic ? " --handsfree" : "") + (wantProxy ? " --proxy" + (allowHid ? " --allow-hid" : "") : "");
                    int? rc = Run.Elevated(a);
                    if (oldInstall && (rc == null || rc == 40 || rc == 41))
                    {
                        problems.Add(rc == null ? "Upgrading from AirPodsBar needs permission to replace its service. Nothing was changed, and AirPodsBar still works. Run setup again when you're ready."
                                                : AdminProblem(rc.Value) + "\r\n\r\nPodPC wasn't installed.\r\n\r\nDetails:\r\n" + Run.AdminLogTail(12));
                        Say("Nothing was changed.");
                        return;
                    }
                    if (rc == null) problems.Add("You declined the permission prompt, so the call sound and hand-over options weren't set up. Run setup again to add them.");
                    else if (rc == 0) { if (wantMic) done.Add("clear sound on calls"); if (wantProxy) done.Add("Mac-style hand-over"); }
                    else problems.Add(AdminProblem(rc.Value) + "\r\n\r\nDetails:\r\n" + Run.AdminLogTail(12));
                }

                Say("Installing PodPC\u2026");
                Installer.InstallUser(p, wantStartup);
                done.Insert(0, "PodPC installed");
                if (wantVoice && wantProxy && done.Contains("Mac-style hand-over"))
                {
                    if (!FFmpeg.Present()) Say("Getting FFmpeg for the AirPods microphone, about 115 MB. This can take a few minutes\u2026");
                    string no = FFmpeg.Get();
                    if (no == null) done.Add("AirPods microphone with full sound");
                    else problems.Add("FFmpeg couldn't be downloaded, so calls will use this PC's own microphone for now. Everything else works. Run setup again to retry, or open Terminal and run:\r\nwinget install Gyan.FFmpeg.Essentials\r\n\r\nDetails: " + no);
                }
                Installer.Launch(p);
                Say(problems.Count == 0 ? "Done: " + string.Join(", ", done) + ".\r\nPodPC is in the system tray (click ^ by the clock if you can't see it)." : "Installed, with a problem:");
            }
            catch (Exception e) { problems.Add(e.Message); Say("Setup failed."); }
            finally { BeginInvoke(new Action(() =>
            {
                UseWaitCursor = false; busy = false;
                close.Text = "Close"; close.Enabled = true; AcceptButton = close;
                if (problems.Count > 0)
                    MessageBox.Show(this, string.Join("\r\n\r\n", problems), "PodPC setup", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            })); }
        }) { IsBackground = true }.Start();
    }

    static string AdminProblem(int rc)
    {
        switch (rc)
        {
            case 10: return "The call sound option couldn't be set up.";
            case 20: return "usbip-win2 couldn't be installed automatically. Install it from https://github.com/vadimgrn/usbip-win2/releases, then run setup again.";
            case 21: return "The hand-over service couldn't start. Your Bluetooth has been put back as it was. The details below will help if you report it on GitHub.";
            case 22: return "The hand-over wasn't set up: a Bluetooth controller, keyboard or mouse is paired, and Windows may forget it if it's switched off when the hand-over starts. Switch it on, then run setup again and choose Yes when it asks. Nothing was changed.";
            case 40:
            case 41: return "The old AirPodsBar hand-over service couldn't be removed, so nothing else was changed. Your Bluetooth is as it was.";
            default: return "Something went wrong in the admin step (code " + rc + ").";
        }
    }
}

// ------------------------------------------------------------------ the per-user half
static class Installer
{
    public static void InstallUser(PairedPods p, bool startup)
    {
        Run.StopApp();
        Thread.Sleep(400);
        Directory.CreateDirectory(SetupInfo.AppDir);
        Run.Extract("PodPC.exe", SetupInfo.AppExe);
        Run.Extract("hfp.exe", Path.Combine(SetupInfo.AppDir, "hfp.exe"));
        // PodPC remembers which pair it was using, so the shortcuts don't name one; this sets where it starts.
        if (CurrentMac() != p.Mac) { SetSetting("mac", p.Mac); SetSetting("model", p.Model); }
        if (p.Colour != null) SetSetting("colour_for", p.Mac + "," + p.Colour);
        foreach (string doc in new[] { "README.md", "LICENSE", "THIRD-PARTY-NOTICES.md" })
            try { Run.Extract(doc, Path.Combine(SetupInfo.AppDir, doc)); } catch { }

        string self = Assembly.GetExecutingAssembly().Location;
        if (!string.Equals(Path.GetFullPath(self), Path.GetFullPath(SetupInfo.SetupCopy), StringComparison.OrdinalIgnoreCase))
            File.Copy(self, SetupInfo.SetupCopy, true);

        Run.Shortcut(SetupInfo.StartMenuLink, SetupInfo.AppExe, "--show", SetupInfo.AppDir, "AirPods battery and iPhone/PC switching");
        try { File.Delete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "AirPods AutoSwitch.lnk")); } catch { }
        try { File.Delete(SetupInfo.OldStartupLink); } catch { }
        try { File.Delete(Path.Combine(SetupInfo.AppDir, "AirPodsBar.exe")); } catch { }
        if (startup) Run.Shortcut(SetupInfo.StartupLink, SetupInfo.AppExe, "", SetupInfo.AppDir, "AirPods battery popup and iPhone/PC auto-switching");
        else try { File.Delete(SetupInfo.StartupLink); } catch { }

        using (RegistryKey k = Registry.CurrentUser.CreateSubKey(SetupInfo.UninstallKey))
        {
            k.SetValue("DisplayName", SetupInfo.Product);
            k.SetValue("DisplayVersion", SetupInfo.Version);
            k.SetValue("Publisher", SetupInfo.Publisher);
            k.SetValue("DisplayIcon", SetupInfo.AppExe + ",0");
            k.SetValue("InstallLocation", SetupInfo.AppDir);
            k.SetValue("UninstallString", "\"" + SetupInfo.SetupCopy + "\" --uninstall");
            k.SetValue("QuietUninstallString", "\"" + SetupInfo.SetupCopy + "\" --uninstall --quiet");
            k.SetValue("URLInfoAbout", SetupInfo.Url);
            k.SetValue("HelpLink", SetupInfo.Url + "/issues");
            k.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
            k.SetValue("NoModify", 1, RegistryValueKind.DWord);
            k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            long kb = 0;
            foreach (string f in Directory.GetFiles(SetupInfo.AppDir)) kb += new FileInfo(f).Length / 1024;
            k.SetValue("EstimatedSize", (int)kb, RegistryValueKind.DWord);
        }
    }

    // The AirPods the installed app uses, or null on a first install.
    public static string CurrentMac()
    {
        try
        {
            string l = File.ReadAllLines(Path.Combine(SetupInfo.AppDir, "settings.txt")).FirstOrDefault(x => x.StartsWith("mac="));
            return l == null ? null : l.Substring(4).Trim().Replace(":", "").ToUpperInvariant();
        }
        catch { return null; }
    }

    // Sets one key in the app's settings.txt, keeping everything else (the app rewrites the file in its own order).
    static void SetSetting(string key, string value)
    {
        string f = Path.Combine(SetupInfo.AppDir, "settings.txt");
        var lines = File.Exists(f) ? File.ReadAllLines(f).Where(l => !l.StartsWith(key + "=")).ToList() : new List<string>();
        lines.Add(key + "=" + value);
        File.WriteAllLines(f, lines);
    }

    // PodPCSetup --install --mac 001122334455 [--model 2027] [--colour red] [--no-startup] [--mic] [--handover [--allow-hid]] [--ffmpeg] [--no-launch]
    // No window. Without --mac it starts with the pair the installed app uses, or the first paired AirPods. Exit code 0 = everything
    // installed; 3 = no AirPods found; 4 = permission declined; 22 = a Bluetooth controller or keyboard is paired and --allow-hid wasn't given; 23 = all but FFmpeg; otherwise the admin step's code. With 4 or above the basic
    // app is still installed, except when upgrading from AirPodsBar: then nothing changes.
    public static int InstallQuiet(string[] args)
    {
        Func<string, string> arg = n => { int i = Array.IndexOf(args, n); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; };
        Func<string, bool> has = n => Array.IndexOf(args, n) >= 0;
        var paired = Probe.FindAirPods();
        string mac = (arg("--mac") ?? "").Replace(":", "").Replace("-", "").ToUpperInvariant();
        if (mac == "" && paired.Count != 1) mac = CurrentMac() ?? "";
        PairedPods p = mac == "" ? paired.FirstOrDefault() : paired.FirstOrDefault(x => x.Mac == mac);
        if (p == null)
        {
            if (!Regex.IsMatch(mac, "^[0-9A-F]{12}$")) return 3;
            p = new PairedPods { Mac = mac, Model = "2027", Name = "AirPods" };
        }
        string model = arg("--model");
        if (model != null) { if (!Regex.IsMatch(model, "^[0-9A-Fa-f]{4}$")) return 2; p.Model = model.ToUpperInvariant(); }
        string colour = arg("--colour") ?? arg("--color");
        if (colour != null) { if (!Regex.IsMatch(colour, "^[A-Za-z]{2,12}$")) return 2; p.Colour = colour.ToLowerInvariant(); }

        int result = 0;
        bool old = Probe.OldInstall();
        if (has("--mic") || has("--handover") || old)     // permission first, as in the window
        {
            string admin = "--admin --mac " + p.Mac;
            if (has("--mic")) admin += " --handsfree --sid " + WindowsIdentity.GetCurrent().User.Value;
            if (has("--handover")) admin += " --proxy" + (has("--allow-hid") ? " --allow-hid" : "");
            int? rc = Run.Elevated(admin);
            result = rc ?? 4;
            if (old && (rc == null || rc == 40 || rc == 41)) return result;     // nothing changed
        }
        InstallUser(p, !has("--no-startup"));
        if (has("--ffmpeg")) { string no = FFmpeg.Get(); if (no != null) { try { File.WriteAllText(Path.Combine(SetupInfo.AppDir, "ffmpeg-setup.txt"), no); } catch { } if (result == 0) result = 23; } }
        if (!has("--no-launch")) Launch(p);
        return result;
    }

    public static void Launch(PairedPods p)
    {
        Process.Start(new ProcessStartInfo(SetupInfo.AppExe, "--show") { WorkingDirectory = SetupInfo.AppDir, UseShellExecute = false });
    }

    public static int Uninstall(bool quiet)
    {
        if (!quiet && MessageBox.Show("Remove PodPC from this PC?\r\n\r\nIf Mac-style hand-over is installed, your original Bluetooth driver is put back first.",
                "Uninstall PodPC", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return 1;

        Run.StopApp();
        bool needAdmin = Probe.ServiceInstalled() || Probe.TaskExists(SetupInfo.HfpTaskOn) || Probe.TaskExists(SetupInfo.HfpTaskOff)
                         || File.Exists(Path.Combine(SetupInfo.ProgramFilesDir, "PodPCProxy.exe")) || Probe.OldInstall();
        if (needAdmin)
        {
            int? rc = Run.Elevated("--admin --admin-uninstall");
            if (rc != 0)
            {
                if (!quiet)
                    MessageBox.Show(rc == null
                        ? "Uninstall needs permission to remove the hand-over service and restore your Bluetooth driver. Nothing was removed."
                        : "The hand-over service couldn't be removed cleanly, so PodPC was left installed (your Bluetooth restore tool is still in C:\\Program Files\\PodPC).\r\n\r\nDetails:\r\n" + Run.AdminLogTail(12),
                        "Uninstall PodPC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return 2;
            }
        }

        foreach (string f in new[] { SetupInfo.StartupLink, SetupInfo.StartMenuLink, SetupInfo.OldStartupLink })
            try { File.Delete(f); } catch { }
        try { Registry.CurrentUser.DeleteSubKeyTree(SetupInfo.UninstallKey, false); } catch { }

        // This program is running from the folder being removed. Windows lets a running program be moved but not
        // deleted, so it moves itself to the temporary folder (which Windows clears out) and removes the rest.
        Directory.SetCurrentDirectory(Path.GetTempPath());
        string self = Assembly.GetExecutingAssembly().Location;
        if (self.StartsWith(SetupInfo.AppDir + "\\", StringComparison.OrdinalIgnoreCase))
            try { File.Move(self, Path.Combine(Path.GetTempPath(), "PodPC-removed-" + DateTime.Now.ToString("yyyyMMddHHmmss") + ".exe")); } catch { }
        for (int i = 0; i < 10 && Directory.Exists(SetupInfo.AppDir); i++)
            try { Directory.Delete(SetupInfo.AppDir, true); } catch { Thread.Sleep(300); }

        if (!quiet)
            MessageBox.Show("PodPC has been removed." + (needAdmin ? "\r\n\r\nusbip-win2 was left installed. Remove it from Settings \u203A Apps if nothing else uses it." : ""),
                "Uninstall PodPC", MessageBoxButtons.OK, MessageBoxIcon.Information);
        return 0;
    }
}

static class SetupProgram
{
    [STAThread]
    static int Main(string[] args)
    {
        if (Array.IndexOf(args, "--admin") >= 0) return AdminTasks.Execute(args);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        if (Array.IndexOf(args, "--uninstall") >= 0) return Installer.Uninstall(Array.IndexOf(args, "--quiet") >= 0);
        if (Array.IndexOf(args, "--install") >= 0) return Installer.InstallQuiet(args);
        int snap = Array.IndexOf(args, "--snapshot");   // for checking the layout: draw the window to a PNG and exit
        if (snap >= 0 && snap + 1 < args.Length)
        {
            using (var f = new SetupForm())
            {
                f.StartPosition = FormStartPosition.Manual; f.Location = new Point(-4000, -4000); f.ShowInTaskbar = false;
                f.Show(); Application.DoEvents(); Thread.Sleep(300); Application.DoEvents();
                using (var bmp = new Bitmap(f.Width, f.Height)) { f.DrawToBitmap(bmp, new Rectangle(0, 0, f.Width, f.Height)); bmp.Save(args[snap + 1]); }
            }
            return 0;
        }
        Application.Run(new SetupForm());
        return 0;
    }
}
