// PodPC: the AAP side of the app (only active while the PodPCProxy service is running).
//
// With the service, this PC speaks Apple's AirPods protocol and, with Apple's vendor id in its Bluetooth
// Device ID, the AirPods stay connected to the iPhone AND this PC at once ("two-host" mode, like a Mac).
// Who plays is then decided by ownership messages instead of connecting and disconnecting:
//   take      -> we claim ownership and ask the iPhone to let go: it shows "Moved to ..."
//   iPhone    -> it claims ownership; we get OwnsConnection=0, pause and move Windows' output off the AirPods
//   give back -> we release ownership; the iPhone takes over as soon as it plays
// Without the service (or before the AirPods report ownership) everything works as before.
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows.Media;

partial class App
{
    AapLink link; readonly AapState aap = new AapState();
    static readonly Dictionary<string, int> ModeVerbs = new Dictionary<string, int> { { "off", 1 }, { "anc", 2 }, { "transparency", 3 }, { "adaptive", 4 } };
    // The iPhone's "Moved to ..." does not print this name: it maps it to an Apple device type ("Mac", "iPad";
    // anything it doesn't recognise reads "iPhone"). Can be changed with handoff_name= in settings.txt.
    string selfMac, handoffName = "Mac";

    // This PC's maker and model ("Razer Blade 14"), as Windows reads it from the firmware.
    static string DefaultHandoffName()
    {
        try
        {
            using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS"))
            {
                string maker = ((k == null ? null : k.GetValue("SystemManufacturer") as string) ?? "").Trim();
                string model = ((k == null ? null : k.GetValue("SystemProductName") as string) ?? "").Trim();
                int cut = model.IndexOf(" - "); if (cut > 0) model = model.Substring(0, cut).Trim();
                foreach (var junk in new[] { "Inc.", "Inc", "Corporation", "Corp.", "Co., Ltd.", "Ltd.", "Technology", "International" })
                    if (maker.EndsWith(" " + junk)) maker = maker.Substring(0, maker.Length - junk.Length - 1).Trim();
                if (model.Length == 0 || model.IndexOf("filled", StringComparison.OrdinalIgnoreCase) >= 0 || model.IndexOf("System Product", StringComparison.OrdinalIgnoreCase) >= 0)
                    return "Windows PC";
                string name = maker.Length > 0 && !model.StartsWith(maker, StringComparison.OrdinalIgnoreCase) && maker.IndexOf("filled", StringComparison.OrdinalIgnoreCase) < 0
                    ? maker + " " + model : model;
                return name.Length > 40 ? name.Substring(0, 40).Trim() : name;
            }
        }
        catch { return "Windows PC"; }
    }
    readonly HashSet<string> greetedHosts = new HashSet<string>();
    string prevDefault;                       // Windows' output before we moved it to the AirPods
    internal DateTime pipeBleAt = DateTime.MinValue;
    DateTime takeSentAt = DateTime.MinValue, releaseSentAt = DateTime.MinValue;
    bool keysRequested;

    // AAP channel open and the AirPods have told us who owns the audio route.
    bool TwoHost { get { return link != null && link.AapOpen && aap.OwnsConnection >= 0; } }
    bool AapFresh { get { return link != null && link.AapOpen; } }

