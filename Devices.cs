// Devices.cs - every pair of AirPods this PC knows, and the Apple devices they're shared with.
//
//   One pair is "the" pair at any moment: the card, the switching and the settings are about it. The others wait
//   with their own name, colour, identity key and settings (devices.txt), and PodPC moves to one of them when
//     - it connects to this PC,
//     - you open its case right next to the PC,
//     - you put it on, and you've used it on this PC before, or
//     - you pick it under Settings > Known devices.
//   It never leaves a pair that's connected to this PC, and never changes pair during a call.
//
//   A pair PodPC hasn't been used with yet doesn't come over by itself: it may be someone else's, paired with a
//   shared PC, and playing something here must not pull it off their iPhone.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

// ---------------------------------------------------------------- what's remembered about a pair
sealed class Pair
{
    public string Mac = "", Name = "", WinName = "";              // Name: yours, "" = none given
    public int Model;
    public string Colour = "", Form = "", WornBit = "", SmartCaseBit = "";
    public int Auto = -1;                                         // 1 comes over by itself, 0 doesn't, -1 not used on this PC yet
    public int FpL = -1, FpR = -1, FpC = -1; public DateTime FpAt = DateTime.MinValue;
    public byte[] Irk, Enc;
    public int ColourCode = -1;                                   // the number the AirPods broadcast for their colour
    public float Volume = -1;                                     // on this PC, 0-1
    public bool SmartSaved; public bool? SmartPending; public int SmartWasMode = -1, SmartWasVolume = -1;

    // right now
    public bool Paired, Linked;
    public PodState Adv;                                          // its latest advert, recognised by its own key
    public DateTime LinkedAt = DateTime.MinValue, WornAt = DateTime.MinValue, OpenAt = DateTime.MinValue;   // when each last began
    public readonly Dictionary<ulong, bool> Checked = new Dictionary<ulong, bool>();
}

// An iPhone, iPad or Mac that has shared a pair with this PC.
sealed class HostDevice { public string Mac = "", Kind = "", Name = "", Called = ""; public readonly HashSet<string> With = new HashSet<string>(); }      // With: the pairs it was seen using

partial class App
{
    readonly List<Pair> pairs = new List<Pair>();
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, HostDevice> hosts = new System.Collections.Concurrent.ConcurrentDictionary<string, HostDevice>();
    string pairOwner = "", colourFor = "";       // whose settings settings.txt holds; a colour chosen in setup
    bool autoUnset;                              // the current pair hasn't been used on this PC yet
    volatile int pairGen;                        // goes up with every change of pair, so late results for the old one are dropped
    DateTime pairChangedAt = DateTime.MinValue;
    volatile HashSet<int> pairModels = new HashSet<int>();

    // ---------------------------------------------------------------- names
    static bool IsOverEar(int m, string form, string winName)
    {
        return form == "overear" || (form != "buds" && (OverEarModels.Contains(m) || (winName ?? "").IndexOf("Max", StringComparison.OrdinalIgnoreCase) >= 0));
    }
    static bool IsOverEar(Pair p) { return IsOverEar(p.Model, p.Form, p.WinName); }

    // What Apple calls them; for a model we don't know, what Windows calls them.
    static string ModelName(Pair p)
    {
        string m;
        if (Models.TryGetValue(p.Model, out m)) return m;
        if (IsOverEar(p)) return "AirPods Max";
        return p.WinName != "" ? p.WinName : "AirPods";
    }

    // Windows adds this to AirPods that are in Find My.
    static string WindowsName(string n)
    {
        n = (n ?? "").Trim(); const string tail = " - Find My";
        return n.EndsWith(tail, StringComparison.OrdinalIgnoreCase) ? n.Substring(0, n.Length - tail.Length).Trim() : n;
    }

    // Your name for them, else the model. Two pairs of the same model need telling apart: then the name from Windows, if
    // it says more than "AirPods Pro", else a number.
    string TitleOf(Pair p)
    {
        if (p.Name != "") return p.Name;
        string m = ModelName(p);
        var same = pairs.Where(x => x.Name == "" && ModelName(x) == m).ToList();
        if (same.Count < 2) return m;
        Func<Pair, bool> personal = x => x.WinName != "" && !x.WinName.StartsWith("AirPods", StringComparison.OrdinalIgnoreCase) && same.Count(y => y.WinName == x.WinName) == 1;
        if (personal(p)) return p.WinName;
        int n = same.Where(x => !personal(x)).ToList().IndexOf(p);
        return n <= 0 ? m : m + " (" + (n + 1) + ")";
    }

