// Diagnostics.cs - over-ear (AirPods Max) handling, "Teach PodPC", connection metrics and the
// one-click problem report, so a model or PC nobody has tested can be fixed from a single zip file.
//
//   Teach PodPC (on the card's settings page): a one-minute guided check. You put the headphones on, take them off and
//   put them in the Smart Case; PodPC records the adverts in each state and works out which bit means
//   "on your head" and which means "in the Smart Case". The result goes in settings.txt (worn_bit,
//   smart_case_bit) and is used from then on.
//
//   Report a problem (tray menu): writes PodPC-report-<date>.zip to the Desktop with the logs, settings,
//   metrics and a system summary. Bluetooth addresses, the Windows user name and the PC name are replaced
//   before anything is written. With report_dir= in settings.txt (e.g. a shared OneDrive folder) a copy
//   goes there too.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

[assembly: System.Reflection.AssemblyTitle("PodPC")]
[assembly: System.Reflection.AssemblyProduct("PodPC")]
[assembly: System.Reflection.AssemblyCompany("jallkay")]
[assembly: System.Reflection.AssemblyDescription("AirPods switching between iPhone and Windows. Open source: https://github.com/jallkay/PodPC")]
[assembly: System.Reflection.AssemblyCopyright("MIT License")]
[assembly: System.Reflection.AssemblyVersion("0.13.0.0")]

partial class App
{
    string reportDir = "";

    // ------------------------------------------------------------------ over-ear adverts
    // AirPods Max send the same advert as AirPods, but with one battery (the other nibble reads "unknown")
    // and no charging case. This folds that into the two-bud state the rest of the app understands:
    // both "buds" carry the one battery, both are "in ear" while the headphones are worn.
    void NormaliseOverEar(PodState s) { FoldOverEar(s, wornBit, smartCaseBit); }
    static void FoldOverEar(PodState s, string wornBit, string smartCaseBit)
    {
        byte[] b = s.Bytes;
        int batt = Math.Max(s.L, s.R);
        bool chg = s.LChg || s.RChg;
        bool? worn = Bit(b, wornBit), inCase = Bit(b, smartCaseBit);
        bool w = worn ?? (b != null && b.Length > 5 && (b[5] & 0x0A) != 0);
        s.L = s.R = batt; s.LChg = s.RChg = chg;
        s.LEar = s.REar = w;
        s.BothInCase = inCase ?? false;
        s.Case = -1; s.CaseChg = false; s.LidOpen = false;
    }

    // "5:02" = byte 5, mask 0x02, set means yes; "5:02!" = clear means yes. Null when no rule is set.
    static bool? Bit(byte[] b, string rule)
    {
        if (string.IsNullOrEmpty(rule) || b == null) return null;
        try
        {
            bool inv = rule.EndsWith("!");
            var p = rule.TrimEnd('!').Split(':');
            int i = int.Parse(p[0]), mask = Convert.ToInt32(p[1], 16);
            if (i >= b.Length) return null;
            bool set = (b[i] & mask) != 0;
            return inv ? !set : set;
        }
        catch { return null; }
    }

    // ------------------------------------------------------------------ AAP frames worth learning from
    // Every distinct battery / ear / unknown AAP frame, while the model is over-ear or not in the model list.
    readonly HashSet<string> aapSeen = new HashSet<string>();
    void NoteAapFrame(byte[] f)
    {
        if (f == null || f.Length < 6) return;
        if (teach != null) teach.AddAap(f);
        if (!OverEar && Models.ContainsKey(model)) return;
        int op = f[4] | f[5] << 8;
        bool interesting = op == 0x04 || op == 0x06 || op == 0x09 || op == 0x1D || !KnownOps.Contains(op);
        if (!interesting) return;
        string hex = BitConverter.ToString(f);
        if (aapSeen.Count > 400 || !aapSeen.Add(hex)) return;
        try
        {
            string p = Path.Combine(dir, "aap-learn.log");
            if (File.Exists(p) && new FileInfo(p).Length > 1000000) File.Delete(p);
            File.AppendAllText(p, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " op " + op.ToString("X2") + " " + hex + Environment.NewLine);
        }
        catch { }
    }
    static readonly HashSet<int> KnownOps = new HashSet<int> { 0x04, 0x06, 0x09, 0x0E, 0x2E, 0x11, 0x19, 0x1D, 0x31, 0x4B };