    void StartAap()
    {
        string n; selfMac = Radio.Address(out n); radioSeen = selfMac;
        Log("this PC's Bluetooth address " + (selfMac == null ? "unknown" : "known") + "; AAP service pipe: " + AapLink.PipeName);
        link = new AapLink();
        link.Log += s => Log(s);
        link.ServiceUp += up => ui.BeginInvoke(new Action(() =>
        {
            serviceUp = up;
            Log(up ? "PodPCProxy service connected" : "PodPCProxy service gone (BLE-only mode)");
            if (!up) { aap.OwnsConnection = -1; keysRequested = false; }
            else if (mac != "") link.SendLine("target " + mac);
            CheckBluetooth();
            RefreshTray(); if (popup.IsVisible) RenderPopup();
        }));
        link.Status += s => ui.BeginInvoke(new Action(() => OnLinkStatus()));
        link.Frame += f => { int g = pairGen; ui.BeginInvoke(new Action(() => { if (g != pairGen) return; NoteAapFrame(f); try { aap.Parse(f); } catch (Exception ex) { Log("aap parse: " + ex.Message); } })); };
        // The service sees every advert the radio receives (Windows' own scanner may not deliver them while the
        // radio is behind the proxy): use those, and skip the duplicates from Windows while they flow.
        link.Mic += OnMicFrame;
        link.Ble += (rssi, addr, d) =>
        {
            if (!Interesting(d) && !MaybeNew(d, rssi)) return;
            pipeBleAt = DateTime.Now;
            ui.BeginInvoke(new Action(() => OnRawAdvert(d, rssi, addr)));
        };
        link.IncomingAcl += () => ui.BeginInvoke(new Action(() => Log("AirPods are connecting (ACL request)")));
        aap.Changed += what => OnAap(what);
        aap.Stem += (type, bud) => OnSqueeze(type);
        link.SetWant(mac == "" ? null : mac);
        aap.RelayFromHost += (sender, giveUp) =>
        {
            Log("relay from " + HostName(sender) + ": " + (giveUp ? "wants the audio" : "show nearby UI"));
            // You moved the audio on the iPhone: whatever take this PC had in progress is over. Without this the
            // next "hosts" update re-sent our take-over and the audio bounced straight back to the PC.
            if (giveUp) EndTake();
        };
        link.Start();
    }

    // ---- is this PC's own Bluetooth working? Without it nothing about the AirPods means anything ("Not nearby").
    internal enum Bt { Ok, Preparing, Off, Broken }
    Bt bt = Bt.Ok;
    DateTime radioGoneAt = DateTime.MinValue, btMovingAt = DateTime.MinValue;   // MinValue: it's there / not moving
    volatile bool radioSwitchedOff;

    // service: what the PodPC service says (null without it); gone: seconds without a radio, -1 when there is one;
    // moving: seconds the service has been at it; off: Bluetooth is switched off in Windows
    internal static Bt BluetoothState(string service, double gone, double moving, bool off)
    {
        if (service == "down") return Bt.Broken;
        if (service == "moving") return moving < 180 ? Bt.Preparing : Bt.Broken;
        if (gone < 4) return Bt.Ok;                                  // there, or gone for a blink
        if (off) return Bt.Off;
        return gone < (service != null ? 60 : 20) ? Bt.Preparing : Bt.Broken;
    }

    void CheckBluetooth()
    {
        var now = DateTime.Now;
        string s = link != null && link.Up ? link.Bluetooth : null;
        if (s != "moving") btMovingAt = DateTime.MinValue; else if (btMovingAt == DateTime.MinValue) btMovingAt = now;
        var was = bt;
        bt = BluetoothState(s, radioGoneAt == DateTime.MinValue ? -1 : (now - radioGoneAt).TotalSeconds,
            btMovingAt == DateTime.MinValue ? 0 : (now - btMovingAt).TotalSeconds, radioSwitchedOff);
        if (bt == was) return;
        Log("this PC's Bluetooth: " + (bt == Bt.Ok ? "working" : bt == Bt.Preparing ? "getting ready" : bt == Bt.Off ? "switched off" : "NOT WORKING"));
        RefreshTray(); if (popup != null && popup.IsVisible) RenderPopup();
    }

    // Runs on the sense thread, every few seconds.
    void NoteRadio(bool there)
    {
        if (there) { radioGoneAt = DateTime.MinValue; radioSwitchedOff = false; }
        else
        {
            if (radioGoneAt == DateTime.MinValue) radioGoneAt = DateTime.Now;
            radioSwitchedOff = SwitchedOff();
        }
        ui.BeginInvoke(new Action(CheckBluetooth));
    }

    static bool SwitchedOff()
    {
        try
        {
            var op = global::Windows.Devices.Radios.Radio.GetRadiosAsync();
            for (int i = 0; i < 40 && op.Status == global::Windows.Foundation.AsyncStatus.Started; i++) System.Threading.Thread.Sleep(50);
            if (op.Status != global::Windows.Foundation.AsyncStatus.Completed) return false;
            foreach (var r in op.GetResults())
                if (r.Kind == global::Windows.Devices.Radios.RadioKind.Bluetooth) return r.State == global::Windows.Devices.Radios.RadioState.Off;
        }
        catch { }
        return false;
    }

