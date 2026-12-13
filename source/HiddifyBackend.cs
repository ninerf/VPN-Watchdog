using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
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
        string savedProxyOverride = "";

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

        public bool LastReadYieldedManagedCore { get; private set; }

        public int ActiveMixedPort
        {
            get { return ManagedCoreActive ? managedMixedPort : 0; }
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
            return ClaudeGuard.IsProcessRunningInSession("Hiddify", Path.Combine(InstallDir, "Hiddify.exe"));
        }

        public bool GuiEngineRunning()
        {
            if (!Installed) return false;
            return ClaudeGuard.IsProcessRunningInSession("HiddifyCoreEngine", Path.Combine(InstallDir, "HiddifyCoreEngine.exe"));
        }

        public Snapshot Read(WatchdogConfig cfg)
        {
            LastReadYieldedManagedCore = false;
            Snapshot s = new Snapshot { Backend = VpnBackendKind.Hiddify, Installed = Installed };
            if (!s.Installed) return s;

            s.AppRunning = AppRunning();
            bool guiEngine = GuiEngineRunning();
            bool managed = ManagedCoreActive;

            if (managed && cfg.HiddifyControl == HiddifyControlMode.Gui)
            {
                StopManagedCore();
                managed = false;
            }
            else if (managed && cfg.HiddifyControl == HiddifyControlMode.Auto && guiEngine)
            {
                HiddifyConfigInfo guiEp = ResolveGuiEndpoint(cfg);
                if (guiEp.Ok && guiEp.ClashPort > 0 &&
                    !string.IsNullOrEmpty(HiddifyClient.GetVersion(guiEp.ClashHost, guiEp.ClashPort, guiEp.ClashSecret, 800)) &&
                    HiddifyClient.IsProxyWired(guiEp.HasTun, guiEp.MixedPort))
                {
                    StopManagedCore();
                    managed = false;
                    LastReadYieldedManagedCore = true;
                }
            }

            s.ManagedCoreActive = managed;
            s.ServiceRunning = managed || guiEngine;
            s.Internet = NetworkInterface.GetIsNetworkAvailable();

            HiddifyConfigInfo endpoint = ResolveActiveEndpoint(cfg, managed, guiEngine, s);
            if (endpoint.Ok)
            {
                s.ActiveMixedPort = endpoint.HasTun ? 0 : endpoint.MixedPort;
                s.ProxyWired = HiddifyClient.IsProxyWired(endpoint.HasTun, endpoint.MixedPort);
            }
            if (!s.ServiceRunning || !endpoint.Ok || endpoint.ClashPort <= 0)
            {
                s.Tunnel = Tunnel.Disconnected;
                s.Valid = true;
                return s;
            }

            string ver = HiddifyClient.GetVersion(endpoint.ClashHost, endpoint.ClashPort, endpoint.ClashSecret, 1500);
            if (string.IsNullOrEmpty(ver))
            {
                s.Tunnel = Tunnel.Disconnected;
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
                delayMs = HiddifyClient.ProbeViaProxyWithFallback("127.0.0.1", endpoint.MixedPort, cfg.TestUrl, 4500);
            else if (!string.IsNullOrEmpty(s.PinnedNode) && !s.RotatingGroupActive)
                delayMs = HiddifyClient.TestNodeDelay(endpoint.ClashHost, endpoint.ClashPort, endpoint.ClashSecret, s.PinnedNode, cfg.TestUrl, 3500);
            else
                delayMs = HiddifyClient.ProbeDirectThroughTunWithFallback(cfg.TestUrl, 4500);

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

        public bool IsGuiHealthy(WatchdogConfig cfg)
        {
            if (!Installed || cfg == null || !GuiEngineRunning()) return false;
            HiddifyConfigInfo guiEp = ResolveGuiEndpoint(cfg);
            if (!guiEp.Ok || guiEp.ClashPort <= 0) return false;
            if (string.IsNullOrEmpty(HiddifyClient.GetVersion(guiEp.ClashHost, guiEp.ClashPort, guiEp.ClashSecret, 1000)))
                return false;
            if (!HiddifyClient.IsProxyWired(guiEp.HasTun, guiEp.MixedPort)) return false;
            int d = (!guiEp.HasTun && guiEp.MixedPort > 0)
                ? HiddifyClient.ProbeViaProxyWithFallback("127.0.0.1", guiEp.MixedPort, cfg.TestUrl, 4000)
                : HiddifyClient.ProbeDirectThroughTunWithFallback(cfg.TestUrl, 4000);
            return d > 0;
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

            string previousSelect = proxies.SelectNow;

            if (string.IsNullOrEmpty(excludeNode) && !string.IsNullOrEmpty(proxies.RotatingGroupCurrentNode))
            {
                string curNode = proxies.RotatingGroupCurrentNode;
                int curDelay = HiddifyClient.TestNodeDelay(ep.ClashHost, ep.ClashPort, ep.ClashSecret, curNode, cfg.TestUrl, 3000);
                if (curDelay > 0 && curDelay <= cfg.MaxHealthyDelayMs &&
                    HiddifyClient.SelectOutbound(ep.ClashHost, ep.ClashPort, ep.ClashSecret, "select", curNode, 2000) &&
                    VerifyE2eOrRollback(ep, cfg.TestUrl, previousSelect))
                {
                    selectedNode = curNode;
                    selectedDelay = curDelay;
                    return true;
                }
            }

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
            for (int offset = 0; offset < candidates.Count; offset += 3)
            {
                int count = Math.Min(3, candidates.Count - offset);
                Task<int>[] tasks = new Task<int>[count];
                for (int j = 0; j < count; j++)
                {
                    string nodeName = candidates[offset + j];
                    tasks[j] = Task.Run(() => HiddifyClient.TestNodeDelay(ep.ClashHost, ep.ClashPort, ep.ClashSecret, nodeName, cfg.TestUrl, 2500));
                }
                Task.WaitAll(tasks, 3500);
                for (int j = 0; j < count; j++)
                {
                    int d = tasks[j].IsCompleted ? tasks[j].Result : -1;
                    if (d > 0 && d <= cfg.MaxHealthyDelayMs && d < bestDelay)
                    {
                        bestDelay = d;
                        best = candidates[offset + j];
                    }
                }
                if (!string.IsNullOrEmpty(best) && bestDelay <= 600) break;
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
            if (!VerifyE2eOrRollback(ep, cfg.TestUrl, previousSelect)) return false;

            selectedNode = best;
            selectedDelay = bestDelay;
            return true;
        }

        static bool VerifyE2eOrRollback(HiddifyConfigInfo ep, string testUrl, string previousSelect)
        {
            if (ep.HasTun || ep.MixedPort <= 0) return true;
            Thread.Sleep(250);
            int e2e = HiddifyClient.ProbeViaProxyWithFallback("127.0.0.1", ep.MixedPort, testUrl, 4500);
            if (e2e > 0) return true;
            if (!string.IsNullOrEmpty(previousSelect))
                HiddifyClient.SelectOutbound(ep.ClashHost, ep.ClashPort, ep.ClashSecret, "select", previousSelect, 2000);
            return false;
        }

        public bool StartManagedCore(WatchdogConfig cfg, string configPath, string profileId, string presetName, string preferredNode)
        {
            if (!Installed || string.IsNullOrEmpty(configPath)) return false;
            string coreExe = Path.Combine(InstallDir, "HiddifyCore.exe");
            if (!File.Exists(coreExe)) return false;

            int pMix = PickManagedPort(cfg.HiddifyManagedMixedPort, cfg.HiddifyMixedPort);
            int pWeb = PickManagedPort(cfg.HiddifyManagedClashPort, cfg.HiddifyClashPort);
            if (pWeb == pMix) pWeb = PickManagedPort(pMix + 1, cfg.HiddifyClashPort);
            if (pMix <= 0 || pWeb <= 0) return false;

            string secret = HiddifyOptimizer.GenerateSecret(16);
            HiddifyPreset preset = HiddifyOptimizer.FindPreset(presetName);
            Directory.CreateDirectory(Path.Combine(managedDataDir, "data"));
            string managedJson = Path.Combine(managedDataDir, "managed.json");
            string stagedJson = Path.Combine(managedDataDir, "managed.next.json");
            string extraFlags = (cfg.HiddifyService == HiddifyServiceMode.Tun ? "--tun" : "--system-proxy") +
                                (string.IsNullOrWhiteSpace(preset.Args) ? "" : " " + preset.Args);
            if (!HiddifyOptimizer.BuildSingBoxConfig(coreExe, configPath, pMix, pWeb, secret, extraFlags, stagedJson))
            {
                try { if (File.Exists(stagedJson)) File.Delete(stagedJson); } catch { }
                return false;
            }

            bool wasActive = ManagedCoreActive;
            string capturedOverride = (!wasActive && cfg.HiddifyService != HiddifyServiceMode.Tun)
                ? ReadCurrentProxyOverride()
                : savedProxyOverride;

            if (wasActive) StopManagedCore();
            try
            {
                if (File.Exists(managedJson)) File.Delete(managedJson);
                File.Move(stagedJson, managedJson);
            }
            catch
            {
                try { if (File.Exists(stagedJson)) File.Delete(stagedJson); } catch { }
                return false;
            }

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
                savedProxyOverride = capturedOverride ?? "";

                if (!managedHasTun && !string.IsNullOrEmpty(savedProxyOverride))
                    PreserveProxyOverride(savedProxyOverride);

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

                if (!managedHasTun && !string.IsNullOrEmpty(savedProxyOverride))
                    PreserveProxyOverride(savedProxyOverride);
                return true;
            }
            catch
            {
                job.Dispose();
                p.Dispose();
                return false;
            }
        }

        public static int PickManagedPort(int preferredManagedPort, int reservedGuiPort)
        {
            int candidate = (preferredManagedPort > 0 && preferredManagedPort <= 65535)
                ? preferredManagedPort
                : (reservedGuiPort <= 65533 ? reservedGuiPort + 2 : 12336);
            if (candidate == reservedGuiPort)
                candidate = reservedGuiPort <= 65533 ? reservedGuiPort + 2 : Math.Max(1024, reservedGuiPort - 2);

            for (int i = 0; i < 64; i++)
            {
                int p = candidate + i;
                if (p > 65535) break;
                if (p != reservedGuiPort && HiddifyOptimizer.IsPortFree(p)) return p;
            }

            int scan = Math.Min(65535, candidate + 64);
            while (scan < 65535)
            {
                int p = HiddifyOptimizer.FindFreeTcpPort(ref scan);
                if (p <= 0) break;
                if (p != reservedGuiPort) return p;
                scan++;
            }

            int fallback = 22400;
            while (fallback < 65535)
            {
                int p = HiddifyOptimizer.FindFreeTcpPort(ref fallback);
                if (p <= 0) break;
                if (p != reservedGuiPort) return p;
                fallback++;
            }
            return -1;
        }

        public void StopManagedCore()
        {
            int stoppedPort = managedMixedPort;
            bool wasTun = managedHasTun;
            string overrideToRestore = savedProxyOverride;
            if (managedJob != null) { managedJob.Dispose(); managedJob = null; }
            if (managedProcess != null) { managedProcess.Dispose(); managedProcess = null; }
            managedClashPort = 0;
            managedSecret = "";
            managedMixedPort = 0;
            managedHasTun = false;
            managedSubId = "";
            managedPreset = "";
            savedProxyOverride = "";

            if (!wasTun && stoppedPort > 0)
                ClearSystemProxyIfPortMatches(stoppedPort, overrideToRestore);
        }

        HiddifyConfigInfo ResolveGuiEndpoint(WatchdogConfig cfg)
        {
            string cfgFile = Path.Combine(DataDir, "data", "current-config.json");
            HiddifyConfigInfo info = HiddifyClient.ParseCurrentConfigFile(cfgFile);
            if (info.Ok)
            {
                if (info.ClashPort == 0) info.ClashPort = cfg.HiddifyClashPort;
                if (info.MixedPort == 0 && !info.HasTun) info.MixedPort = cfg.HiddifyMixedPort;
            }
            return info;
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
                HiddifyConfigInfo info = ResolveGuiEndpoint(cfg);
                s.ActiveSubId = HiddifyOptimizer.GetActiveGuiProfileId(DataDir, InstallDir);
                s.ActivePreset = "gui";
                return info;
            }
            return new HiddifyConfigInfo();
        }

        [DllImport("wininet.dll", SetLastError = true)]
        static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);

        public static bool ProxyServerMatchesPort(string server, int port)
        {
            return HiddifyClient.ProxyServerMatchesPort(server, port);
        }

        static string ReadCurrentProxyOverride()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings"))
                    return key != null ? (key.GetValue("ProxyOverride") as string ?? "") : "";
            }
            catch { return ""; }
        }

        static void PreserveProxyOverride(string saved)
        {
            if (string.IsNullOrEmpty(saved)) return;
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings", true))
                {
                    if (key == null) return;
                    string current = key.GetValue("ProxyOverride") as string ?? "";
                    string merged = HiddifyClient.MergeProxyOverride(current, saved);
                    if (!string.Equals(current, merged, StringComparison.Ordinal))
                    {
                        key.SetValue("ProxyOverride", merged, RegistryValueKind.String);
                        RefreshWinInetProxy();
                    }
                }
            }
            catch { }
        }

        static void ClearSystemProxyIfPortMatches(int port, string restoreOverride)
        {
            if (port <= 0) return;
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings", true))
                {
                    if (key == null) return;
                    object enabledObj = key.GetValue("ProxyEnable");
                    int enabled = enabledObj is int ? (int)enabledObj : 0;
                    if (enabled != 1) return;
                    string server = key.GetValue("ProxyServer") as string ?? "";
                    if (!ProxyServerMatchesPort(server, port)) return;
                    key.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
                    if (!string.IsNullOrEmpty(restoreOverride))
                        key.SetValue("ProxyOverride", restoreOverride, RegistryValueKind.String);
                }
                RefreshWinInetProxy();
            }
            catch { }
        }

        static void RefreshWinInetProxy()
        {
            const int INTERNET_OPTION_SETTINGS_CHANGED = 39;
            const int INTERNET_OPTION_REFRESH = 37;
            InternetSetOption(IntPtr.Zero, INTERNET_OPTION_SETTINGS_CHANGED, IntPtr.Zero, 0);
            InternetSetOption(IntPtr.Zero, INTERNET_OPTION_REFRESH, IntPtr.Zero, 0);
        }

        static string QuoteArg(string value)
        {
            if (string.IsNullOrEmpty(value)) return "\"\"";
            return "\"" + value.Replace("\"", "\\\"") + "\"";
        }
    }
}
