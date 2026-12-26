// Updates.cs - "Tell me about updates". Off until you say yes, and as light as it can be:
//   - once a day, PodPC asks github.com for the address of the newest release: one request, answered by a redirect with no
//     page behind it (about 6 KB in all). It sends nothing about you or this PC, not even which version you have.
//   - it only says that there is a new version. It never downloads or installs anything.
//   - never while a full-screen app is in front, and a check that fails is simply tried again the next day.
using System;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Threading;

partial class App
{
    const string LatestUrl = "https://github.com/jallkay/PodPC/releases/latest";
    int updates = -1, updatesAsked;                       // -1 not answered yet, 0 no, 1 yes
    DateTime updateCheckedAt = DateTime.MinValue; string updateTold = "", updateNew;
    DispatcherTimer updateTimer;

    void StartUpdates()
    {
        updateTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(3) };       // not while the PC is still busy starting
        updateTimer.Tick += delegate { updateTimer.Interval = TimeSpan.FromHours(1); UpdateTick(); };
        updateTimer.Start();
    }

    internal static bool CheckDue(int setting, DateTime last, DateTime now) { return setting == 1 && ((now - last).TotalHours >= 24 || last > now); }

    // "https://github.com/.../releases/tag/v0.13.0" -> 0.13.0, if it's newer than what's running
    internal static string NewerThan(string address, Version mine)
    {
        var m = Regex.Match(address ?? "", @"/releases/tag/v(\d+\.\d+(?:\.\d+)?)$"); Version v;
        if (!m.Success || !Version.TryParse(m.Groups[1].Value, out v)) return null;
        return new Version(v.Major, v.Minor, Math.Max(0, v.Build)) > new Version(mine.Major, mine.Minor, Math.Max(0, mine.Build)) ? m.Groups[1].Value : null;
    }
    static Version Mine { get { return System.Reflection.Assembly.GetExecutingAssembly().GetName().Version; } }

    static string AskForLatest(out long ms)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
        var q = (HttpWebRequest)WebRequest.Create(LatestUrl);
        q.Method = "HEAD"; q.AllowAutoRedirect = false; q.UserAgent = "PodPC"; q.Timeout = 10000; q.KeepAlive = false;
        try { using (var r = (HttpWebResponse)q.GetResponse()) return r.Headers["Location"]; }
        finally { ms = sw.ElapsedMilliseconds; }
    }

    void UpdateTick()
    {
        if (quitting || Popup.FullScreenBusy()) return;
        if (updates < 0) { AskAboutUpdates(); return; }
        if (!CheckDue(updates, updateCheckedAt, DateTime.Now)) return;
        updateCheckedAt = DateTime.Now; SaveSettings();
        Task.Run(() =>
        {
            string where; long ms;
            try { where = AskForLatest(out ms); } catch (Exception ex) { Log("update check: no answer (" + ex.Message + ")"); return; }
            string v = NewerThan(where, Mine);
            Log("update check: " + (v == null ? "nothing newer" : v + " is out") + " (" + ms + " ms)");
            ui.BeginInvoke(new Action(() => TellAboutUpdate(v)));
        });
    }

    void TellAboutUpdate(string v)
    {
        updateNew = v; popup.SetUpdate(v);
        if (v == null || v == updateTold || popup.Busy) return;      // each version is mentioned once; after that only in the settings
        updateTold = v; SaveSettings();
        popup.ShowOffer("PodPC " + v + " is out", "See what's new and download it from GitHub.", "See what's new", "Later", OpenLatest, null);
        popup.ShowNear(false, 12);
    }
    static void OpenLatest() { try { System.Diagnostics.Process.Start(LatestUrl); } catch { } }

    // Asked at most three times, on different days. Closing the card counts as no.
    void AskAboutUpdates()
    {
        if (updatesAsked >= 3 || popup.Busy || popup.IsVisible || !popup.PopUps || (DateTime.Now - updateCheckedAt).TotalHours < 24) return;
        updatesAsked++; updateCheckedAt = DateTime.Now; SaveSettings();
        popup.ShowOffer("Tell you about new versions?", "PodPC would ask GitHub once a day. It sends nothing about you, and never installs anything by itself.", "Yes please", "No thanks",
            () => SetUpdates(true), () => SetUpdates(false));
        popup.ShowNear(false, 20);
    }

    void SetUpdates(bool on)
    {
        updates = on ? 1 : 0; Log("update check " + (on ? "on" : "off"));
        if (on) updateCheckedAt = DateTime.MinValue; else { updateNew = null; popup.SetUpdate(null); }
        SaveSettings(); RenderPopup();
        if (on) UpdateTick();
    }
}