    void TurnOnBluetooth()
    {
        Log("turning Bluetooth on (you asked)");
        Task.Run(() =>
        {
            string how = "no Bluetooth radio found";
            try
            {
                if (Finish(global::Windows.Devices.Radios.Radio.RequestAccessAsync(), 10) != global::Windows.Devices.Radios.RadioAccessStatus.Allowed) how = "Windows doesn't allow it";
                else foreach (var r in Finish(global::Windows.Devices.Radios.Radio.GetRadiosAsync(), 10))
                    if (r.Kind == global::Windows.Devices.Radios.RadioKind.Bluetooth) how = Finish(r.SetStateAsync(global::Windows.Devices.Radios.RadioState.On), 15).ToString();
            }
            catch (Exception ex) { how = ex.Message; }
            Log("Bluetooth on: " + how);
            // Flight mode, or a policy: Windows' own page says why.
            if (how != "Allowed") try { System.Diagnostics.Process.Start("ms-settings:bluetooth"); } catch { }
        });
    }

    bool lastAapOpen;
    void OnLinkStatus()
    {
        CheckBluetooth();
        FollowService();
        if (link.AapOpen == lastAapOpen) return;
        lastAapOpen = link.AapOpen;
        Log("AAP channel " + (link.AapOpen ? "open" : "closed"));
        if (!link.AapOpen) { StopSqueeze("the AirPods left"); aap.OwnsConnection = -1; aap.ListeningMode = -1; aap.Settings.Clear(); greetedHosts.Clear(); }   // they report afresh next time
        else
        {
            link.Send(AapPackets.RequestConnectedDevices());
            if (!keysRequested)
            {
                keysRequested = true; keysTries = 0; keysAskedAt = DateTime.Now;
                link.Send(AapPackets.RequestProximityKeys());       // every start: they change if the AirPods are reset
            }
            // A take that had to connect first: the iPhone must know this PC before the sound is taken, or it never asks for
            // the AirPods back (seen on 26 December: 9 of 11 times it did when both were linked already, 2 of 30 when not).
            // So: wait for the list of devices, say hello, and take a moment later. No other device: take at once.
            helloDone = false;
            if (TakePending) TakeSoon(1800, "no other device answered");
        }
        RefreshTray(); if (popup.IsVisible) RenderPopup();
    }

    // The other host to talk to: whoever is playing, else the first other connected device.
    string OtherHost()
    {
        if (aap.AudioSourceMac != null && aap.AudioSourceType > 0 && aap.AudioSourceMac != selfMac) return aap.AudioSourceMac;
        foreach (var h in aap.Connected) if (h != selfMac) return h;
        return null;
    }

    void OnAap(string what)
    {
        var now = DateTime.Now;
        switch (what)
        {
            case "owns":
                Log("audio route: " + (aap.OwnsConnection == 1 ? "this PC" : "another device"));
                // The take is over once it arrived, or when another device has the route well after we asked
                if (aap.OwnsConnection == 1 || (now - takeSentAt).TotalSeconds > 3) EndTake();
                if (aap.OwnsConnection == 1) OnRouteToPc();
                else OnRouteAway();
                break;
            case "relay":
                NoteHosts(); if (popup.IsVisible) ShowLinks();
                break;
            case "source":
                if (popup.IsVisible) ShowLinks();
                break;
            case "devices":
                NoteHosts();
                foreach (var h in aap.Connected)
                {
                    if (h == selfMac || selfMac == null || greetedHosts.Contains(h)) continue;
                    greetedHosts.Add(h);
                    // like a Mac does when another Apple device joins: say who we are (two-host mode)
                    link.Send(AapPackets.MediaInformationNewDevice(h, selfMac, handoffName));
                    link.Send(AapPackets.AddTiPi(h, selfMac, handoffName));
                    Log("greeted another host connected to the AirPods");
                }
                Log("hosts on the AirPods: " + aap.Connected.Count + (OtherHost() != null ? " (" + HostName(OtherHost()) + " too)" : ""));
                if (TakePending) { if (OtherHost() != null && !helloDone) { helloDone = true; TakeSoon(700, "introduced first"); } }
                else if ((DateTime.Now - takeSentAt).TotalSeconds < 30) SendTakeRelay();
                break;
            case "ear":
                OnAapEar(now);
                break;
            case "battery":
                RefreshTray(); if (popup.IsVisible) RenderPopup();
                break;
            case "mode":
            case "setting":
                OnAapSetting();
                if (popup.IsVisible) RenderPopup();
                break;
            case "keys":
                if (aap.Irk != null && aap.EncKey != null) 
                {
                    bool same = fpIrk != null && BitConverter.ToString(fpIrk) == BitConverter.ToString(aap.Irk);
                    if (!same) { fpIrk = aap.Irk; fpEnc = aap.EncKey; keyHit = false; SaveSettings(); Log("your AirPods' identity key saved"); }
                }
                break;
            case "conversation":
                OnTalking(now);
                break;
        }
    }

