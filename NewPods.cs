// NewPods.cs - AirPods next to this PC that it doesn't know yet: a card says so and offers to connect them.
//
//   Other people's AirPods are around all the time, so the card only comes up for
//     - AirPods whose light is flashing (they're asking to be paired), close by, or
//     - a case opened, or headphones switched on, right next to the PC: once a day per model, and never again for a
//       model whose card you closed with the x.
//   "Connect" pairs them through Windows, the same as Settings > Bluetooth does; nothing is paired without the click.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using WB = global::Windows.Devices.Bluetooth;
using WE = global::Windows.Devices.Enumeration;

partial class App
{
    readonly Dictionary<int, DateTime> newShown = new Dictionary<int, DateTime>();
    readonly HashSet<int> newSilenced = new HashSet<int>();        // models whose card was closed (kept in settings.txt)
    readonly Dictionary<ulong, DateTime> newHeard = new Dictionary<ulong, DateTime>();
    DateTime newQuietUntil = DateTime.MinValue;                    // "not now", while the light goes on flashing
    string newColour = ""; int newColourOf;
    int newModel; bool newFlashing, settingUp; string justPaired; DateTime justPairedAt = DateTime.MinValue;

    // The third byte of the advert: 01 in everyday use, something else while the light flashes.
    static bool Flashing(byte[] d) { return d[2] != 0x01; }

    // Off the UI thread: could this be a pair we don't know, close enough to matter?
    bool MaybeNew(byte[] d, int rssi) { return d.Length >= 11 && d[0] == 0x07 && rssi >= (Flashing(d) ? -60 : -50) && !settingUp; }

    // Worth a card? ours: recognised by its key; couldBeOurs: same model as a paired pair whose key we don't have yet.
    internal static bool WorthACard(bool flashing, bool ours, bool couldBeOurs, bool open, int rssi, double hoursSinceShown, bool silenced)
    {
        if (ours) return false;
        if (flashing) return rssi >= -60;                    // for as long as it flashes: the card stays, or comes back
        return !couldBeOurs && open && rssi >= -50 && hoursSinceShown > 20 && !silenced;
    }

    void NoteNewcomer(byte[] d, int rssi, ulong addr, bool ours)
    {
        var now = DateTime.Now; int m = d[3] | d[4] << 8;
        if (settingUp || now < newQuietUntil || bt != Bt.Ok || mac == "" && pairs.Any(p => p.Paired)) return;
        // Somebody walking past is heard once; a pair lying here again and again.
        DateTime first; if (newHeard.Count > 500) newHeard.Clear();
        if (!newHeard.TryGetValue(addr, out first) || (now - first).TotalSeconds > 30) { newHeard[addr] = now; return; }
        bool over = OverEarModels.Contains(m);
        var s = PodState.Parse(d, m, rssi, addr);
        DateTime shown; double hours = newShown.TryGetValue(m, out shown) ? (now - shown).TotalHours : 9999;
        bool keyless = pairs.Any(p => p.Paired && (p.Model == m || p.Model == 0) && (p.Mac == mac ? fpIrk : p.Irk) == null);
        if (!WorthACard(Flashing(d), ours, keyless, over || (s != null && s.BothInCase && s.LidOpen), rssi, hours, newSilenced.Contains(m))) return;
        if (popup.IsVisible && popup.Busy) return;
        if (Flashing(d) && !newFlashing) Log("light flashing: advert starts " + BitConverter.ToString(d, 0, Math.Min(12, d.Length)));
        bool again = newFlashing && newModel == m && popup.OfferingNew;
        newShown[m] = now; newModel = m; newFlashing = Flashing(d);
        if (again) { popup.ShowNear(false, 45); return; }          // it's up already: keep it there
        Log("AirPods this PC doesn't know are next to it: model " + m.ToString("X4") + ", rssi " + rssi + (newFlashing ? ", ready to pair" : ""));
        string name; if (!Models.TryGetValue(m, out name)) name = "AirPods";
        if (!newFlashing) newColour = ColourOf(m, d[9]); else if (!again && newColourOf != m) newColour = "";      // while it flashes that byte is part of their address
        newColourOf = m;
        popup.ShowNew(name, over, newFlashing, newColour, m); popup.ShowNear(false, newFlashing ? 45 : 20);
    }