    // The AirPods say what they are (e.g. A3454 = AirPods Max 2): switch to the headphones card if needed.
    void CheckModelNumber()
    {
        string mn = aap.Model;
        if (string.IsNullOrEmpty(mn)) return;
        Log("AirPods report model number " + mn + (aap.Firmware != null ? ", firmware " + aap.Firmware : ""));
        if (!OverEar && form != "buds" && OverEarModelNumbers.Contains(mn.Trim().ToUpperInvariant()))
        {
            OverEar = true;
            form = "overear"; var cur = Current; if (cur != null) cur.Form = form; NameCurrent();
            Log("model number " + mn + " is over-ear headphones: switching to the AirPods Max card");
            popup.SetOverEar(true, Current != null ? ColourOf(Current) : colour); popup.CanTeach = true;
            RenderPopup(); RefreshTray();
        }
    }

    // ------------------------------------------------------------------ metrics
    // Counted since PodPC started; written to metrics.txt every 15 minutes and into every report.
    int mTakeTries, mTakeOk, mTakeFail, mAapUp, mAapDown, mEvents;
    readonly List<double> mTakeSecs = new List<double>();
    DateTime mTakeAt = DateTime.MinValue, mTroubleShown = DateTime.MinValue;
    readonly List<DateTime> mRecentFails = new List<DateTime>();
    int mPrevPhase;
    DispatcherTimer metricsTimer;

    void MetricPhase(int p)
    {
        var now = DateTime.Now;
        if (p == 1 && mPrevPhase != 1) { mTakeTries++; mTakeAt = now; }
        else if (p == 2 && mPrevPhase == 1) { mTakeOk++; double s = (now - mTakeAt).TotalSeconds; if (mTakeSecs.Count < 500) mTakeSecs.Add(s); Log("metric: connected in " + s.ToString("0.0") + " s"); }
        else if (p == 0 && mPrevPhase == 1)
        {
            mTakeFail++; mRecentFails.Add(now);
            mRecentFails.RemoveAll(t => (now - t).TotalMinutes > 15);
            Log("metric: connect attempt ended without audio after " + (now - mTakeAt).TotalSeconds.ToString("0.0") + " s");
            // Two failures in 15 minutes: point at the report, at most once a day.
            if (mRecentFails.Count >= 2 && (now - mTroubleShown).TotalHours > 20 && !replay)
            {
                mTroubleShown = now;
                eventMsg = "Having trouble? Right-click PodPC \u203A Report a problem"; eventUntil = now.AddSeconds(8);
                RenderPopup(); popup.ShowNear(false, 8);
            }
        }
        mPrevPhase = p;
    }

    string MetricsText()
    {
        var sb = new StringBuilder();
        sb.AppendLine("PodPC metrics since " + started.ToString("yyyy-MM-dd HH:mm") + " (" + (DateTime.Now - started).TotalHours.ToString("0.0") + " h)");
        sb.AppendLine("model " + model.ToString("X4") + " " + devName + (OverEar ? " (over-ear)" : "") + (aap.Model != null ? ", reports " + aap.Model : "") + (aap.Firmware != null ? ", firmware " + aap.Firmware : ""));
        sb.AppendLine("switch to PC: tried " + mTakeTries + ", worked " + mTakeOk + ", no audio " + mTakeFail);
        if (mTakeSecs.Count > 0)
        {
            var o = mTakeSecs.OrderBy(x => x).ToList();
            sb.AppendLine("time to audio: median " + o[o.Count / 2].ToString("0.0") + " s, slowest " + o[o.Count - 1].ToString("0.0") + " s, fastest " + o[0].ToString("0.0") + " s");
        }
        sb.AppendLine("proxy service: connected " + mAapUp + "x, lost " + mAapDown + "x, open now " + AapFresh);
        sb.AppendLine("popup events: " + mEvents);
        sb.AppendLine("learned bits: worn " + (wornBit == "" ? "(default)" : wornBit) + ", smart case " + (smartCaseBit == "" ? "(default)" : smartCaseBit));
        return sb.ToString();
    }