    // AirPods broadcast a number for their colour next to their battery; it means something different for each model. 17 was
    // measured here on (PRODUCT)RED ones. The others are as noted by open-source projects that agree with each other
    // (show-all-batteries, clangnotch, isola, Momentum's continuity table, AirPodsDesktop); the list for the USB-C and Max 2
    // runs on in Apple's order, 12 to 17. A number that isn't here is logged, and the headphones are drawn in silver.
    static readonly Dictionary<int, string> ColourCodes = new Dictionary<int, string> {
        { 0x200A << 8 | 0x00, "silver" }, { 0x200A << 8 | 0x10, "silver" }, { 0x200A << 8 | 0x02, "pink" }, { 0x200A << 8 | 0x03, "skyblue" },
        { 0x200A << 8 | 0x0F, "spacegray" }, { 0x200A << 8 | 0x11, "green" },
        { 0x201F << 8 | 0x12, "midnight" }, { 0x201F << 8 | 0x13, "starlight" }, { 0x201F << 8 | 0x14, "blue" }, { 0x201F << 8 | 0x15, "orange" }, { 0x201F << 8 | 0x16, "purple" },
        { 0x202D << 8 | 0x12, "midnight" }, { 0x202D << 8 | 0x13, "starlight" }, { 0x202D << 8 | 0x14, "blue" }, { 0x202D << 8 | 0x15, "orange" }, { 0x202D << 8 | 0x16, "purple" },
        { 0x202D << 8 | 0x17, "red" } };
    internal static string ColourOf(int model, int code) { string c; return code >= 0 && ColourCodes.TryGetValue(model << 8 | code, out c) ? c : ""; }
    string ColourOf(Pair p) { return p.Mac == mac && colour != "" ? colour : p.Mac != mac && p.Colour != "" ? p.Colour : ColourOf(p.Model, p.ColourCode); }
    void NoteColour(Pair p, byte[] d)
    {
        if (p == null || d.Length < 10 || Flashing(d) || p.ColourCode == d[9]) return;
        p.ColourCode = d[9];
        if (IsOverEar(p)) Log("colour number " + d[9].ToString("X2") + " for model " + p.Model.ToString("X4") + (ColourOf(p.Model, d[9]) == "" ? ": not known yet, please report it with the colour they are" : ": " + ColourOf(p.Model, d[9])));
        SaveDevices();
        if (p.Mac == mac && OverEar) { popup.SetOverEar(true, ColourOf(p)); if (popup.IsVisible) RenderPopup(); }
    }

