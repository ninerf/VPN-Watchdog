using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using VpnWatchdog;

class PolicyTests
{
    static int checks;
    static void Check(bool value, string name) { checks++; if (!value) throw new Exception(name); }

    static Snapshot WsState(Tunnel t)
    {
        return new Snapshot
        {
            Backend = VpnBackendKind.Windscribe,
            Installed = true,
            AppRunning = true,
            ServiceRunning = true,
            Valid = true,
            LoggedIn = true,
            Login = LoginState.LoggedIn,
            Internet = true,
            Tunnel = t
        };
    }

    static Snapshot HidState(Tunnel t, bool wired = true, int delay = 180, bool rotating = false, string pinned = "pan3")
    {
        return new Snapshot
        {
            Backend = VpnBackendKind.Hiddify,
            Installed = true,
            AppRunning = true,
            ServiceRunning = true,
            Valid = true,
            LoggedIn = true,
            Internet = true,
            ProxyWired = wired,
            RotatingGroupActive = rotating,
            PinnedNode = pinned,
            ActiveDelayMs = delay,
            Tunnel = t
        };
    }

    static string WsText(string connection, string login = "Login state: Logged in")
    {
        return "Internet connectivity: available\n" + login + "\n" + connection + "\nVPN IP: 198.51.100.99\nData usage: private\n";
    }

