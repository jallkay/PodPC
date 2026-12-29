// PodPC.exe --selftest <out>: checks the noise control and Smart listening rules against a pretend pair of AirPods.
// Needs no Bluetooth and changes no settings. Exit code = number of failures.
using System;
using System.Collections.Generic;
using System.Linq;

partial class App
{
    bool testing;
    static int RunSelfTest(string file)
    {
        Popup.BusyForTest = false;
        var o = new System.Text.StringBuilder(); int bad = 0;
        Action<string, bool> ok = (what, good) => { o.AppendLine((good ? "ok    " : "FAIL  ") + what); if (!good) bad++; };
        var sent = new List<string>();
        Func<int, App> make = m =>
        {
            sent.Clear();
            var a = new App { testing = true, model = m, popup = new Popup(), serviceUp = true };
            a.link = new AapLink { AapOpen = true };
            a.link.Tap = b => { if (b.Length > 7 && b[4] == 0x09) sent.Add(b[6].ToString("X2") + "=" + b[7]); };
            a.aap.Changed += w => a.OnAap(w);
            return a;
        };
        Action<App, int, int> says = (a, id, v) => a.aap.Parse(new byte[] { 4, 0, 4, 0, 9, 0, (byte)id, (byte)v, 0, 0, 0 });
        Func<string> all = () => string.Join(" ", sent);

        var p = make(0x2027);
        ok("nothing shown until the AirPods report a mode", !p.ModesShown);
        says(p, 0x0D, 2); ok("then the picker shows", p.ModesShown);
        ok("Pro 3: Off hidden while unknown", !p.OffOk);
        says(p, 0x34, 2); ok("Pro 3: Off hidden when the iPhone doesn't allow it", !p.OffOk);
        says(p, 0x34, 1); ok("Pro 3: Off shown when allowed", p.OffOk);
        says(p, 0x34, 2); says(p, 0x0D, 1); ok("Off shown while it's the current mode", p.OffOk);
        ok("AirPods 4 (ANC): Off shown", make(0x201B).OffOk);
        ok("AirPods Pro: no Adaptive", !make(0x200E).AdaptiveOk);
        ok("shortcut skips Off and Adaptive", Next(false, false, 3) == 2 && Next(false, true, 4) == 2 && Next(true, true, 4) == 1 && Next(true, false, 3) == 1);

        p = make(0x2027); says(p, 0x0D, 3); says(p, 0x26, 2); says(p, 0x28, 2);
        p.SetSmart(true); ok("Smart listening on: " + all(), all() == "28=1 26=1 0D=4" && p.SmartOn);
        sent.Clear(); p.SetSmart(false); ok("off puts back what was there: " + all(), all() == "28=2 26=2 0D=3" && !p.SmartOn);
        p = make(0x2027); says(p, 0x0D, 2); says(p, 0x26, 1); says(p, 0x28, 2);
        p.SetSmart(true); sent.Clear(); p.SetSmart(false); ok("volume setting that was already on stays on: " + all(), all() == "28=2 0D=2");
        p = make(0x2027); says(p, 0x0D, 4); says(p, 0x28, 1); ok("follows the iPhone: on", p.SmartOn);
        says(p, 0x28, 2); ok("follows the iPhone: off", !p.SmartOn);
        ok("nothing is sent just for following", sent.Count == 0);
        p = make(0x2027); p.link.AapOpen = false; p.SetSmart(true); ok("AirPods away: remembered, nothing sent", sent.Count == 0 && p.SmartOn);
        p.link.AapOpen = true; says(p, 0x0D, 2); says(p, 0x28, 2); ok("waits until they've reported everything", sent.Count == 0 && p.SmartOn);
        says(p, 0x26, 1); ok("then sent, and still shown as on: " + all(), all() == "28=1 26=1 0D=4" && p.smartPending == null && p.SmartOn && p.smartSaved && p.smartWasVolume == 1);
        p.lastAapOpen = true; p.link.AapOpen = false; p.OnLinkStatus(); ok("their settings are asked afresh after a disconnect", !p.SmartReady && p.SmartOn);

        p = make(0x2027); says(p, 0x0D, 3); says(p, 0x1B, 2); p.aap.Parse(new byte[] { 4, 0, 4, 0, 6, 0, 0, 2 });
        p.SetListeningMode(2); ok("one AirPod in: noise cancelling is allowed first: " + all(), all() == "1B=1 0D=2");
        p = make(0x2027); says(p, 0x0D, 3); says(p, 0x1B, 2); p.aap.Parse(new byte[] { 4, 0, 4, 0, 6, 0, 0, 0 });
        p.SetListeningMode(2); ok("both in: only the mode is sent: " + all(), all() == "0D=2");

        ok("Smart listening: Pro 3 yes, AirPods 3 no", make(0x2027).SmartState == 1 && make(0x2013).SmartState == 0);
        p = make(0x2027); p.serviceUp = false; ok("without the hand-over service it says so", p.SmartState == 2);
        string ui = new Popup().ClickThrough();
        ok("settings page: " + ui, ui == "mode 4, open, same size, auto False, smart True, report, shows false/true, closed");

        // this PC's own Bluetooth
        Func<string, double, double, bool, string> bs = (s, gone, moving, off) => BluetoothState(s, gone, moving, off).ToString();
        ok("Bluetooth there: working", bs("ok", -1, 0, false) == "Ok" && bs(null, -1, 0, false) == "Ok" && bs("ok", 3, 0, false) == "Ok");
        ok("service moving the adapter: getting ready, not a failed connection", bs("moving", -1, 27, false) == "Preparing" && bs("moving", 30, 30, false) == "Preparing");
        ok("service stuck for 3 minutes: not working", bs("moving", 200, 181, false) == "Broken");
        ok("adapter failed: not working", bs("down", 5, 0, false) == "Broken" && bs("down", 5, 0, true) == "Broken");
        ok("no radio: getting ready for a while, then not working", bs("ok", 10, 0, false) == "Preparing" && bs("ok", 61, 0, false) == "Broken" && bs(null, 10, 0, false) == "Preparing" && bs(null, 21, 0, false) == "Broken");
        ok("switched off in Windows: says so", bs("ok", 5, 0, true) == "Off" && bs(null, 500, 0, true) == "Off");
        Func<Bt, string> shown = b => { var a = make(0x2027); a.mac = "0A0000000001"; a.bt = b; string t; System.Windows.Media.Color dc; a.Status(out t, out dc); return t; };
        ok("card: " + shown(Bt.Broken) + " / " + shown(Bt.Off) + " / " + shown(Bt.Preparing) + " / " + shown(Bt.Ok),
            shown(Bt.Broken) == "Bluetooth isn't working" && shown(Bt.Off) == "Bluetooth is off" && shown(Bt.Preparing) == "Getting Bluetooth ready\u2026" && shown(Bt.Ok) == "Not nearby");
        var lk = new AapLink(); lk.Handle("status aap=0 handle=-1 safe=0 rx=0 tx=0 scan=-1 disc=-1 bt=down err=proxy not active bt=ok");
        bool d1 = lk.Bluetooth == "down"; lk.Handle("status aap=1 handle=5 safe=0 rx=0 tx=0 scan=-1 disc=-1 err=-");
        ok("reads the adapter's state from the service, and an older service still works", d1 && lk.Bluetooth == null && lk.AapOpen && lk.AclHandle == 5);

        // every setting survives being saved and read back, with an ignore= line in the middle and one broken line
        string td = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "podpc-selftest-" + Guid.NewGuid().ToString("N")); System.IO.Directory.CreateDirectory(td);
        string set = System.IO.Path.Combine(td, "settings.txt");
        var w1 = new App { dir = td, mac = "001122334455", model = 0x202D, auto = false, releaseAfter = 77.5, minRssi = -71, earPause = false, earPauseMode = "both", trayBattery = true, hfMode = "on",
            smartSaved = true, smartPending = true, smartWasMode = 3, smartWasVolume = 1, fpL = 70, fpR = 60, fpC = 20, fpAt = new DateTime(2026, 12, 23, 11, 59, 28), handoffName = "iPad", colour = "red", form = "overear",
            wornBit = "5:02", smartCaseBit = "8:10", reportDir = "C:\\x", fpIrk = new byte[16], fpEnc = new byte[16] };
        w1.fpIrk[3] = 9; w1.ignored.Add("Spotify"); w1.SaveSettings();
        System.IO.File.WriteAllLines(set, new[] { "min_rssi=rubbish" }.Concat(System.IO.File.ReadAllLines(set)));
        var r1 = new App { dir = td }; r1.LoadSettings();
        Func<App, string> dump = a => string.Join("|", new object[] { a.mac, a.model, a.auto, a.releaseAfter, a.minRssi, a.earPause, a.earPauseMode, a.trayBattery, a.hfMode, a.smartSaved, a.smartPending, a.smartWasMode, a.smartWasVolume,
            a.fpL, a.fpR, a.fpC, a.fpAt.Ticks, a.handoffName, a.colour, a.form, a.wornBit, a.smartCaseBit, a.reportDir, a.fpIrk == null ? "" : BitConverter.ToString(a.fpIrk), string.Join(",", a.ignored) });
        ok("all settings come back after a restart", dump(w1) == dump(r1)); if (dump(w1) != dump(r1)) o.AppendLine("  saved " + dump(w1) + "\r\n  read  " + dump(r1));
        var r2 = new App { dir = td, mac = "AABBCCDDEEFF" }; r2.LoadSettings(); ok("another pair's key isn't used", r2.fpIrk == null);
        try { System.IO.Directory.Delete(td, true); } catch { }