    void InitDiagnostics()
    {
        aap.Changed += what => { if (what == "info") CheckModelNumber(); };
        if (link != null) link.ServiceUp += up => { if (up) mAapUp++; else mAapDown++; };
        metricsTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(15) };
        metricsTimer.Tick += delegate { try { File.WriteAllText(Path.Combine(dir, "metrics.txt"), MetricsText()); } catch { } };
        metricsTimer.Start();
    }

    // ------------------------------------------------------------------ Teach PodPC
    TeachSession teach;

    void ShowTeach()
    {
        var w = new TeachWindow(OverEar, devName);
        teach = new TeachSession { Step = -1 };
        w.StepStarted += step => { if (teach != null) { teach.Step = step; if (step >= 0) Log("teach: recording step " + (step + 1)); } };
        w.Finished += () =>
        {
            var t = teach; teach = null;
            if (t == null) return "Nothing was recorded.";
            string result = t.Analyse(OverEar);
            if (t.Worn != null) wornBit = t.Worn;
            if (t.SmartCase != null) smartCaseBit = t.SmartCase;
            SaveSettings();
            try { File.WriteAllText(Path.Combine(dir, "teach-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".txt"), t.Dump() + Environment.NewLine + result); } catch { }
            Log("teach: " + result.Replace(Environment.NewLine, " | "));
            return result;
        };
        w.Closed += delegate { teach = null; };
        w.Show(); w.Activate();
    }

    // ------------------------------------------------------------------ Report a problem
    void ShowReport()
    {
        var w = new ReportWindow();
        w.Create += note =>
        {
            try
            {
                string zip = CreateReport(note);
                System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + zip + "\"");
                return "Saved to your Desktop:\n" + Path.GetFileName(zip) + "\n\nSend this file to whoever set up PodPC. Bluetooth addresses and names in it are hidden."
                    + (reportDir != "" && Directory.Exists(reportDir) ? "\n\nA copy is also in " + reportDir + "." : "");
            }
            catch (Exception ex) { Log("report failed: " + ex.Message); return "Couldn't create the report: " + ex.Message; }
        };
        w.Show(); w.Activate();
    }

    string CreateReport(string note, string folder = null)
    {
        Log("report requested" + (string.IsNullOrEmpty(note) ? "" : ": " + note.Replace("\r", " ").Replace("\n", " ")));
        try { File.WriteAllText(Path.Combine(dir, "metrics.txt"), MetricsText()); } catch { }
        string desk = folder ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        string zip = Path.Combine(desk, "PodPC-report-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".zip");
        var red = new Redactor(mac, selfMac, pairs.SelectMany(p => new[] { p.Name, p.WinName }).Concat(hosts.Values.SelectMany(h => new[] { h.Name, h.Called })));
        using (var fs = File.Create(zip))
        using (var za = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            Action<string, string> add = (name, text) =>
            {
                var e = za.CreateEntry(name);
                using (var sw = new StreamWriter(e.Open(), new UTF8Encoding(false))) sw.Write(red.Clean(text));
            };
            add("what-happened.txt", string.IsNullOrEmpty(note) ? "(no description)" : note);
            add("system.txt", SystemSummary());
            add("metrics.txt", MetricsText());
            foreach (string f in new[] { "podpc.log", "podpc-diag.log", "aap-learn.log", "status.txt" })
            {
                string p = Path.Combine(dir, f);
                if (File.Exists(p)) add(f, Tail(p, 1500000));
            }
            string set = Path.Combine(dir, "settings.txt");
            if (File.Exists(set))
                add("settings.txt", string.Join(Environment.NewLine, File.ReadAllLines(set).Where(l => !l.StartsWith("keys=") && !l.StartsWith("fingerprint="))));
            foreach (string t in Directory.GetFiles(dir, "teach-*.txt").OrderBy(x => x).Reverse().Take(5)) add(Path.GetFileName(t), File.ReadAllText(t));
            string pd = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            string hci = Path.Combine(pd, @"PodPC\hci.log");
            if (File.Exists(hci)) try { add("hci.log", Tail(hci, 1500000)); } catch { }
        }
        if (folder == null && reportDir != "" && Directory.Exists(reportDir))
            try { File.Copy(zip, Path.Combine(reportDir, Path.GetFileName(zip)), true); } catch (Exception ex) { Log("report copy to report_dir failed: " + ex.Message); }
        Log("report saved: " + Path.GetFileName(zip));
        return zip;
    }

    static string Tail(string path, int max)
    {
        using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            long start = Math.Max(0, f.Length - max);
            f.Seek(start, SeekOrigin.Begin);
            using (var r = new StreamReader(f)) return (start > 0 ? "(earlier lines cut)\r\n" : "") + r.ReadToEnd();
        }
    }

    string SystemSummary()
    {
        var sb = new StringBuilder();
        sb.AppendLine("PodPC " + System.Reflection.Assembly.GetExecutingAssembly().GetName().Version + ", built " + File.GetLastWriteTime(System.Reflection.Assembly.GetExecutingAssembly().Location).ToString("yyyy-MM-dd HH:mm"));
        try
        {
            using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                if (k != null)
                {
                    string prod = (k.GetValue("ProductName") as string) ?? "Windows", build = (k.GetValue("CurrentBuild") as string) ?? "0";
                    int bn; if (int.TryParse(build, out bn) && bn >= 22000) prod = prod.Replace("Windows 10", "Windows 11");   // the registry still says 10
                    sb.AppendLine("  " + prod + " " + k.GetValue("DisplayVersion") + " build " + build + "." + k.GetValue("UBR"));
                }
        }
        catch { }
        sb.AppendLine("PC: " + DefaultHandoffName());
        sb.AppendLine("AirPods: model " + model.ToString("X4") + " \"" + devName + "\"" + (OverEar ? ", over-ear" : "") + ", colour " + (colour == "" ? "(not set)" : colour)
            + ", connected " + wasConnected + ", proxy " + (AapFresh ? "open" : "not running"));
        if (pairs.Count > 1) sb.AppendLine("  other pairs: " + string.Join(", ", pairs.Where(p => p.Mac != mac).Select(p => p.Model.ToString("X4") + (p.Paired ? "" : " (not paired)") + (p.Irk != null ? "" : " (no key yet)"))));
        if (aap.Model != null) sb.AppendLine("  reports model number " + aap.Model + ", firmware " + aap.Firmware);
        try
        {
            using (var s = new System.Management.ManagementObjectSearcher("SELECT Name, DeviceID, Status FROM Win32_PnPEntity WHERE PNPClass = 'Bluetooth'"))
                foreach (System.Management.ManagementObject o in s.Get())
                {
                    string id = (o["DeviceID"] as string) ?? "";
                    if (id.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase) || id.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase) || id.StartsWith("ROOT\\", StringComparison.OrdinalIgnoreCase))
                        sb.AppendLine("Bluetooth adapter: " + o["Name"] + " [" + id.Split('\\')[0] + "\\" + (id.Split('\\').Length > 1 ? id.Split('\\')[1] : "") + "] " + o["Status"]);
                }
        }
        catch (Exception ex) { sb.AppendLine("adapter query failed: " + ex.Message); }
        try
        {
            foreach (var sc in System.ServiceProcess.ServiceController.GetServices())
                if (sc.ServiceName == "PodPCProxy" || sc.ServiceName == "AirPodsBarHci" || sc.ServiceName == "bthserv")
                    sb.AppendLine("service " + sc.ServiceName + ": " + sc.Status);
        }
        catch { }
        return sb.ToString();
    }

    // Replaces Bluetooth addresses (kept apart by a short hash), the Windows user name and the PC name.
    sealed class Redactor
    {
        readonly string pods, self;
        // not \b: in device IDs the address is glued to "_C00000000" and "&", and both must still match
        static readonly Regex Colon = new Regex(@"(?<![0-9A-Fa-f:])[0-9A-Fa-f]{2}(?:[:-][0-9A-Fa-f]{2}){5}(?![0-9A-Fa-f:])");
        static readonly Regex Plain = new Regex(@"(?<![0-9A-Fa-f])[0-9A-Fa-f]{12}(?![0-9A-Fa-f])");
        readonly string[] names;            // what you call your AirPods and devices, and what Windows calls them
        public Redactor(string podsMac, string selfMac, IEnumerable<string> own)
        {
            names = own.Where(n => !string.IsNullOrEmpty(n) && n.Length > 2 && !n.StartsWith("AirPods", StringComparison.OrdinalIgnoreCase)).Distinct().OrderByDescending(n => n.Length).ToArray();
            pods = Norm(podsMac); self = Norm(selfMac);
        }
        static string Norm(string m) { return string.IsNullOrEmpty(m) ? "" : m.Replace(":", "").Replace("-", "").ToUpperInvariant(); }
        string Label(string raw)
        {
            string n = Norm(raw);
            if (n.All(c => c == '0') || n == "00805F9B34FB") return raw;     // the Bluetooth base UUID, not an address
            if (n == pods) return "<airpods>";
            if (n == self) return "<this-pc>";
            uint h = 2166136261;
            foreach (char c in n) { h ^= c; h *= 16777619; }
            return "<bt-" + (h & 0xFFFFFF).ToString("x6") + ">";
        }
        public string Clean(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            text = Colon.Replace(text, m => Label(m.Value));
            text = Plain.Replace(text, m => Label(m.Value));
            foreach (string n in names) text = Regex.Replace(text, Regex.Escape(n), "<name>", RegexOptions.IgnoreCase);
            foreach (var pair in new[] { new[] { Environment.UserName, "<user>" }, new[] { Environment.MachineName, "<pc>" } })
                if (!string.IsNullOrEmpty(pair[0]) && pair[0].Length > 2)
                    text = Regex.Replace(text, Regex.Escape(pair[0]), pair[1], RegexOptions.IgnoreCase);
            return text;
        }
    }
}

