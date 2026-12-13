using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace VpnWatchdog
{
    public static class Program
    {
        internal static readonly string Prefix = @"Global\VpnWatchdog." + WindowsIdentity.GetCurrent().User.Value;

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool AttachConsole(int dwProcessId);
        const int ATTACH_PARENT_PROCESS = -1;

        internal static readonly string[] ControlSwitches =
        {
            "--exit", "--pause15", "--pause60", "--resume", "--reconnect",
            "--probe-now", "--release-failover", "--vpn-hiddify", "--vpn-windscribe", "--vpn-auto",
            "--claude-guard-on", "--claude-guard-off"
        };

        [STAThread]
        public static int Main(string[] args)
        {
            string command = args.Length == 1 ? args[0] : "";

            if (command == "--help" || command == "-h" || command == "/?")
            {
                EnsureConsole();
                PrintHelp();
                return 0;
            }
            if (command == "--version" || command == "-v")
            {
                EnsureConsole();
                Console.WriteLine("VpnWatchdog 1.0.0");
                return 0;
            }
            if (command == "--status")
            {
                EnsureConsole();
                return RunStatusCli();
            }
            if (command == "--probe-once")
            {
                EnsureConsole();
                return RunProbeOnceCli();
            }

            if (command.Length > 0)
            {
                if (Array.IndexOf(ControlSwitches, command) < 0) return 1;
                // Do not lose early control commands while a startup instance is initializing.
                for (int attempt = 0; attempt < 200; attempt++)
                {
                    try
                    {
                        using (EventWaitHandle signal = EventWaitHandle.OpenExisting(Prefix + command))
                        {
                            signal.Set();
                            return 0;
                        }
                    }
                    catch (WaitHandleCannotBeOpenedException)
                    {
                        try { using (Mutex running = Mutex.OpenExisting(Prefix + ".instance")) { } }
                        catch
                        {
                            bool starting = false;
                            int self = Process.GetCurrentProcess().Id, session = Process.GetCurrentProcess().SessionId;
                            foreach (Process candidate in Process.GetProcessesByName("VpnWatchdog"))
                            {
                                using (candidate)
                                {
                                    try { if (candidate.Id != self && candidate.SessionId == session) starting = true; }
                                    catch { }
                                }
                            }
                            if (!starting) return 1;
                        }
                        Thread.Sleep(100);
                    }
                    catch { return 1; }
                }
                return 1;
            }

            bool created;
            using (Mutex mutex = CreateUserMutex(Prefix + ".instance", out created))
            {
                if (!created) return 0;
                string dataDir = GetDataDir();
                DiagnosticLog startupLog = new DiagnosticLog(Path.Combine(dataDir, "logs"));
                startupLog.Write("Process starting");
                try
                {
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    using (Tray tray = new Tray(dataDir)) Application.Run(tray);
                    return 0;
                }
                catch (Exception ex)
                {
                    startupLog.Write("Startup failed: " + ex.GetType().Name);
                    MessageBox.Show("VPN Watchdog could not start. Check its diagnostic log and Windows session.", "VPN Watchdog");
                    return 1;
                }
                finally
                {
                    try { mutex.ReleaseMutex(); } catch { }
                }
            }
        }

        internal static Mutex CreateUserMutex(string name, out bool created)
        {
            try
            {
                SecurityIdentifier user = WindowsIdentity.GetCurrent().User;
                MutexSecurity sec = new MutexSecurity();
                sec.AddAccessRule(new MutexAccessRule(user, MutexRights.FullControl, AccessControlType.Allow));
                sec.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), MutexRights.FullControl, AccessControlType.Allow));
                sec.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), MutexRights.FullControl, AccessControlType.Allow));
                return new Mutex(true, name, out created, sec);
            }
            catch
            {
                return new Mutex(true, name, out created);
            }
        }

        public static EventWaitHandle CreateUserEvent(string name)
        {
            bool created;
            try
            {
                SecurityIdentifier user = WindowsIdentity.GetCurrent().User;
                EventWaitHandleSecurity sec = new EventWaitHandleSecurity();
                sec.AddAccessRule(new EventWaitHandleAccessRule(user, EventWaitHandleRights.FullControl, AccessControlType.Allow));
                sec.AddAccessRule(new EventWaitHandleAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), EventWaitHandleRights.FullControl, AccessControlType.Allow));
                sec.AddAccessRule(new EventWaitHandleAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), EventWaitHandleRights.FullControl, AccessControlType.Allow));
                return new EventWaitHandle(false, EventResetMode.AutoReset, name, out created, sec);
            }
            catch
            {
                return new EventWaitHandle(false, EventResetMode.AutoReset, name);
            }
        }

        internal static string GetDataDir()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VpnWatchdog", "data");
        }

        internal static string EnsureSeedConfig(string dataDir)
        {
            Directory.CreateDirectory(dataDir);
            string iniPath = Path.Combine(dataDir, "watchdog.ini");
            if (!File.Exists(iniPath))
            {
                string exeDir = AppDomain.CurrentDomain.BaseDirectory;
                string[] candidates =
                {
                    Path.Combine(exeDir, "watchdog.ini"),
                    Path.GetFullPath(Path.Combine(exeDir, "..", "watchdog.ini"))
                };
                foreach (string c in candidates)
                {
                    if (File.Exists(c))
                    {
                        try { File.Copy(c, iniPath, false); break; } catch { }
                    }
                }
            }
            return iniPath;
        }

        internal static WatchdogConfig LoadEffectiveConfig(string dataDir)
        {
            string iniPath = Path.Combine(dataDir, "watchdog.ini");
            string legacyWindscribeIni = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WindscribeWatchdog", "data", "recovery.ini");
            if (!File.Exists(iniPath))
            {
                string exeDir = AppDomain.CurrentDomain.BaseDirectory;
                string[] candidates =
                {
                    Path.Combine(exeDir, "watchdog.ini"),
                    Path.GetFullPath(Path.Combine(exeDir, "..", "watchdog.ini"))
                };
                foreach (string c in candidates)
                {
                    if (File.Exists(c)) { iniPath = c; break; }
                }
            }
            return WatchdogConfig.Load(iniPath, legacyWindscribeIni);
        }

        static void EnsureConsole()
        {
            try
            {
                if (!Console.IsOutputRedirected && AttachConsole(ATTACH_PARENT_PROCESS))
                    Console.SetOut(new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true });
            }
            catch { }
        }

        static void PrintHelp()
        {
            Console.WriteLine("VpnWatchdog 1.0.0 - Always-on Hiddify + Windscribe tray watchdog & Claude guard");
            Console.WriteLine("Usage: VpnWatchdog.exe [option]");
            Console.WriteLine("  (no args)           Start the tray watchdog (single-instance)");
            Console.WriteLine("  --status            Print read-only VPN & Claude guard status (no secrets/IPs)");
            Console.WriteLine("  --probe-once        Probe Hiddify profiles & anti-DPI presets on isolated ports");
            Console.WriteLine("  --vpn-hiddify       Switch running watchdog to Hiddify");
            Console.WriteLine("  --vpn-windscribe    Switch running watchdog to Windscribe");
            Console.WriteLine("  --vpn-auto          Switch running watchdog to Auto (Primary + Failover)");
            Console.WriteLine("  --claude-guard-on   Enable Claude Guard on running watchdog");
            Console.WriteLine("  --claude-guard-off  Disable Claude Guard on running watchdog");
            Console.WriteLine("  --reconnect         Trigger immediate reconnect on running watchdog");
            Console.WriteLine("  --probe-now         Update Hiddify subs & trigger immediate background probe");
            Console.WriteLine("  --release-failover  Stop managed failover core and return control to Hiddify GUI");
            Console.WriteLine("  --pause15           Pause recovery for 15 minutes");
            Console.WriteLine("  --pause60           Pause recovery for 1 hour");
            Console.WriteLine("  --resume            Resume recovery");
            Console.WriteLine("  --exit              Exit running watchdog (leaves VPN running)");
        }

        static int RunStatusCli()
        {
            WatchdogConfig cfg = LoadEffectiveConfig(GetDataDir());
            HiddifyBackend hid = new HiddifyBackend(cfg.HiddifyInstallDir);
            Backend ws = new Backend(cfg.WindscribeInstallDir);

            Snapshot hs = hid.Read(cfg);
            Snapshot wsnap = ws.Installed ? ws.Read().GetAwaiter().GetResult() : new Snapshot { Backend = VpnBackendKind.Windscribe, Installed = false };

            Console.WriteLine("ActiveVpnConfig : " + cfg.ActiveVpn);
            Console.WriteLine("Primary         : " + cfg.Primary + " (Failover=" + (cfg.FailoverEnabled ? "on" : "off") + ")");
            Console.WriteLine("ClaudeGuard     : " + (cfg.ClaudeGuardEnabled ? "enabled" : "disabled") +
                              " (Scope=" + cfg.ClaudeScope + ", Grace=" + cfg.ClaudeGraceSec + "s, HardImmediate=" + (cfg.KillImmediatelyOnHardDown ? "on" : "off") + ")");
            Console.WriteLine("Hiddify         : installed=" + hs.Installed +
                              " appRunning=" + hs.AppRunning +
                              " coreRunning=" + hs.ServiceRunning +
                              " managedCore=" + hs.ManagedCoreActive +
                              " proxyWired=" + hs.ProxyWired +
                              " port=" + hs.ActiveMixedPort +
                              " tunnel=" + hs.Tunnel +
                              " protected=" + hs.IsProtected +
                              " rotatingGroup=" + hs.RotatingGroupActive +
                              " selectNow=" + (string.IsNullOrEmpty(hs.PinnedNode) ? "(none)" : hs.PinnedNode) +
                              " delayMs=" + hs.ActiveDelayMs +
                              " workingNodes=" + hs.WorkingNodeCount);
            Console.WriteLine("Windscribe      : installed=" + wsnap.Installed +
                              " appRunning=" + wsnap.AppRunning +
                              " serviceRunning=" + wsnap.ServiceRunning +
                              " login=" + wsnap.Login +
                              " tunnel=" + wsnap.Tunnel +
                              " protected=" + wsnap.IsProtected);
            return 0;
        }

        static int RunProbeOnceCli()
        {
            string dataDir = GetDataDir();
            WatchdogConfig cfg = LoadEffectiveConfig(dataDir);
            HiddifyBackend hid = new HiddifyBackend(cfg.HiddifyInstallDir);
            if (!hid.Installed)
            {
                Console.WriteLine("Hiddify is not installed.");
                return 1;
            }
            string subsDir = HiddifyOptimizer.SubsCacheDir(dataDir);
            int activeProxy = (cfg.HiddifyMixedPort > 0 && HiddifyClient.IsProxyWired(false, cfg.HiddifyMixedPort)) ? cfg.HiddifyMixedPort : 0;
            List<HiddifyProfileInfo> profiles = HiddifyOptimizer.DiscoverProfiles(hid.DataDir, hid.InstallDir, cfg, subsDir);
            Console.WriteLine("Discovered Hiddify profiles: " + profiles.Count);
            using (CancellationTokenSource cts = new CancellationTokenSource(TimeSpan.FromSeconds(120)))
            {
                List<HiddifyCandidateResult> ranked = HiddifyOptimizer.ProbeAllCandidates(hid.InstallDir, hid.DataDir, cfg, null, cts.Token, true, activeProxy, subsDir);
                if (Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VpnWatchdog")))
                {
                    HiddifyOptimizer.SaveCache(Path.Combine(dataDir, "optimizer_cache.ini"), ranked);
                }
                int healthyCount = 0;
                foreach (HiddifyCandidateResult r in ranked)
                {
                    bool ok = r.Score < int.MaxValue;
                    if (ok) healthyCount++;
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                        "  profile={0} preset={1} workingNodes={2} delayMs={3} score={4} bestNode={5}",
                        r.ProfileId,
                        r.PresetName,
                        r.WorkingNodes,
                        r.DelayMs,
                        ok ? r.Score.ToString(CultureInfo.InvariantCulture) : "UNHEALTHY",
                        string.IsNullOrEmpty(r.BestNode) ? "-" : r.BestNode));
                }
                Console.WriteLine("Healthy candidates: " + healthyCount + " / " + ranked.Count);
                return healthyCount > 0 ? 0 : 1;
            }
        }
    }

    public sealed class Tray : ApplicationContext
    {
        readonly Policy policy = new Policy();
        readonly string dataDir;
        readonly string iniPath;
        readonly string cachePath;
        readonly string lastCityPath;
        readonly DiagnosticLog log;
        readonly NotifyIcon icon;
        readonly ContextMenu menu;
        readonly Control dispatcher = new Control();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        readonly Stopwatch clock = Stopwatch.StartNew();

        readonly MenuItem statusItem = new MenuItem("Starting...");
        readonly MenuItem vpnHiddifyItem = new MenuItem("Hiddify");
        readonly MenuItem vpnWindscribeItem = new MenuItem("Windscribe");
        readonly MenuItem vpnAutoItem = new MenuItem("Auto (Primary + Failover)");
        readonly MenuItem claudeGuardItem = new MenuItem("Claude Guard (End Claude if VPN off)");

        readonly Icon greenIcon;
        readonly Icon amberIcon;
        readonly Icon redIcon;

        readonly EventWaitHandle[] signals;
        readonly RegisteredWaitHandle[] waits;

        WatchdogConfig cfg;
        HiddifyBackend hiddify;
        Backend windscribe;
        VpnBackendKind currentAutoBackend;
        List<HiddifyCandidateResult> rankedCandidates = new List<HiddifyCandidateResult>();
        CancellationTokenSource probeCts = new CancellationTokenSource();

        bool busy, pending, exiting, suspended, probingBg;
        string lastStatus = "";
        string lastObservedCity = "";
        string persistedCity = "";
        double nextProbe;
        double lastBgProbeAt;
        DateTime pauseUtc = DateTime.MinValue;

        double Now { get { return clock.Elapsed.TotalSeconds; } }

        public Tray(string dataPath)
        {
            dataDir = dataPath;
            Directory.CreateDirectory(dataDir);
            log = new DiagnosticLog(Path.Combine(dataDir, "logs"));
            iniPath = Program.EnsureSeedConfig(dataDir);
            cachePath = Path.Combine(dataDir, "optimizer_cache.ini");
            lastCityPath = Path.Combine(dataDir, "last_city.txt");

            cfg = WatchdogConfig.Load(iniPath, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WindscribeWatchdog", "data", "recovery.ini"));
            hiddify = new HiddifyBackend(cfg.HiddifyInstallDir);
            windscribe = new Backend(cfg.WindscribeInstallDir);
            currentAutoBackend = cfg.Primary;
            rankedCandidates = HiddifyOptimizer.LoadCache(cachePath);
            LoadLastCity();

            dispatcher.CreateControl();
            if (dispatcher.Handle == IntPtr.Zero) throw new InvalidOperationException("Dispatcher handle failed");
            LoadPause();

            greenIcon = CreateStatusIcon(Color.FromArgb(30, 158, 82));
            amberIcon = CreateStatusIcon(Color.FromArgb(217, 130, 24));
            redIcon = CreateStatusIcon(Color.FromArgb(198, 40, 40));

            menu = new ContextMenu();
            statusItem.Enabled = false;
            menu.MenuItems.Add(statusItem);
            menu.MenuItems.Add(new MenuItem("-"));

            MenuItem activeVpnMenu = new MenuItem("Active VPN");
            vpnHiddifyItem.Click += (s, e) => SetActiveVpn(VpnSelection.Hiddify);
            vpnWindscribeItem.Click += (s, e) => SetActiveVpn(VpnSelection.Windscribe);
            vpnAutoItem.Click += (s, e) => SetActiveVpn(VpnSelection.Auto);
            activeVpnMenu.MenuItems.Add(vpnHiddifyItem);
            activeVpnMenu.MenuItems.Add(vpnWindscribeItem);
            activeVpnMenu.MenuItems.Add(vpnAutoItem);
            menu.MenuItems.Add(activeVpnMenu);

            claudeGuardItem.Click += (s, e) => SetClaudeGuard(!cfg.ClaudeGuardEnabled);
            menu.MenuItems.Add(claudeGuardItem);
            menu.MenuItems.Add(new MenuItem("-"));

            menu.MenuItems.Add(new MenuItem("Reconnect now", (s, e) => TriggerReconnect()));
            menu.MenuItems.Add(new MenuItem("Update Hiddify subs && probe now", (s, e) => TriggerProbeNow()));
            menu.MenuItems.Add(new MenuItem("Switch to best Hiddify sub", (s, e) => TriggerSwitchBestSub()));
            menu.MenuItems.Add(new MenuItem("Release failover core (use Hiddify GUI)", (s, e) => TriggerReleaseFailover()));
            menu.MenuItems.Add(new MenuItem("-"));

            menu.MenuItems.Add(new MenuItem("Pause recovery for 15 minutes", (s, e) => Pause(15)));
            menu.MenuItems.Add(new MenuItem("Pause recovery for 1 hour", (s, e) => Pause(60)));
            menu.MenuItems.Add(new MenuItem("Resume recovery", (s, e) => Resume()));
            menu.MenuItems.Add(new MenuItem("-"));

            menu.MenuItems.Add(new MenuItem("Open config", (s, e) => OpenFileSafe(iniPath)));
            menu.MenuItems.Add(new MenuItem("Open logs", (s, e) => OpenFileSafe(Path.Combine(dataDir, "logs"))));
            menu.MenuItems.Add(new MenuItem("Exit", (s, e) => ExitThread()));

            icon = new NotifyIcon
            {
                Icon = amberIcon,
                Text = "VPN Watchdog: starting",
                ContextMenu = menu,
                Visible = true
            };
            icon.DoubleClick += (s, e) => ShowAboutDialog();

            RefreshMenuChecks();

            timer.Interval = 1000;
            timer.Tick += async (s, e) => await Check();

            signals = new EventWaitHandle[Program.ControlSwitches.Length];
            waits = new RegisteredWaitHandle[Program.ControlSwitches.Length];
            for (int i = 0; i < Program.ControlSwitches.Length; i++)
            {
                string command = Program.ControlSwitches[i];
                signals[i] = Program.CreateUserEvent(Program.Prefix + command);
                waits[i] = ThreadPool.RegisterWaitForSingleObject(signals[i], (s, t) => Dispatch(() => ControlCommand(command)), null, Timeout.Infinite, false);
            }

            NetworkChange.NetworkAvailabilityChanged += OnAvailability;
            NetworkChange.NetworkAddressChanged += OnAddress;
            SystemEvents.PowerModeChanged += OnPower;

            log.Write("Watchdog started; activeVpn=" + cfg.ActiveVpn + "; claudeGuard=" + (cfg.ClaudeGuardEnabled ? "on" : "off"));
            lastBgProbeAt = Now;
            Schedule();
        }

        void RefreshMenuChecks()
        {
            vpnHiddifyItem.Checked = cfg.ActiveVpn == VpnSelection.Hiddify;
            vpnWindscribeItem.Checked = cfg.ActiveVpn == VpnSelection.Windscribe;
            vpnAutoItem.Checked = cfg.ActiveVpn == VpnSelection.Auto;
            claudeGuardItem.Checked = cfg.ClaudeGuardEnabled;
        }

        void SetActiveVpn(VpnSelection sel)
        {
            if (cfg.ActiveVpn == sel) return;
            cfg.ActiveVpn = sel;
            if (sel == VpnSelection.Auto) currentAutoBackend = cfg.Primary;
            if (sel == VpnSelection.Windscribe) hiddify.StopManagedCore();
            cfg.Save(iniPath);
            RefreshMenuChecks();
            policy.MarkBackendSwitched(Now);
            nextProbe = 0;
            log.Write("Active VPN changed to " + sel);
            Schedule();
        }

        void SetClaudeGuard(bool enabled)
        {
            if (cfg.ClaudeGuardEnabled == enabled) return;
            cfg.ClaudeGuardEnabled = enabled;
            cfg.Save(iniPath);
            RefreshMenuChecks();
            log.Write("Claude Guard " + (enabled ? "enabled" : "disabled"));
            Schedule();
        }

        void TriggerReconnect()
        {
            pauseUtc = DateTime.MinValue;
            SavePause();
            policy.Request(Now);
            nextProbe = 0;
            Schedule();
        }

        void TriggerProbeNow()
        {
            if (probingBg) return;
            StartBackgroundProbe(true);
        }

        async void TriggerSwitchBestSub()
        {
            if (busy || exiting) return;
            cfg.ActiveVpn = cfg.ActiveVpn == VpnSelection.Windscribe ? VpnSelection.Hiddify : cfg.ActiveVpn;
            if (cfg.ActiveVpn == VpnSelection.Auto) currentAutoBackend = VpnBackendKind.Hiddify;
            cfg.Save(iniPath);
            RefreshMenuChecks();
            log.Write("Manual switch to best Hiddify subscription requested");
            await SwitchHiddifyToBestSub(true, false);
            nextProbe = 0;
            Schedule();
        }

        void TriggerReleaseFailover()
        {
            hiddify.StopManagedCore();
            log.Write("Released managed failover core on user request");
            nextProbe = 0;
            Schedule();
        }

        void ShowAboutDialog()
        {
            string msg = statusItem.Text +
                "\nActive VPN mode: " + cfg.ActiveVpn +
                "\nClaude Guard: " + (cfg.ClaudeGuardEnabled ? "Enabled (" + cfg.ClaudeScope + ")" : "Disabled") +
                "\n\nNote: Polling checks cannot guarantee zero packet exposure during sudden VPN drops unless TUN/kill-switch firewall rules are active.";
            MessageBox.Show(msg, "VPN Watchdog");
        }

        void Dispatch(Action action)
        {
            if (exiting) return;
            try { dispatcher.BeginInvoke(action); } catch { }
        }

        void ControlCommand(string command)
        {
            if (command == "--exit") ExitThread();
            else if (command == "--pause15") Pause(15);
            else if (command == "--pause60") Pause(60);
            else if (command == "--resume") Resume();
            else if (command == "--reconnect") TriggerReconnect();
            else if (command == "--probe-now") TriggerProbeNow();
            else if (command == "--release-failover") TriggerReleaseFailover();
            else if (command == "--vpn-hiddify") SetActiveVpn(VpnSelection.Hiddify);
            else if (command == "--vpn-windscribe") SetActiveVpn(VpnSelection.Windscribe);
            else if (command == "--vpn-auto") SetActiveVpn(VpnSelection.Auto);
            else if (command == "--claude-guard-on") SetClaudeGuard(true);
            else if (command == "--claude-guard-off") SetClaudeGuard(false);
        }

        void OnAvailability(object sender, NetworkAvailabilityEventArgs args) { Dispatch(Schedule); }
        void OnAddress(object sender, EventArgs args) { Dispatch(Schedule); }

        void OnPower(object sender, PowerModeChangedEventArgs args)
        {
            Dispatch(() =>
            {
                if (args.Mode == PowerModes.Suspend)
                {
                    suspended = true;
                    timer.Stop();
                    log.Write("System suspending");
                }
                else if (args.Mode == PowerModes.Resume)
                {
                    suspended = false;
                    if (pauseUtc != DateTime.MinValue) policy.RestorePause(Now, (pauseUtc - DateTime.UtcNow).TotalSeconds);
                    log.Write("System resumed");
                    Schedule();
                }
            });
        }

        void Schedule()
        {
            if (exiting || suspended) return;
            if (busy) { pending = true; return; }
            timer.Stop();
            timer.Interval = 500;
            timer.Start();
        }

        void Pause(int minutes)
        {
            policy.Pause(Now, minutes);
            pauseUtc = DateTime.UtcNow.AddMinutes(minutes);
            SavePause();
            log.Write(minutes == 15 ? "Paused for 15 minutes" : "Paused for 1 hour");
            SetStatus("Paused", "Paused", false, false);
            Schedule();
        }

        void Resume()
        {
            policy.Resume(Now);
            pauseUtc = DateTime.MinValue;
            SavePause();
            nextProbe = 0;
            log.Write("Resumed");
            Schedule();
        }

        void LoadPause()
        {
            try
            {
                long ticks;
                if (long.TryParse(File.ReadAllText(Path.Combine(dataDir, "pause.txt")), out ticks))
                {
                    pauseUtc = new DateTime(ticks, DateTimeKind.Utc);
                    if (pauseUtc > DateTime.UtcNow && pauseUtc < DateTime.UtcNow.AddHours(1.1))
                        policy.RestorePause(Now, (pauseUtc - DateTime.UtcNow).TotalSeconds);
                }
            }
            catch { }
        }

        void SavePause()
        {
            try { File.WriteAllText(Path.Combine(dataDir, "pause.txt"), pauseUtc.Ticks.ToString(CultureInfo.InvariantCulture)); }
            catch { log.Write("Pause persistence unavailable"); }
        }

        void LoadLastCity()
        {
            try
            {
                string path = lastCityPath;
                if (File.Exists(path))
                {
                    string c = File.ReadAllText(path, System.Text.Encoding.UTF8).Trim();
                    if (RecoveryPlan.SafeLocation(c)) persistedCity = c;
                }
            }
            catch { }
        }

        void SaveLastCity(string city)
        {
            if (!RecoveryPlan.SafeLocation(city)) return;
            if (string.Equals(persistedCity, city, StringComparison.Ordinal)) return;
            persistedCity = city;
            try { File.WriteAllText(lastCityPath, city, System.Text.Encoding.UTF8); } catch { }
        }

        void SetStatus(string policyLabel, string uiDisplay, bool isProtected, bool isHardDown)
        {
            string display = policyLabel == "Paused"
                ? "Paused until " + pauseUtc.ToLocalTime().ToString("HH:mm")
                : (string.IsNullOrEmpty(uiDisplay) ? policyLabel : uiDisplay);
            statusItem.Text = display;
            string tip = "VPN Watchdog: " + display;
            icon.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
            if (policyLabel != lastStatus)
            {
                log.Write(policyLabel);
                lastStatus = policyLabel;
            }
            icon.Icon = isProtected ? greenIcon : isHardDown ? redIcon : amberIcon;
        }

        static string FormatUiStatus(Snapshot snap, Decision d)
        {
            if (snap != null && snap.IsProtected)
            {
                if (snap.Backend == VpnBackendKind.Hiddify && !string.IsNullOrEmpty(snap.PinnedNode) && snap.ActiveDelayMs > 0)
                {
                    if (snap.ManagedCoreActive && snap.ActiveMixedPort > 0)
                        return "Hiddify (Failover :" + snap.ActiveMixedPort + "): " + snap.PinnedNode + " (" + snap.ActiveDelayMs + "ms)";
                    return "Hiddify: " + snap.PinnedNode + " (" + snap.ActiveDelayMs + "ms)";
                }
                if (snap.Backend == VpnBackendKind.Windscribe && !string.IsNullOrEmpty(snap.City))
                    return "Windscribe: " + snap.City + " (connected)";
            }
            return d != null ? d.Status : "";
        }

        VpnBackendKind ActiveBackend()
        {
            if (cfg.ActiveVpn == VpnSelection.Hiddify) return VpnBackendKind.Hiddify;
            if (cfg.ActiveVpn == VpnSelection.Windscribe) return VpnBackendKind.Windscribe;
            return currentAutoBackend;
        }

        async Task Check()
        {
            if (busy || exiting || suspended) return;
            timer.Stop();
            busy = true;
            pending = false;
            bool fastRecheck = false;

            try
            {
                bool paused = Now < policy.PausedUntil;
                if (!paused && pauseUtc != DateTime.MinValue) { pauseUtc = DateTime.MinValue; SavePause(); }
                if (!paused && Now < nextProbe) return;

                VpnBackendKind active = ActiveBackend();
                Snapshot snap = active == VpnBackendKind.Hiddify
                    ? await Task.Run(() => hiddify.Read(cfg))
                    : await windscribe.Read();
                if (exiting || suspended) return;
                if (active == VpnBackendKind.Hiddify && hiddify.LastReadYieldedManagedCore)
                    log.Write("Hiddify GUI reconnected; yielded managed core");

                if (snap.Backend == VpnBackendKind.Windscribe && snap.Valid && snap.Tunnel == Tunnel.Connected && !string.IsNullOrEmpty(snap.City))
                {
                    lastObservedCity = snap.City;
                    SaveLastCity(snap.City);
                }

                nextProbe = Now + 2;

                // Always evaluate Claude Guard regardless of pause (unless GuardWhenPaused=0).
                ClaudeGuardDecision cd = policy.EvaluateClaudeGuard(snap.IsProtected, snap.IsHardDown, Now, cfg, paused);
                if (cd.FastRecheck) fastRecheck = true;
                if (cd.ShouldTerminate)
                {
                    ClaudeGuardResult cg = await Task.Run(() => ClaudeGuard.Enforce(cfg, log));
                    if (cg.Terminated > 0)
                        icon.ShowBalloonTip(5000, "Claude Guard", "Ended Claude task(s) because VPN is not verified active.", ToolTipIcon.Warning);
                }

                if (paused)
                {
                    SetStatus("Paused", "Paused", snap.IsProtected, false);
                    return;
                }

                bool secondaryInstalled = active == VpnBackendKind.Hiddify ? windscribe.Installed : hiddify.Installed;
                Decision d = policy.Evaluate(snap, Now, cfg, secondaryInstalled);
                SetStatus(d.Status, FormatUiStatus(snap, d), snap.IsProtected, snap.IsHardDown);

                if (d.Notify)
                    icon.ShowBalloonTip(10000, "VPN Watchdog needs attention", d.Status + ".", ToolTipIcon.Warning);

                if (d.Operation == Operation.None)
                {
                    if (snap.IsProtected && active == VpnBackendKind.Hiddify && cfg.AutoBgProbe && !probingBg &&
                        cfg.BgProbeIntervalSec >= 60 && (Now - lastBgProbeAt >= cfg.BgProbeIntervalSec))
                    {
                        StartBackgroundProbe(false);
                    }
                    return;
                }

                if (Now < policy.PausedUntil) return;

                if (d.Operation == Operation.FailoverBackend && d.TargetBackend != VpnBackendKind.None)
                {
                    if (d.TargetBackend == VpnBackendKind.Windscribe) hiddify.StopManagedCore();
                    currentAutoBackend = d.TargetBackend;
                    policy.MarkBackendSwitched(Now);
                    nextProbe = 0;
                    pending = true;
                    log.Write("Auto failover engaged -> " + d.TargetBackend);
                    return;
                }

                if (d.Operation == Operation.WindscribeStartApp)
                {
                    policy.Issued(Now, d.Operation);
                    bool ok = windscribe.StartApp();
                    log.Write(ok ? "Windscribe launch accepted" : "Windscribe launch failed");
                }
                else if (d.Operation == Operation.WindscribeConnect)
                {
                    if (!windscribe.AppRunning()) { log.Write("Windscribe exited before connect request"); return; }
                    string cmd = cfg.ToWindscribeRecoveryPlan().Command(policy.ConnectAttempts, lastObservedCity, persistedCity);
                    log.Write(cmd == "connect -n" ? "Trying saved Windscribe connection" :
                              policy.ConnectAttempts < 4 ? "Trying configured Windscribe city fallback" : "Trying configured Windscribe country fallback");
                    CliResult result = await windscribe.Run(cmd);
                    result.Output = "";
                    if (result.Started) policy.Issued(Now, d.Operation);
                    else { policy.Unissued(Now, d.Status == "Reconnecting at your request"); log.Write("Windscribe CLI busy; deferred"); return; }
                    log.Write(result.Success ? "Windscribe recovery request accepted" : "Windscribe recovery unavailable");
                }
                else if (d.Operation == Operation.HiddifyStartApp)
                {
                    policy.Issued(Now, d.Operation);
                    bool ok = hiddify.StartGui();
                    log.Write(ok ? "Hiddify GUI launch accepted" : "Hiddify GUI launch unavailable");
                }
                else if (d.Operation == Operation.HiddifyPinNode)
                {
                    policy.Issued(Now, d.Operation);
                    string chosen = ""; int chosenDelay = -1;
                    bool ok = await Task.Run(() => hiddify.PinBestNode(cfg, null, out chosen, out chosenDelay));
                    log.Write(ok ? "Pinned Hiddify single node (" + chosenDelay + "ms)" : "Hiddify single-node pin unavailable");
                }
                else if (d.Operation == Operation.HiddifySwitchNode)
                {
                    policy.Issued(Now, d.Operation);
                    string chosen = ""; int chosenDelay = -1;
                    bool ok = await Task.Run(() => hiddify.PinBestNode(cfg, snap.PinnedNode, out chosen, out chosenDelay));
                    log.Write(ok ? "Switched Hiddify node (" + chosenDelay + "ms)" : "Hiddify node switch unavailable");
                }
                else if (d.Operation == Operation.HiddifySwitchSub)
                {
                    policy.Issued(Now, d.Operation);
                    await SwitchHiddifyToBestSub(true, true);
                }
            }
            catch
            {
                log.Write("Check unavailable; will retry");
                SetStatus("Check unavailable", "Check unavailable", false, true);
            }
            finally
            {
                busy = false;
                if (!exiting && !suspended)
                {
                    timer.Interval = (fastRecheck || pending) ? Math.Max(1000, cfg.ConfirmDelaySec * 1000) : cfg.CheckIntervalSec * 1000;
                    timer.Start();
                }
            }
        }

        int CurrentProxyPort()
        {
            int managed = hiddify.ActiveMixedPort;
            if (managed > 0 && HiddifyClient.IsProxyWired(false, managed)) return managed;
            if (cfg.HiddifyMixedPort > 0 && HiddifyClient.IsProxyWired(false, cfg.HiddifyMixedPort)) return cfg.HiddifyMixedPort;
            return 0;
        }

        async Task SwitchHiddifyToBestSub(bool forceRefresh, bool fastEmergency = false)
        {
            if (fastEmergency && cfg.HiddifyControl == HiddifyControlMode.Auto &&
                await Task.Run(() => hiddify.IsGuiHealthy(cfg)))
            {
                log.Write("Hiddify GUI already recovered; skipped managed failover");
                return;
            }

            string subsDir = HiddifyOptimizer.SubsCacheDir(dataDir);
            int activeProxy = CurrentProxyPort();
            string prefProf = (rankedCandidates.Count > 0 && rankedCandidates[0].Score < int.MaxValue) ? rankedCandidates[0].ProfileId : null;
            string prefPreset = (rankedCandidates.Count > 0 && rankedCandidates[0].Score < int.MaxValue) ? rankedCandidates[0].PresetName : null;
            if (forceRefresh || rankedCandidates.Count == 0 || rankedCandidates[0].Score == int.MaxValue)
            {
                List<HiddifyCandidateResult> fresh = await Task.Run(() =>
                    HiddifyOptimizer.ProbeAllCandidates(hiddify.InstallDir, hiddify.DataDir, cfg, log, probeCts.Token, true, activeProxy, subsDir, fastEmergency, prefProf, prefPreset));
                if (fresh.Count > 0)
                {
                    rankedCandidates = fresh;
                    HiddifyOptimizer.SaveCache(cachePath, rankedCandidates);
                }
            }

            HiddifyCandidateResult best = null;
            foreach (HiddifyCandidateResult c in rankedCandidates)
            {
                if (c.Score < int.MaxValue && !string.IsNullOrEmpty(c.ConfigPath) && File.Exists(c.ConfigPath))
                {
                    best = c;
                    break;
                }
            }

            if (best == null)
            {
                log.Write("No healthy Hiddify subscription/settings candidate available");
                return;
            }

            if (cfg.HiddifyControl == HiddifyControlMode.Auto &&
                await Task.Run(() => hiddify.IsGuiHealthy(cfg)))
            {
                log.Write("Hiddify GUI already recovered; skipped managed failover");
                return;
            }

            bool ok = await Task.Run(() => hiddify.StartManagedCore(cfg, best.ConfigPath, best.ProfileId, best.PresetName, best.BestNode));
            if (ok)
            {
                log.Write("Started managed Hiddify core (profile=" + best.ProfileId + ", preset=" + best.PresetName + ", port=" + hiddify.ActiveMixedPort + ")");
                icon.ShowBalloonTip(5000, "Hiddify Failover Active",
                    "Failover tunnel active on port " + hiddify.ActiveMixedPort + ". Turning on Hiddify GUI will automatically yield.", ToolTipIcon.Info);
            }
            else
            {
                log.Write("Managed Hiddify core start failed (profile=" + best.ProfileId + ", preset=" + best.PresetName + ")");
            }
        }

        void StartBackgroundProbe(bool notifyResult)
        {
            if (probingBg || exiting) return;
            probingBg = true;
            lastBgProbeAt = Now;
            string subsDir = HiddifyOptimizer.SubsCacheDir(dataDir);
            int activeProxy = CurrentProxyPort();
            Task.Run(() =>
            {
                try
                {
                    List<HiddifyCandidateResult> fresh = HiddifyOptimizer.ProbeAllCandidates(hiddify.InstallDir, hiddify.DataDir, cfg, log, probeCts.Token, true, activeProxy, subsDir);
                    if (fresh.Count > 0)
                    {
                        HiddifyOptimizer.SaveCache(cachePath, fresh);
                        Dispatch(() =>
                        {
                            rankedCandidates = fresh;
                            if (notifyResult)
                            {
                                HiddifyCandidateResult top = fresh[0];
                                string msg = top.Score < int.MaxValue
                                    ? "Best: profile=" + top.ProfileId + " preset=" + top.PresetName + " (" + top.DelayMs + "ms, " + top.WorkingNodes + " nodes)"
                                    : "No healthy Hiddify sub/settings found.";
                                icon.ShowBalloonTip(5000, "Hiddify probe complete", msg, ToolTipIcon.Info);
                            }
                        });
                    }
                }
                catch { }
                finally { Dispatch(() => { probingBg = false; }); }
            });
        }

        static void OpenFileSafe(string target)
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe", "\"" + target + "\"") { UseShellExecute = true }); }
            catch { }
        }

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool DestroyIcon(IntPtr hIcon);

        static Icon CreateStatusIcon(Color color)
        {
            using (Bitmap bmp = new Bitmap(16, 16))
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (SolidBrush outer = new SolidBrush(Color.FromArgb(245, 245, 245))) g.FillEllipse(outer, 0, 0, 15, 15);
                using (SolidBrush inner = new SolidBrush(color)) g.FillEllipse(inner, 2, 2, 11, 11);
                IntPtr hIcon = bmp.GetHicon();
                try { return (Icon)Icon.FromHandle(hIcon).Clone(); }
                finally { DestroyIcon(hIcon); }
            }
        }

        protected override void ExitThreadCore()
        {
            if (exiting) return;
            exiting = true;
            timer.Stop();
            try { probeCts.Cancel(); } catch { }
            NetworkChange.NetworkAvailabilityChanged -= OnAvailability;
            NetworkChange.NetworkAddressChanged -= OnAddress;
            SystemEvents.PowerModeChanged -= OnPower;
            foreach (RegisteredWaitHandle wait in waits) if (wait != null) wait.Unregister(null);
            foreach (EventWaitHandle signal in signals) if (signal != null) signal.Dispose();
            hiddify.StopManagedCore();
            log.Write("Watchdog exited; VPN left as is");
            icon.Visible = false;
            icon.Dispose();
            if (menu != null) menu.Dispose();
            greenIcon.Dispose();
            amberIcon.Dispose();
            redIcon.Dispose();
            timer.Dispose();
            dispatcher.Dispose();
            probeCts.Dispose();
            base.ExitThreadCore();
        }
    }
}