        // identity key: the example in the Bluetooth specification (Core, "ah" sample data)
        var irk = AapLink.Hex("ec0234a357c8ad05341010a60a397d9b"); Array.Reverse(irk);
        ok("recognises an address by its key", ResolvesTo(irk, 0x7081940dfbaaUL) && !ResolvesTo(irk, 0x7081940dfbabUL));

        SeveralPairs(ok, make, says, sent);

        o.AppendLine(bad == 0 ? "all passed" : bad + " FAILED");
        System.IO.File.WriteAllText(file, o.ToString());
        return bad;
    }

    static string all2(List<string> s) { return string.Join(" ", s); }
    static void SeveralPairs(Action<string, bool> ok, Func<int, App> make, Action<App, int, int> says, List<string> sent)
    {
        const string A = "0A0000000001", B = "0B0000000002", C = "0C0000000003";
        var irk = AapLink.Hex("ec0234a357c8ad05341010a60a397d9b"); Array.Reverse(irk); const ulong addr = 0x7081940dfbaaUL;

        // when to move to another pair, and when not to
        Func<bool, double, bool, bool, double, bool, bool, int, bool, string> why = (al, ah, aw, bl, bh, bw, bo, rs, used) => WhyFollow(al, ah, aw, bl, bh, bw, bo, rs, used, -72) ?? "stay";
        ok("another pair connects: follow it", why(false, 1, true, true, 9999, false, false, -127, false) != "stay");
        ok("never leaves a pair that's connected here", why(true, 9999, false, true, 1, true, true, -40, true) == "stay");
        ok("case opened next to the PC: follow, across the room: no", why(false, 9999, false, false, 1, false, true, -50, false) != "stay" && why(false, 9999, false, false, 1, false, true, -70, false) == "stay");
        ok("put on, and used here before: follow", why(false, 9999, false, false, 1, true, false, -65, true) != "stay");
        ok("put on, but never used on this PC (someone else's): stay", why(false, 9999, false, false, 1, true, false, -40, false) == "stay");
        ok("not while you're wearing the current pair", why(false, 2, true, false, 1, true, true, -40, true) == "stay");

        // moving there and back keeps each pair's own settings, and nothing leaks from one to the other
        var p = make(0x2027); p.mac = A; p.auto = true; p.colour = "blue"; p.fpL = 70; p.fpIrk = irk; p.fpEnc = new byte[16]; p.smartSaved = true; p.keyHit = true;
        p.EnsurePair(A, 0x2027).Paired = true;
        var b = p.EnsurePair(B, 0x202D); b.Paired = true; b.WinName = "Someone's AirPods Max"; b.Colour = "red";
        p.link.SetWant(A); p.BindPair();
        says(p, 0x0D, 2); p.aap.Parse(new byte[] { 4, 0, 4, 0, 4, 0, 1, 4, 1, 55, 2, 1 }); p.mine = new PodState { L = 70, R = 60, At = DateTime.Now }; p.lastCase = 40; p.pinned = true;
        ok("starts on the first pair", p.devName == "AirPods Pro 3" && !OverEar && p.aap.L == 55);
        int gen = p.pairGen;
        ok("picks the second", p.SwitchPair(b, "test", true) && p.mac == B && p.model == 0x202D && OverEar && p.devName == "AirPods Max 2" && p.colour == "red" && p.pairGen == gen + 1);
        ok("nothing of the first pair is left", p.mine == null && p.lastCase == -1 && p.aap.L == -1 && p.aap.ListeningMode == -1 && !p.ModesShown && p.fpIrk == null && p.fpL == -1 && !p.pinned && !p.smartSaved);
        ok("a pair never used here doesn't come over by itself", !p.auto && p.autoUnset);
        p.colour = "green"; p.auto = true; p.autoUnset = false;
        ok("and back: the first pair is as it was", p.SwitchPair(p.FindPair(A), "test", true) && p.model == 0x2027 && !OverEar && p.colour == "blue" && p.auto && p.fpL == 70 && p.fpIrk == irk && p.smartSaved);
        ok("the second kept what was changed", b.Colour == "green" && b.Auto == 1);
        p.busyAct = true; ok("no change of pair in the middle of a switch", !p.SwitchPair(b, "test", true) && p.mac == A); p.busyAct = false;
        p.micCallApp = "Zoom"; ok("nor during a call", !p.SwitchPair(b, "test", false) && p.mac == A); p.micCallApp = null;

        // adverts: a second pair of the SAME model is recognised by its key and never taken for the first
        p = make(0x2027); p.mac = A; p.EnsurePair(A, 0x2027).Paired = true; b = p.EnsurePair(B, 0x2027); b.Paired = true; b.Irk = irk; b.Enc = new byte[16]; b.Auto = 1; p.link.SetWant(A); p.BindPair();
        p.fpL = 80; p.fpR = 80; p.fpAt = DateTime.Now; p.pairChangedAt = DateTime.Now;
        Func<byte, byte[]> adv = st => { var d = new byte[27]; d[0] = 7; d[1] = 0x19; d[2] = 1; d[3] = 0x27; d[4] = 0x20; d[5] = st; d[6] = 0x88; d[7] = 0x05; d[10] = 5; return d; };
        p.OnRawAdvert(adv(0x2B), -45, addr);
        ok("same model, same battery, other pair's key: it's the other pair", p.mine == null && b.Adv != null && b.Adv.L == 80 && p.mac == A);
        p.OnRawAdvert(adv(0x2B), -45, 0x700000000001UL);
        ok("an address that key doesn't match is judged as before", p.mine != null);
        // picked by hand: wearing the old pair doesn't undo it, putting it on again later does
        p.keyHit = true; p.mine = null; p.pairChangedAt = DateTime.MinValue; b.WornAt = DateTime.Now; p.ConsiderPairs();
        ok("put on after that: PodPC turns to it", p.mac == B);
        var a1 = p.FindPair(A); a1.Irk = null; a1.Auto = 1; a1.Adv = new PodState { LEar = true, REar = true, Rssi = -40, At = DateTime.Now }; a1.WornAt = DateTime.Now.AddSeconds(-60); p.pairChangedAt = DateTime.Now.AddSeconds(-30); p.mine = null;
        p.ConsiderPairs(); ok("still wearing the one you put down: stays on your pick", p.mac == B);
        a1.LinkedAt = DateTime.Now.AddSeconds(-60); a1.Linked = true; p.ConsiderPairs(); ok("nor does its old connection", p.mac == B);
        a1.LinkedAt = DateTime.Now; p.ConsiderPairs(); ok("a new connection does", p.mac == A);

        // the service: only the current pair is passed on; what a new pair said first isn't lost
        var got = new List<string>(); var lk = new AapLink(); lk.Frame += f => got.Add(AapLink.Hex(f)); lk.SetWant(A);
        lk.Handle("status aap=1 handle=5 safe=0 rx=0 tx=0 scan=-1 disc=-1 bt=ok pod=" + A + " err=-"); lk.Handle("aap 0400040006000000");
        bool one = lk.AapOpen && got.Count == 1;
        lk.Handle("pod " + B); bool closed = !lk.AapOpen;
        lk.Handle("aap 0400040006000001"); lk.Handle("status aap=1 handle=6 safe=0 rx=0 tx=0 scan=-1 disc=-1 bt=ok pod=" + B + " err=-");
        ok("another pair on the service: its data isn't taken for this one's", one && closed && got.Count == 1 && !lk.AapOpen && lk.PodUp && lk.Pod == B);
        lk.SetWant(B); ok("after turning to it, everything it said arrives", lk.AapOpen && got.Count == 2 && got[1] == "0400040006000001");
        lk = new AapLink(); lk.SetWant(A); lk.Handle("status aap=1 handle=5 safe=0 rx=0 tx=0 scan=-1 disc=-1 bt=ok err=-"); ok("an older service still works", lk.AapOpen && lk.Pod == null);

        // the first pair ever, found after PodPC started: that one is yours
        p = make(0x2027); p.mac = ""; p.UpdatePairs(new List<Found> { new Found { Mac = A, Model = 0x2027, WinName = "x" } });
        ok("AirPods paired after PodPC started: picked up, and they come over by themselves", p.mac == A && p.auto && !p.autoUnset && p.FindPair(A).Paired);
        p.UpdatePairs(new List<Found> { new Found { Mac = A, Model = 0x2027, WinName = "x" }, new Found { Mac = B, Model = 0x202D, WinName = "y" } });
        ok("a second pair is added, not switched to", p.mac == A && p.pairs.Count == 2 && p.FindPair(B).Auto == -1);
        p.UpdatePairs(new List<Found>()); ok("the adapter away for a moment: nothing is forgotten", p.FindPair(A).Paired && p.FindPair(B).Paired);

        // the identity key: asked again until it comes
        p = make(0x2027); p.mac = A; int asked = 0; p.link.Tap = x => { if (x.Length > 4 && x[4] == 0x30) asked++; }; p.keysRequested = true; var k0 = DateTime.Now;
        for (int i = 0; i < 100; i++) p.KeysTick(k0.AddSeconds(i)); int without = asked; p.keysTries = 0; p.keysAskedAt = DateTime.MinValue; p.fpIrk = irk; p.KeysTick(k0.AddSeconds(200));
        ok("asks for the identity key again, not for ever, and not once it's there", without == 8 && asked == 8);

        // colour, as they broadcast it
        ok("every colour code draws a colour there is artwork for", ColourCodes.Values.All(c => Popup.ColourNames.Any(n => n[0] == c)) && Popup.ColourNames.All(n => ColourCodes.ContainsValue(n[0])));
        ok("the same number means different things on different models", ColourOf(0x200A, 0x02) == "pink" && ColourOf(0x202D, 0x02) == "" && ColourOf(0x201F, 0x12) == "midnight" && ColourOf(0x201F, 0x17) == "");
        ok("each model gets its own drawing", Popup.PodKind(0x2027) == "pro" && Popup.PodKind(0x2019) == "open" && Popup.PodKind(0x2036) == "open" && Popup.PodKind(0x200F) == "classic" && Popup.PodKind(0x2FFF) == "pro"
            && Popup.CaseKind(0x200E) == "pro1" && Popup.CaseKind(0x2024) == "pro" && Popup.CaseKind(0x2013) == "open3" && Popup.CaseKind(0x201B) == "open4" && Popup.CaseKind(0x2002) == "classic");
        ok("AirPods 5: known by name, with Adaptive", ModelName(new Pair { Model = 0x2030 }) == "AirPods 5" && make(0x2036).AdaptiveOk);
        ok("knows the colours seen so far, and doesn't guess the rest", ColourOf(0x202D, 0x17) == "red" && ColourOf(0x202D, 0x05) == "" && ColourOf(0x2027, 0x17) == "" && ColourOf(0x202D, -1) == "");
        p = make(0x202D); p.mac = B; var cp = p.EnsurePair(B, 0x202D); cp.Paired = true; p.BindPair(); p.NoteColour(cp, AapLink.Hex("0719012D2020F78F021704")); string c1 = p.ColourOf(cp); p.RecolourDevice(B, "midnight"); string c2 = p.ColourOf(cp); p.NoteColour(cp, AapLink.Hex("0719002D200A0B0C0D0E0F20"));
        ok("red ones are drawn red by themselves, unless you pick another colour; the flashing signal isn't a colour", c1 == "red" && c2 == "midnight" && cp.ColourCode == 0x17); OverEar = false;

        // names
        p = make(0x2027); p.mac = A; var n1 = p.EnsurePair(A, 0x2027); n1.Paired = true; n1.WinName = "Sam's AirPods"; p.BindPair();
        ok("one pair: the model", p.devName == "AirPods Pro 3");
        var n2 = p.EnsurePair(B, 0x2027); n2.WinName = "Alex's AirPods"; ok("two of a kind: told apart by the name in Windows", p.TitleOf(n1) == "Sam's AirPods" && p.TitleOf(n2) == "Alex's AirPods");
        n2.WinName = WindowsName("AirPods Pro - Find My"); ok("a name that says nothing isn't used: the model is", n2.WinName == "AirPods Pro" && p.TitleOf(n1) == "Sam's AirPods" && p.TitleOf(n2) == "AirPods Pro 3");
        n2.WinName = n1.WinName; ok("same name too: numbered", p.TitleOf(n1) == "AirPods Pro 3" && p.TitleOf(n2) == "AirPods Pro 3 (2)");
        p.RenameDevice(B, "  Gym pair\r\n "); ok("your own name wins", p.TitleOf(n2) == "Gym pair" && p.TitleOf(n1) == "AirPods Pro 3");
        p.RenameDevice(A, "Work"); ok("the card shows it at once", p.devName == "Work"); p.RenameDevice(A, ""); ok("emptied: back to the usual name", p.devName == "AirPods Pro 3" && n1.Name == "");
        var n3 = p.EnsurePair(C, 0x2FFF); n3.WinName = "Brand new AirPods"; ok("a model PodPC doesn't know: the name from Windows", p.TitleOf(n3) == "Brand new AirPods" && ModelName(new Pair { Model = 0x2FFF }) == "AirPods");
        ok("Known devices lists them all, unpaired last", string.Join(",", p.DeviceItems().Select(i => i.Title + (i.Current ? "*" : "") + (i.CanUse ? "+" : "") + (i.CanRemove ? "-" : ""))) == "AirPods Pro 3*+,Gym pair-,Brand new AirPods-");

        // the other Apple devices
        p.selfMac = "00:00:00:00:00:01"; const string H1 = "00:00:00:00:00:0A", H2 = "00:00:00:00:00:0B";
        ok("nothing known: your iPhone", p.HostName(null) == "your iPhone" && p.HostName(H1) == "your iPhone");
        p.aap.Connected = new List<string> { p.selfMac, H1 }; p.aap.HostKind[H2] = "iPad"; p.NoteHosts();
        ok("this PC isn't listed, the others are", p.hosts.Count == 2 && !p.hosts.ContainsKey(p.selfMac));
        ok("says iPad when it is one, and doesn't guess about the other", p.HostName(H2) == "your iPad" && p.HostName(H1) == "your other device");
        p.RenameDevice(H1, "Work phone"); ok("a name for the phone", p.HostName(H1) == "Work phone");

        // the byte that says what they're doing
        Func<int, PodState> cn = v => new PodState { Conn = v };
        ok("music with one device and with two", cn(5).Music && cn(9).Music && cn(0x0D).Music && !cn(4).Music && !cn(8).Music && !cn(0x0C).Music && !cn(6).Music);
        ok("two devices", !cn(5).TwoDevices && cn(8).TwoDevices && cn(9).TwoDevices && !cn(-1).TwoDevices);
        { var a = make(0x2027); string t; System.Windows.Media.Color dc; a.Status(out t, out dc); ok("no AirPods paired: says what to do", t.StartsWith("Pair AirPods")); }
        ok("calls", cn(6).OnCall && cn(7).OnCall && !cn(9).OnCall);
        Func<int, string> card = v => { var a = make(0x2027); a.mac = A; a.mine = new PodState { LEar = true, REar = true, Conn = v, At = DateTime.Now }; string t; System.Windows.Media.Color dc; a.Status(out t, out dc); return t; };
        { var a = make(0x202D); a.mac = B; OverEar = true; Func<int, int, string> ear = (x, y) => { a.aap.Parse(new byte[] { 4, 0, 4, 0, 6, 0, (byte)x, (byte)y }); return a.eventMsg ?? "-"; }; a.popup.Left = -5000;
          ear(1, 1); string e1 = ear(0, 1), e2 = ear(0, 0), e3 = ear(1, 0), e4 = ear(1, 1); ok("headphones: " + e1 + ", " + e2 + ", " + e3 + ", " + e4, e1 == "On your head" && e2 == "On your head" && e3 == "Ear cup lifted" && e4 == "Off your head"); OverEar = false; a.popup.Close(); }
        { var a = make(0x2027); a.mac = A; a.EnsurePair(A, 0x2027).Paired = true; a.BindPair(); a.fpL = 90; a.fpR = 90; a.fpAt = DateTime.Now; a.OnRawAdvert(new byte[] { 7, 0x19, 0, 0x27, 0x20, 0x70, 0xF9, 0x4A, 0xD0, 0x49, 0x9B, 0x20, 0, 0, 0 }, -40, 9); ok("the flashing-light signal isn't read as a battery", a.mine == null); }
        ok("card: " + card(5) + " / " + card(9) + " / " + card(8), card(5) == "Playing on your iPhone" && card(9) == "Playing on another device" && card(8) == "On another device");

        // settings.txt and devices.txt
        string td = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "podpc-selftest-" + Guid.NewGuid().ToString("N")); System.IO.Directory.CreateDirectory(td);
        string set = System.IO.Path.Combine(td, "settings.txt");
        System.IO.File.WriteAllLines(set, new[] { "mac=" + A, "model=2027", "auto=1", "colour=blue", "fingerprint=70,60,20261226120000,50", "smart=1" });      // as 0.11 wrote it
        var u = new App { dir = td }; u.LoadSettings(); ok("settings from 0.11 carry over", u.mac == A && u.auto && !u.autoUnset && u.colour == "blue" && u.fpL == 70 && u.smartSaved && u.pairs.Count == 1);
        u.fpIrk = irk; u.fpEnc = new byte[16]; u.pairs[0].Name = "Mine = yours"; var ub = u.EnsurePair(B, 0x202D); ub.WinName = "Max"; ub.SmartPending = true; u.hosts[H1] = new HostDevice { Mac = H1, Kind = "iPad", Name = "Kitchen" }; u.hosts[H1].With.Add(A); u.volume.Last = 0.35f; ub.Volume = 0.8f; u.squeezeMute = true; u.SaveSettings();
        ok("keys aren't readable in the file", !System.IO.File.ReadAllText(System.IO.Path.Combine(td, "devices.txt")).Contains(BitConverter.ToString(irk).Replace("-", "")) && System.IO.File.ReadAllText(System.IO.Path.Combine(td, "devices.txt")).Contains("keys="));
        var v2 = new App { dir = td }; v2.LoadSettings();
        ok("names, pairs and devices come back after a restart", v2.pairs.Count == 2 && v2.FindPair(A).Name == "Mine = yours" && v2.FindPair(B).WinName == "Max" && v2.FindPair(B).Auto == -1 && v2.FindPair(B).SmartPending == true && v2.hosts[H1].Name == "Kitchen" && v2.hosts[H1].Kind == "iPad" && v2.hosts[H1].With.Contains(A) && v2.volume.Last == 0.35f && v2.FindPair(B).Volume == 0.8f && v2.squeezeMute && v2.auto && v2.fpIrk != null);
        // setup picked the other pair, with a colour
        System.IO.File.WriteAllLines(set, System.IO.File.ReadAllLines(set).Where(l => !l.StartsWith("mac=") && !l.StartsWith("model=")).Concat(new[] { "mac=" + B, "model=202D", "colour_for=" + B + ",red" }));
        var s3 = new App { dir = td }; s3.LoadSettings();
        ok("another pair chosen in setup: starts with it, and the first keeps its own settings", s3.mac == B && s3.model == 0x202D && s3.colour == "red" && !s3.auto && s3.fpIrk == null && s3.fpL == -1
            && s3.FindPair(A).Colour == "blue" && s3.FindPair(A).Auto == 1 && s3.FindPair(A).Irk != null && s3.FindPair(A).Model == 0x2027 && s3.FindPair(A).SmartSaved);
        s3.SaveSettings(); var s4 = new App { dir = td }; s4.LoadSettings(); ok("and that lasts", s4.mac == B && s4.colour == "red" && s4.autoUnset && s4.FindPair(A).Auto == 1);
        System.IO.File.WriteAllText(System.IO.Path.Combine(td, "devices.txt"), "rubbish\r\n[airpods nonsense]\r\n[airpods " + A + "]\r\nmodel=zz\r\nname=Still here\r\n"); var s5 = new App { dir = td }; s5.LoadSettings();
        ok("a damaged file costs only its bad lines", s5.mac == B && s5.FindPair(A) != null && s5.FindPair(A).Name == "Still here");
        s5.popUps = false; s5.updates = 1; s5.updatesAsked = 2; s5.updateTold = "0.13.0"; s5.updateCheckedAt = new DateTime(2026, 12, 26, 9, 30, 0);
        s5.SaveSettings(); var s7 = new App { dir = td }; s7.LoadSettings(); ok("options and the update answer are kept", !s7.popUps && s7.updates == 1 && s7.updatesAsked == 2 && s7.updateTold == "0.13.0" && s7.updateCheckedAt == s5.updateCheckedAt);
        s5.newSilenced.Add(0x202D); s5.SaveSettings(); var s6 = new App { dir = td }; s6.LoadSettings(); ok("closed cards stay closed after a restart", s6.newSilenced.Count == 1 && s6.newSilenced.Contains(0x202D));
        try { System.IO.Directory.Delete(td, true); } catch { }

        // hand-over held back by a controller
        ok("knows which controller holds the hand-over back", HeldBackBy("2026-12-26T10:00:00 Not starting: Xbox Wireless Controller, K380 (classic Bluetooth controller/keyboard) is paired, and Windows unpairs") == "Xbox Wireless Controller, K380" && HeldBackBy("other") == null && HeldBackBy(null) == null);
        var red = new Redactor("0A0000000001", "0B0000000002", new[] { "Gym pair", "AirPods Pro", "Sam's phone" });
        ok("reports hide the names you gave", red.Clean("now On sam's phone, Gym pair 0C0000000003 AirPods Pro 3").StartsWith("now On <name>, <name> <bt-") && red.Clean("AirPods Pro 3") == "AirPods Pro 3");

        // AirPods this PC doesn't know
        Func<bool, bool, bool, bool, int, double, bool, bool> card2 = (fl, ours, could, open, rs, hrs, sil) => WorthACard(fl, ours, could, open, rs, hrs, sil);
        ok("new pair opened next to the PC: a card", card2(false, false, false, true, -45, 9999, false));
        ok("across the desk, or just in the room: no", !card2(false, false, false, true, -55, 9999, false) && !card2(false, false, false, false, -40, 9999, false));
        ok("your own, or possibly your own: no", !card2(false, true, false, true, -40, 9999, false) && !card2(false, false, true, true, -40, 9999, false) && !card2(true, true, false, true, -40, 9999, false));
        ok("once a day, and never after the x", !card2(false, false, false, true, -40, 5, false) && !card2(false, false, false, true, -40, 9999, true));
        ok("says how, even without knowing the model", HowToFlash(0).Contains("flash white"));
        ok("light flashing: always, a little further away", card2(true, false, true, false, -58, 9999, true) && !card2(true, false, false, false, -70, 9999, false));
        p = make(0x2027); p.mac = A; p.EnsurePair(A, 0x2027).Paired = true; p.fpIrk = irk; p.BindPair();
        Func<int, byte, byte, byte[]> nadv = (mdl, kind, lid) => { var d = new byte[27]; d[0] = 7; d[1] = 0x19; d[2] = kind; d[3] = (byte)mdl; d[4] = (byte)(mdl >> 8); d[5] = 0x75; d[6] = 0xAA; d[7] = 0x35; d[8] = lid; return d; };
        ok("a stranger's advert is let through only when it's close", p.MaybeNew(nadv(0x202D, 1, 0), -45) && !p.MaybeNew(nadv(0x202D, 1, 0), -60) && p.MaybeNew(nadv(0x202D, 0, 0), -58));
        p.newHeard[5] = DateTime.Now; p.popup.previewing = true; p.OnRawAdvert(nadv(0x202D, 1, 0), -44, 5);
        ok("headphones next to the PC: the card is up, nothing else changed", p.newModel == 0x202D && !p.newFlashing && p.mac == A && p.mine == null);
        p.DismissNew(); p.newShown.Clear(); p.newModel = 0; p.OnRawAdvert(nadv(0x202D, 1, 0), -44, 5); ok("closed with the x: not again", p.newModel == 0 && p.newSilenced.Contains(0x202D));
        p.newHeard[6] = DateTime.Now; p.OnRawAdvert(nadv(0x202D, 0, 0), -44, 6); ok("until its light flashes", p.newModel == 0x202D && p.newFlashing);
        p.popup.Close();
        p = make(0x2027); p.mac = A; p.EnsurePair(A, 0x2027).Paired = true; p.fpIrk = irk; p.BindPair(); p.popup.previewing = true; p.popup.Dismissed += () => { if (p.newFlashing && p.popup.OfferingNew) p.newQuietUntil = DateTime.Now.AddMinutes(3); }; p.popup.NewRefused += p.DismissNew;
        p.newHeard[7] = DateTime.Now; p.OnRawAdvert(nadv(0x202D, 1, 0), -40, 7); p.popup.Refuse(); p.newHeard[8] = DateTime.Now; p.OnRawAdvert(nadv(0x202D, 0, 0), -40, 8);
        ok("closing the first card doesn't hide the one for the flashing light", p.newFlashing && p.newModel == 0x202D && p.popup.OfferingNew);
        p.popup.Refuse(); p.newFlashing = false; p.newHeard[9] = DateTime.Now; p.OnRawAdvert(nadv(0x202D, 0, 0), -40, 9); ok("closing that one does", !p.newFlashing); p.popup.Close();
        Func<string, int, Unpaired> un = (n, mj) => new Unpaired { Name = n, Major = mj, Mac = n };
        ok("picks AirPods by name, before any other headphones", PickPods(new List<Unpaired> { un("Speaker", 4), un("Someone's AirPods Max", -1) }, true).Name == "Someone's AirPods Max");
        ok("renamed ones: only if they're the only headphones around", PickPods(new List<Unpaired> { un("Bob", 4), un("Laptop", 1) }, true).Name == "Bob" && PickPods(new List<Unpaired> { un("Bob", 4), un("Speaker", 4) }, true) == null && PickPods(new List<Unpaired> { un("Bob", 4) }, false) == null);
        ok("says how to make the light flash", HowToFlash(0x202D).Contains("noise control") && HowToFlash(0x2027).Contains("double-tap") && HowToFlash(0x2024).Contains("button on the case"));
        string nu = new Popup().ClickThroughNew();
        ok("new AirPods card and the x: " + nu, nu == "shown, connect, try again, done, refused, dismissed, quiet, front, dismissed");

        // sharing with an iPhone and an iPad: letting go
        Func<bool, bool, bool, bool, bool, bool, bool, double, bool> lg = (sh, li, aw2, pi, bu, pl, ca, id) => ShouldLetGo(sh, li, aw2, pi, bu, pl, ca, id, 60);
        ok("one iPhone: PodPC keeps its connection, as before", !lg(false, true, true, false, false, false, false, 9999));
        ok("iPhone and iPad: lets go 20 s after the sound moved away, or 60 s after the PC went quiet", lg(true, true, true, false, false, false, false, 21) && !lg(true, true, true, false, false, false, false, 19) && lg(true, true, false, false, false, false, false, 61) && !lg(true, true, false, false, false, false, false, 59));
        ok("never while playing, on a call, switching, or when you asked to keep them", !lg(true, true, false, false, false, true, false, 999) && !lg(true, true, true, false, false, false, true, 999) && !lg(true, true, true, false, true, false, false, 999) && !lg(true, true, false, true, false, false, false, 999));
        ok("asked to keep them, but the iPhone took them since: lets go", lg(true, true, true, true, false, false, false, 21));
        p = make(0x2027); p.mac = A; p.selfMac = "00:00:00:00:00:01"; p.EnsurePair(A, 0x2027); p.EnsurePair(B, 0x202D);
        p.aap.Connected = new List<string> { p.selfMac, H1 }; p.NoteHosts(); bool s1 = p.Shared; p.mac = B; p.aap.Connected = new List<string> { p.selfMac, H2 }; p.NoteHosts(); bool s2 = p.Shared; p.mac = A; bool s3b = p.Shared; p.aap.Connected = new List<string> { p.selfMac, H2 }; p.NoteHosts();
        ok("counted for each pair on its own: two phones with two pairs isn't sharing", !s1 && !s2 && !s3b && p.Shared);

        // taking and giving back, with an iPhone: what goes out, in order
        const string PH2 = "00:00:00:00:00:0A"; var ops = new List<string>();
        Func<App> two2 = () =>
        {
            var a = make(0x2027); a.mac = A; a.EnsurePair(A, 0x2027).Paired = true; a.selfMac = "00:00:00:00:00:01"; a.link.AapOpen = false; a.lastAapOpen = false; a.keysRequested = true; ops.Clear();
            a.link.Tap = x => { string t = System.Text.Encoding.ASCII.GetString(x); ops.Add(x[4] == 9 && x[6] == 6 ? (x[7] == 1 ? "take" : "give") : x[4] == 0x10 ? (t.Contains("newTipi") ? "hello" : t.Contains("playingApp") ? "quiet" : t.Contains("Hijackv2") ? "ask" : t.Contains("ShowNearbyUI") ? "banner" : "playing") : "-"); }; return a;
        };
        Action<App, string[]> hostsAre = (a, hs) => { var f2 = new List<byte> { 4, 0, 4, 0, 0x2E, 0, 0, 0, (byte)hs.Length }; foreach (var x in hs) { f2.AddRange(AapPackets.MacBytes(x)); f2.Add(0); f2.Add(0); } a.aap.Parse(f2.ToArray()); };
        p = two2(); p.pendingTakeAt = DateTime.Now; p.pendingTakeWhy = "auto"; p.link.AapOpen = true; p.OnLinkStatus(); bool early = ops.Contains("take"); hostsAre(p, new[] { p.selfMac, PH2 }); early |= ops.Contains("take"); p.testTake();
        string seq = string.Join(" ", ops.Where(x => x != "-")); ok("connecting first: says hello, then takes: " + seq, !early && seq == "quiet hello take playing banner ask");
        p = two2(); p.pendingTakeAt = DateTime.Now; p.link.AapOpen = true; p.OnLinkStatus(); hostsAre(p, new[] { p.selfMac }); p.testTake(); ok("no iPhone about: just takes", string.Join(" ", ops.Where(x => x != "-")) == "take");
        p = two2(); p.link.AapOpen = true; p.lastAapOpen = true; hostsAre(p, new[] { p.selfMac, PH2 }); says(p, 0x06, 1); ops.Clear(); var q0 = DateTime.Now; p.lastSound = q0; p.QuietTick(q0, true, false, false); p.QuietTick(q0.AddSeconds(1.4), true, false, false); bool soon = ops.Count > 0; p.QuietTick(q0.AddSeconds(4), true, false, false); p.QuietTick(q0.AddSeconds(5), true, false, false);
        ok("gone quiet: tells the iPhone, once", !soon && string.Join(" ", ops) == "quiet"); ops.Clear(); p.QuietTick(q0.AddSeconds(6), true, true, false); p.QuietTick(q0.AddSeconds(59), true, true, false); ok("playing: says nothing, keeps the sound", ops.Count == 0);
        ok("lets go 2.5 s after a real pause; a quiet scene or a bud taken out waits a minute; unsure waits 15 s; switched off never", LetGoAfter(1, 60, false) == 2.5 && LetGoAfter(0, 60, false) == 60 && LetGoAfter(1, 60, true) == 60 && LetGoAfter(-1, 60, false) == 15 && LetGoAfter(1, 0, false) > 1e9);
        Func<int, bool, double, string> quietFor = (pl, pin, sec) =>
        {
            var a = two2(); a.link.AapOpen = true; a.lastAapOpen = true; hostsAre(a, new[] { a.selfMac, PH2 }); says(a, 0x06, 1); a.pinned = pin; a.lastSound = q0.AddSeconds(-1); ops.Clear();
            a.QuietTick(q0, true, false, false); a.lastSound = pin && sec > 100 ? q0.AddSeconds(-1) : q0.AddSeconds(0.1); a.players = pl; a.QuietTick(q0.AddSeconds(sec), true, false, false); for (int w = 0; w < 100 && a.quietGaveAt != DateTime.MinValue && !ops.Contains("give"); w++) System.Threading.Thread.Sleep(10); return string.Join(" ", ops);
        };
        string r1 = quietFor(1, false, 3), r2 = quietFor(0, false, 30), r3 = quietFor(1, true, 3), r4 = quietFor(1, true, 500);
        ok("paused: " + r1 + "; quiet scene: " + r2 + "; asked for, played, paused: " + r3 + "; asked for, not played yet: " + r4, r1 == "quiet give" && r2 == "quiet" && r3 == "quiet give" && r4 == "quiet");
        p = two2(); p.takeAfter = 1.5; double d0 = p.TakeDelay(q0); p.quietGaveAt = q0; double d1 = p.TakeDelay(q0.AddSeconds(20)); p.aap.AudioSourceType = 2; p.aap.AudioSourceMac = PH2; double d2 = p.TakeDelay(q0.AddSeconds(20)); ok("play again here: comes straight back, unless the iPhone is playing", d0 == 1.5 && d1 == 0.5 && d2 == 1.5);

        // who else they're connected to
        {
            Func<string, string, string, byte[]> hi = (from, hiAddr, nm) => { var o = new List<byte> { 4, 0, 4, 0, 0x11, 0 }; var mb = AapPackets.MacBytes(from); Array.Reverse(mb); o.AddRange(mb); o.AddRange(new byte[] { 0, 0, 1, 0xE2 });
                foreach (var w in new[] { "btAddress", hiAddr, "btName", nm }) { var wb8 = System.Text.Encoding.UTF8.GetBytes(w); if (wb8.Length > 32) o.Add(0x61); o.Add((byte)(wb8.Length > 32 ? wb8.Length : 0x40 + wb8.Length)); o.AddRange(wb8); } return o.ToArray(); };
            var a = two2(); a.link.AapOpen = true; a.lastAapOpen = true; a.linkedHere = true; hostsAre(a, new[] { a.selfMac }); a.ShowLinks(); string l0 = a.popup.LinksText; hostsAre(a, new[] { a.selfMac, PH2 }); a.ShowLinks(); string l1 = a.popup.LinksText;
            says(a, 0x06, 1); a.aap.Parse(hi(PH2, PH2, "Sam\u2019s iPhone")); a.aap.AudioSourceType = 2; a.aap.AudioSourceMac = a.selfMac; a.ShowLinks(); string l2 = a.popup.LinksText;
            says(a, 0x06, 0); a.aap.AudioSourceMac = PH2; a.ShowLinks(); string l3 = a.popup.LinksText; a.aap.AudioSourceType = 0; a.ShowLinks(); string l4 = a.popup.LinksText;
            a.aap.Parse(hi(PH2, "00:00:00:00:00:0B", "Someone else")); a.ShowLinks(); bool own = a.popup.LinksText == l4; a.aap.Parse(hi(PH2, PH2, "A name longer than thirty-two letters")); a.ShowLinks(); string l5 = a.popup.LinksText;
            a.hosts[PH2].Name = "Work phone"; a.ShowLinks(); string l6 = a.popup.LinksText; a.link.AapOpen = false; a.ShowLinks(); string l7 = a.popup.LinksText; a.popup.Close();
            ok("both devices on the card: " + string.Join(" / ", l0, l1, l2, l3, l4), l0 == "" && l1 == "This PC: Ready to play | Another Apple device: Connected" && l2 == "This PC: Playing | Sam\u2019s iPhone: Connected" && l3 == "This PC: Connected | Sam\u2019s iPhone: Playing" && l4 == "This PC: Connected | Sam\u2019s iPhone: Ready to play");
            ok("its name: only its own, long ones too, yours wins, gone when it's gone", own && l5.Contains("| A name longer than thirty-two letters:") && l6.Contains("| Work phone:") && l7 == "");
            ok("its name stays out of problem reports", !new Redactor("0A0000000001", "0B0000000002", a.hosts.Values.SelectMany(h => new[] { h.Name, h.Called })).Clean("x " + a.hosts[PH2].Called + " y").Contains("thirty"));
        }
        { var c = new Popup(); string cl = c.ClickLinks(); c.Close(); ok("click the other one, not the one that has it, nor while connecting: " + cl, cl == "phone pc"); }
        {
            var a = two2(); a.link.AapOpen = true; a.linkedHere = true; says(a, 0x06, 1); bool k1 = a.PickLink(true), k2 = a.PickLink(false); says(a, 0x06, 0); bool k3 = a.PickLink(false), k4 = a.PickLink(true); a.popup.Close();
            ok("picking a device: moves only if the sound isn't there already", !k1 && k2 && !k3 && k4);
        }
        ok("a ping that's over doesn't pull them across; a video does", !StillPlaying(1.5, 1.3, 1.5) && StillPlaying(1.6, 0, 1.5) && !StillPlaying(0.4, 0, 1.5) && StillPlaying(0.5, 0.1, 0.5));

        // calls
        ok("calls: this PC's microphone, unless you ask for the AirPods' or there's no other", !WantsAirPodsMic("auto", false, true) && WantsAirPodsMic("auto", true, true) && WantsAirPodsMic("auto", false, false) && !WantsAirPodsMic("off", true, false) && WantsAirPodsMic("on", false, true));
        {
            var a = two2(); a.hfKnown = true; a.hfWorked = true; a.pcMic = true; a.micCallApp = "Zoom"; var c0 = DateTime.Now; a.HandsFreeTick(c0, true); a.HandsFreeTick(c0.AddSeconds(5), true); bool left = !a.hfBusy; a.SetOption("mic", true); bool chosen = a.AirPodsMicOnCalls && a.micChosen; a.SetOption("mic", false); a.popup.Close();
            ok("a Zoom call doesn't switch the AirPods to call mode by itself", left && chosen && !a.AirPodsMicOnCalls);
        }
        ok("the AirPods' microphone comes and goes with them, and a short gap doesn't end a call", MicPlug(true, true, true, false, false, 0) == 1 && MicPlug(true, true, true, true, false, 0) == 0 && MicPlug(true, true, false, true, false, 5) == 0 && MicPlug(true, true, false, true, false, 9) == -1 && MicPlug(true, true, false, true, true, 30) == 0 && MicPlug(true, true, false, true, true, 61) == -1 && MicPlug(false, true, true, true, false, 0) == -1 && MicPlug(true, false, true, false, false, 0) == 0);
        MicTests(ok);
        {
            // 29 December: pause a video for a chat, play again, over and over, with an iPhone connected
            var a = two2(); a.link.AapOpen = true; a.lastAapOpen = true; a.linkedHere = true; a.auto = true; hostsAre(a, new[] { a.selfMac, PH2 }); a.podsEp = "airpods"; a.podsActive = true; a.players = 1; string outp = "airpods"; var moves = new List<string>();
            a.outputForTest = () => outp; a.aimForTest = on => { outp = on ? "airpods" : "speakers"; moves.Add(outp); }; bool loud = false, quick = true; a.connectedAt = DateTime.Now.AddMinutes(-9); var c0 = DateTime.Now.AddMinutes(-4);
            Action<double, bool, bool> sense = (t, l, r) => { a.mine = new PodState { LEar = l, REar = r, Conn = 8, At = DateTime.Now }; a.aimAt = DateTime.MinValue; a.AimSense(); };
            for (int i = 0; i < 5; i++) { says(a, 0x06, 1); sense(0, true, true); says(a, 0x06, 0); a.quietGaveAt = DateTime.Now; sense(0, true, true); loud |= outp != "airpods"; a.aap.AudioSourceType = 0; quick &= a.aimed && a.TakeDelay(DateTime.Now) <= 0.2; }
            ok("pausing for a chat: the sound never leaves the AirPods, and comes straight back", !loud && quick && moves.Count == 0);
            a.aap.AudioSourceType = 2; a.aap.AudioSourceMac = PH2; bool waits = a.TakeDelay(DateTime.Now) == a.takeAfter; outp = "speakers"; sense(0, true, false); bool moved = outp == "airpods"; sense(0, false, false); bool blink = outp == "airpods"; a.wornAt = DateTime.Now.AddSeconds(-9); sense(0, false, false); a.notAimedSince = DateTime.Now.AddSeconds(-2); sense(0, false, false); bool off = outp == "speakers" && !a.aimed; a.popup.Close();
            ok("aimed at the AirPods while worn, at the speakers once they're out; music on the iPhone isn't cut off by a ping", waits && moved && blink && off);
            ok("only when it makes sense", ShouldAim(true, true, true, false, true) && !ShouldAim(false, true, true, false, true) && !ShouldAim(true, false, true, false, true) && !ShouldAim(true, true, false, false, true) && !ShouldAim(true, true, true, true, true) && !ShouldAim(true, true, true, false, false));
        }
        {
            var a = two2(); a.testing = true; a.link.AapOpen = true; a.lastAapOpen = true; a.linkedHere = true; hostsAre(a, new[] { a.selfMac, PH2 }); says(a, 0x06, 0); var c0 = DateTime.Now; a.linkOpenAt = c0.AddMinutes(-1);
            Action<int, double> tick = (conn, t) => { a.mine = new PodState { LEar = true, REar = true, Conn = conn, At = c0.AddSeconds(t) }; a.AloneTick(c0.AddSeconds(t)); };
            says(a, 0x06, 1); a.pinned = false; a.lastSound = c0.AddSeconds(-30); a.players = 1; a.mine = new PodState { Conn = 5, At = c0 }; ops.Clear(); a.QuietTick(c0, true, false, false); a.QuietTick(c0.AddSeconds(3), true, false, false); ok("no giving back to an iPhone that isn't there", !ops.Contains("give") && a.quietGaveAt == DateTime.MinValue); says(a, 0x06, 0);
            for (double t = 0; t < 10; t += 0.5) tick(8, t); bool two = a.aap.OwnsConnection == 0 && a.OtherHost() != null; tick(4, 10); tick(4, 11); tick(12, 12); tick(4, 13); tick(4, 15.5); bool joining = a.OtherHost() != null;
            tick(5, 16.5); bool fixedNow = a.aap.OwnsConnection == 1 && a.OtherHost() == null; ops.Clear(); a.lastSound = c0; a.QuietTick(c0.AddSeconds(80), true, false, false); a.QuietTick(c0.AddSeconds(200), true, false, false); bool keeps = !ops.Contains("give");
            hostsAre(a, new[] { a.selfMac, PH2 }); bool back = a.OtherHost() != null; a.popup.Close();
            ok("the iPhone left without a word: noticed, the sound stays here, and it's welcome back", two && joining && fixedNow && keeps && back);
        }
        ok("silent AirPods are noticed, and nothing else is", SoundIsLost(true, true, false, 0, 0.1, 9) && !SoundIsLost(true, true, false, 2, 0.1, 9) && !SoundIsLost(true, true, false, -1, 0.1, 9) && !SoundIsLost(true, true, true, 0, 0.1, 9) && !SoundIsLost(false, true, false, 0, 0.1, 9) && !SoundIsLost(true, true, false, 0, 3, 9) && !SoundIsLost(true, true, false, 0, 0.1, 2));
        {
            var a = two2(); a.link.AapOpen = true; a.lastAapOpen = true; hostsAre(a, new[] { a.selfMac, PH2 }); says(a, 0x06, 1); a.podsActive = true; a.connectedAt = a.takeSentAt = DateTime.Now.AddMinutes(-1); a.aap.AudioSourceType = 0; int kicks = 0; a.stereoForTest = () => kicks++;
            var c0 = DateTime.Now; for (double t = 0; t < 60; t += 0.5) { a.podsHeardAt = c0.AddSeconds(t); a.SilentTick(c0.AddSeconds(t), true); } int k1 = kicks; a.aap.AudioSourceType = 2; a.SilentTick(c0.AddSeconds(61), true); a.aap.AudioSourceType = 0;
            a.podsHeardAt = c0.AddSeconds(62); a.SilentTick(c0.AddSeconds(62), true); a.SilentTick(c0.AddSeconds(66), true); a.popup.Close(); ok("starts the sound again twice at most, not for a pause: " + k1 + ", " + (kicks - k1), k1 == 2 && kicks == 2);
        }

        // nothing out loud
        ok("hushes only when they're in your ears, elsewhere, and would come over", ShouldArm(true, true, false, false, true, 2, false) && !ShouldArm(false, true, false, false, true, 2, false) && !ShouldArm(true, true, true, false, true, 2, false)
            && !ShouldArm(true, true, false, true, true, 2, false) && !ShouldArm(true, true, false, false, false, 2, false) && !ShouldArm(true, true, false, false, true, 30, false) && !ShouldArm(true, true, false, false, true, 2, true));
        ok("worn on the iPhone nearby: speakers stay off; taken out: on again; a sound nobody comes for: on again; while they're coming: off", HushVerdict(false, true, 0, 1.5) == 0 && HushVerdict(false, true, 3, 1.5) == 0 && HushVerdict(false, false, 0, 1.5) == 1 && HushVerdict(false, true, 3.6, 1.5) == 2 && HushVerdict(true, false, 9, 1.5) == 0);
        p = two2(); var mt = new List<string>(); p.muteForTest = (id, on) => mt.Add((on ? "off " : "on ") + id); p.mine = new PodState { LEar = true, REar = true, At = DateTime.Now };
        p.Hush("speakers"); p.Hush("speakers"); bool once = string.Join(",", mt) == "off speakers"; p.auto = true; var hq = DateTime.Now; p.mine.Conn = 5; for (int i = 0; i < 40; i++) { p.mine.At = hq.AddSeconds(i); p.HushTick(hq.AddSeconds(i), false, i % 9 == 0); } bool pings = mt.Count == 1 && p.hushed != null;
        p.mine.LEar = p.mine.REar = false; p.mine.At = hq.AddSeconds(41); p.HushTick(hq.AddSeconds(41), false, false); bool grace = mt.Count == 1; p.HushTick(hq.AddSeconds(44), false, false); ok("pings on the iPhone's time: never out loud, and the speakers are back once they're out", once && pings && grace && string.Join(",", mt) == "off speakers,on speakers" && p.hushed == null); p.mine.LEar = p.mine.REar = true; p.mine.At = DateTime.Now; p.hushSeen = DateTime.MinValue;
        mt.Clear(); p.Hush("speakers"); p.takeSentAt = DateTime.Now; p.AdoptHush(); p.HushTick(DateTime.Now.AddSeconds(1), false, true); bool still = mt.Count == 1 && p.connectMuted != null && p.hushed == null; p.EndConnectMute(); p.EndConnectMute(); p.EndHush("x"); ok("taken: quiet until the sound has moved, then on again, once", still && string.Join(",", mt) == "off speakers,on speakers");
        { var a = two2(); a.link.AapOpen = true; a.lastAapOpen = true; a.linkedHere = true; hostsAre(a, new[] { a.selfMac, PH2 }); says(a, 0x06, 0); a.mine = new PodState { LEar = true, REar = true, Conn = 9, At = DateTime.Now }; a.eventMsg = "Moved to iPhone"; a.eventUntil = DateTime.Now.AddSeconds(5); string t; System.Windows.Media.Color dc; a.Status(out t, out dc); string t1 = t; a.eventMsg = "Both in ear"; a.Status(out t, out dc); ok("card: " + t1 + " / " + t, t1 == "Moved to iPhone" && t == "Both in ear \u00B7 on your iPhone"); a.popup.Close(); }

        // volume
        Func<double, DateTime> at = sec => new DateTime(2026, 12, 26, 12, 0, 0).AddSeconds(sec);
        float dev = 0.30f; var vm = new VolumeMemory { Last = 0.55f }; Func<float> gv = () => dev; Action<float> sv = v => dev = v;
        for (double s = 0; s < 3; s += 0.3) vm.Tick(at(s), true, gv, sv); ok("comes over: the volume you last had here", Math.Abs(dev - 0.55f) < 0.001f);
        dev = 0.30f; for (double s = 3; s < 5; s += 0.3) vm.Tick(at(s), true, gv, sv); ok("the AirPods put their own back: once more", Math.Abs(dev - 0.55f) < 0.001f);
        bool learnt = false; dev = 0.42f; for (double s = 5; s < 9; s += 0.3) learnt |= vm.Tick(at(s), true, gv, sv); ok("you change it: remembered, not fought", learnt && Math.Abs(dev - 0.42f) < 0.001f && Math.Abs(vm.Last - 0.42f) < 0.001f);
        vm.Tick(at(9), false, gv, sv); dev = 0.10f; vm.Tick(at(20), true, gv, sv); vm.Tick(at(21.5), true, gv, sv); dev = 0.60f; for (double s = 22; s < 25; s += 0.3) vm.Tick(at(s), true, gv, sv); ok("changed straight after coming over: left alone", Math.Abs(dev - 0.60f) < 0.001f);
        ok("never a sudden blast", Math.Abs(VolumeMemory.Target(0.2f, 1f) - 0.75f) < 0.001f && VolumeMemory.Target(0.8f, 1f) == -1 && Math.Abs(VolumeMemory.Target(0.9f, 0.3f) - 0.3f) < 0.001f && VolumeMemory.Target(0.5f, -1) == -1 && VolumeMemory.Target(0.5f, 0.51f) == -1);
        p = make(0x2027); p.mac = A; p.EnsurePair(A, 0x2027).Paired = true; p.volume.Last = 0.4f; var pv = p.EnsurePair(B, 0x202D); pv.Paired = true; pv.Volume = 0.7f; p.SwitchPair(pv, "test", true); bool v7 = p.volume.Last == 0.7f; p.SwitchPair(p.FindPair(A), "test", true); ok("each pair has its own", v7 && p.volume.Last == 0.4f); OverEar = false;

        // battery news
        p = make(0x2027); p.mac = A; Func<int, bool, int, bool, int, bool, bool, string> bn = (l, lc, r, rc, c, cc, lid) => p.BatteryNews(new PodState { L = l, LChg = lc, R = r, RChg = rc, Case = c, CaseChg = cc, LidOpen = lid }) ?? "-";
        ok("case low: said once, when it's open", bn(100, false, 100, false, 10, false, false) == "-" && bn(100, false, 100, false, 10, false, true) == "Case battery low \u00B7 10%" && bn(100, false, 100, false, 10, false, true) == "-");
        ok("and again only after it was charged", bn(100, false, 100, false, 20, true, true) == "-" && bn(100, false, 100, false, 20, false, true) == "Case battery low \u00B7 20%");
        ok("charged: said once, when both are done", bn(50, true, 60, true, -1, false, true) == "-" && bn(100, false, 90, true, -1, false, true) == "-" && bn(100, false, 100, false, -1, false, true) == "AirPods charged" && bn(100, false, 100, false, -1, false, true) == "-");
        ok("full all along, or unplugged early: nothing", bn(80, true, 100, false, -1, false, true) == "-" && bn(80, false, 100, false, -1, false, true) == "-" && bn(100, false, 100, false, -1, false, true) == "-");
        ok("case charged", bn(100, false, 100, false, 80, true, false) == "-" && bn(100, false, 100, false, 100, true, false) == "Case charged");

        // squeeze to mute
        p = make(0x2027); p.mac = A; p.EnsurePair(A, 0x2027); p.squeezeMute = true; p.micCallApp = "Zoom"; p.micSince = DateTime.Now.AddSeconds(-5); p.lastMicCall = DateTime.Now;
        p.SqueezeTick(DateTime.Now, true); ok("call starts: squeezes come to this PC: " + all2(sent), all2(sent) == "39=1" && p.squeezeOn);
        p.OnSqueeze(6); bool dbl = p.mutedMic != null; p.OnSqueeze(5); bool m1 = p.mutedMic != null && p.eventMsg == "Microphone muted"; p.OnSqueeze(5); bool m2 = p.mutedMic != null; p.squeezedAt = DateTime.MinValue; p.OnSqueeze(5); ok("one squeeze mutes, the next unmutes; a double squeeze or a bounce doesn't", !dbl && m1 && m2 && p.mutedMic == null && p.eventMsg == "Microphone on");
        p.squeezedAt = DateTime.MinValue; p.OnSqueeze(5); p.micCallApp = null; p.micSince = null; p.lastMicCall = DateTime.Now.AddSeconds(-1); p.SqueezeTick(DateTime.Now, true); bool brief = p.squeezeOn && p.mutedMic != null; p.lastMicCall = DateTime.Now.AddSeconds(-10); sent.Clear(); p.SqueezeTick(DateTime.Now, true);
        ok("call over: microphone back on, squeezes back to normal: " + all2(sent), brief && !p.squeezeOn && p.mutedMic == null && all2(sent) == "39=0");
        p.micCallApp = "Zoom"; p.micSince = DateTime.Now.AddSeconds(-5); p.SqueezeTick(DateTime.Now, true); p.OnSqueeze(5); p.squeezedAt = DateTime.MinValue; if (p.mutedMic == null) p.OnSqueeze(5); p.lastAapOpen = true; p.link.AapOpen = false; p.OnLinkStatus(); ok("the AirPods leave mid-call: never left muted", p.mutedMic == null && !p.squeezeOn);
        p = make(0x2027); p.mac = A; p.micCallApp = "Zoom"; p.micSince = DateTime.Now.AddSeconds(-5); p.SqueezeTick(DateTime.Now, true); p.OnSqueeze(5); ok("switched off: nothing is sent, nothing is muted", sent.Count == 0 && p.mutedMic == null);

        // microphone messages
        var mf = AapLink.Hex("0400040058000100" + "0000000000000000000000000000" + "0000000003AABBCC" + "00000000021122"); var mu = MicStream.Units(mf);
        ok("takes the audio frames out of a microphone message", mu.Count == 2 && AapLink.Hex(mu[0]) == "AABBCC" && AapLink.Hex(mu[1]) == "1122" && MicStream.Units(mf.Concat(new byte[] { 1 }).ToArray()) == null && MicStream.Units(new byte[] { 4, 0, 4, 0, 6, 0, 0, 0 }).Count == 0);

        // updates
        var nowT = new DateTime(2026, 12, 26, 12, 0, 0);
        ok("no request unless you said yes, and at most one a day", !CheckDue(-1, DateTime.MinValue, nowT) && !CheckDue(0, DateTime.MinValue, nowT) && CheckDue(1, DateTime.MinValue, nowT) && !CheckDue(1, nowT.AddHours(-23), nowT) && CheckDue(1, nowT.AddHours(-25), nowT));
        const string tag = "https://github.com/jallkay/PodPC/releases/tag/v"; var v12 = new Version(0, 12, 0, 0);
        ok("newer versions only", NewerThan(tag + "0.13.0", v12) == "0.13.0" && NewerThan(tag + "0.12.1", v12) == "0.12.1" && NewerThan(tag + "1.0", v12) == "1.0" && NewerThan(tag + "0.12.0", v12) == null && NewerThan(tag + "0.9.0", v12) == null);
        ok("anything else in the answer is ignored", NewerThan(null, v12) == null && NewerThan("https://github.com/login", v12) == null && NewerThan(tag + "9.9.9/../evil", v12) == null && NewerThan(tag + "9", v12) == null);
        p = make(0x2027); p.mac = A; p.popup.previewing = true; p.TellAboutUpdate("0.13.0"); bool told = p.updateTold == "0.13.0" && p.popup.newTitleText == "PodPC 0.13.0 is out"; p.popup.CloseSettings(); p.popup.ShowOffer("x", "", "", "", null, null); p.TellAboutUpdate("0.13.0");
        ok("each new version is mentioned once", told && p.popup.newTitleText == "x"); p.popup.Close();

        // Bluetooth off, options
        p = make(0x2027); p.mac = A; p.bt = Bt.Off; p.RenderPopup(); string b1 = p.popup.PrimaryLabel; p.bt = Bt.Ok; p.RenderPopup();
        ok("Bluetooth off: the button turns it on", b1 == "Turn on Bluetooth" && p.popup.PrimaryLabel == null);
        p.SetOption("popups", false); p.SetOption("mic", false); p.SetOption("pause", false); bool off3 = !p.popup.PopUps && !p.popUps && p.hfMode == "off" && !p.earPause; p.SetOption("mic", true);
        ok("options do what they say", off3 && p.hfMode == "auto");
        p.popup.ShowNear(false); bool stays = !p.popup.IsVisible; p.popup.Left = -5000; p.popup.ShowNear(true); ok("pop-ups off: only comes when you ask", stays && p.popup.IsVisible); p.popup.Close(); p.SetOption("popups", true);

        string acc = new Popup().CheckAccess();
        ok("keyboard and screen readers (things to press per page): " + acc, !acc.Contains("page 0:") && !acc.Contains("NO") && !acc.Contains("CAN'T") && acc.EndsWith("mic On, then Off, esc to page 1, esc to page 0"));

        string ui = new Popup().ClickThroughDevices();
        ok("Known devices page: " + ui, ui == "open, use B, remove C, editing, kept while typing, colour B=green, rename B=Sam's, saved, back, front");
        OverEar = false;
    }
}