    void DismissNew()
    {
        if (newModel == 0 || newFlashing || !newSilenced.Add(newModel)) return;
        Log("no more cards for new AirPods of model " + newModel.ToString("X4")); SaveSettings();
    }

    // How to make the light flash. Newer cases have no button: a double tap on the front does it.
    static readonly HashSet<int> NoButton = new HashSet<int> { 0x2027, 0x2019, 0x201B };
    internal static string HowToFlash(int m)
    {
        if (m == 0 || m == 0x2030 || m == 0x2036) return "Open the case next to this PC and make the light flash white.";
        if (OverEarModels.Contains(m)) return "Hold the noise control button until the light flashes white.";
        return NoButton.Contains(m) ? "Leave the lid open and double-tap the front of the case until the light flashes white."
            : "Leave the lid open and hold the button on the case until the light flashes white.";
    }

    // "Set up new AirPods" under Known devices: the same, without waiting to be asked.
    void SetUpByHand()
    {
        if (settingUp) return;
        if (newModel == 0 || !newShown.ContainsKey(newModel) || (DateTime.Now - newShown[newModel]).TotalMinutes > 15) { newModel = 0; newFlashing = false; }
        string name; if (!Models.TryGetValue(newModel, out name)) name = "AirPods";
        popup.ShowNew(name, OverEarModels.Contains(newModel), newFlashing, newColourOf == newModel ? newColour : "", newModel); popup.ShowNear(true, 60);
        SetUpNew();
    }

    void SetUpNew()
    {
        if (settingUp) return;
        settingUp = true; int m = newModel; Log("setting up new AirPods (you asked), model " + m.ToString("X4"));
        popup.NewState(1, newFlashing ? "Connecting\u2026" : HowToFlash(m));
        if (link != null) link.SendLine("pairing 90");
        Task.Run(() =>
        {
            string mac2 = null, problem = null;
            try { mac2 = PairNearby(75, name => ui.BeginInvoke(new Action(() => popup.NewState(1, "Found " + name + ". Connecting\u2026"))), out problem); }
            catch (Exception ex) { problem = "Windows couldn't connect them."; Log("setting up new AirPods: " + ex.Message); }
            if (link != null) link.SendLine("pairing 0");
            ui.BeginInvoke(new Action(() =>
            {
                settingUp = false;
                Log("new AirPods: " + (mac2 != null ? "paired" : problem));
                if (mac2 != null)
                {
                    justPaired = mac2; justPairedAt = DateTime.Now; rebindChecked = DateTime.MinValue; newSilenced.Remove(m);
                    popup.NewState(2, "They're set up on this PC. You can name them under Settings \u203A Known devices.");
                }
                else popup.NewState(3, problem);
                popup.ShowNear(false, 12);
            }));
        });
    }

    static T Finish<T>(global::Windows.Foundation.IAsyncOperation<T> op, int seconds)
    {
        for (int i = 0; i < seconds * 10 && op.Status == global::Windows.Foundation.AsyncStatus.Started; i++) Thread.Sleep(100);
        if (op.Status == global::Windows.Foundation.AsyncStatus.Completed) return op.GetResults();
        if (op.Status == global::Windows.Foundation.AsyncStatus.Started) { op.Cancel(); throw new TimeoutException("Windows didn't answer in time"); }
        throw op.ErrorCode ?? new Exception("cancelled");
    }

    internal sealed class Unpaired { public string Id, Name = "", Mac = ""; public int Major = -1; }