// ------------------------------------------------------------------ what Teach PodPC records and works out
sealed class TeachSession
{
    public int Step;                                      // 0 worn, 1 off and held, 2 in the Smart Case
    readonly List<byte[]>[] adverts = { new List<byte[]>(), new List<byte[]>(), new List<byte[]>() };
    readonly List<string>[] aapEar = { new List<string>(), new List<string>(), new List<string>() };
    public string Worn, SmartCase;

    public void Add(PodState s) { if (s.Bytes != null && Step >= 0 && Step < 3) adverts[Step].Add(s.Bytes); }
    public void AddAap(byte[] f)
    {
        if (Step < 0 || Step > 2 || f.Length < 8) return;
        int op = f[4] | f[5] << 8;
        if (op == 0x06) aapEar[Step].Add(f[6].ToString("X2") + "/" + f[7].ToString("X2"));
    }

    // A bit that holds one value in every advert of step a and the opposite value in every advert of step b.
    static string Separating(List<byte[]> a, List<byte[]> b)
    {
        if (a.Count < 2 || b.Count < 2) return null;
        int len = Math.Min(a.Min(x => x.Length), b.Min(x => x.Length));
        // only the plain part of the advert: from byte 11 on it's encrypted, so it changes every time
        foreach (int i in new[] { 5, 8, 9, 7, 10 })
        {
            if (i >= len) continue;
            for (int bit = 0; bit < 8; bit++)
            {
                int mask = 1 << bit;
                if (i == 8 && mask <= 0x07) continue;                     // the lid counter, not a state
                bool a0 = (a[0][i] & mask) != 0;
                if (a.Any(x => ((x[i] & mask) != 0) != a0)) continue;
                if (b.Any(x => ((x[i] & mask) != 0) == a0)) continue;
                return i + ":" + mask.ToString("X2") + (a0 ? "" : "!");
            }
        }
        return null;
    }

