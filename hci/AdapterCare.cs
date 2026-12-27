// Makes sure the PC's own Bluetooth adapter really works after it has been handed back, and gets it going
// again if it doesn't. A USB adapter can come back on its own driver and still fail a second later (Windows
// shows error 43 or 10): seen on an Intel AX210 after the battery ran out while the service had the adapter.
// A software re-plug of its USB port, sometimes two, brings it back.
//
// C# 5 only (csc from .NET Framework 4).
using System;
using System.Collections.Generic;

sealed class AdapterCare
{
    // Everything it touches is passed in, so the rules can be tested without an adapter.
    public Func<BtAdapter> Read;          // the adapter now, or null if it isn't there
    public Func<string> Replug;           // null = done, else why not
    public Func<string> Restart;
    public Func<bool> KeepGoing = delegate { return true; };
    public Action<int> Sleep = delegate(int ms) { System.Threading.Thread.Sleep(ms); };
    public Action<string> Log = delegate { };

    public const int StepMs = 500;
    public const int SteadyMs = 4000;     // it has to stay up this long: the failure comes about a second after the start
    public const int FailedMs = 6000;     // failed for this long: waiting longer won't help
    public const int WaitMs = 20000;

    // On its own driver, but the driver couldn't start it (10) or gave up on it (43). Anything else is left alone,
    // above all an adapter you switched off yourself in Device Manager (22).
    public static bool Broken(BtAdapter a)
    {
        return a != null && !a.IsWinUsb && !a.HasNoDriver && !a.Virtual && !a.IsInterface
            && a.HasProblem && (a.Problem == 10 || a.Problem == 43);
    }

    public static bool SwitchedOff(BtAdapter a) { return a != null && a.HasProblem && a.Problem == 22 && !a.IsWinUsb && !a.HasNoDriver; }

    // True once the adapter has worked without a break for SteadyMs.
    public bool Steady(string want)
    {
        int good = 0, bad = 0;
        for (int t = 0; t <= WaitMs; t += StepMs)
        {
            if (!KeepGoing()) return false;
            BtAdapter a = Read();
            good = DriverSwap.IsNative(a, want) ? good + StepMs : 0;
            bad = Broken(a) ? bad + StepMs : 0;
            if (good > SteadyMs) return true;
            if (bad > FailedMs) return false;
            Sleep(StepMs);
        }
        return false;
    }

    public bool Run(string want)
    {
        if (Steady(want)) return true;
        for (int n = 1; n <= 4; n++)
        {
            if (!KeepGoing()) return false;
            BtAdapter a = Read();
            if (a != null && !Broken(a))
            {
                Log("the adapter isn't working, but not in a way a reset fixes: " + a);
                return false;
            }
            bool restart = n == 3 && a != null;
            string err = a == null ? "not there right now" : restart ? Restart() : Replug();
            Log("Bluetooth adapter " + (a == null ? "missing" : "failed (error " + a.Problem + ")") + "; "
                + (restart ? "restart" : "re-plug") + " " + n + " of 4: " + (err ?? "done"));
            if (Steady(want)) { Log("Bluetooth adapter is working again"); return true; }
        }
        Log("Bluetooth adapter still isn't working after 4 tries");
        return false;
    }

    // How long to leave it before the next round.
    public static TimeSpan Pause(int roundsFailed)
    {
        return TimeSpan.FromMinutes(roundsFailed <= 1 ? 1 : roundsFailed == 2 ? 5 : 15);
    }

    // ---------------------------------------------------------------- self-test
    static BtAdapter Fake(string service, uint problem)
    {
        var a = new BtAdapter();
        a.InstanceId = "test"; a.Service = service; a.Problem = problem; a.HasProblem = problem != 0; a.Started = problem == 0;
        return a;
    }

    // plays(t since the last reset in ms, resets so far) -> the adapter
    static string Play(Func<int, int, BtAdapter> plays, out bool ok, out int ms)
    {
        int now = 0, since = 0, resets = 0;
        var did = new List<string>();
        var c = new AdapterCare();
        c.Sleep = delegate(int d) { now += d; since += d; };
        c.Read = delegate { return plays(since, resets); };
        c.Replug = delegate { resets++; since = 0; did.Add("replug"); return null; };
        c.Restart = delegate { resets++; since = 0; did.Add("restart"); return null; };
        ok = c.Run("BTHUSB");
        ms = now;
        return string.Join(",", did);
    }

    public static string SelfTest()
    {
        bool ok; int ms;
        BtAdapter good = Fake("BTHUSB", 0), e43 = Fake("BTHUSB", 43), e10 = Fake("BTHUSB", 10);
        string d = Play(delegate { return good; }, out ok, out ms);
        if (!ok || d != "" || ms > 5000) return "FAIL: working adapter was touched (" + d + ", " + ms + " ms)";
        // The service name can change before Windows has finished switching drivers.
        BtAdapter pending = Fake("BTHUSB", 0); pending.NeedRestart = true;
        d = Play(delegate { return pending; }, out ok, out ms);
        if (ok || d != "") return "FAIL: accepted or reset an adapter awaiting restart";
        if (DriverSwap.IsNative(pending, null)) return "FAIL: accepted a pending restart without a saved service";
        d = Play(delegate(int t, int n) { return t < 2000 ? pending : good; }, out ok, out ms);
        if (!ok || d != "" || ms < 2000 + SteadyMs) return "FAIL: counted restart time as steady";
        // what happened on 24 December: starts, fails after a second; error 10 after the first re-plug; fine after the second
        d = Play(delegate(int t, int n) { return n == 0 ? (t < 1000 ? good : e43) : n == 1 ? (t < 1000 ? good : e10) : good; }, out ok, out ms);
        if (!ok || d != "replug,replug") return "FAIL: flat battery case (" + ok + ", " + d + ")";
        d = Play(delegate(int t, int n) { return t < 2000 ? null : good; }, out ok, out ms);
        if (!ok || d != "") return "FAIL: slow adapter was reset (" + d + ")";
        d = Play(delegate { return e43; }, out ok, out ms);
        if (ok || d != "replug,replug,restart,replug" || ms > 60000) return "FAIL: dead adapter (" + d + ", " + ms + " ms)";
        d = Play(delegate { return Fake("BTHUSB", 22); }, out ok, out ms);
        if (ok || d != "") return "FAIL: touched an adapter that was switched off (" + d + ")";
        if (Broken(Fake("WINUSB", 43)) || Broken(Fake("", 10)) || Broken(null) || Broken(good) || !Broken(e10) || !Broken(e43)) return "FAIL: broken";
        d = Play(delegate { return null; }, out ok, out ms);
        if (ok || d != "") return "FAIL: missing adapter (" + d + ")";
        var stop = new AdapterCare(); int calls = 0;
        stop.Read = delegate { return e43; }; stop.Sleep = delegate { }; stop.Replug = delegate { calls++; return null; }; stop.Restart = stop.Replug;
        stop.KeepGoing = delegate { return false; };
        if (stop.Run("BTHUSB") || calls != 0) return "FAIL: carried on while stopping";
        if (Pause(1).TotalMinutes != 1 || Pause(9).TotalMinutes != 15) return "FAIL: pauses";
        return "ok";
    }
}