    // Asked the moment the channel opens, some AirPods (Max 2) don't answer: ask a pair whose key we don't have again.
    int keysTries; DateTime keysAskedAt = DateTime.MinValue;
    void KeysTick(DateTime now)
    {
        if (!AapFresh || fpIrk != null || !keysRequested || keysTries >= 8 || (now - keysAskedAt).TotalSeconds < 4) return;
        keysTries++; keysAskedAt = now;
        link.Send(AapPackets.RequestProximityKeys());
        if (keysTries == 8) Log("these AirPods haven't given their identity key; telling them apart by battery and distance");
    }

    // ---- ear detection from AAP (<50 ms, instead of the ~1 s BLE adverts)
    int aapEarPrev = -1;
    void OnAapEar(DateTime now)
    {
        int count = aap.InEarCount;
        if (mine != null)
        {
            // keep the BLE state in step so the next advert doesn't fire the same event again
            bool primaryLeft = mine.LeftSrc;
            mine.LEar = (primaryLeft ? aap.Primary : aap.Secondary) == 0;
            mine.REar = (primaryLeft ? aap.Secondary : aap.Primary) == 0;
            int l = primaryLeft ? aap.Primary : aap.Secondary, r = primaryLeft ? aap.Secondary : aap.Primary;
            mine.BothInCase = l == 2 && r == 2;
        }
        if (aapEarPrev >= 0 && count != aapEarPrev)
        {
            EarPause(aapEarPrev, count, now);
            eventMsg = OverEar ? (count == 0 ? "Off your head" : count == 2 ? "On your head" : count < aapEarPrev ? "Ear cup lifted" : "On your head")
                : count > aapEarPrev ? (count == 2 ? "Both in ear" : "AirPod in ear") : (count == 0 ? "Both out of ear" : "AirPod out of ear");
            eventUntil = now.AddSeconds(4.5);
            Log("event (AAP): " + eventMsg);
            RenderPopup(); popup.ShowNear(false, 4.5);
        }
        aapEarPrev = count;
    }

    // ---- taking and giving back in two-host mode
    // returns false if two-host mode isn't available (caller falls back to connect/disconnect)
    // A connect pressed before the AAP channel exists (the AirPods are on the iPhone, so there is no link to the
    // PC yet) goes through Windows' own connect; the Apple take-over messages are then sent as soon as the
    // channel opens, and the relay to the iPhone once the AirPods have said which host it is.
    string relayLogged;
    DateTime pendingTakeAt = DateTime.MinValue; string pendingTakeWhy; string relayedTo; DateTime relayedAt = DateTime.MinValue;
    bool TakePending { get { return (DateTime.Now - pendingTakeAt).TotalSeconds < 30; } }
    void EndTake() { pendingTakeAt = DateTime.MinValue; takeSentAt = DateTime.MinValue; }

    bool helloDone; int takeRun;
    void TakeSoon(int ms, string how)
    {
        int run = ++takeRun; string why = pendingTakeWhy;
        Action go = () => { if (run != takeRun || !TakePending) return; Log("take: " + how); takeSentAt = DateTime.Now; pendingTakeAt = DateTime.MinValue; SendTakeSignals(why); };
        if (testing) { testTake = go; return; }
        System.Threading.Tasks.Task.Run(() => { System.Threading.Thread.Sleep(ms); ui.BeginInvoke(go); });
    }
    Action testTake;

