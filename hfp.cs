// hfp.exe  on|off|status <MAC>|active
// "active" is the pair PodPC is using now (mac= in its settings.txt): the scheduled tasks use it, so they work for every pair.
// Turns the AirPods' Hands-Free (call) service on or off for this PC, the same switch as
// Control Panel > Devices and Printers > AirPods > Properties > Services > "Handsfree Telephony".
// Changing it needs admin. The result is written to hfp-result.txt next to the exe, because an
// elevated window closes on its own.
using System;
using System.Runtime.InteropServices;

[assembly: System.Reflection.AssemblyTitle("PodPC microphone switch")]
[assembly: System.Reflection.AssemblyProduct("PodPC")]
[assembly: System.Reflection.AssemblyCompany("jallkay")]
[assembly: System.Reflection.AssemblyDescription("Turns the AirPods microphone on or off. Open source: https://github.com/jallkay/PodPC")]
[assembly: System.Reflection.AssemblyCopyright("MIT License")]
[assembly: System.Reflection.AssemblyVersion("0.13.0.0")]

static class Hfp
{
    [StructLayout(LayoutKind.Sequential)]
    struct SYSTEMTIME { public ushort a, b, c, d, e, f, g, h; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct BLUETOOTH_DEVICE_INFO
    {
        public int dwSize;
        public ulong Address;
        public uint ulClassofDevice;
        public int fConnected, fRemembered, fAuthenticated;
        public SYSTEMTIME stLastSeen, stLastUsed;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)] public string szName;
    }

    [DllImport("bthprops.cpl", SetLastError = true)]
    static extern int BluetoothGetDeviceInfo(IntPtr radio, ref BLUETOOTH_DEVICE_INFO info);
    [DllImport("bthprops.cpl", SetLastError = true)]
    static extern int BluetoothSetServiceState(IntPtr radio, ref BLUETOOTH_DEVICE_INFO info, ref Guid service, int flags);
    [DllImport("bthprops.cpl", SetLastError = true)]
    static extern int BluetoothEnumerateInstalledServices(IntPtr radio, ref BLUETOOTH_DEVICE_INFO info, ref int count, [Out] Guid[] guids);

    static readonly Guid HandsFree = new Guid("0000111E-0000-1000-8000-00805F9B34FB");

    static string Active()
    {
        string f = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), @".airpods-autoswitch\app\settings.txt");
        foreach (string line in System.IO.File.ReadAllLines(f))
        {
            string m = line.StartsWith("mac=") ? line.Substring(4).Trim() : "";
            if (System.Text.RegularExpressions.Regex.IsMatch(m, "^[0-9A-Fa-f]{12}$")) return m;
        }
        throw new Exception("PodPC hasn't chosen any AirPods yet");
    }

    static int Main(string[] args)
    {
        string outFile = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "hfp-result.txt");
        string msg; int rc = 1;
        try
        {
            if (args.Length < 2) throw new Exception("usage: hfp on|off|status <MAC>|active");
            string mac = args[1] == "active" ? Active() : args[1].Replace(":", "");
            var info = new BLUETOOTH_DEVICE_INFO { dwSize = Marshal.SizeOf(typeof(BLUETOOTH_DEVICE_INFO)), Address = Convert.ToUInt64(mac, 16) };
            int r = BluetoothGetDeviceInfo(IntPtr.Zero, ref info);
            if (r != 0) throw new Exception("device not found (" + r + ")");
            if (((info.ulClassofDevice >> 8) & 0x1F) != 0x04) throw new Exception("not headphones");     // major class: audio
            if (args[0] != "status")
            {
                var g = HandsFree;
                r = BluetoothSetServiceState(IntPtr.Zero, ref info, ref g, args[0] == "on" ? 1 : 0);
                if (r != 0) throw new Exception("BluetoothSetServiceState failed: " + r + (r == 5 ? " (needs admin)" : ""));
            }
            int n = 32; var list = new Guid[32];
            BluetoothEnumerateInstalledServices(IntPtr.Zero, ref info, ref n, list);
            bool on = Array.IndexOf(list, HandsFree, 0, n) >= 0;
            msg = info.szName + ": hands-free " + (on ? "ON" : "OFF");
            rc = 0;
        }
        catch (Exception ex) { msg = "error: " + ex.Message; }
        Console.WriteLine(msg);
        try { System.IO.File.WriteAllText(outFile, msg); } catch { }
        return rc;
    }
}
