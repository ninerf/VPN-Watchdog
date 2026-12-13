using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.NetworkInformation;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace VpnWatchdog
{
    public sealed class HiddifyBackend
    {
        public readonly string InstallDir;
        public readonly string DataDir;
        readonly string managedDataDir;

        JobObject managedJob;
        Process managedProcess;
        string managedHost = "127.0.0.1";
        int managedClashPort;
        string managedSecret = "";
        int managedMixedPort;
        bool managedHasTun;
        string managedSubId = "";
        string managedPreset = "";

        public HiddifyBackend(string overrideInstallDir = null)
        {
            if (!string.IsNullOrWhiteSpace(overrideInstallDir))
            {
                InstallDir = Path.GetFullPath(overrideInstallDir);
            }
            else
            {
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
                                if (key != null && string.Equals(key.GetValue("DisplayName") as string, "Hiddify", StringComparison.OrdinalIgnoreCase))
                                {
                                    string loc = key.GetValue("InstallLocation") as string;
                                    if (!string.IsNullOrWhiteSpace(loc)) path = loc;
                                }
                            }
                        }
                    }
                }
                InstallDir = Path.GetFullPath(path ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Hiddify"));
            }

            DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Hiddify", "hiddify");
            managedDataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VpnWatchdog", "data", "hiddify_managed");
        }

        public bool Installed
        {
            get
            {
                try
                {
                    return Directory.Exists(InstallDir) &&
                           (File.Exists(Path.Combine(InstallDir, "HiddifyCore.exe")) ||
                            File.Exists(Path.Combine(InstallDir, "Hiddify.exe")));
                }
                catch { return false; }
            }
        }

        public bool ManagedCoreActive
        {
            get
            {
                try { return managedProcess != null && !managedProcess.HasExited; }
                catch { return false; }
            }
        }

        public bool AppRunning()
        {
            if (!Installed) return false;
            return ProcessRunningInSession("Hiddify", Path.Combine(InstallDir, "Hiddify.exe"));
        }

        public bool GuiEngineRunning()
        {
            if (!Installed) return false;
            return ProcessRunningInSession("HiddifyCoreEngine", Path.Combine(InstallDir, "HiddifyCoreEngine.exe"));
        }

        public Snapshot Read(WatchdogConfig cfg)
        {
            Snapshot s = new Snapshot { Backend = VpnBackendKind.Hiddify, Installed = Installed };
            if (!s.Installed) return s;

            s.AppRunning = AppRunning();
            bool guiEngine = GuiEngineRunning();
            bool managed = ManagedCoreActive;
            s.ManagedCoreActive = managed;
            s.ServiceRunning = managed || guiEngine;
            s.Internet = NetworkInterface.GetIsNetworkAvailable();

            HiddifyConfigInfo endpoint = ResolveActiveEndpoint(cfg, managed, guiEngine, s);
            if (!s.ServiceRunning || !endpoint.Ok || endpoint.ClashPort <= 0)
            {
                s.Tunnel = Tunnel.Disconnected;
                s.Valid = true;
                return s;
            }

            string ver = HiddifyClient.GetVersion(endpoint.ClashHost, endpoint.ClashPort, endpoint.ClashSecret, 1500);
            if (string.IsNullOrEmpty(ver))
            {
                s.Tunnel = s.ServiceRunning ? Tunnel.Connecting : Tunnel.Disconnected;
                s.Valid = true;
                return s;
            }

            ClashProxiesState proxies = HiddifyClient.GetProxies(endpoint.ClashHost, endpoint.ClashPort, endpoint.ClashSecret, 2000);
            if (!proxies.Ok)
            {
                s.Valid = false;
                s.Probe = ProbeOutcome.TransientError;
                return s;
            }

            s.Valid = true;
            s.LoggedIn = true;
            s.RotatingGroupActive = proxies.RotatingGroupActive;
            s.PinnedNode = proxies.SelectNow;

            int working = 0;
            foreach (ClashNodeInfo n in proxies.Nodes)
                if (n.LastDelayMs > 0 && n.LastDelayMs <= cfg.MaxHealthyDelayMs) working++;
            s.WorkingNodeCount = working;

            s.ProxyWired = HiddifyClient.IsProxyWired(endpoint.HasTun, endpoint.MixedPort);
            if (!s.ProxyWired)
            {
                s.Tunnel = Tunnel.Disconnected;
                return s;
            }

            int delayMs = -1;
            if (!endpoint.HasTun && endpoint.MixedPort > 0)
                delayMs = HiddifyClient.ProbeViaProxy("127.0.0.1", endpoint.MixedPort, cfg.TestUrl, 4000);
            else if (!string.IsNullOrEmpty(s.PinnedNode) && !s.RotatingGroupActive)
                delayMs = HiddifyClient.TestNodeDelay(endpoint.ClashHost, endpoint.ClashPort, endpoint.ClashSecret, s.PinnedNode, cfg.TestUrl, 3500);
            else
                delayMs = HiddifyClient.ProbeDirectThroughTun(cfg.TestUrl, 4000);

            if (delayMs > 0)
            {
                s.Tunnel = Tunnel.Connected;
                s.ActiveDelayMs = delayMs;
            }
            else
            {
                s.Tunnel = s.Internet ? Tunnel.Interference : Tunnel.Disconnected;
            }
            return s;
        }

        public bool StartGui()
        {
            if (!Installed) return false;
            string exe = Path.Combine(InstallDir, "Hiddify.exe");
            if (!File.Exists(exe)) return false;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(exe);
                psi.WorkingDirectory = InstallDir;
                psi.UseShellExecute = false;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                using (Process p = Process.Start(psi)) { }
                return true;
            }
            catch { return false; }
        }

        public bool PinBestNode(WatchdogConfig cfg, string excludeNode, out string selectedNode, out int selectedDelay)
        {
            selectedNode = "";
            selectedDelay = -1;
            Snapshot tmp = new Snapshot();
            HiddifyConfigInfo ep = ResolveActiveEndpoint(cfg, ManagedCoreActive, GuiEngineRunning(), tmp);
            if (!ep.Ok || ep.ClashPort <= 0) return false;

            ClashProxiesState proxies = HiddifyClient.GetProxies(ep.ClashHost, ep.ClashPort, ep.ClashSecret, 2000);
            if (!proxies.Ok || proxies.Nodes.Count == 0) return false;

            int limit = Math.Min(proxies.Nodes.Count, 12);
            List<string> candidates = new List<string>();
            for (int i = 0; i < limit; i++)
            {
                string node = proxies.Nodes[i].Name;
                if (!string.IsNullOrEmpty(excludeNode) && string.Equals(node, excludeNode, StringComparison.Ordinal)) continue;
                candidates.Add(node);
            }

            string best = "";
            int bestDelay = int.MaxValue;
            if (candidates.Count > 0)
            {
                Task<int>[] tasks = new Task<int>[candidates.Count];
                for (int i = 0; i < candidates.Count; i++)
                {
                    string nodeName = candidates[i];
                    tasks[i] = Task.Run(() => HiddifyClient.TestNodeDelay(ep.ClashHost, ep.ClashPort, ep.ClashSecret, nodeName, cfg.TestUrl, 2500));
                }
                Task.WaitAll(tasks, 4500);
                for (int i = 0; i < candidates.Count; i++)
                {
                    int d = tasks[i].IsCompleted ? tasks[i].Result : -1;
                    if (d > 0 && d <= cfg.MaxHealthyDelayMs && d < bestDelay)
                    {
                        bestDelay = d;
                        best = candidates[i];
                    }
                }
            }

            // Fallback to excludeNode only if no alternative exists and it actually works.
            if (string.IsNullOrEmpty(best) && !string.IsNullOrEmpty(excludeNode))
            {
                int d = HiddifyClient.TestNodeDelay(ep.ClashHost, ep.ClashPort, ep.ClashSecret, excludeNode, cfg.TestUrl, 2500);
                if (d > 0 && d <= cfg.MaxHealthyDelayMs)
                {
                    bestDelay = d;
                    best = excludeNode;
                }
            }

            if (string.IsNullOrEmpty(best)) return false;
            if (!HiddifyClient.SelectOutbound(ep.ClashHost, ep.ClashPort, ep.ClashSecret, "select", best, 2000)) return false;

            if (!ep.HasTun && ep.MixedPort > 0)
            {
                Thread.Sleep(250);
                int e2e = HiddifyClient.ProbeViaProxy("127.0.0.1", ep.MixedPort, cfg.TestUrl, 4000);
                if (e2e <= 0)
                {
                    Thread.Sleep(350);
                    e2e = HiddifyClient.ProbeViaProxy("127.0.0.1", ep.MixedPort, cfg.TestUrl, 4000);
                }
                if (e2e <= 0) return false;
            }

            selectedNode = best;
            selectedDelay = bestDelay;
            return true;
        }

        public bool StartManagedCore(WatchdogConfig cfg, string configPath, string profileId, string presetName, string preferredNode)
        {
            if (!Installed || string.IsNullOrEmpty(configPath)) return false;
            string coreExe = Path.Combine(InstallDir, "HiddifyCore.exe");
            if (!File.Exists(coreExe)) return false;

            StopManagedCore();

            int mixStart = cfg.HiddifyMixedPort;
            int clashStart = cfg.HiddifyClashPort;
            int pMix = HiddifyOptimizer.IsPortFree(mixStart) ? mixStart : HiddifyOptimizer.FindFreeTcpPort(ref mixStart);
            int pWeb = HiddifyOptimizer.IsPortFree(clashStart) ? clashStart : HiddifyOptimizer.FindFreeTcpPort(ref clashStart);
            if (pMix <= 0 || pWeb <= 0) return false;

            string secret = HiddifyOptimizer.GenerateSecret(16);
            HiddifyPreset preset = HiddifyOptimizer.FindPreset(presetName);
            Directory.CreateDirectory(Path.Combine(managedDataDir, "data"));
            string managedJson = Path.Combine(managedDataDir, "managed.json");
            string extraFlags = (cfg.HiddifyService == HiddifyServiceMode.Tun ? "--tun" : "--system-proxy") +
                                (string.IsNullOrWhiteSpace(preset.Args) ? "" : " " + preset.Args);
            if (!HiddifyOptimizer.BuildSingBoxConfig(coreExe, configPath, pMix, pWeb, secret, extraFlags, managedJson))
                return false;

            JobObject job = new JobObject();
            Process p = new Process();
            try
            {
                string srunArgs = "srun -D " + QuoteArg(managedDataDir) + " -c " + QuoteArg(managedJson);
                ProcessStartInfo psi = new ProcessStartInfo(coreExe, srunArgs);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.WorkingDirectory = InstallDir;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.EnvironmentVariables["ENABLE_DEPRECATED_LEGACY_DNS_RULE_STRATEGY"] = "true";
                p.StartInfo = psi;
                p.OutputDataReceived += (s, e) => { };
                p.ErrorDataReceived += (s, e) => { };
                if (!p.Start()) { job.Dispose(); p.Dispose(); return false; }
                job.AddProcess(p);
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();

                Stopwatch sw = Stopwatch.StartNew();
                bool ready = false;
                while (sw.ElapsedMilliseconds < 6000)
                {
                    if (p.HasExited) break;
                    if (!string.IsNullOrEmpty(HiddifyClient.GetVersion("127.0.0.1", pWeb, secret, 500)))
                    {
                        ready = true;
                        break;
                    }
                    Thread.Sleep(200);
                }
                if (!ready)
                {
                    job.Dispose();
                    p.Dispose();
                    return false;
                }

                managedJob = job;
                managedProcess = p;
                managedHost = "127.0.0.1";
                managedClashPort = pWeb;
                managedSecret = secret;
                managedMixedPort = pMix;
                managedHasTun = cfg.HiddifyService == HiddifyServiceMode.Tun;
                managedSubId = profileId ?? "";
                managedPreset = preset.Name;

                if (!string.IsNullOrEmpty(preferredNode))
                {
                    int d = HiddifyClient.TestNodeDelay(managedHost, managedClashPort, managedSecret, preferredNode, cfg.TestUrl, 3500);
                    if (d > 0 && d <= cfg.MaxHealthyDelayMs)
                        HiddifyClient.SelectOutbound(managedHost, managedClashPort, managedSecret, "select", preferredNode, 2000);
                    else
                    {
                        string chosen; int chosenDelay;
                        PinBestNode(cfg, null, out chosen, out chosenDelay);
                    }
                }
                else
                {
                    string chosen; int chosenDelay;
                    PinBestNode(cfg, null, out chosen, out chosenDelay);
                }
                return true;
            }
            catch
            {
                job.Dispose();
                p.Dispose();
                return false;
            }
        }

        public void StopManagedCore()
        {
            if (managedJob != null) { managedJob.Dispose(); managedJob = null; }
            if (managedProcess != null) { managedProcess.Dispose(); managedProcess = null; }
            managedClashPort = 0;
            managedSecret = "";
            managedMixedPort = 0;
            managedHasTun = false;
            managedSubId = "";
            managedPreset = "";
        }

        HiddifyConfigInfo ResolveActiveEndpoint(WatchdogConfig cfg, bool managed, bool guiEngine, Snapshot s)
        {
            if (managed && cfg.HiddifyControl != HiddifyControlMode.Gui)
            {
                s.ActiveSubId = managedSubId;
                s.ActivePreset = managedPreset;
                return new HiddifyConfigInfo
                {
                    Ok = true,
                    ClashHost = managedHost,
                    ClashPort = managedClashPort,
                    ClashSecret = managedSecret,
                    MixedPort = managedMixedPort,
                    HasTun = managedHasTun
                };
            }
            if (guiEngine)
            {
                string cfgFile = Path.Combine(DataDir, "data", "current-config.json");
                HiddifyConfigInfo info = HiddifyClient.ParseCurrentConfigFile(cfgFile);
                if (info.Ok)
                {
                    if (info.ClashPort == 0) info.ClashPort = cfg.HiddifyClashPort;
                    if (info.MixedPort == 0 && !info.HasTun) info.MixedPort = cfg.HiddifyMixedPort;
                }
                s.ActiveSubId = HiddifyOptimizer.GetActiveGuiProfileId(DataDir, InstallDir);
                s.ActivePreset = "gui";
                return info;
            }
            return new HiddifyConfigInfo();
        }

        static bool ProcessRunningInSession(string name, string expectedExe)
        {
            int session = Process.GetCurrentProcess().SessionId;
            foreach (Process p in Process.GetProcessesByName(name))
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

        static string QuoteArg(string value)
        {
            if (string.IsNullOrEmpty(value)) return "\"\"";
            return "\"" + value.Replace("\"", "\\\"") + "\"";
        }
    }
}
