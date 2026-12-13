using System;
using System.Diagnostics;
using System.IO;
using System.ServiceProcess;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace VpnWatchdog
{
    public sealed class CliResult
    {
        public bool Success;
        public bool Started;
        public string Output = "";
    }

    public sealed class Backend
    {
        public readonly string DirectoryPath;

        public Backend(string overrideDirectory = null)
        {
            if (!string.IsNullOrWhiteSpace(overrideDirectory))
            {
                DirectoryPath = Path.GetFullPath(overrideDirectory);
                return;
            }

            string path = null;
            foreach (RegistryView view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                using (RegistryKey root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view))
                using (RegistryKey all = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"))
                {
                    if (all == null) continue;
                    foreach (string name in all.GetSubKeyNames())
                    {
                        using (RegistryKey key = all.OpenSubKey(name))
                        {
                            if (key != null && string.Equals(key.GetValue("DisplayName") as string, "Windscribe", StringComparison.OrdinalIgnoreCase))
                            {
                                string loc = key.GetValue("InstallLocation") as string;
                                if (!string.IsNullOrWhiteSpace(loc)) path = loc;
                            }
                        }
                    }
                }
            }
            DirectoryPath = Path.GetFullPath(path ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Windscribe"));
        }

        public bool Installed
        {
            get
            {
                try { return Directory.Exists(DirectoryPath) && File.Exists(Path.Combine(DirectoryPath, "windscribe-cli.exe")); }
                catch { return false; }
            }
        }

        public bool AppRunning()
        {
            if (!Installed) return false;
            int session = Process.GetCurrentProcess().SessionId;
            string expectedExe = Path.Combine(DirectoryPath, "Windscribe.exe");
            foreach (Process p in Process.GetProcessesByName("Windscribe"))
            {
                using (p)
                {
                    try
                    {
                        if (p.SessionId == session && string.Equals(p.MainModule.FileName, expectedExe, StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                    catch { }
                }
            }
            return false;
        }

        public bool ServiceRunning()
        {
            if (!Installed) return false;
            try
            {
                using (ServiceController service = new ServiceController("WindscribeService"))
                    return service.Status == ServiceControllerStatus.Running;
            }
            catch { return false; }
        }

        public bool StartApp()
        {
            if (!Installed) return false;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(Path.Combine(DirectoryPath, "Windscribe.exe"));
                psi.WorkingDirectory = DirectoryPath;
                psi.UseShellExecute = false;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                using (Process p = Process.Start(psi)) { }
                return true;
            }
            catch { return false; }
        }

        public Task<CliResult> Run(string command)
        {
            if (!RecoveryPlan.SafeCommand(command)) throw new ArgumentException("Unsupported command");
            return Task.Run(() =>
            {
                CliResult result = new CliResult();
                if (!Installed) return result;
                // Windscribe allows one CLI instance. Never kill a caller's CLI process.
                Process[] others = Process.GetProcessesByName("windscribe-cli");
                foreach (Process other in others) other.Dispose();
                if (others.Length > 0) return result;
                try
                {
                    ProcessStartInfo psi = new ProcessStartInfo(Path.Combine(DirectoryPath, "windscribe-cli.exe"), command);
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                    psi.WorkingDirectory = DirectoryPath;
                    psi.RedirectStandardOutput = true;
                    psi.RedirectStandardError = true;
                    // Documented Qt category rules: suppress CLI logs, including status IP fields.
                    psi.EnvironmentVariables["QT_LOGGING_RULES"] = "*=false";
                    using (Process p = new Process())
                    {
                        p.StartInfo = psi;
                        StringBuilder output = new StringBuilder();
                        object gate = new object();
                        p.OutputDataReceived += (sender, args) =>
                        {
                            if (args.Data != null)
                            {
                                lock (gate)
                                {
                                    if (output.Length + args.Data.Length < 65536) output.AppendLine(args.Data);
                                }
                            }
                        };
                        p.ErrorDataReceived += (sender, args) => { }; // Never save or log stderr.
                        p.Start();
                        result.Started = true;
                        p.BeginOutputReadLine();
                        p.BeginErrorReadLine();
                        if (!p.WaitForExit(20000))
                        {
                            try { p.Kill(); p.WaitForExit(2000); } catch { }
                            return result; // Only our short-lived CLI is terminated, never the VPN.
                        }
                        p.WaitForExit();
                        result.Success = p.ExitCode == 0;
                        lock (gate) result.Output = output.ToString();
                        return result;
                    }
                }
                catch { return result; }
            });
        }

        public async Task<Snapshot> Read()
        {
            Snapshot s = new Snapshot { Backend = VpnBackendKind.Windscribe, Installed = Installed };
            if (!s.Installed) return s;
            s.AppRunning = AppRunning();
            s.ServiceRunning = ServiceRunning();
            if (!s.AppRunning || !s.ServiceRunning) return s;

            CliResult result = await Run("status");
            string output = result.Output ?? "";
            result.Output = ""; // Never retain raw output: newer versions include public/VPN IP.

            if (!result.Started)
            {
                s.Probe = ProbeOutcome.CliBusy;
                return s;
            }
            if (!result.Success || string.IsNullOrWhiteSpace(output))
            {
                s.Probe = ProbeOutcome.TransientError;
                return s;
            }

            ParseInto(s, output);
            if (!s.Valid) s.Probe = ProbeOutcome.UnsupportedFormat;
            return s;
        }

        public static Snapshot Parse(string text)
        {
            Snapshot s = new Snapshot
            {
                Backend = VpnBackendKind.Windscribe,
                Installed = true,
                AppRunning = true,
                ServiceRunning = true
            };
            ParseInto(s, text ?? "");
            if (!s.Valid) s.Probe = ProbeOutcome.UnsupportedFormat;
            return s;
        }

        static void ParseInto(Snapshot s, string text)
        {
            int loginFields = 0, internetFields = 0, connectFields = 0;
            bool recognizedLogin = false, recognizedInternet = false, recognizedConnect = false;
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Trim();
                bool pending = line.StartsWith("*", StringComparison.Ordinal);
                if (pending) line = line.Substring(1).TrimStart();

                if (line.StartsWith("Login state: ", StringComparison.Ordinal))
                {
                    loginFields++;
                    string value = line.Substring(13);
                    if (value == "Logged in")
                    {
                        s.LoggedIn = true;
                        s.Login = LoginState.LoggedIn;
                        recognizedLogin = true;
                    }
                    else if (value == "Logging in")
                    {
                        s.LoggedIn = false;
                        s.Login = LoginState.LoggingIn;
                        recognizedLogin = true;
                    }
                    else if (value == "Logged out")
                    {
                        s.LoggedIn = false;
                        s.Login = LoginState.LoggedOut;
                        recognizedLogin = true;
                    }
                    else if (value.StartsWith("Error: ", StringComparison.Ordinal))
                    {
                        s.LoggedIn = false;
                        s.Login = LoginState.Error;
                        recognizedLogin = true;
                    }
                }
                if (line.StartsWith("Internet connectivity: ", StringComparison.Ordinal))
                {
                    internetFields++;
                    string value = line.Substring(23);
                    s.Internet = value == "available";
                    recognizedInternet = s.Internet || value == "unavailable";
                }
                if (line.StartsWith("Connect state: ", StringComparison.Ordinal))
                {
                    connectFields++;
                    string value = line.Substring(15);
                    if (value == "Connected" || value.StartsWith("Connected: ", StringComparison.Ordinal))
                    {
                        s.Tunnel = pending || value.StartsWith("*", StringComparison.Ordinal)
                            ? Tunnel.TestPending
                            : value.Contains("[Network interference]") ? Tunnel.Interference : Tunnel.Connected;
                        if (value.StartsWith("Connected: ", StringComparison.Ordinal))
                        {
                            string city = value.Substring(11).Split(new[] { " - ", " [" }, StringSplitOptions.None)[0].Trim();
                            if (RecoveryPlan.SafeLocation(city)) s.City = city;
                        }
                    }
                    else if (value == "Connecting" || value.StartsWith("Connecting: ", StringComparison.Ordinal))
                        s.Tunnel = Tunnel.Connecting;
                    else if (value == "Disconnecting")
                        s.Tunnel = Tunnel.Disconnecting;
                    else if (value == "Disconnected" || value.StartsWith("Disconnected due to ", StringComparison.Ordinal) || value.StartsWith("Error: ", StringComparison.Ordinal))
                    {
                        s.Tunnel = Tunnel.Disconnected;
                        s.ActionRequired = value.Contains("key limit") || value.Contains("out of data") || value.Contains("account has been disabled");
                    }
                    recognizedConnect = s.Tunnel != Tunnel.Unknown;
                }
            }
            // Logged-out and Logging-in status legitimately omit the connection field.
            s.Valid = loginFields == 1 && recognizedLogin && internetFields == 1 && recognizedInternet &&
                ((!s.LoggedIn && connectFields == 0) || (connectFields == 1 && recognizedConnect));
        }
    }
}
