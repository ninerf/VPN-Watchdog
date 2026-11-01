using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net.NetworkInformation;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace WindscribeWatchdog
{
    public static class Program
    {
        internal static readonly string Prefix = @"Global\WindscribeWatchdog." + WindowsIdentity.GetCurrent().User.Value;
        [STAThread]
        public static void Main(string[] args)
        {
            string command = args.Length == 1 ? args[0] : "";
            if (command.Length > 0)
            {
                if (command != "--exit" && command != "--pause15" && command != "--pause60" && command != "--resume" && command != "--reconnect") return;
                // A startup shortcut can still be initializing. Do not lose pause/exit requests
                // in that interval. No app is launched by a control command.
                for (int attempt = 0; attempt < 200; attempt++)
                {
                    try { using (EventWaitHandle signal = EventWaitHandle.OpenExisting(Prefix + command)) signal.Set(); return; }
                    catch (WaitHandleCannotBeOpenedException)
                    {
                        try { using (Mutex running = Mutex.OpenExisting(Prefix + ".instance")) { } }
                        catch
                        {
                            bool starting = false;
                            int self = Process.GetCurrentProcess().Id, session = Process.GetCurrentProcess().SessionId;
                            foreach (Process candidate in Process.GetProcessesByName("WindscribeWatchdog"))
                                using (candidate) { try { if (candidate.Id != self && candidate.SessionId == session) starting = true; } catch { } }
                            if (!starting) return;
                        }
                        Thread.Sleep(100);
                    }
                    catch { return; }
                }
                return;
            }
            bool created;
            using (Mutex mutex = new Mutex(true, Prefix + ".instance", out created))
            {
                if (!created) return;
                DiagnosticLog startupLog = new DiagnosticLog(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WindscribeWatchdog", "data", "logs"));
                startupLog.Write("Process starting");
                try { Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false); using (Tray tray = new Tray()) Application.Run(tray); }
                catch (Exception ex) { startupLog.Write("Startup failed: " + ex.GetType().Name); MessageBox.Show("The watchdog could not start. Check its diagnostic log and your Windows user session.", "Windscribe Watchdog"); }
                finally { mutex.ReleaseMutex(); }
            }
        }
    }
    public sealed class Tray : ApplicationContext
    {
        readonly Policy policy = new Policy();
        readonly Backend backend = new Backend();
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly string data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WindscribeWatchdog", "data");
        readonly DiagnosticLog log;
        readonly RecoveryPlan recovery;
        readonly NotifyIcon icon;
        readonly Control dispatcher = new Control();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        readonly ToolStripMenuItem status = new ToolStripMenuItem("Starting...");
        readonly EventWaitHandle[] signals = new EventWaitHandle[5];
        readonly RegisteredWaitHandle[] waits = new RegisteredWaitHandle[5];
        bool busy, pending, exiting, suspended;
        string lastStatus = "";
        double nextProbe;
        string lastObservedCity = "";
        DateTime pauseUtc = DateTime.MinValue;
        double Now { get { return clock.Elapsed.TotalSeconds; } }
        public Tray()
        {
            Directory.CreateDirectory(data); log = new DiagnosticLog(Path.Combine(data, "logs"));
            recovery = RecoveryPlan.Load(Path.Combine(data, "recovery.ini"));
            dispatcher.CreateControl();
            LoadPause();
            ContextMenuStrip menu = new ContextMenuStrip();
            status.Enabled = false; menu.Items.Add(status);
            menu.Items.Add("Reconnect now", null, (s,e) => { pauseUtc = DateTime.MinValue; SavePause(); policy.Request(Now); nextProbe = 0; Schedule(); });
            menu.Items.Add("Pause for 15 minutes", null, (s,e) => Pause(15));
            menu.Items.Add("Pause for 1 hour", null, (s,e) => Pause(60));
            menu.Items.Add("Resume", null, (s,e) => Resume());
            menu.Items.Add("Open logs", null, (s,e) => { try { Process.Start(new ProcessStartInfo("explorer.exe", "\"" + Path.Combine(data, "logs") + "\"") { UseShellExecute = true }); } catch { } });
            menu.Items.Add("Exit", null, (s,e) => ExitThread());
            icon = new NotifyIcon { Icon = SystemIcons.Application, Text = "Windscribe watchdog: starting", ContextMenuStrip = menu, Visible = true };
            icon.DoubleClick += (s,e) => MessageBox.Show(status.Text + "\n\nTunnel state is reported by Windscribe. Reconnection cannot guarantee zero IP exposure while the VPN is down. LAN and split exclusions intentionally bypass it.", "Windscribe Watchdog");
            timer.Interval = 1000; timer.Tick += async (s,e) => await Check();
            NetworkChange.NetworkAvailabilityChanged += OnAvailability;
            NetworkChange.NetworkAddressChanged += OnAddress;
            SystemEvents.PowerModeChanged += OnPower;
            string[] commands = { "--exit", "--pause15", "--pause60", "--resume", "--reconnect" };
            for (int i = 0; i < commands.Length; i++)
            {
                string command = commands[i];
                signals[i] = new EventWaitHandle(false, EventResetMode.AutoReset, Program.Prefix + command);
                waits[i] = ThreadPool.RegisterWaitForSingleObject(signals[i], (s,t) => Dispatch(() => ControlCommand(command)), null, Timeout.Infinite, false);
            }
            log.Write("Watchdog started; interval=10s; no VPN preference writes"); Schedule();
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
            else { pauseUtc = DateTime.MinValue; SavePause(); policy.Request(Now); nextProbe = 0; Schedule(); }
        }
        void OnAvailability(object sender, NetworkAvailabilityEventArgs args) { Dispatch(Schedule); }
        void OnAddress(object sender, EventArgs args) { Dispatch(Schedule); }
        void OnPower(object sender, PowerModeChangedEventArgs args)
        {
            Dispatch(() => { if (args.Mode == PowerModes.Suspend) { suspended = true; timer.Stop(); log.Write("System suspending"); } else if (args.Mode == PowerModes.Resume) { suspended = false; if (pauseUtc != DateTime.MinValue) policy.RestorePause(Now, (pauseUtc - DateTime.UtcNow).TotalSeconds); log.Write("System resumed"); Schedule(); } });
        }
        void Schedule()
        {
            if (exiting || suspended) return;
            if (busy) { pending = true; return; }
            // Coalesce event storms and keep at least two seconds between CLI checks.
            timer.Stop(); timer.Interval = 1000; timer.Start();
        }
        void Pause(int minutes)
        {
            policy.Pause(Now, minutes); pauseUtc = DateTime.UtcNow.AddMinutes(minutes); SavePause();
            log.Write(minutes == 15 ? "Paused for 15 minutes" : "Paused for 1 hour"); SetStatus("Paused"); Schedule();
        }
        void Resume()
        {
            policy.Resume(Now); pauseUtc = DateTime.MinValue; SavePause(); nextProbe = 0; log.Write("Resumed"); Schedule();
        }
        void LoadPause()
        {
            try
            {
                long ticks; if (long.TryParse(File.ReadAllText(Path.Combine(data, "pause.txt")), out ticks))
                {
                    pauseUtc = new DateTime(ticks, DateTimeKind.Utc);
                    if (pauseUtc > DateTime.UtcNow && pauseUtc < DateTime.UtcNow.AddHours(1.1))
                        policy.RestorePause(Now, (pauseUtc - DateTime.UtcNow).TotalSeconds);
                }
            }
            catch { }
        }
        void SavePause() { try { File.WriteAllText(Path.Combine(data, "pause.txt"), pauseUtc.Ticks.ToString()); } catch { log.Write("Pause persistence unavailable"); } }
        void SetStatus(string value)
        {
            status.Text = value == "Paused" ? "Paused until " + pauseUtc.ToLocalTime().ToString("HH:mm") : value;
            icon.Text = ("Windscribe watchdog: " + value).Substring(0, Math.Min(63, 21 + value.Length));
            if (value != lastStatus) { log.Write(value); lastStatus = value; }
            icon.Icon = value.StartsWith("Tunnel connected", StringComparison.Ordinal) ? SystemIcons.Information : value == "Paused" ? SystemIcons.Application : SystemIcons.Warning;
        }
        async Task Check()
        {
            if (busy || exiting || suspended) return;
            timer.Stop(); busy = true; pending = false;
            try
            {
                if (Now < policy.PausedUntil) { SetStatus("Paused"); return; }
                if (pauseUtc != DateTime.MinValue) { pauseUtc = DateTime.MinValue; SavePause(); }
                if (Now < nextProbe) return;
                Snapshot snapshot = await backend.Read();
                if (exiting || suspended) return;
                if (snapshot.Valid && snapshot.Tunnel == Tunnel.Connected) lastObservedCity = snapshot.City;
                nextProbe = Now + 2;
                Decision d = policy.Evaluate(snapshot, Now); SetStatus(d.Status);
                if (d.Notify) icon.ShowBalloonTip(10000, "Windscribe needs attention", d.Status + ". Open Windscribe to check. The watchdog has not changed its settings.", ToolTipIcon.Warning);
                if (d.Operation != Operation.None)
                {
                    // No async gap between this final pause check and an issued operation.
                    if (Now < policy.PausedUntil) return;
                    bool success;
                    if (d.Operation == Operation.StartApp) { policy.Issued(Now, d.Operation); success = backend.StartApp(); }
                    else
                    {
                        // Recheck app presence without CLI: an exit during status must not let
                        // the CLI auto-start the GUI with its logging suppression environment.
                        if (!backend.AppRunning()) { log.Write("App exited before connection request"); return; }
                        string command = recovery.Command(policy.ConnectAttempts, lastObservedCity);
                        log.Write(command == "connect -n" ? "Trying saved connection; Windscribe manages pins" : policy.ConnectAttempts < 4 ? "Trying configured city fallback" : "Trying configured country fallback");
                        CliResult result = await backend.Run(command); success = result.Success; result.Output = "";
                        if (result.Started) policy.Issued(Now, d.Operation);
                        else { policy.Unissued(Now, d.Status == "Reconnecting at your request"); log.Write("Recovery deferred; CLI busy or unavailable"); return; }
                    }
                    log.Write(success ? "Recovery request accepted" : "Recovery request unavailable; bounded retry scheduled");
                }
            }
            catch { log.Write("Check unavailable; will retry"); SetStatus("Check unavailable"); }
            finally
            {
                busy = false;
                if (!exiting && !suspended) { timer.Interval = pending ? 2000 : 10000; timer.Start(); }
            }
        }
        protected override void ExitThreadCore()
        {
            if (exiting) return; exiting = true; timer.Stop();
            NetworkChange.NetworkAvailabilityChanged -= OnAvailability; NetworkChange.NetworkAddressChanged -= OnAddress; SystemEvents.PowerModeChanged -= OnPower;
            foreach (RegisteredWaitHandle wait in waits) if (wait != null) wait.Unregister(null);
            foreach (EventWaitHandle signal in signals) if (signal != null) signal.Dispose();
            log.Write("Watchdog exited; VPN left as is"); icon.Visible = false; icon.Dispose(); timer.Dispose(); dispatcher.Dispose();
            base.ExitThreadCore();
        }
    }
}
