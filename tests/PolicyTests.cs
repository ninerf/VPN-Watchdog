using System;
using System.IO;
using WindscribeWatchdog;

class PolicyTests
{
    static int checks;
    static void Check(bool value, string name) { checks++; if (!value) throw new Exception(name); }
    static Snapshot State(Tunnel t) { return new Snapshot { AppRunning = true, ServiceRunning = true, Valid = true, LoggedIn = true, Internet = true, Tunnel = t }; }
    static string Text(string connection) { return "Internet connectivity: available\nLogin state: Logged in\n" + connection + "\nVPN IP: 198.51.100.99\nData usage: private\n"; }
    static int Main()
    {
        try
        {
            Check(Backend.Parse(Text("Connect state: Connected: City")).Tunnel == Tunnel.Connected, "connected parser");
            Check(Backend.Parse(Text("*Connect state: Connected: City")).Tunnel == Tunnel.TestPending, "pending marker before label");
            Check(Backend.Parse(Text("Connect state: Connected: City [Network interference]")).Tunnel == Tunnel.Interference, "interference parser");
            Check(Backend.Parse(Text("Connect state: Disconnected")).Valid, "disconnected parser");
            Check(!Backend.Parse(Text("Connect state: Unknown state")).Valid, "unknown state safe");
            Check(!Backend.Parse(Text("Connect state: Connected: City") + "Connect state: Disconnected\n").Valid, "duplicate field safe");
            Check(!Backend.Parse("translated or changed output").Valid, "unsupported localization safe");
            Check(Backend.Parse("Internet connectivity: available\nLogin state: Logged out\n").Valid, "logged out without connect field");
            Check(Backend.Parse(Text("Connect state: Error: Location does not exist or is disabled")).Tunnel == Tunnel.Disconnected, "unavailable location may use fallback");
            Check(Backend.Parse(Text("Connect state: Connected: Philadelphia - Sunny")).City == "Philadelphia", "safe city parser");
            RecoveryPlan plan = new RecoveryPlan { City = "Philadelphia", Country = "US" };
            Check(plan.Command(0, "Philadelphia") == "connect -n", "saved pinned connection first");
            Check(plan.Command(1, "Philadelphia") == "connect -n", "saved connection second attempt");
            Check(plan.Command(2, "Philadelphia") == "connect -n \"Philadelphia\"", "city fallback third");
            Check(plan.Command(4, "Philadelphia") == "connect -n \"US\"", "same configured country fifth");
            Check(plan.Command(4, "Toronto") == "connect -n", "no wrong-country fallback after manual location change");
            Check(plan.Command(4, "") == "connect -n", "no country inference on cold disconnected startup");
            Check(!RecoveryPlan.SafeCommand("connect -n \"best\""), "no global best fallback");
            Check(!RecoveryPlan.SafeCommand("connect -n \"Sunny\" firewall off"), "no arbitrary CLI arguments");
            Policy p = new Policy(); Snapshot down = State(Tunnel.Disconnected);
            Check(p.Evaluate(down, 0).Operation == Operation.Connect, "startup disconnected"); p.Issued(0, Operation.Connect);
            Check(p.Evaluate(down, 89).Operation == Operation.None, "90 second grace");
            Check(p.Evaluate(down, 90).Operation == Operation.Connect, "retry after grace");
            foreach (Tunnel t in new [] { Tunnel.Connecting, Tunnel.Disconnecting, Tunnel.TestPending, Tunnel.Interference })
                Check(p.Evaluate(State(t), 200).Operation == Operation.None, "no interruption " + t);
            Check(p.Evaluate(State(Tunnel.Connected), 201).Operation == Operation.None, "actual tunnel state");
            p.Evaluate(State(Tunnel.Connected), 232);
            Check(p.Evaluate(down, 233).Operation == Operation.Connect, "manual disconnect recovery");
            p.Pause(234, 15); Check(p.Evaluate(down, 1133).Operation == Operation.None, "15 min pause");
            Check(p.Evaluate(down, 1134).Operation == Operation.Connect, "pause expiry");
            p.Pause(1200, 60); Check(p.Evaluate(down, 4799).Operation == Operation.None, "1 hour pause");
            p.Resume(1201); Check(p.Evaluate(down, 1201).Operation == Operation.Connect, "resume");
            Snapshot absent = new Snapshot { ServiceRunning = true };
            Check(new Policy().Evaluate(absent, 0).Operation == Operation.StartApp, "app exit recovery");
            absent.ServiceRunning = false;
            Check(new Policy().Evaluate(absent, 0).Operation == Operation.None, "no privileged service restart");
            Snapshot offline = State(Tunnel.Disconnected); offline.Internet = false;
            p = new Policy(); Check(p.Evaluate(offline, 0).Operation == Operation.None, "network loss");
            Check(p.Evaluate(down, 1).Operation == Operation.Connect, "network restoration");
            p = new Policy();
            double[] at = { 0, 90, 180, 270, 360, 520 };
            foreach (double time in at) { Check(p.Evaluate(down, time).Operation == Operation.Connect, "budget action " + time); p.Issued(time, Operation.Connect); }
            Check(p.Evaluate(down, 899).Operation == Operation.None, "bounded six actions per 15 minutes");
            Check(p.Evaluate(down, 900).Operation == Operation.None, "full cooldown after last budgeted action");
            Check(p.Evaluate(down, 1420).Operation == Operation.Connect, "new bounded batch after 15 minute cooldown");
            Check(p.ConnectAttempts == 0, "new batch retries saved pins first");
            p = new Policy(); p.Issued(0, Operation.Connect);
            Check(p.Evaluate(State(Tunnel.Connecting), 3600).Operation == Operation.None, "stuck connection never restarted");
            Check(p.Evaluate(State(Tunnel.Connecting), 3601).Operation == Operation.None, "wake preserves active attempt");
            Snapshot invalid = State(Tunnel.Disconnected); invalid.Valid = false;
            Check(new Policy().Evaluate(invalid, 0).Operation == Operation.None, "status failure never guessed");
            Snapshot login = State(Tunnel.Disconnected); login.LoggedIn = false;
            Check(new Policy().Evaluate(login, 0).Operation == Operation.None, "no credential automation");
            Snapshot account = State(Tunnel.Disconnected); account.ActionRequired = true;
            Check(new Policy().Evaluate(account, 0).Operation == Operation.None, "account failure no loop");
            p = new Policy(); p.Request(0);
            Check(p.Evaluate(State(Tunnel.Connected), 0).Operation == Operation.Connect, "explicit reconnect from connected");
            p = new Policy(); p.Request(0);
            Check(p.Evaluate(State(Tunnel.Connecting), 0).Operation == Operation.None, "explicit reconnect does not interrupt active attempt");
            Check(p.Evaluate(State(Tunnel.Connected), 1).Operation == Operation.None, "discard deferred reconnect after active attempt");
            p = new Policy(); p.Unissued(0, false);
            Check(p.Evaluate(down, 9).Operation == Operation.None, "unissued busy CLI brief wait");
            Check(p.Evaluate(down, 10).Operation == Operation.Connect, "unissued CLI does not incur 90 second attempt grace");
            p = new Policy(); p.Evaluate(down, 0);
            Check(p.Evaluate(down, 300).Notify, "persistent failure notification");
            Check(!p.Evaluate(down, 310).Notify, "notification throttle");
            string dir = Path.Combine(Path.GetTempPath(), "WindscribeWatchdogTest-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(dir);
                DiagnosticLog log = new DiagnosticLog(dir);
                for (int i = 0; i < 6; i++) { File.WriteAllText(Path.Combine(dir, "watchdog.log"), new string('x', 131072)); log.Write("Rotation boundary test"); }
                Check(Directory.GetFiles(dir).Length <= 4, "rotation file count");
                foreach (string file in Directory.GetFiles(dir)) Check(new FileInfo(file).Length < 131300, "rotation file size");
            }
            finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
            Console.WriteLine("PASS: " + checks + " policy/parser/log checks. Simulations are not live network tests."); return 0;
        }
        catch (Exception ex) { Console.WriteLine("FAIL: " + ex.Message); return 1; }
    }
}