    // This PC has gone quiet but still has the sound. A Mac tells the other devices so; without it the iPhone may take
    // this PC to be in use, and play through its own speaker instead of asking for the AirPods.
    // Seen on 26 December: for as long as this PC holds the sound, an app that's already open on the iPhone (TikTok) plays
    // through the iPhone's speaker and never asks for the AirPods. So once the player here is really paused, let go at once;
    // both stay linked, and pressing play here takes the sound again.
    bool toldQuiet; DateTime routeSince = DateTime.MinValue, quietGaveAt = DateTime.MinValue;
    volatile int players = -1; volatile bool askingPlayers;
    internal static double LetGoAfter(int players, double releaseAfter, bool pausedByEar)
    {
        if (releaseAfter <= 0) return double.MaxValue;
        if (pausedByEar || players == 0) return releaseAfter;          // a quiet scene, or a bud that's coming back
        return Math.Min(releaseAfter, players == 1 ? 2.5 : 15);
    }
    // Has it been playing for long enough, and is it still? A ping is over by then, and mustn't pull the AirPods off the iPhone.
    internal static bool StillPlaying(double since, double heardAgo, double delay) { return since >= delay && heardAgo < 0.8; }
    // Straight after letting go, with nothing playing on the iPhone, there's nobody to disturb: no need to wait and see.
    double TakeDelay(DateTime now)
    {
        bool phonePlaying = aap.AudioSourceType > 0 && aap.AudioSourceMac != selfMac;
        if (aimed && !phonePlaying) return Math.Min(takeAfter, 0.2);        // it's already going to the AirPods
        return (now - quietGaveAt).TotalSeconds < 120 && !phonePlaying ? Math.Min(takeAfter, 0.5) : takeAfter;
    }
    void QuietTick(DateTime now, bool here, bool playing, bool busy)
    {
        if (!TwoHost || !here) { toldQuiet = false; routeSince = DateTime.MinValue; return; }
        if (routeSince == DateTime.MinValue) routeSince = now;
        if (playing || micCallApp != null || (now - lastMicCall).TotalSeconds < 30) { toldQuiet = false; players = -1; return; }
        double quiet = (now - (lastSound > routeSince ? lastSound : routeSince)).TotalSeconds;
        string other = OtherHost();
        if (quiet >= 1.5 && !askingPlayers && !testing)
        {
            askingPlayers = true;
            System.Threading.ThreadPool.QueueUserWorkItem(_ => { try { players = MediaCtl.Players(); } catch { players = -1; } finally { askingPlayers = false; } });
        }
        if (!toldQuiet && quiet >= 2 && other != null && selfMac != null)
        {
            toldQuiet = true;
            link.Send(AapPackets.MediaInformationNewDevice(other, selfMac, handoffName));
            Log("told " + HostName(other) + " this PC has gone quiet");
        }
        if (mine != null && (now - mine.At).TotalSeconds < 6 && mine.Conn >= 4 && mine.Conn <= 7) return;      // they say only this PC is connected
        bool keep = pinned && lastSound <= routeSince;                  // you pressed Connect and haven't played anything yet
        if (auto && !keep && !busy && resumeOnConnect == null && other != null && (now - releaseSentAt).TotalSeconds > 5
            && quiet >= LetGoAfter(players, releaseAfter, earPaused != null))
        {
            Log("PC quiet for " + (int)quiet + " s: giving the sound back, staying linked");
            quietGaveAt = now; HandoffRelease(players == 0);
        }
    }

    void SendTakeSignals(string why)
    {
        if (link == null || !link.AapOpen) return;
        link.Send(AapPackets.OwnsConnection(true));
        SendTakeRelay();
        Log("take-over sent to the AirPods (" + why + ")");
    }

    void SendTakeRelay()
    {
        string target = OtherHost();
        if (target == null || selfMac == null) return;
        if (target == relayedTo && (DateTime.Now - relayedAt).TotalSeconds < 20) return;
        relayedTo = target; relayedAt = DateTime.Now;
        link.Send(AapPackets.MediaInformation(target, selfMac, handoffName, false));
        if (relayLogged != handoffName + target) { relayLogged = handoffName + target; Log("hand-over details sent: name \"" + handoffName + "\", this PC " + selfMac); }
        link.Send(AapPackets.ShowNearbyUI(target));
        link.Send(AapPackets.HijackRequest(target));
        Log("told " + HostName(target) + " the audio is moving to this PC");
    }