    public string Analyse(bool overEar)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Adverts recorded: on head " + adverts[0].Count + ", off " + adverts[1].Count + ", Smart Case " + adverts[2].Count + ".");
        Worn = Separating(adverts[0], adverts[1]);
        if (Worn != null) sb.AppendLine("Learned: 'on your head' is " + Describe(Worn) + ".");
        else sb.AppendLine(adverts[0].Count < 2 || adverts[1].Count < 2
            ? "Not enough adverts to learn 'on your head'. Keep the headphones near the PC and try again."
            : "Couldn't find a signal for 'on your head' in the adverts; PodPC will rely on the defaults (and on the proxy, if it's installed).");
        if (adverts[2].Count >= 2)
        {
            SmartCase = Separating(adverts[2], adverts[1]);
            sb.AppendLine(SmartCase != null ? "Learned: 'in the Smart Case' is " + Describe(SmartCase) + "." : "Couldn't find a signal for the Smart Case.");
        }
        else sb.AppendLine("The headphones went quiet in the Smart Case (that's normal: they sleep), so PodPC treats silence as 'put away'.");
        for (int i = 0; i < 3; i++)
            if (aapEar[i].Count > 0) sb.AppendLine("Proxy ear reports in step " + (i + 1) + ": " + string.Join(", ", aapEar[i].Distinct()));
        return sb.ToString().TrimEnd();
    }

    static string Describe(string rule) { var p = rule.TrimEnd('!').Split(':'); return "byte " + p[0] + " bit 0x" + p[1] + (rule.EndsWith("!") ? " clear" : " set"); }

    public string Dump()
    {
        var sb = new StringBuilder();
        string[] names = { "on head", "off, in hand", "in Smart Case" };
        for (int i = 0; i < 3; i++)
        {
            sb.AppendLine("== " + names[i] + " (" + adverts[i].Count + " adverts)");
            foreach (var hex in adverts[i].Select(x => BitConverter.ToString(x)).Distinct()) sb.AppendLine(hex);
        }
        return sb.ToString();
    }
}