    // Unpaired Bluetooth devices around that let themselves be found. "enough" ends the search early.
    static List<Unpaired> FindUnpaired(int seconds, Func<List<Unpaired>, bool> enough, bool paired = false)
    {
        var seen = new Dictionary<string, Unpaired>();
        const string AddrKey = "System.Devices.Aep.DeviceAddress", CodKey = "System.Devices.Aep.Bluetooth.Cod.Major";
        var w = WE.DeviceInformation.CreateWatcher(WB.BluetoothDevice.GetDeviceSelectorFromPairingState(paired), new[] { AddrKey, CodKey }, WE.DeviceInformationKind.AssociationEndpoint);
        Action<string, string, IReadOnlyDictionary<string, object>> note = (id, name, props) =>
        {
            lock (seen)
            {
                Unpaired u; if (!seen.TryGetValue(id, out u)) seen[id] = u = new Unpaired { Id = id };
                if (!string.IsNullOrEmpty(name)) u.Name = name;
                object v;
                if (props.TryGetValue(AddrKey, out v) && v is string) u.Mac = ((string)v).Replace(":", "").ToUpperInvariant();
                if (props.TryGetValue(CodKey, out v) && v != null) try { u.Major = Convert.ToInt32(v); } catch { }
                if (props.TryGetValue("System.ItemNameDisplay", out v) && v is string && (string)v != "") u.Name = (string)v;
            }
        };
        w.Added += (s, e) => note(e.Id, e.Name, e.Properties);
        w.Updated += (s, e) => note(e.Id, null, e.Properties);
        w.Removed += (s, e) => { lock (seen) seen.Remove(e.Id); };
        w.Start();
        try
        {
            for (int i = 0; i < seconds * 4; i++)
            {
                Thread.Sleep(250);
                lock (seen) if (enough != null && enough(seen.Values.ToList())) break;
            }
            lock (seen) return seen.Values.ToList();
        }
        finally { try { w.Stop(); } catch { } }
    }

    // AirPods by name; failing that, the only pair of headphones around (they may have been given any name on the iPhone).
    internal static Unpaired PickPods(List<Unpaired> all, bool settle)
    {
        var named = all.Where(u => u.Name.IndexOf("AirPods", StringComparison.OrdinalIgnoreCase) >= 0).ToList();
        if (named.Count > 0) return named[0];
        var phones = all.Where(u => u.Major == 4 && u.Name != "").ToList();
        return settle && phones.Count == 1 ? phones[0] : null;
    }

    string PairNearby(int seconds, Action<string> found, out string problem)
    {
        problem = null; Unpaired pick = null; var t = System.Diagnostics.Stopwatch.StartNew(); double soleSince = -1;
        FindUnpaired(seconds, all =>
        {
            pick = PickPods(all, false); if (pick != null) return true;
            // headphones with another name: give their AirPods-named rivals 8 s to turn up first
            var one = PickPods(all, true); if (one == null) { soleSince = -1; return false; }
            if (soleSince < 0) soleSince = t.Elapsed.TotalSeconds;
            if (t.Elapsed.TotalSeconds - soleSince < 8) return false;
            pick = one; return true;
        });
        if (pick == null) { problem = "Didn't find them. Is the light flashing white?"; return null; }
        found(pick.Name);
        var info = Finish(WE.DeviceInformation.CreateFromIdAsync(pick.Id), 10);
        var custom = info.Pairing.Custom;
        custom.PairingRequested += (s, e) => e.Accept();
        var r = Finish(custom.PairAsync(WE.DevicePairingKinds.ConfirmOnly), 40);
        Log("pairing new AirPods: " + r.Status);
        if (r.Status == WE.DevicePairingResultStatus.Paired || r.Status == WE.DevicePairingResultStatus.AlreadyPaired) return pick.Mac != "" ? pick.Mac : "?";
        problem = "Windows couldn't connect them. Make the light flash again, then try once more.";
        return null;
    }
}