    bool HandoffTake(string why)
    {
        if (!TwoHost)
        {
            if (link != null) { pendingTakeAt = DateTime.Now; pendingTakeWhy = why; }
            return false;
        }
        string target = OtherHost();
        takeSentAt = DateTime.Now; bool ready = aimed;
        quickBack = ready && why == "auto" && (DateTime.Now - quietGaveAt).TotalMinutes < 15;
        relayedTo = null;          // every press tells the other host again
        AdoptHush();
        Log("taking the audio route (" + why + ")" + (target == null ? "" : " from " + HostName(target)));
        // The Apple messages go out first, on a thread of their own: nothing (media controls, the thread pool)
        // may hold them up. If the AirPods haven't moved the route a moment later, they are sent again.
        DateTime mark = takeSentAt;
        var tx = new System.Threading.Thread(() =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            link.Send(AapPackets.OwnsConnection(true));
            SendTakeRelay();
            if (sw.ElapsedMilliseconds > 300) Log("take-over messages took " + sw.ElapsedMilliseconds + " ms to hand to the service");
            foreach (int wait in new[] { 1500, 2500, 4000 })
            {
                System.Threading.Thread.Sleep(wait);
                if (takeSentAt != mark || aap.OwnsConnection == 1 || link == null || !link.AapOpen) return;
                relayedTo = null;
                link.Send(AapPackets.OwnsConnection(true));
                SendTakeRelay();
                Log("route not moved yet: take-over sent again");
            }
        }) { IsBackground = true, Name = "take" };
        tx.Start();
        Task.Run(() =>
        {
            if (why != "auto")
            {
                string n0; var p0 = MediaCtl.PausePlaying(out n0);
                if (p0.Count > 0) Log("paused " + n0 + " while switching");
            }
            else if (resumeOnConnect == null && !ready)      // already on the AirPods: nothing to hold back, it just carries on
            {
                string n; var p = MediaCtl.PausePlaying(out n);
                if (p.Count > 0) { resumeOnConnect = p; resumeSetAt = DateTime.Now; }
            }
            // Windows' stereo link may have been dropped while the iPhone played: bring it back
            if (AudioRouting.FindA2dp(container) == null)
            {
                BeginConnectMute();
                Log("stereo link: " + Native.KsAll(Native.FindBtFilters(mac, container), true));
            }
        });
        return true;
    }

    bool HandoffRelease(bool pause = true)
    {
        if (!TwoHost) return false;
        Log("giving the audio route back");
        releaseSentAt = DateTime.Now;
        Task.Run(() =>
        {
            if (pause) Away("handing the AirPods back");
            if (!AimNow(DateTime.Now)) MoveOutputOffAirPods();
            link.Send(AapPackets.OwnsConnection(false));
        });
        return true;
    }

    void OnRouteToPc()
    {
        Task.Run(() =>
        {
            string ep = AudioRouting.FindA2dp(container);
            if (ep != null)
            {
                string cur = AudioRouting.DefaultRender();
                if (cur != ep) { if (cur != null) prevDefault = cur; Log("sound output -> AirPods" + (AudioRouting.SetDefault(ep) ? "" : " FAILED")); }
                if (connectMuted != null) System.Threading.Thread.Sleep(500);      // apps take a moment to follow to the new output
                EndConnectMute();
            }
            ui.BeginInvoke(new Action(() =>
            {
                if (popup.Phase == 1 && ep != null) SetConnPhase(2);
                RefreshTray(); RenderPopup();
            }));
            var r = resumeOnConnect; resumeOnConnect = null;
            if (ep != null && r != null && r.Count > 0 && (DateTime.Now - resumeSetAt).TotalSeconds < 40)
            {
                System.Threading.Thread.Sleep(600);
                selfMediaUntil = DateTime.Now.AddSeconds(4);
                MediaCtl.Resume(r); Log("resumed on AirPods");
                System.Threading.Thread.Sleep(1500);
                if (MediaCtl.ResumeIfStillPaused(r) > 0) Log("resumed again (AirPods paused it on connect)");
            }
        });
    }

    // The iPhone (or another Apple device) took the audio route.
    void OnRouteAway()
    {
        if ((DateTime.Now - releaseSentAt).TotalSeconds < 5) { RefreshTray(); RenderPopup(); return; }   // our own release
        eventMsg = "Moved to " + HostName(OtherHost()).Replace("your ", ""); eventUntil = DateTime.Now.AddSeconds(5);
        Task.Run(() => { Away("AirPods moved to " + HostName(OtherHost())); if (!AimNow(DateTime.Now)) MoveOutputOffAirPods(); });
        if (popup.Phase == 1) SetConnPhase(0);
        RefreshTray(); RenderPopup(); popup.ShowNear(false, 5);
    }

    // Windows keeps the AirPods' stereo output while the iPhone plays: move the default back to where it was,
    // so nothing plays into AirPods that aren't listening. (Paused first by Away, so no speaker blast.)
    void MoveOutputOffAirPods()
    {
        string ep = AudioRouting.FindA2dp(container);
        if (ep == null || AudioRouting.DefaultRender() != ep) return;
        string to = null;
        if (prevDefault != null && prevDefault != ep && AudioRouting.ActiveRender().Contains(prevDefault)) to = prevDefault;
        if (to == null) foreach (var id in AudioRouting.ActiveRender()) if (id != ep) { to = id; break; }
        if (to != null) Log("sound output -> " + (to == prevDefault ? "previous device" : "speakers") + (AudioRouting.SetDefault(to) ? "" : " FAILED"));
    }

    // ---- noise control
    public void SetListeningMode(int mode)
    {
        if (!AapFresh) return;
        // The AirPods quietly ignore these two unless a setting allows them, so asking for the mode allows it.
        if (mode == 1 && aap.Setting(AapPackets.AllowOff) == 2) SendSwitch(AapPackets.AllowOff, true);
        if ((mode == 2 || mode == 4) && !OverEar && aap.InEarCount == 1 && aap.Setting(AapPackets.OneBudNoiseControl) == 2)
        { SendSwitch(AapPackets.OneBudNoiseControl, true); Log("noise control allowed with one AirPod in"); }
        link.Send(AapPackets.ListeningMode(mode));
        aap.ListeningMode = mode;
        RenderPopup();
    }

    void SendSwitch(int id, bool on) { link.Send(AapPackets.Switch(id, on)); aap.Settings[id] = on ? 1 : 2; }

    // Only modes these AirPods will really accept get a button.
    static readonly HashSet<int> AdaptiveModels = new HashSet<int> { 0x2014, 0x2024, 0x2027, 0x201B, 0x2030, 0x2036, 0x202D };
    static readonly HashSet<int> OffNeedsAllowing = new HashSet<int> { 0x2014, 0x2024, 0x2027 };
    bool AdaptiveOk
    {
        get
        {
            if (OverEar) return model != 0x200A && model != 0x201F && aap.Model != "A2096" && aap.Model != "A3184";
            return AdaptiveModels.Contains(model) || !Models.ContainsKey(model);
        }
    }
    bool OffOk
    {
        get
        {
            int v = aap.Setting(AapPackets.AllowOff);
            return aap.ListeningMode == 1 || v == 1 || (v != 2 && !OffNeedsAllowing.Contains(model));
        }
    }
    bool ModesShown { get { return AapFresh && aap.ListeningMode > 0; } }

    // Ctrl+Alt+N: the next mode, in the order the card shows them
    void NextMode()
    {
        if (!ModesShown) { Log("noise control shortcut: not available now"); return; }
        SetListeningMode(Next(OffOk, AdaptiveOk, aap.ListeningMode)); popup.ShowNear(false, 2.5);
    }
    static int Next(bool off, bool adaptive, int m)
    {
        do m = m % 4 + 1; while ((m == 1 && !off) || (m == 4 && !adaptive));
        return m;
    }

    // ---- Smart listening: one switch for Adaptive noise control, Personalized Volume and Conversation Awareness.
    // The settings live in the AirPods, so the switch shows what they say and follows changes made on the iPhone.
    // Switching it off puts back what was there before.
    bool serviceUp, smartSaved; bool? smartPending; int smartWasMode = -1, smartWasVolume = -1;
    bool SmartOn { get { return smartPending ?? smartSaved; } }
    int SmartState { get { return OverEar && !AdaptiveOk ? 0 : !OverEar && Models.ContainsKey(model) && !AdaptiveModels.Contains(model) ? 0 : serviceUp ? 1 : 2; } }   // 0 these AirPods can't, 1 ready, 2 needs the hand-over service

    // The AirPods report their settings one by one when the channel opens (AirPods Pro 3: mode, conversation, then volume). Acting on
    // the first would lose what to put back, and the late "conversation off" would then look like a change of mind.
    bool SmartReady { get { return AapFresh && aap.ListeningMode > 0 && aap.Setting(AapPackets.Conversation) > 0 && aap.Setting(AapPackets.PersonalizedVolume) > 0; } }

    void SetSmart(bool on)
    {
        if (!SmartReady) smartPending = on;      // sent as soon as the AirPods are here and have said how they're set
        else ApplySmart(on);
        SaveSettings();
        if (popup != null) RenderPopup();
    }

    void ApplySmart(bool on)
    {
        smartPending = null; smartSaved = on;
        if (on)
        {
            smartWasMode = aap.ListeningMode; smartWasVolume = aap.Setting(AapPackets.PersonalizedVolume);
            SendSwitch(AapPackets.Conversation, true); SendSwitch(AapPackets.PersonalizedVolume, true);
            SetListeningMode(4);
        }
        else
        {
            SendSwitch(AapPackets.Conversation, false);
            if (smartWasVolume != 1) SendSwitch(AapPackets.PersonalizedVolume, false);
            if (aap.ListeningMode == 4 && smartWasMode >= 1 && smartWasMode <= 3) SetListeningMode(smartWasMode);
        }
        Log("smart listening " + (on ? "on" : "off"));
    }

    void OnAapSetting()
    {
        if (smartPending != null && SmartReady) { ApplySmart(smartPending.Value); SaveSettings(); }
        int v = aap.Setting(AapPackets.Conversation);
        if (smartPending == null && v > 0 && (v == 1) != smartSaved) { smartSaved = v == 1; SaveSettings(); }
    }

    // ---- you're talking: everything playing here goes down, and comes back when you stop
    DateTime duckUntil = DateTime.MinValue;
    string DuckPath { get { return System.IO.Path.Combine(dir, "ducked.txt"); } }
    void OnTalking(DateTime now)
    {
        int lv = aap.Conversation;
        if (lv == 1 || lv == 2)
        {
            if (!wasConnected || !podsActive || micCallApp != null) return;   // not on this PC, or it's a call
            duckUntil = now.AddSeconds(30);
            if (!AudioActivity.IsDucked) Task.Run(() => { int n = AudioActivity.Duck(0.25f, DuckPath); if (n > 0) Log("you're talking: " + n + " turned down"); });
        }
        else if (lv == 3 || lv >= 8) StopDucking();
    }
    void StopDucking()
    {
        duckUntil = DateTime.MinValue;
        Task.Run(() => { if (AudioActivity.IsDucked) { AudioActivity.Unduck(DuckPath); Log("volume back up"); } });
    }

    // ---- keep a link awake with silence when it matters (runs on the sense thread)
    AudioRouting.Silence silence; DateTime silenceTriedAt = DateTime.MinValue; volatile string micAnyApp;
    void KeepAwake()
    {
        var now = DateTime.Now; string want = null, why = null; bool call = false;
        if (hfIsOn && linkedHere && (micCallApp != null || (hfMode == "on" && micAnyApp != null)))
        {
            // The AirPods end a call the PC sends no sound into after ~3 s.
            if (silence != null && silenceCall && !silence.Ended) return;
            if ((now - silenceTriedAt).TotalSeconds < 2) return;
            // Newer Windows 11 gives the AirPods one output that switches between music and calls by itself.
            string hc; AudioRouting.FindHandsFree(container, out want, out hc); if (hc != null && want == null) want = podsEp;
            call = true; why = "call link kept open";
        }
        else if (podsActive && wasConnected && (now - lastSound).TotalMinutes < 3 && Popup.FullScreenBusy()) { want = podsEp; why = "kept awake for the full-screen app"; }
        if (silence != null && (silence.Ended || silence.Id != want || silenceCall != call)) { silence.Stop(); silence = null; }
        if (want == null || silence != null || (now - silenceTriedAt).TotalSeconds < 2) return;
        silenceTriedAt = now; silenceCall = call;
        silence = new AudioRouting.Silence(want);
        Log(why);
    }
    bool silenceCall;

    // AAP battery (1%) when it's recent, else the BLE values
    PodState WithAapBattery(PodState s)
    {
        if (!AapFresh || (DateTime.Now - aap.BatteryAt).TotalMinutes > 10) return s;
        var m = s != null ? s.Clone() : new PodState { At = DateTime.Now };
        if (aap.L >= 0) { m.L = aap.L; m.LChg = aap.LChg; }
        if (aap.R >= 0) { m.R = aap.R; m.RChg = aap.RChg; }
        if (aap.Case >= 0) { m.Case = aap.Case; m.CaseChg = aap.CaseChg; }
        return m;
    }
}