// ------------------------------------------------------------------ the two small windows
sealed class TeachWindow : Window
{
    public event Action<int> StepStarted;            // 0..2 record that step, -1 pause recording
    public event Func<string> Finished;
    readonly TextBlock big = new TextBlock { FontSize = 20, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
    readonly TextBlock small = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.FromRgb(90, 90, 100)) };
    readonly Button go = new Button { Content = "Start", Width = 130, Height = 34, Margin = new Thickness(0, 18, 0, 0), IsDefault = true };
    readonly Button skip = new Button { Content = "Skip this step", Width = 120, Height = 34, Margin = new Thickness(0, 18, 10, 0), Visibility = Visibility.Collapsed };
    readonly DispatcherTimer tick = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
    readonly string[] say;
    int step = -1, left;
    string state = "intro";                          // intro, waiting, recording, done

    public TeachWindow(bool overEar, string name)
    {
        Title = "Teach PodPC"; Width = 460; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen; Topmost = true;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        say = overEar
            ? new[] { "Put your " + name + " on your head.", "Take them off and hold them in your hand.", "Put them in the Smart Case." }
            : new[] { "Put both AirPods in your ears.", "Take them out and hold them in your hand.", "Put them in the case and leave the lid open." };
        var sp = new StackPanel { Margin = new Thickness(26, 22, 26, 22) };
        big.Text = "Let PodPC learn your " + name + ".";
        small.Text = "Three steps of 8 seconds each. Keep them within a metre or two of this PC. This only listens to what they broadcast and changes nothing on them.";
        sp.Children.Add(big); sp.Children.Add(small);
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        row.Children.Add(skip); row.Children.Add(go);
        sp.Children.Add(row);
        Content = sp;
        go.Click += delegate { Press(); };
        skip.Click += delegate { if (state == "waiting") Finish(); };
        tick.Tick += delegate
        {
            left--;
            if (left > 0) { small.Text = "Recording\u2026 " + left + " s"; return; }
            tick.Stop();
            if (StepStarted != null) StepStarted(-1);
            if (step < 2) ShowStep(step + 1); else Finish();
        };
        Closed += delegate { tick.Stop(); };
    }

    void Press()
    {
        if (state == "intro") ShowStep(0);
        else if (state == "waiting")
        {
            state = "recording";
            if (StepStarted != null) StepStarted(step);
            left = 8; small.Text = "Recording\u2026 8 s"; go.IsEnabled = false; skip.Visibility = Visibility.Collapsed;
            tick.Start();
        }
        else if (state == "done") Close();
    }

    void ShowStep(int s)
    {
        step = s; state = "waiting";
        big.Text = (s + 1) + " of 3. " + say[s];
        small.Text = "Press Ready once they're there.";
        go.Content = "Ready"; go.IsEnabled = true;
        skip.Visibility = s == 2 ? Visibility.Visible : Visibility.Collapsed;
    }

    void Finish()
    {
        state = "done";
        if (StepStarted != null) StepStarted(-1);
        string r = Finished != null ? Finished() : "";
        big.Text = "Done";
        small.Text = r + "\n\nIf something still looks wrong, right-click PodPC \u203A Report a problem.";
        skip.Visibility = Visibility.Collapsed;
        go.Content = "Close"; go.IsEnabled = true;
    }
}