    static int Main()
    {
        try
        {
            // 1. Windscribe parser + Bug 1 (LoggingIn) + Bug 4 (CliBusy/TransientError)
            Check(Backend.Parse(WsText("Connect state: Connected: City")).Tunnel == Tunnel.Connected, "connected parser");
            Check(Backend.Parse(WsText("*Connect state: Connected: City")).Tunnel == Tunnel.TestPending, "pending marker before label");
            Check(Backend.Parse(WsText("Connect state: Connected: City [Network interference]")).Tunnel == Tunnel.Interference, "interference parser");
            Check(Backend.Parse(WsText("Connect state: Disconnected")).Valid, "disconnected parser");
            Check(!Backend.Parse(WsText("Connect state: Unknown state")).Valid, "unknown state safe");
            Check(!Backend.Parse(WsText("Connect state: Connected: City") + "Connect state: Disconnected\n").Valid, "duplicate field safe");
            Check(!Backend.Parse("translated or changed output").Valid, "unsupported localization safe");
            Check(Backend.Parse("Internet connectivity: available\nLogin state: Logged out\n").Valid, "logged out without connect field");
            Check(Backend.Parse("Internet connectivity: available\nLogin state: Logging in\n").Login == LoginState.LoggingIn, "logging in parsed");
            Check(Backend.Parse("Internet connectivity: available\nLogin state: Logging in\n").Valid, "logging in without connect field valid");
            Check(Backend.Parse(WsText("Connect state: Error: Location does not exist or is disabled")).Tunnel == Tunnel.Disconnected, "unavailable location may use fallback");
            Check(Backend.Parse(WsText("Connect state: Connected: Philadelphia - Sunny")).City == "Philadelphia", "safe city parser");

            // Bug 1 policy verification: LoggingIn must NOT trigger immediate "Login required" alarm
            Policy p = new Policy();
            Snapshot loggingIn = new Snapshot
            {
                Backend = VpnBackendKind.Windscribe,
                Installed = true,
                AppRunning = true,
                ServiceRunning = true,
                Valid = true,
                LoggedIn = false,
                Login = LoginState.LoggingIn,
                Internet = true
            };
            Decision dLogIn = p.Evaluate(loggingIn, 0);
            Check(dLogIn.Status == "Windscribe signing in" && !dLogIn.Notify && dLogIn.Operation == Operation.None, "bug1: logging in no false alarm");
            Check(p.Evaluate(loggingIn, 300).Notify, "bug1: logging in notifies only if stuck 5m");

            // Bug 4 policy verification: CliBusy does NOT trigger Status unavailable or consume retry budget
            p = new Policy();
            Snapshot cliBusy = new Snapshot
            {
                Backend = VpnBackendKind.Windscribe,
                Installed = true,
                AppRunning = true,
                ServiceRunning = true,
                Valid = false,
                Probe = ProbeOutcome.CliBusy
            };
            Decision dBusy = p.Evaluate(cliBusy, 0);
            Check(dBusy.Status == "Windscribe CLI busy; deferring" && !dBusy.Notify && dBusy.Operation == Operation.None, "bug4: cli busy handled cleanly");
            Check(p.Evaluate(WsState(Tunnel.Disconnected), 4).Operation == Operation.None, "bug4: cli busy brief 5s defer");
            Check(p.Evaluate(WsState(Tunnel.Disconnected), 5).Operation == Operation.WindscribeConnect, "bug4: resumes after cli busy defer");

            // 2. Windscribe recovery plan + Bug 2 (configured fallback works on cold startup unless different city manually selected)
            RecoveryPlan plan = new RecoveryPlan { City = "Philadelphia", Country = "US" };
            Check(plan.Command(0, "Philadelphia") == "connect -n", "saved pinned connection first");
            Check(plan.Command(1, "Philadelphia") == "connect -n", "saved connection second attempt");
            Check(plan.Command(2, "Philadelphia") == "connect -n \"Philadelphia\"", "city fallback third");
            Check(plan.Command(4, "Philadelphia") == "connect -n \"US\"", "same configured country fifth");
            Check(plan.Command(2, "", "") == "connect -n \"Philadelphia\"", "bug2: configured city fallback works on cold startup");
            Check(plan.Command(4, "", "") == "connect -n \"US\"", "bug2: configured country fallback works on cold startup");
            Check(plan.Command(4, "", "Philadelphia") == "connect -n \"US\"", "bug2: persisted matching city allows fallback");
            Check(plan.Command(4, "Toronto") == "connect -n", "no wrong-country fallback after manual location change");
            Check(plan.Command(4, "", "Toronto") == "connect -n", "no wrong-country fallback from persisted different city");
            Check(!RecoveryPlan.SafeCommand("connect -n \"best\""), "no global best fallback");
            Check(!RecoveryPlan.SafeCommand("connect -n \"Sunny\" firewall off"), "no arbitrary CLI arguments");

            // 3. Core Windscribe Policy + Bug 5 (actions queue cleared on 30s stable connection)
            p = new Policy();
            Snapshot down = WsState(Tunnel.Disconnected);
            Check(p.Evaluate(down, 0).Operation == Operation.WindscribeConnect, "startup disconnected");
            p.Issued(0, Operation.WindscribeConnect);
            Check(p.Evaluate(down, 89).Operation == Operation.None, "90 second grace");
            Check(p.Evaluate(down, 90).Operation == Operation.WindscribeConnect, "retry after grace");
            foreach (Tunnel t in new[] { Tunnel.Connecting, Tunnel.Disconnecting, Tunnel.TestPending, Tunnel.Interference })
                Check(p.Evaluate(WsState(t), 200).Operation == Operation.None, "no interruption " + t);
            Check(p.Evaluate(WsState(Tunnel.Connected), 201).Operation == Operation.None, "actual tunnel state");
            p.Evaluate(WsState(Tunnel.Connected), 232);
            Check(p.Evaluate(down, 233).Operation == Operation.WindscribeConnect, "manual disconnect recovery");
            p.Pause(234, 15);
            Check(p.Evaluate(down, 1133).Operation == Operation.None, "15 min pause");
            Check(p.Evaluate(down, 1134).Operation == Operation.WindscribeConnect, "pause expiry");
            p.Pause(1200, 60);
            Check(p.Evaluate(down, 4799).Operation == Operation.None, "1 hour pause");
            p.Resume(1201);
            Check(p.Evaluate(down, 1201).Operation == Operation.WindscribeConnect, "resume");

            Snapshot absent = new Snapshot { Backend = VpnBackendKind.Windscribe, Installed = true, ServiceRunning = true };
            Check(new Policy().Evaluate(absent, 0).Operation == Operation.WindscribeStartApp, "app exit recovery");
            absent.ServiceRunning = false;
            Check(new Policy().Evaluate(absent, 0).Operation == Operation.None, "no privileged service restart");

            Snapshot offline = WsState(Tunnel.Disconnected); offline.Internet = false;
            p = new Policy();
            Check(p.Evaluate(offline, 0).Operation == Operation.None, "network loss");
            Check(p.Evaluate(down, 1).Operation == Operation.WindscribeConnect, "network restoration");

            p = new Policy();
            double[] at = { 0, 90, 180, 270, 360, 520 };
            foreach (double time in at)
            {
                Check(p.Evaluate(down, time).Operation == Operation.WindscribeConnect, "budget action " + time);
                p.Issued(time, Operation.WindscribeConnect);
            }
            Check(p.Evaluate(down, 899).Operation == Operation.None, "bounded six actions per 15 minutes");
            Check(p.Evaluate(down, 900).Operation == Operation.None, "full cooldown after last budgeted action");
            Check(p.Evaluate(down, 1420).Operation == Operation.WindscribeConnect, "new bounded batch after 15 minute cooldown");
            Check(p.ConnectAttempts == 0, "new batch retries saved pins first");

            // Bug 5 regression: 30s stable clears rolling actions queue & cooldown
            p = new Policy();
            for (int i = 0; i < 4; i++) p.Issued(i * 10, Operation.WindscribeConnect);
            p.Evaluate(WsState(Tunnel.Connected), 100);
            p.Evaluate(WsState(Tunnel.Connected), 131); // 31s stable -> clears actions
            double[] bug5At = { 140, 230, 320, 410, 500, 660 };
            for (int i = 0; i < bug5At.Length; i++)
            {
                double t = bug5At[i];
                Check(p.Evaluate(down, t).Operation == Operation.WindscribeConnect, "bug5: full 6 action budget after stable reset step " + i);
                p.Issued(t, Operation.WindscribeConnect);
            }

            p = new Policy(); p.Issued(0, Operation.WindscribeConnect);
            Check(p.Evaluate(WsState(Tunnel.Connecting), 3600).Operation == Operation.None, "stuck connection never restarted");
            Check(p.Evaluate(WsState(Tunnel.Connecting), 3601).Operation == Operation.None, "wake preserves active attempt");
            Snapshot invalid = WsState(Tunnel.Disconnected); invalid.Valid = false; invalid.Probe = ProbeOutcome.UnsupportedFormat;
            Check(new Policy().Evaluate(invalid, 0).Operation == Operation.None, "status failure never guessed");
            Snapshot login = WsState(Tunnel.Disconnected); login.LoggedIn = false; login.Login = LoginState.LoggedOut;
            Check(new Policy().Evaluate(login, 0).Operation == Operation.None, "no credential automation");
            Snapshot account = WsState(Tunnel.Disconnected); account.ActionRequired = true;
            Check(new Policy().Evaluate(account, 0).Operation == Operation.None, "account failure no loop");

            p = new Policy(); p.Request(0);
            Check(p.Evaluate(WsState(Tunnel.Connected), 0).Operation == Operation.WindscribeConnect, "explicit reconnect from connected");
            p = new Policy(); p.Request(0);
            Check(p.Evaluate(WsState(Tunnel.Connecting), 0).Operation == Operation.None, "explicit reconnect does not interrupt active attempt");
            Check(p.Evaluate(WsState(Tunnel.Connected), 1).Operation == Operation.None, "discard deferred reconnect after active attempt");
            p = new Policy(); p.Unissued(0, false);
            Check(p.Evaluate(down, 9).Operation == Operation.None, "unissued busy CLI brief wait");
            Check(p.Evaluate(down, 10).Operation == Operation.WindscribeConnect, "unissued CLI does not incur 90 second attempt grace");
            p = new Policy(); p.Evaluate(down, 0);
            Check(p.Evaluate(down, 300).Notify, "persistent failure notification");
            Check(!p.Evaluate(down, 310).Notify, "notification throttle");

            // 4. Hiddify JSON parsers
            string cfgJson = "{\"experimental\":{\"clash_api\":{\"external_controller\":\"127.0.0.1:16756\",\"secret\":\"abc123\"}},\"inbounds\":[{\"type\":\"mixed\",\"listen_port\":12334}]}";
            HiddifyConfigInfo hc = HiddifyClient.ParseCurrentConfigJson(cfgJson);
            Check(hc.Ok && hc.ClashHost == "127.0.0.1" && hc.ClashPort == 16756 && hc.ClashSecret == "abc123" && hc.MixedPort == 12334 && !hc.HasTun, "hiddify current-config mixed");
            HiddifyConfigInfo hcTun = HiddifyClient.ParseCurrentConfigJson("{\"experimental\":{\"clash_api\":{\"external_controller\":\"127.0.0.1:16756\",\"secret\":\"s\"}},\"inbounds\":[{\"type\":\"tun\"}]}");
            Check(hcTun.Ok && hcTun.HasTun, "hiddify current-config tun");

            string proxiesJson = "{\"proxies\":{" +
                "\"select\":{\"type\":\"Selector\",\"now\":\"balance\",\"all\":[\"lowest\",\"balance\",\"Finland - Helsinki000\",\"pan2\",\"pan3\",\"🇩🇪 Germany\"]}," +
                "\"balance\":{\"type\":\"Balancer\",\"now\":\"pan3\",\"history\":[{\"delay\":100}]}," +
                "\"lowest\":{\"type\":\"Balancer\",\"now\":\"pan2\",\"history\":[{\"delay\":106}]}," +
                "\"Finland - Helsinki000\":{\"type\":\"SSH\",\"history\":[{\"delay\":65535}]}," +
                "\"pan2\":{\"type\":\"VLESS\",\"history\":[{\"delay\":106}]}," +
                "\"pan3\":{\"type\":\"VLESS\",\"history\":[{\"delay\":100}]}," +
                "\"🇩🇪 Germany\":{\"type\":\"VLESS\",\"history\":[{\"delay\":210}]}," +
                "\"direct §hide§\":{\"type\":\"Direct\",\"history\":[{\"delay\":99}]}}}";
            ClashProxiesState cp = HiddifyClient.ParseClashProxiesJson(proxiesJson);
            Check(cp.Ok && cp.SelectNow == "balance" && cp.RotatingGroupActive, "clash rotating balance detected");
            Check(cp.Nodes.Count == 4, "clash filters meta/balancer/hidden tags");
            Check(cp.Nodes[0].Name == "Finland - Helsinki000" && cp.Nodes[0].LastDelayMs == -1, "clash 65535 timeout treated as -1");
            Check(cp.Nodes[2].Name == "pan3" && cp.Nodes[2].LastDelayMs == 100 && cp.Nodes[3].Name == "🇩🇪 Germany", "clash unicode node name preserved");
            Check(HiddifyClient.ParseClashDelayJson("{\"delay\":202}") == 202, "clash delay valid");
            Check(HiddifyClient.ParseClashDelayJson("{\"message\":\"timeout\"}") == -1, "clash delay error");

            // 5. Hiddify anti-flap & sticky pinning policy
            WatchdogConfig hcfg = new WatchdogConfig();
            p = new Policy();
            Check(p.Evaluate(HidState(Tunnel.Connected, true, 120, true, "balance"), 0, hcfg).Operation == Operation.HiddifyPinNode, "pin single node when rotating group active");
            Check(p.Evaluate(HidState(Tunnel.Connected, true, 120, false, "pan3"), 10, hcfg).Operation == Operation.None, "steady when single node pinned");

            Check(!Policy.ShouldSwitchHealthyNode(2200, 300, 0, 1799, hcfg), "anti-flap: respects MinNodeDwellSec");
            Check(!Policy.ShouldSwitchHealthyNode(1100, 200, 0, 2000, hcfg), "anti-flap: healthy <= 1500ms never switched");
            Check(!Policy.ShouldSwitchHealthyNode(2200, 2000, 0, 2000, hcfg), "anti-flap: ignores marginal improvement");
            Check(Policy.ShouldSwitchHealthyNode(2200, 400, 0, 2000, hcfg), "anti-flap: switches degraded after dwell when significantly faster");

            p = new Policy();
            Snapshot hFail = HidState(Tunnel.Interference, true, -1, false, "pan3");
            Check(p.Evaluate(hFail, 0, hcfg).Operation == Operation.None && p.ConsecutiveNodeFails == 1, "hiddify confirm fail 1");
            Check(p.Evaluate(hFail, 2, hcfg).Operation == Operation.None && p.ConsecutiveNodeFails == 2, "hiddify confirm fail 2");
            Check(p.Evaluate(hFail, 4, hcfg).Operation == Operation.HiddifySwitchNode, "hiddify switches node at threshold 3");
            p.Issued(4, Operation.HiddifySwitchNode);
            p.Evaluate(hFail, 14, hcfg); p.Evaluate(hFail, 16, hcfg);
            Check(p.Evaluate(hFail, 18, hcfg).Operation == Operation.HiddifySwitchNode, "hiddify second node attempt");
            p.Issued(18, Operation.HiddifySwitchNode);
            p.Evaluate(hFail, 28, hcfg); p.Evaluate(hFail, 30, hcfg);
            Check(p.Evaluate(hFail, 32, hcfg).Operation == Operation.HiddifySwitchSub, "hiddify escalates to sub/settings after SubFailThreshold=2");

            // 6. HiddifyOptimizer scoring & cache round-trip
            Check(HiddifyOptimizer.ScoreCandidate(0, 100, 0, false, 4500) == int.MaxValue, "0 working nodes unhealthy");
            Check(HiddifyOptimizer.ScoreCandidate(3, 5000, 0, false, 4500) == int.MaxValue, "excessive delay unhealthy");
            int sDirect = HiddifyOptimizer.ScoreCandidate(5, 200, 0, false, 4500);
            int sFrag = HiddifyOptimizer.ScoreCandidate(5, 200, 30, false, 4500);
            int sQuota = HiddifyOptimizer.ScoreCandidate(5, 200, 0, true, 4500);
            Check(sDirect < sFrag && sFrag < sQuota, "optimizer prefers lower penalty and non-over-quota");

            string cacheDir = Path.Combine(Path.GetTempPath(), "VpnWatchdogCacheTest-" + Guid.NewGuid().ToString("N"));
            try
            {
                string cacheFile = Path.Combine(cacheDir, "optimizer_cache.ini");
                List<HiddifyCandidateResult> cands = new List<HiddifyCandidateResult>
                {
                    new HiddifyCandidateResult { ProfileId = "p2", ConfigPath = "b.json", PresetName = "fragment-fast", BestNode = "n2", DelayMs = 300, WorkingNodes = 2, Score = 285 },
                    new HiddifyCandidateResult { ProfileId = "p1", ConfigPath = "a.json", PresetName = "direct", BestNode = "n1", DelayMs = 150, WorkingNodes = 4, Score = 90 }
                };
                HiddifyOptimizer.SaveCache(cacheFile, cands);
                List<HiddifyCandidateResult> loaded = HiddifyOptimizer.LoadCache(cacheFile);
                Check(loaded.Count == 2 && loaded[0].ProfileId == "p1" && loaded[0].Score == 90, "optimizer cache sorted round-trip");
            }
            finally { if (Directory.Exists(cacheDir)) Directory.Delete(cacheDir, true); }

            // 7. Active VPN selection & Auto failover
            WatchdogConfig fixedHid = new WatchdogConfig { ActiveVpn = VpnSelection.Hiddify, FailoverEnabled = true };
            Snapshot missingHid = new Snapshot { Backend = VpnBackendKind.Hiddify, Installed = false };
            Check(new Policy().Evaluate(missingHid, 0, fixedHid, true).Operation == Operation.None, "fixed Hiddify mode does not fail over");

            WatchdogConfig autoCfg = new WatchdogConfig { ActiveVpn = VpnSelection.Auto, Primary = VpnBackendKind.Hiddify, FailoverEnabled = true, MinSubDwellSec = 3600 };
            p = new Policy();
            Decision fo = p.Evaluate(missingHid, 0, autoCfg, true);
            Check(fo.Operation == Operation.FailoverBackend && fo.TargetBackend == VpnBackendKind.Windscribe, "auto mode fails over when primary missing");
            p.MarkBackendSwitched(0);
            Snapshot missingWs = new Snapshot { Backend = VpnBackendKind.Windscribe, Installed = false };
            Check(p.Evaluate(missingWs, 100, autoCfg, true).Operation == Operation.None, "auto failover respects MinSubDwellSec anti-flap");
            Check(p.Evaluate(missingWs, 3600, autoCfg, true).Operation == Operation.FailoverBackend, "auto failover allowed after dwell");

            // 8. Claude Guard policy checks
            WatchdogConfig cgCfg = new WatchdogConfig { ClaudeGuardEnabled = true, ClaudeGraceSec = 5, KillImmediatelyOnHardDown = true, GuardWhenPaused = true };
            p = new Policy();
            Check(!p.EvaluateClaudeGuard(true, false, 0, cgCfg, false).ShouldTerminate, "claude guard allows when vpn protected");
            Check(p.EvaluateClaudeGuard(false, true, 1, cgCfg, false).ShouldTerminate, "claude guard kills immediately on hard down");
            p = new Policy();
            ClaudeGuardDecision cgSoft0 = p.EvaluateClaudeGuard(false, false, 10, cgCfg, false);
            Check(!cgSoft0.ShouldTerminate && cgSoft0.FastRecheck, "claude guard waits grace on soft degradation");
            Check(p.EvaluateClaudeGuard(false, false, 15, cgCfg, false).ShouldTerminate, "claude guard kills after grace expires");
            p = new Policy();
            p.EvaluateClaudeGuard(false, false, 10, cgCfg, false);
            p.EvaluateClaudeGuard(true, false, 12, cgCfg, false); // recovered!
            Check(!p.EvaluateClaudeGuard(false, false, 16, cgCfg, false).ShouldTerminate, "claude guard resets timer after recovery");
            Check(new Policy().EvaluateClaudeGuard(false, true, 0, cgCfg, true).ShouldTerminate, "claude guard protects even when paused if GuardWhenPaused=1");
            cgCfg.GuardWhenPaused = false;
            Check(!new Policy().EvaluateClaudeGuard(false, true, 0, cgCfg, true).ShouldTerminate, "claude guard skips pause if GuardWhenPaused=0");
            cgCfg.ClaudeGuardEnabled = false;
            Check(!new Policy().EvaluateClaudeGuard(false, true, 0, cgCfg, false).ShouldTerminate, "claude guard disabled check");

            // 9. Safe live Win32 ClaudeGuard process termination & allowlist tests (DummyClaudeTarget.exe ONLY!)
            Check(ClaudeGuard.IsProtectedProcessName("Hiddify"), "protect Hiddify");
            Check(ClaudeGuard.IsProtectedProcessName("HiddifyCoreEngine"), "protect HiddifyCoreEngine");
            Check(ClaudeGuard.IsProtectedProcessName("Windscribe"), "protect Windscribe");
            Check(ClaudeGuard.IsProtectedProcessName("VpnWatchdog"), "protect VpnWatchdog");
            Check(ClaudeGuard.IsProtectedProcessName("explorer"), "protect explorer");
            Check(ClaudeGuard.IsClaudeDesktopPath(@"C:\Program Files\WindowsApps\Claude_18.35363.2.0_x64__pzs8sxrjxfjjc\app\claude.exe"), "classify MSIX Claude desktop");
            Check(!ClaudeGuard.IsClaudeDesktopPath(@"C:\Users\ADR-WS\.local\bin\claude.exe"), "classify CLI claude");
            Check(ClaudeGuard.IsNodeClaudeCodeCommandLine("node C:\\nvm\\node_modules\\@anthropic-ai\\claude-code\\cli.js"), "match node claude-code");
            Check(!ClaudeGuard.IsNodeClaudeCodeCommandLine("node C:\\app\\server.js"), "ignore unrelated node process");

            string dummyExe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "DummyClaudeTarget.exe");
            Check(File.Exists(dummyExe), "DummyClaudeTarget.exe built");
            Process dummy = Process.Start(new ProcessStartInfo(dummyExe, "--sleep") { UseShellExecute = false, CreateNoWindow = true });
            try
            {
                Thread.Sleep(250);
                WatchdogConfig dryCfg = WatchdogConfig.Parse("[claude_guard]\nEnabled=1\nExtraProcesses=DummyClaudeTarget,Hiddify,Windscribe\nDryRun=1\n");
                ClaudeGuardResult dryRes = ClaudeGuard.Enforce(dryCfg, null);
                Check(dryRes.Matched == 1 && dryRes.Terminated == 0 && !dummy.HasExited, "claude guard dry-run matches DummyClaudeTarget without killing");

                dryCfg.ClaudeDryRun = false;
                ClaudeGuardResult liveRes = ClaudeGuard.Enforce(dryCfg, null);
                Check(liveRes.Matched == 1 && liveRes.Terminated == 1 && dummy.HasExited, "claude guard terminates DummyClaudeTarget and spares protected VPN processes");
            }
            finally
            {
                try { if (dummy != null && !dummy.HasExited) dummy.Kill(); dummy.Dispose(); } catch { }
            }

            // 10. Config INI round-trip & Log rotation
            WatchdogConfig parsedCfg = WatchdogConfig.Parse("[general]\nActiveVpn=windscribe\n[hiddify]\nPinSingleNode=0\n[hiddify_subs]\nSub1=C:\\tmp\\a.json\n[windscribe]\nCity=London\nCountry=gb\n[claude_guard]\nScope=cli\nGraceSec=9\n");
            Check(parsedCfg.ActiveVpn == VpnSelection.Windscribe && !parsedCfg.PinSingleNode && parsedCfg.ExtraSubs.Count == 1 && parsedCfg.WindscribeCountry == "GB" && parsedCfg.ClaudeScope == ClaudeScope.Cli && parsedCfg.ClaudeGraceSec == 9, "config parse");
            WatchdogConfig reSerialized = WatchdogConfig.Parse(parsedCfg.SerializeIni());
            Check(reSerialized.ActiveVpn == VpnSelection.Windscribe && reSerialized.WindscribeCity == "London" && reSerialized.ClaudeGraceSec == 9, "config serialize round-trip");

            string logDir = Path.Combine(Path.GetTempPath(), "VpnWatchdogLogTest-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(logDir);
                DiagnosticLog log = new DiagnosticLog(logDir);
                for (int i = 0; i < 6; i++)
                {
                    File.WriteAllText(Path.Combine(logDir, "watchdog.log"), new string('x', 131072));
                    log.Write("Rotation boundary test");
                }
                Check(Directory.GetFiles(logDir).Length <= 4, "rotation file count");
                foreach (string file in Directory.GetFiles(logDir))
                    Check(new FileInfo(file).Length < 131300, "rotation file size");
            }
            finally { if (Directory.Exists(logDir)) Directory.Delete(logDir, true); }

            // 11. IPC user-SID ACL regression test
            string evtName = @"Global\VpnWatchdog.Test-" + Guid.NewGuid().ToString("N");
            using (EventWaitHandle createdEvt = Program.CreateUserEvent(evtName))
            {
                SecurityIdentifier userSid = WindowsIdentity.GetCurrent().User;
                bool hasUserRule = false;
                foreach (EventWaitHandleAccessRule rule in createdEvt.GetAccessControl().GetAccessRules(true, false, typeof(SecurityIdentifier)))
                {
                    if (rule.IdentityReference.Equals(userSid) && rule.AccessControlType == AccessControlType.Allow)
                        hasUserRule = true;
                }
                Check(hasUserRule, "ipc event grants explicit user SID access");
                using (EventWaitHandle openedEvt = EventWaitHandle.OpenExisting(evtName))
                {
                    openedEvt.Set();
                    Check(createdEvt.WaitOne(1000), "ipc event open and signal works");
                }
            }

            // 12. Port isolation, disconnected GUI failover escalation, proxy matching & sub cache preference
            int pickedMix = HiddifyBackend.PickManagedPort(12334, 12334);
            Check(pickedMix > 0 && pickedMix != 12334, "managed port never picks reserved GUI mixed port");
            int pickedClash = HiddifyBackend.PickManagedPort(16756, 16756);
            Check(pickedClash > 0 && pickedClash != 16756, "managed port never picks reserved GUI clash port");

            Check(HiddifyBackend.ProxyServerMatchesPort("http://127.0.0.1:12336", 12336), "matches 127.0.0.1 exact port");
            Check(HiddifyBackend.ProxyServerMatchesPort("socks=localhost:12336;http=localhost:12336", 12336), "matches localhost delimited port");
            Check(!HiddifyBackend.ProxyServerMatchesPort("http://127.0.0.1:123360", 12336), "does not match prefix of longer port");
            Check(!HiddifyBackend.ProxyServerMatchesPort("http://127.0.0.1:12334", 12336), "does not clear GUI proxy port");

            WatchdogConfig portCfg = WatchdogConfig.Parse("[hiddify]\nMixedPort=12334\nClashPort=16756\nManagedMixedPort=12334\nManagedClashPort=16756\nSubUpdateRetries=4\nSubUpdateRetryDelayMs=750\n");
            Check(portCfg.HiddifyManagedMixedPort == 12336 && portCfg.HiddifyManagedClashPort == 16758, "config collision guard separates managed ports from GUI ports");
            Check(portCfg.SubUpdateRetries == 4 && portCfg.SubUpdateRetryDelayMs == 750, "config parses sub update retry settings");
            WatchdogConfig portRe = WatchdogConfig.Parse(portCfg.SerializeIni());
            Check(portRe.HiddifyManagedMixedPort == 12336 && portRe.HiddifyManagedClashPort == 16758 && portRe.SubUpdateRetries == 4 && portRe.SubUpdateRetryDelayMs == 750, "config round-trips managed ports & sub retries");

            p = new Policy();
            Snapshot guiOff = HidState(Tunnel.Disconnected, false, -1, false, "");
            Decision dDisc1 = p.Evaluate(guiOff, 0, hcfg);
            Check(dDisc1.Operation == Operation.None && dDisc1.Status == "Confirming Hiddify disconnected", "disconnected Hiddify with AppRunning waits confirm 1/4");
            Check(p.Evaluate(guiOff, 2, hcfg).Operation == Operation.None, "disconnected Hiddify with AppRunning waits confirm 2/4");
            Check(p.Evaluate(guiOff, 4, hcfg).Operation == Operation.None, "disconnected Hiddify with AppRunning waits confirm 3/4");
            Decision dDisc4 = p.Evaluate(guiOff, 6, hcfg);
            Check(dDisc4.Operation == Operation.HiddifySwitchSub, "disconnected Hiddify escalates on 4th confirmation when AppRunning");

            Policy pNoApp = new Policy();
            Snapshot noAppOff = HidState(Tunnel.Disconnected, false, -1, false, "");
            noAppOff.AppRunning = false;
            Check(pNoApp.Evaluate(noAppOff, 0, hcfg).Operation == Operation.None, "disconnected Hiddify without AppRunning confirms once");
            Check(pNoApp.Evaluate(noAppOff, 2, hcfg).Operation == Operation.HiddifySwitchSub, "disconnected Hiddify without AppRunning escalates on 2nd confirmation");

            WatchdogConfig safeDefaults = new WatchdogConfig();
            Check(!safeDefaults.AutoBgProbe && safeDefaults.DisconnectConfirmChecks == 4, "safe defaults disable AutoBgProbe and set DisconnectConfirmChecks=4");
            WatchdogConfig safeParsed = WatchdogConfig.Parse("[hiddify]\nAutoBgProbe=1\nDisconnectConfirmChecks=6\n");
            WatchdogConfig safeRe = WatchdogConfig.Parse(safeParsed.SerializeIni());
            Check(safeRe.AutoBgProbe && safeRe.DisconnectConfirmChecks == 6, "config round-trips AutoBgProbe and DisconnectConfirmChecks");

            string[] probeUrls = HiddifyClient.BuildProbeUrls("http://www.gstatic.com/generate_204");
            Check(probeUrls.Length == 3 && probeUrls[0] == "http://www.gstatic.com/generate_204" && probeUrls[1] == "http://cp.cloudflare.com/generate_204", "BuildProbeUrls adds fallback URLs");
            string[] dedupUrls = HiddifyClient.BuildProbeUrls("http://cp.cloudflare.com/generate_204");
            Check(dedupUrls.Length == 2, "BuildProbeUrls deduplicates fallback URL if already primary");

            string mergedOverride = HiddifyClient.MergeProxyOverride("<local>;127.0.0.1", "omniroute.localhost;omniroute.local;127.0.0.1");
            Check(mergedOverride == "<local>;127.0.0.1;omniroute.localhost;omniroute.local", "MergeProxyOverride preserves custom hosts without duplicating");

            ClashProxiesState rotState = HiddifyClient.ParseClashProxiesJson("{\"proxies\":{\"select\":{\"type\":\"Selector\",\"now\":\"balance\",\"all\":[\"balance\",\"pan3\"]},\"balance\":{\"type\":\"Balancer\",\"now\":\"pan3\"},\"pan3\":{\"type\":\"VLESS\",\"history\":[{\"delay\":110}]}}}");
            Check(rotState.Ok && rotState.RotatingGroupActive && rotState.RotatingGroupCurrentNode == "pan3", "ParseClashProxiesJson extracts RotatingGroupCurrentNode");

            WatchdogConfig guiOnlyCfg = new WatchdogConfig { HiddifyControl = HiddifyControlMode.Gui };
            Decision dGuiOnly = new Policy().Evaluate(guiOff, 0, guiOnlyCfg);
            Check(dGuiOnly.Operation == Operation.None && dGuiOnly.Status == "Hiddify GUI disconnected", "Gui control mode does not launch managed core when GUI is disconnected");

            string tmpSubRoot = Path.Combine(Path.GetTempPath(), "VpnWatchdogSubPrefTest-" + Guid.NewGuid().ToString("N"));
            try
            {
                string subsDir = Path.Combine(tmpSubRoot, "subs");
                Directory.CreateDirectory(subsDir);
                string cachedFile = Path.Combine(subsDir, "extra-1.json");
                File.WriteAllText(cachedFile, "{\"outbounds\":[{\"type\":\"direct\"}]}");
                WatchdogConfig subCfg = WatchdogConfig.Parse("[hiddify]\nAutoDiscoverProfiles=0\n[hiddify_subs]\nSub1=https://example.invalid/sub\n");
                List<HiddifyProfileInfo> profs = HiddifyOptimizer.DiscoverProfiles("", "", subCfg, subsDir);
                Check(profs.Count == 1 && profs[0].ConfigPath == cachedFile && profs[0].Url == "https://example.invalid/sub", "DiscoverProfiles prefers cached sub json while preserving URL");
            }
            finally { if (Directory.Exists(tmpSubRoot)) Directory.Delete(tmpSubRoot, true); }

            using (Process me = Process.GetCurrentProcess())
            {
                string myExe = me.MainModule.FileName;
                Check(string.Equals(Path.GetFullPath(ClaudeGuard.TryGetProcessImagePath(me.Id)), Path.GetFullPath(myExe), StringComparison.OrdinalIgnoreCase), "TryGetProcessImagePath matches current process executable");
                Check(ClaudeGuard.IsProcessRunningInSession(me.ProcessName, myExe), "IsProcessRunningInSession finds current process in session");
                Check(!ClaudeGuard.IsProcessRunningInSession(me.ProcessName, @"C:\nonexistent\other.exe"), "IsProcessRunningInSession rejects mismatched executable path");
            }

            Console.WriteLine("PASS: " + checks + " checks passed (unit + safe process guard checks).");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine("FAIL: " + ex.Message);
            return 1;
        }
    }
}