    static string CleanName(string s)
    {
        s = new string((s ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        return s.Length > 40 ? s.Substring(0, 40).Trim() : s;
    }

    string HostName(string m)
    {
        HostDevice h; string kind = null;
        if (m != null)
        {
            if (hosts.TryGetValue(m, out h)) { if (h.Name != "") return h.Name; if (h.Kind != "") kind = h.Kind; }
            if (kind == null) aap.HostKind.TryGetValue(m, out kind);
        }
        if (kind != null) return "your " + kind;
        return m != null && hosts.Count > 1 ? "your other device" : "your iPhone";
    }

    void NoteHosts()
    {
        bool news = false;
        foreach (var m in aap.Connected.Concat(aap.HostKind.Keys).Distinct().ToList())
        {
            if (selfMac == null || m == selfMac) continue;
            HostDevice h; string kind;
            if (!hosts.TryGetValue(m, out h)) { hosts[m] = h = new HostDevice { Mac = m }; news = true; }
            if (mac != "" && aap.Connected.Contains(m) && h.With.Add(mac))
            {
                news = true; if (OthersWith(mac) == 2) Log("these AirPods are used with two other Apple devices: this PC will let go of them when it's done");
            }
            if (aap.HostKind.TryGetValue(m, out kind) && kind != h.Kind) { h.Kind = kind; news = true; }
            string called; if (aap.HostCalled.TryGetValue(m, out called) && CleanName(called) != h.Called) { h.Called = CleanName(called); news = true; }
        }
        if (news) SaveDevices();
    }

    // ---------------------------------------------------------------- devices.txt
    Pair FindPair(string m) { return pairs.FirstOrDefault(p => p.Mac == m); }
    Pair Current { get { return FindPair(mac); } }

    Pair EnsurePair(string m, int mdl)
    {
        var p = FindPair(m);
        if (p == null) { p = new Pair { Mac = m }; pairs.Add(p); }
        if (mdl != 0) p.Model = mdl;
        return p;
    }

    void StorePair(Pair p)
    {
        p.Colour = colour; p.Form = form; p.WornBit = wornBit; p.SmartCaseBit = smartCaseBit;
        p.Auto = autoUnset ? -1 : auto ? 1 : 0;
        p.FpL = fpL; p.FpR = fpR; p.FpC = fpC; p.FpAt = fpAt; p.Irk = fpIrk; p.Enc = fpEnc;
        p.Volume = volume.Last;
        p.SmartSaved = smartSaved; p.SmartPending = smartPending; p.SmartWasMode = smartWasMode; p.SmartWasVolume = smartWasVolume;
    }

    void LoadPair(Pair p)
    {
        mac = p.Mac; model = p.Model; colour = p.Colour; form = p.Form; wornBit = p.WornBit; smartCaseBit = p.SmartCaseBit;
        autoUnset = p.Auto < 0; auto = p.Auto == 1;
        fpL = p.FpL; fpR = p.FpR; fpC = p.FpC; fpAt = p.FpAt; fpCAt = DateTime.MinValue; fpIrk = p.Irk; fpEnc = p.Enc;
        volume.Last = p.Volume;
        smartSaved = p.SmartSaved; smartPending = p.SmartPending; smartWasMode = p.SmartWasMode; smartWasVolume = p.SmartWasVolume;
    }

    string DevicesPath { get { return Path.Combine(dir, "devices.txt"); } }

    void SaveDevices()
    {
        if (testing) return;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var sb = new StringBuilder("# The AirPods and Apple devices PodPC knows. Change names in PodPC: Settings > Known devices.\r\n");
        var cur = Current; if (cur != null) StorePair(cur);
        foreach (var p in pairs)
        {
            sb.Append("[airpods ").Append(p.Mac).Append("]\r\n");
            sb.Append("name=").Append(p.Name).Append("\r\nwindows_name=").Append(p.WinName).Append("\r\nmodel=").Append(p.Model.ToString("X4"));
            sb.Append("\r\nauto=").Append(p.Auto).Append("\r\ncolour=").Append(p.Colour).Append("\r\ncolour_code=").Append(p.ColourCode).Append("\r\nform=").Append(p.Form);
            sb.Append("\r\nworn_bit=").Append(p.WornBit).Append("\r\nsmart_case_bit=").Append(p.SmartCaseBit);
            sb.Append("\r\nsmart=").Append(p.SmartSaved ? 1 : 0).Append(",").Append(p.SmartPending == null ? -1 : p.SmartPending.Value ? 1 : 0).Append(",").Append(p.SmartWasMode).Append(",").Append(p.SmartWasVolume);
            sb.Append("\r\nfingerprint=").Append(p.FpL).Append(",").Append(p.FpR).Append(",").Append(p.FpC).Append(",").Append(p.FpAt.ToString("yyyyMMddHHmmss", inv));
            sb.Append("\r\nvolume=").Append(p.Volume.ToString("0.00", inv));
            string k = ProtectKeys(p.Irk, p.Enc); if (k != null) sb.Append("\r\nkeys=").Append(k);
            sb.Append("\r\n");
        }
        foreach (var h in hosts.Values)
            sb.Append("[device ").Append(h.Mac).Append("]\r\nname=").Append(h.Name).Append("\r\nkind=").Append(h.Kind).Append("\r\ncalled=").Append(h.Called).Append("\r\nwith=").Append(string.Join(",", h.With)).Append("\r\n");
        try { File.WriteAllText(DevicesPath, sb.ToString()); } catch (Exception ex) { Log("devices: couldn't save: " + ex.Message); }
    }

    void LoadDevices()
    {
        string[] lines;
        try { lines = File.ReadAllLines(DevicesPath); } catch { return; }
        Pair p = null; HostDevice h = null;
        foreach (var line in lines)
            try
            {
                if (line.StartsWith("#")) continue;
                if (line.StartsWith("["))
                {
                    p = null; h = null;
                    var s = line.Trim('[', ']', ' ').Split(' ');
                    if (s.Length != 2) continue;
                    if (s[0] == "airpods" && System.Text.RegularExpressions.Regex.IsMatch(s[1], "^[0-9A-F]{12}$")) p = EnsurePair(s[1], 0);
                    else if (s[0] == "device") hosts[s[1]] = h = new HostDevice { Mac = s[1] };
                    continue;
                }
                var kv = line.Split(new[] { '=' }, 2); if (kv.Length < 2) continue;
                string k = kv[0].Trim(), v = kv[1].Trim();
                if (h != null) { if (k == "name") h.Name = CleanName(v); else if (k == "kind") h.Kind = v; else if (k == "called") h.Called = CleanName(v); else if (k == "with") foreach (var w in v.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)) h.With.Add(w); }
                if (p == null) continue;
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                if (k == "name") p.Name = CleanName(v);
                else if (k == "windows_name") p.WinName = WindowsName(v);
                else if (k == "model") p.Model = Convert.ToInt32(v, 16);
                else if (k == "volume") p.Volume = float.Parse(v, inv);
                else if (k == "auto") p.Auto = int.Parse(v, inv);
                else if (k == "colour") p.Colour = v;
                else if (k == "colour_code") p.ColourCode = int.Parse(v, inv);
                else if (k == "form") p.Form = v;
                else if (k == "worn_bit") p.WornBit = v;
                else if (k == "smart_case_bit") p.SmartCaseBit = v;
                else if (k == "smart")
                {
                    var f = v.Split(',').Select(x => int.Parse(x, inv)).ToArray();
                    p.SmartSaved = f[0] == 1; p.SmartPending = f[1] < 0 ? (bool?)null : f[1] == 1; p.SmartWasMode = f[2]; p.SmartWasVolume = f[3];
                }
                else if (k == "fingerprint")
                {
                    var f = v.Split(',');
                    p.FpL = int.Parse(f[0], inv); p.FpR = int.Parse(f[1], inv); p.FpC = int.Parse(f[2], inv);
                    p.FpAt = DateTime.ParseExact(f[3], "yyyyMMddHHmmss", inv);
                }
                else if (k == "keys") UnprotectKeys(v, out p.Irk, out p.Enc);
            }
            catch { Log("devices: couldn't read a line"); }
    }

    static string ProtectKeys(byte[] irk, byte[] enc)
    {
        if (irk == null || enc == null || irk.Length != 16 || enc.Length != 16) return null;
        return Convert.ToBase64String(System.Security.Cryptography.ProtectedData.Protect(irk.Concat(enc).ToArray(), null, System.Security.Cryptography.DataProtectionScope.CurrentUser));
    }
    static void UnprotectKeys(string v, out byte[] irk, out byte[] enc)
    {
        irk = enc = null;
        try
        {
            var raw = System.Security.Cryptography.ProtectedData.Unprotect(Convert.FromBase64String(v), null, System.Security.Cryptography.DataProtectionScope.CurrentUser);
            if (raw.Length == 32) { irk = raw.Take(16).ToArray(); enc = raw.Skip(16).ToArray(); }
        }
        catch { }
    }

    // settings.txt holds the current pair's settings. If it now names another pair (chosen in setup, or --mac), what's in
    // it still belongs to the old one: put that away, and take out what we know about the new one.
    void SortOutPairs()
    {
        string now = mac; int nowModel = model;
        string owner = pairOwner != "" ? pairOwner : keysFor != "" ? keysFor : mac;
        LoadDevices();
        if (now == "") return;
        var known = FindPair(now);
        if (owner != now)
        {
            var old = EnsurePair(owner, 0);
            StorePair(old);
            LoadPair(EnsurePair(now, nowModel));
        }
        else { volume.Last = EnsurePair(now, nowModel).Volume; autoUnset = known != null && known.Auto < 0 && !auto; }
        if (colourFor != "")
        {
            var f = colourFor.Split(',');
            if (f.Length == 2 && f[0] == now) colour = f[1];
            else if (f.Length == 2) { var p = FindPair(f[0]); if (p != null) p.Colour = f[1]; }
            colourFor = "";
        }
    }

    // ---------------------------------------------------------------- which pairs are here (sense thread, every few seconds)
    sealed class Found { public string Mac, WinName; public int Model; public bool Linked; }
    void LookForPairs()
    {
        var list = new List<Found>();
        foreach (var a in Native.FindAirPods())
        {
            if (list.Any(x => x.Mac == a.Key)) continue;
            uint dn = Native.FindDevNode(a.Key);
            list.Add(new Found { Mac = a.Key, Model = a.Value, Linked = dn != 0 && Native.IsConnected(dn), WinName = dn != 0 ? WindowsName(Native.FriendlyName(dn)) : "" });
        }
        ui.BeginInvoke(new Action(() => { try { UpdatePairs(list); } catch (Exception ex) { Log("pairs: " + ex.Message); } }));
    }

    void UpdatePairs(List<Found> list)
    {
        if (list.Count == 0) { foreach (var p in pairs) p.Linked = false; return; }      // the adapter is away: nothing is known, nothing is forgotten
        bool news = false;
        foreach (var f in list)
        {
            var p = FindPair(f.Mac);
            if (p == null) { p = EnsurePair(f.Mac, f.Model); news = true; Log("another pair of AirPods is paired with this PC: model " + f.Model.ToString("X4")); }
            if (p.Model != f.Model) { p.Model = f.Model; news = true; if (p.Mac == mac) { model = f.Model; BindPair(); popup.SetModel(model); popup.SetOverEar(OverEar, ColourOf(p)); } }
            if (f.WinName != "" && f.WinName != p.WinName) { p.WinName = f.WinName; news = true; }
            if (!p.Paired) { p.Paired = true; news = true; }
            if (f.Linked && !p.Linked) p.LinkedAt = DateTime.Now;
            p.Linked = f.Linked;
        }
        foreach (var p in pairs) if (p.Paired && !list.Any(f => f.Mac == p.Mac)) { p.Paired = p.Linked = false; news = true; }
        if (news)
        {
            pairModels = new HashSet<int>(pairs.Select(p => p.Model));
            NameCurrent(); SaveDevices();
            if (link != null) link.SendLine("pods");
            RefreshTray(); if (popup.IsVisible) RenderPopup();
        }
        var fresh = justPaired != null && (DateTime.Now - justPairedAt).TotalSeconds < 60 ? FindPair(justPaired) : null;
        if (fresh != null && fresh.Paired && !PairBusy) { justPaired = null; SwitchPair(fresh, "just set up", true); }
        if (mac == "" && pairs.Count == 1 && pairs[0].Auto < 0) pairs[0].Auto = 1;      // the only pair there is: yours
        if (mac == "") SwitchPair(list.OrderByDescending(f => f.Linked).Select(f => FindPair(f.Mac)).First(), "first pair found", false);
        ConsiderPairs();
    }

    void NameCurrent() { var p = Current; if (p != null) devName = TitleOf(p); }

    // ---------------------------------------------------------------- adverts: whose are they?
    // Off the UI thread: is this from a model we have at all?
    bool Interesting(byte[] d) { return d.Length >= 11 && d[0] == 0x07 && (pairModels.Contains(d[3] | d[4] << 8) || (d[3] | d[4] << 8) == model); }

    void OnRawAdvert(byte[] d, int rssi, ulong addr)
    {
        int m = d[3] | d[4] << 8;
        if (KeyCheck(addr) != 1)
            foreach (var p in pairs)
            {
                if (p.Mac == mac || p.Irk == null || p.Irk.Length != 16) continue;
                bool his; if (p.Checked.Count > 2000) p.Checked.Clear();
                if (!p.Checked.TryGetValue(addr, out his)) p.Checked[addr] = his = ResolvesTo(p.Irk, addr);
                if (!his) continue;
                var o = PodState.Parse(d, m, rssi, addr);
                if (o == null) return;
                if (IsOverEar(p)) FoldOverEar(o, p.WornBit, p.SmartCaseBit);
                NoteColour(p, d);
                var was = p.Adv != null && (o.At - p.Adv.At).TotalSeconds < 20 ? p.Adv : null;
                if (o.AnyInEar && (was == null || !was.AnyInEar)) p.WornAt = o.At;
                if (o.BothInCase && o.LidOpen && (was == null || !was.LidOpen || !was.BothInCase)) p.OpenAt = o.At;
                p.Adv = o;
                ConsiderPairs();
                if (Flashing(d)) NoteNewcomer(d, rssi, addr, true);
                return;                              // known to be another pair: never taken for the current one
            }
        if (MaybeNew(d, rssi)) NoteNewcomer(d, rssi, addr, KeyCheck(addr) == 1);
        if (m != model || Flashing(d)) return;       // seen on AirPods Max 2: while it flashes, their real address is where the battery usually is
        var s = PodState.Parse(d, model, rssi, addr);
        if (s != null) { OnAdvert(s); if (mine != null && mine.Addr == addr) NoteColour(Current, d); }      // only once it's known to be ours
    }

    // ---------------------------------------------------------------- moving to another pair
    // Why PodPC should move from the current pair (a) to another (b), or null. Ages are in seconds.
    internal static string WhyFollow(bool aLinked, double aHeard, bool aWorn, bool bLinked, double bHeard, bool bWorn, bool bCaseOpen, int bRssi, bool bUsedHere, int floor)
    {
        if (aLinked) return null;
        if (bLinked) return "they connected to this PC";
        bool aInUse = aWorn && aHeard < 20;
        if (aInUse || bHeard > 5) return null;
        if (bCaseOpen && bRssi >= -58) return "their case was opened next to the PC";
        if (bWorn && bUsedHere && bRssi >= floor) return "you put them on";
        return null;
    }

    bool PairBusy { get { return busyAct || hfBusy || hfAutoOn || micCallApp != null || (popup != null && popup.Phase == 1); } }

    void ConsiderPairs()
    {
        var now = DateTime.Now;
        if (PairBusy || (now - pairChangedAt).TotalSeconds < 8 || bt != Bt.Ok) return;
        double aHeard = mine == null ? 9999 : (now - mine.At).TotalSeconds;
        foreach (var p in pairs)
        {
            if (p.Mac == mac || !p.Paired) continue;
            var s = p.Adv; bool over = IsOverEar(p);
            // only what began after the last change of pair counts, or picking a pair by hand would be undone at once
            string why = WhyFollow(linkedHere, aHeard, mine != null && mine.AnyInEar, p.Linked && p.LinkedAt > pairChangedAt,
                s == null ? 9999 : (now - s.At).TotalSeconds, s != null && s.AnyInEar && p.WornAt > pairChangedAt,
                s != null && !over && s.BothInCase && s.LidOpen && p.OpenAt > pairChangedAt, s == null ? -127 : s.Rssi, p.Auto == 1, minRssi);
            if (why == null) continue;
            SwitchPair(p, why, false);
            return;
        }
    }

    // Everything about the old pair is put away, everything about the new one taken out.
    bool SwitchPair(Pair p, string why, bool byUser)
    {
        if (p == null || p.Mac == mac) return p != null;
        if (PairBusy) { if (byUser) Log("not changing AirPods now: busy switching, or a call is on"); return false; }
        StopSqueeze("another pair"); filling[0] = filling[1] = filling[2] = caseLowTold = false;
        bool hadLink = linkedHere; string oldMac = mac; Guid oldContainer = container;
        var old = Current; if (old != null) { StorePair(old); old.Adv = mine != null && keyHit ? mine : null; old.Linked = hadLink; }
        pairGen++; pairChangedAt = DateTime.Now;

        // nothing seen, heard or half done with the old pair may leak into the new one
        mine = null; lastCase = -1; own[0] = own[1] = null; myAddrs.Clear(); keyChecked.Clear(); keyHit = false; keysRequested = false;
        eventMsg = null; eventUntil = DateTime.MinValue; lidHold = false; lowWarned[0] = lowWarned[1] = 101; aapEarPrev = -1;
        yielded = pinned = unsolicited = false; soundSince = null; wasConnected = false; linkedHere = false; lastAapOpen = false;
        earPaused = null; handoffPaused = null; podsEp = null; podsActive = false; hfKnown = false; hfIsOn = false; hfWorked = true;
        audioReadyAt = connectedAt = DateTime.MinValue; greetedHosts.Clear(); EndTake(); aap.Reset(); aapSeen.Clear(); teach = null;

        LoadPair(p);
        BindPair();
        Log("now using another pair: " + ModelName(p) + " " + mac + " (" + why + ")");
        SaveSettings();
        if (popup != null)
        {
            popup.ResetValues();
            popup.SetModel(model); popup.SetOverEar(OverEar, ColourOf(p)); popup.CanTeach = OverEar || !Models.ContainsKey(model);
        }
        if (link != null)
        {
            if (byUser || link.Pod != mac) link.SendLine("target " + mac);
            link.SetWant(mac);
        }
        if (testing) return true;
        System.Threading.ThreadPool.QueueUserWorkItem(_ =>
        {
            EndConnectMute();
            if (byUser && hadLink && oldMac != "")
            {
                // the pair you're putting down lets go of this PC, so the other one can have it
                Away("changing to another pair");
                string ep = AudioRouting.FindA2dp(oldContainer);
                if (ep != null && AudioRouting.DefaultRender() == ep)
                    foreach (var id in AudioRouting.ActiveRender()) if (id != ep) { AudioRouting.SetDefault(id); break; }
                Log("the other pair disconnected: " + Native.KsAll(Native.FindBtFilters(oldMac, oldContainer), false));
            }
            OnEndpoint(null, 1);
        });
        RefreshTray(); if (popup.IsVisible) RenderPopup();
        return true;
    }

    // Device node, form and name of the pair in "mac".
    void BindPair()
    {
        var p = EnsurePair(mac, model);
        if (!testing)
        {
            devNode = Native.FindDevNode(mac);
            container = devNode != 0 ? Native.ContainerId(devNode) : Guid.Empty;
            string n = devNode != 0 ? WindowsName(Native.FriendlyName(devNode)) : null;
            if (!string.IsNullOrEmpty(n)) { p.WinName = n; p.Paired = true; }
        }
        p.Form = form; OverEar = IsOverEar(p);
        pairModels = new HashSet<int>(pairs.Select(x => x.Model));
        devName = TitleOf(p);
    }

    // The service says which pair its Apple channel is about. If that's one we know and it's up, that's the pair in use.
    void FollowService()
    {
        if (link.Pod == null || link.Pod == mac || !link.PodUp || linkedHere) return;
        var p = FindPair(link.Pod);
        if (p != null) SwitchPair(p, "they connected to this PC", false);
    }

    // ---------------------------------------------------------------- the Known devices page
    static string Percent(int v) { return v < 0 ? null : v + "%"; }

    string PairNote(Pair p)
    {
        var now = DateTime.Now; bool cur = p.Mac == mac, over = IsOverEar(p);
        var parts = new List<string>();
        string m = ModelName(p);
        if (!TitleOf(p).StartsWith(m)) parts.Add(m);
        if (!p.Paired) { parts.Add("not paired with this PC"); return string.Join(" \u00B7 ", parts); }
        var s = cur ? WithAapBattery(mine != null && (now - mine.At).TotalSeconds < 120 ? mine : null) : p.Adv != null && (now - p.Adv.At).TotalSeconds < 120 ? p.Adv : null;
        if (s != null)
        {
            string b = over || s.L == s.R ? Percent(Math.Max(s.L, s.R)) : string.Join(" ", new[] { s.L >= 0 ? "L " + s.L + "%" : null, s.R >= 0 ? "R " + s.R + "%" : null }.Where(x => x != null));
            if (!string.IsNullOrEmpty(b)) parts.Add(b);
        }
        parts.Add((cur ? linkedHere : p.Linked) ? "connected" : s != null ? "nearby" : "not nearby");
        return string.Join(" \u00B7 ", parts);
    }

    internal List<DeviceItem> DeviceItems()
    {
        var res = new List<DeviceItem>();
        foreach (var p in pairs.OrderByDescending(x => x.Paired))
            res.Add(new DeviceItem { Id = p.Mac, Title = TitleOf(p), Custom = p.Name, Note = PairNote(p), Current = p.Mac == mac, CanUse = p.Paired, CanRemove = !p.Paired && p.Mac != mac,
                Model = p.Model, Kind = IsOverEar(p) ? "overear" : "buds", Colour = ColourOf(p) });
        foreach (var h in hosts.Values.OrderBy(x => x.Mac))
        {
            string kind = h.Kind != "" ? h.Kind : "Apple device";
            res.Add(new DeviceItem { Id = h.Mac, Title = h.Name != "" ? h.Name : h.Called != "" ? h.Called : kind, Custom = h.Name, IsHost = true, Kind = h.Kind, CanRemove = !aap.Connected.Contains(h.Mac),
                Note = (h.Name != "" ? kind + " \u00B7 " : "") + (aap.Connected.Contains(h.Mac) ? "connected to your AirPods" : "has shared your AirPods") });
        }
        return res;
    }

    void ShowDevices() { popup.SetDevices(DeviceItems()); }

    static void DevicesPreview(string folder, string png)
    {
        var a = new App { dir = folder, ui = Dispatcher.CurrentDispatcher }; a.LoadSettings(); a.testing = true; a.popup = new Popup(); a.link = null;
        if (a.mac != "") { a.testing = false; a.BindPair(); a.testing = true; }
        a.UpdatePairs(Native.FindAirPods().GroupBy(x => x.Key).Select(g => g.First()).Select(x => { uint dn = Native.FindDevNode(x.Key); return new Found { Mac = x.Key, Model = x.Value, WinName = dn != 0 ? WindowsName(Native.FriendlyName(dn)) : "" }; }).ToList());
        a.popup.PreviewDevices(a.DeviceItems(), png);
    }

    void RenameDevice(string id, string name)
    {
        name = CleanName(name);
        HostDevice h; var p = FindPair(id);
        if (p != null)
        {
            // typing the name it already has by itself is the same as having no name of its own
            string was = p.Name; p.Name = ""; if (name == TitleOf(p)) name = "";
            p.Name = name; if (was != name) Log("a pair was renamed");
            NameCurrent();
        }
        else if (hosts.TryGetValue(id, out h)) h.Name = name == h.Kind || name == h.Called ? "" : name;
        else return;
        SaveDevices(); ShowDevices(); RefreshTray(); RenderPopup();
    }

    void RecolourDevice(string id, string col)
    {
        var p = FindPair(id); if (p == null) return;
        p.Colour = col;
        if (id == mac) { colour = col; popup.SetOverEar(OverEar, ColourOf(p)); SaveSettings(); } else SaveDevices();
        ShowDevices(); RenderPopup();
    }

    void RemoveDevice(string id)
    {
        var p = FindPair(id);
        if (p != null) { if (p.Paired || p.Mac == mac) return; pairs.Remove(p); }
        else { HostDevice gone; hosts.TryRemove(id, out gone); }
        SaveDevices(); NameCurrent(); ShowDevices(); RenderPopup();
    }

    void UseDevice(string id)
    {
        var p = FindPair(id); if (p == null || !p.Paired) return;
        if (SwitchPair(p, "you picked them", true)) { popup.CloseSettings(); RenderPopup(); popup.ShowNear(true, 10); }
        else popup.DeviceHint("Busy just now. Try again once the call or switch has finished.");
    }

    // ---------------------------------------------------------------- hand-over held back by a Bluetooth controller
    // The service won't start with one paired unless you've said that's fine (Windows may forget it). It leaves the
    // reason in a file; the settings page then offers to allow it.
    string heldBackBy; DateTime heldBackAt = DateTime.MinValue;
    void CheckHeldBack()
    {
        var now = DateTime.Now; if ((now - heldBackAt).TotalSeconds < 15) return; heldBackAt = now;
        string was = heldBackBy; heldBackBy = null;
        if (!serviceUp && (now - started).TotalSeconds > 20)
            try
            {
                heldBackBy = HeldBackBy(File.ReadAllText(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PodPC", "last-service-error.txt")));
            }
            catch { }
        if (was != heldBackBy) { if (heldBackBy != null) Log("the hand-over service isn't starting because a controller or keyboard is paired"); if (popup.IsVisible) RenderPopup(); }
    }
    internal static string HeldBackBy(string error)
    {
        var m = System.Text.RegularExpressions.Regex.Match(error ?? "", @"Not starting: (.+) \(classic Bluetooth controller/keyboard\) is paired");
        return m.Success ? m.Groups[1].Value : null;
    }

    void AllowController()
    {
        string who = heldBackBy; if (who == null) return;
        popup.FadeOut();
        if (MessageBox.Show("Switch on " + who + " now, and leave it on for the next minute. If it's off when the hand-over starts, Windows may forget it, and you'd have to pair it again.\r\n\r\nGo ahead? Windows will ask for permission.",
            "PodPC", MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK) return;
        Task.Run(() =>
        {
            try
            {
                string exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PodPC", "PodPCProxy.exe");
                using (var pr = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, "--allow-classic-hid") { UseShellExecute = true, Verb = "runas", WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden }))
                { pr.WaitForExit(180000); Log("hand-over allowed with a controller paired: exit code " + (pr.HasExited ? pr.ExitCode.ToString() : "still running")); }
            }
            catch (Exception ex) { Log("hand-over with a controller: " + ex.Message); }
        });
    }
}