sealed class ReportWindow : Window
{
    public event Func<string, string> Create;
    public ReportWindow()
    {
        Title = "Report a problem"; Width = 460; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen; Topmost = true;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        var sp = new StackPanel { Margin = new Thickness(26, 22, 26, 22) };
        var big = new TextBlock { Text = "What went wrong?", FontSize = 20, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) };
        var small = new TextBlock { Text = "A sentence or two is plenty, with roughly when it happened (\"10 past 3, pressed Use on this PC, nothing came out\").", FontSize = 13, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.FromRgb(90, 90, 100)) };
        var box = new TextBox { Height = 90, Margin = new Thickness(0, 12, 0, 0), TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontSize = 13 };
        var quick = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        foreach (string q in new[] { "Didn't connect", "Sound came from the speakers", "Popup didn't show", "Wrong status or battery", "Slow to switch" })
        {
            var b = new Button { Content = q, Margin = new Thickness(0, 0, 6, 6), Padding = new Thickness(8, 3, 8, 3) };
            b.Click += delegate { box.Text = (box.Text.Length > 0 ? box.Text.TrimEnd() + ". " : "") + q + " (around " + DateTime.Now.ToString("HH:mm") + ")"; box.Focus(); box.CaretIndex = box.Text.Length; };
            quick.Children.Add(b);
        }
        var go = new Button { Content = "Create report", Width = 150, Height = 34, Margin = new Thickness(0, 14, 0, 0), HorizontalAlignment = HorizontalAlignment.Right, IsDefault = true };
        sp.Children.Add(big); sp.Children.Add(small); sp.Children.Add(quick); sp.Children.Add(box); sp.Children.Add(go);
        Content = sp;
        go.Click += delegate
        {
            if (go.Content as string == "Close") { Close(); return; }
            go.IsEnabled = false;
            string r = Create != null ? Create(box.Text) : "";
            sp.Children.Clear();
            sp.Children.Add(new TextBlock { Text = "Report ready", FontSize = 20, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
            sp.Children.Add(new TextBlock { Text = r, FontSize = 13, TextWrapping = TextWrapping.Wrap });
            go.Content = "Close"; go.IsEnabled = true; sp.Children.Add(go);
        };
    }
}
