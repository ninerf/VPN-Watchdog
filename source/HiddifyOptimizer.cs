using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace VpnWatchdog
{
    public static class HiddifyOptimizer
    {
        public static readonly HiddifyPreset[] AllPresets = new[]
        {
            new HiddifyPreset("direct", "", 0),
            new HiddifyPreset("fragment-fast", "--fragment --fragment-size 10-30 --fragment-sleep 2-5", 15),
            new HiddifyPreset("fragment-deep", "--fragment --fragment-size 2-6 --fragment-sleep 2-8 --mixed-sni-case", 30),
            new HiddifyPreset("fragment-padding", "--fragment --fragment-size 5-20 --fragment-sleep 2-8 --padding --padding-size 1000-1500 --mixed-sni-case", 45),
            new HiddifyPreset("doh-fragment", "--dns-remote https://1.1.1.1/dns-query --dns-direct 1.1.1.1 --fragment --fragment-size 10-30 --fragment-sleep 2-8", 35)
        };

        public static HiddifyPreset FindPreset(string name)
        {
            foreach (HiddifyPreset p in AllPresets)
                if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) return p;
            return AllPresets[0];
        }

        public static int ScoreCandidate(int workingNodes, int bestDelayMs, int presetPenalty, bool overQuota, int maxHealthyDelayMs)
        {
            if (workingNodes <= 0 || bestDelayMs <= 0 || bestDelayMs > maxHealthyDelayMs) return int.MaxValue;
            int nodeBonus = Math.Min(workingNodes, 10) * 15;
            int quotaPenalty = overQuota ? 5000 : 0;
            return bestDelayMs + presetPenalty - nodeBonus + quotaPenalty;
        }

        public static string SubsCacheDir(string dataDir)
        {
            return string.IsNullOrEmpty(dataDir) ? "" : Path.Combine(dataDir, "subs");
        }

        static string SanitizeFileId(string id)
        {
            if (string.IsNullOrEmpty(id)) return "sub";
            StringBuilder sb = new StringBuilder(id.Length);
            foreach (char ch in id)
            {
                if (char.IsLetterOrDigit(ch) || ch == '-' || ch == '_') sb.Append(ch);
                else sb.Append('_');
            }
            return sb.Length > 0 ? sb.ToString() : "sub";
        }

        public static List<HiddifyProfileInfo> DiscoverProfiles(string hiddifyDataDir, string hiddifyInstallDir, WatchdogConfig cfg, string subsCacheDir = null)
        {
            List<HiddifyProfileInfo> list = new List<HiddifyProfileInfo>();
            HashSet<string> seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (cfg == null || cfg.AutoDiscoverProfiles)
            {
                string dbPath = string.IsNullOrEmpty(hiddifyDataDir) ? "" : Path.Combine(hiddifyDataDir, "db.sqlite");
                if (!string.IsNullOrEmpty(dbPath) && File.Exists(dbPath))
                {
                    foreach (HiddifyProfileInfo row in ReadProfilesFromSqlite(dbPath, hiddifyDataDir, hiddifyInstallDir))
                    {
                        if (seenIds.Add(row.Id)) list.Add(row);
                    }
                }

                string configsDir = string.IsNullOrEmpty(hiddifyDataDir) ? "" : Path.Combine(hiddifyDataDir, "configs");
                if (!string.IsNullOrEmpty(configsDir) && Directory.Exists(configsDir))
                {
                    try
                    {
                        foreach (string file in Directory.GetFiles(configsDir, "*.json"))
                        {
                            string fn = Path.GetFileName(file);
                            if (fn.EndsWith(".tmp.json", StringComparison.OrdinalIgnoreCase)) continue;
                            string id = Path.GetFileNameWithoutExtension(file);
                            if (seenIds.Add(id))
                            {
                                list.Add(new HiddifyProfileInfo
                                {
                                    Id = id,
                                    Name = id,
                                    ConfigPath = file
                                });
                            }
                        }
                    }
                    catch { }
                }
            }

            if (cfg != null)
            {
                for (int i = 0; i < cfg.ExtraSubs.Count; i++)
                {
                    string sub = cfg.ExtraSubs[i];
                    if (string.IsNullOrWhiteSpace(sub)) continue;
                    string id = "extra-" + (i + 1).ToString(CultureInfo.InvariantCulture);
                    bool isUrl = sub.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                                 sub.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
                    list.Add(new HiddifyProfileInfo
                    {
                        Id = id,
                        Name = id,
                        ConfigPath = isUrl ? "" : sub,
                        Url = isUrl ? sub : ""
                    });
                }
            }

            if (!string.IsNullOrEmpty(subsCacheDir))
            {
                foreach (HiddifyProfileInfo p in list)
                {
                    try
                    {
                        string cachedJson = Path.Combine(subsCacheDir, SanitizeFileId(p.Id) + ".json");
                        if (!File.Exists(cachedJson) || new FileInfo(cachedJson).Length <= 10) continue;
                        if (string.IsNullOrEmpty(p.ConfigPath) ||
                            !File.Exists(p.ConfigPath) ||
                            File.GetLastWriteTimeUtc(cachedJson) >= File.GetLastWriteTimeUtc(p.ConfigPath))
                        {
                            p.ConfigPath = cachedJson;
                        }
                    }
                    catch { }
                }
            }

            return list;
        }

        public static string GetActiveGuiProfileId(string hiddifyDataDir, string hiddifyInstallDir)
        {
            if (string.IsNullOrEmpty(hiddifyDataDir)) return "";
            string dbPath = Path.Combine(hiddifyDataDir, "db.sqlite");
            if (!File.Exists(dbPath)) return "";
            foreach (HiddifyProfileInfo p in ReadProfilesFromSqlite(dbPath, hiddifyDataDir, hiddifyInstallDir))
                if (p.Active) return p.Id;
            return "";
        }

        public static int RefreshAllSubscriptions(
            string hiddifyInstallDir,
            string hiddifyDataDir,
            WatchdogConfig cfg,
            string subsCacheDir,
            int activeProxyPort,
            DiagnosticLog log,
            CancellationToken cancel)
        {
            if (string.IsNullOrEmpty(hiddifyInstallDir) || cfg == null || string.IsNullOrEmpty(subsCacheDir)) return 0;
            string coreExe = Path.Combine(hiddifyInstallDir, "HiddifyCore.exe");
            if (!File.Exists(coreExe)) return 0;

            List<HiddifyProfileInfo> profiles = DiscoverProfiles(hiddifyDataDir, hiddifyInstallDir, cfg, null);
            int refreshed = 0;
            foreach (HiddifyProfileInfo p in profiles)
            {
                if (cancel.IsCancellationRequested) break;
                if (string.IsNullOrEmpty(p.Url)) continue;
                if (RefreshProfileSubscription(coreExe, p, subsCacheDir, cfg.SubUpdateRetries, cfg.SubUpdateRetryDelayMs, activeProxyPort, log, cancel))
                    refreshed++;
            }
            return refreshed;
        }

        public static bool RefreshProfileSubscription(
            string coreExe,
            HiddifyProfileInfo profile,
            string subsCacheDir,
            int retries,
            int retryDelayMs,
            int activeProxyPort,
            DiagnosticLog log,
            CancellationToken cancel)
        {
            if (string.IsNullOrEmpty(coreExe) || !File.Exists(coreExe) || profile == null ||
                string.IsNullOrEmpty(profile.Url) || string.IsNullOrEmpty(subsCacheDir))
                return false;

            if (!profile.Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !profile.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return false;

            try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; } catch { }

            int maxAttempts = Math.Max(1, retries);
            int delayMs = Math.Max(0, retryDelayMs);
            string safeId = SanitizeFileId(profile.Id);
            string destJson = Path.Combine(subsCacheDir, safeId + ".json");

            try { Directory.CreateDirectory(subsCacheDir); }
            catch { return false; }

            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                if (cancel.IsCancellationRequested) break;
                string token = Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                string tmpRaw = Path.Combine(Path.GetTempPath(), "VpnWatchdogSub-" + token + ".txt");
                string tmpJson = Path.Combine(subsCacheDir, safeId + "." + token + ".tmp.json");
                try
                {
                    HttpWebRequest req = (HttpWebRequest)WebRequest.Create(profile.Url);
                    req.Method = "GET";
                    req.UserAgent = "HiddifyNext/5.9.15";
                    req.KeepAlive = false;
                    req.AllowAutoRedirect = true;
                    req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
                    req.Timeout = 8000;
                    req.ReadWriteTimeout = 8000;
                    req.Proxy = (attempt == 1 && activeProxyPort > 0) ? new WebProxy("127.0.0.1", activeProxyPort) : null;

                    using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                    {
                        int code = (int)resp.StatusCode;
                        if (code >= 200 && code < 300)
                        {
                            using (Stream rs = resp.GetResponseStream())
                            using (FileStream fs = File.Create(tmpRaw))
                            {
                                if (rs != null)
                                {
                                    byte[] buf = new byte[16384];
                                    long total = 0;
                                    int n;
                                    while ((n = rs.Read(buf, 0, buf.Length)) > 0)
                                    {
                                        total += n;
                                        if (total > 8 * 1024 * 1024) throw new InvalidOperationException("Subscription payload too large");
                                        fs.Write(buf, 0, n);
                                    }
                                }
                            }
                        }
                    }

                    if (File.Exists(tmpRaw) && new FileInfo(tmpRaw).Length > 0 &&
                        ParseSubscriptionFile(coreExe, tmpRaw, tmpJson) &&
                        new FileInfo(tmpJson).Length > 10)
                    {
                        if (File.Exists(destJson)) File.Delete(destJson);
                        File.Move(tmpJson, destJson);
                        if (log != null) log.Write("Refreshed Hiddify sub cache: profile=" + profile.Id + " attempt=" + attempt + " ok=true");
                        return true;
                    }
                }
                catch { }
                finally
                {
                    try { if (File.Exists(tmpRaw)) File.Delete(tmpRaw); } catch { }
                    try { if (File.Exists(tmpJson)) File.Delete(tmpJson); } catch { }
                }

                if (attempt < maxAttempts && delayMs > 0)
                {
                    try { cancel.WaitHandle.WaitOne(delayMs); } catch { break; }
                }
            }

            if (log != null) log.Write("Refreshed Hiddify sub cache: profile=" + profile.Id + " attempts=" + maxAttempts + " ok=false");
            return false;
        }

        public static List<HiddifyCandidateResult> ProbeAllCandidates(
            string hiddifyInstallDir,
            string hiddifyDataDir,
            WatchdogConfig cfg,
            DiagnosticLog log,
            CancellationToken cancel,
            bool refreshSubsFirst = false,
            int activeProxyPort = 0,
            string subsCacheDir = null,
            bool stopOnFirstHealthy = false,
            string preferredProfileId = null,
            string preferredPresetName = null)
        {
            List<HiddifyCandidateResult> results = new List<HiddifyCandidateResult>();
            if (string.IsNullOrEmpty(hiddifyInstallDir) || cfg == null) return results;
            string coreExe = Path.Combine(hiddifyInstallDir, "HiddifyCore.exe");
            if (!File.Exists(coreExe)) return results;

            if (refreshSubsFirst && !string.IsNullOrEmpty(subsCacheDir))
                RefreshAllSubscriptions(hiddifyInstallDir, hiddifyDataDir, cfg, subsCacheDir, activeProxyPort, log, cancel);

            List<HiddifyProfileInfo> profiles = DiscoverProfiles(hiddifyDataDir, hiddifyInstallDir, cfg, subsCacheDir);
            if (!string.IsNullOrEmpty(preferredProfileId))
            {
                int prefIdx = profiles.FindIndex(p => string.Equals(p.Id, preferredProfileId, StringComparison.OrdinalIgnoreCase));
                if (prefIdx > 0)
                {
                    HiddifyProfileInfo prefProf = profiles[prefIdx];
                    profiles.RemoveAt(prefIdx);
                    profiles.Insert(0, prefProf);
                }
            }

            List<HiddifyPreset> orderedPresets = new List<HiddifyPreset>();
            if (!string.IsNullOrEmpty(preferredPresetName))
            {
                foreach (HiddifyPreset p in AllPresets)
                {
                    if (cfg.PresetEnabled(p.Name) && string.Equals(p.Name, preferredPresetName, StringComparison.OrdinalIgnoreCase))
                        orderedPresets.Add(p);
                }
            }
            foreach (HiddifyPreset p in AllPresets)
            {
                if (cfg.PresetEnabled(p.Name) && !orderedPresets.Contains(p))
                    orderedPresets.Add(p);
            }

            int nextPort = 22410;
            bool foundHealthy = false;

            foreach (HiddifyProfileInfo prof in profiles)
            {
                if (cancel.IsCancellationRequested || foundHealthy) break;
                string configTarget = !string.IsNullOrEmpty(prof.ConfigPath) && File.Exists(prof.ConfigPath)
                    ? prof.ConfigPath
                    : prof.Url;
                if (string.IsNullOrEmpty(configTarget)) continue;

                foreach (HiddifyPreset preset in orderedPresets)
                {
                    if (cancel.IsCancellationRequested) break;

                    HiddifyCandidateResult r = ProbeOneCandidate(coreExe, prof, configTarget, preset, cfg, ref nextPort, cancel);
                    results.Add(r);
                    if (log != null)
                    {
                        log.Write(r.Score < int.MaxValue
                            ? "Probe ok: profile=" + prof.Id + " preset=" + preset.Name + " delayMs=" + r.DelayMs + " nodes=" + r.WorkingNodes
                            : "Probe failed: profile=" + prof.Id + " preset=" + preset.Name);
                    }
                    if (stopOnFirstHealthy && r.Score < int.MaxValue)
                    {
                        foundHealthy = true;
                        break;
                    }
                }
            }

            results.Sort((a, b) => a.Score.CompareTo(b.Score));
            return results;
        }

        public static bool ParseSubscriptionFile(string coreExe, string rawFilePath, string outJsonPath)
        {
            if (string.IsNullOrEmpty(coreExe) || string.IsNullOrEmpty(rawFilePath) || string.IsNullOrEmpty(outJsonPath))
                return false;
            try
            {
                string outDir = Path.GetDirectoryName(outJsonPath);
                if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
                string args = "parse " + QuoteArg(rawFilePath) + " -o " + QuoteArg(outJsonPath);
                return RunCoreTool(coreExe, args, 15000) && File.Exists(outJsonPath);
            }
            catch { return false; }
        }

        public static bool BuildSingBoxConfig(
            string coreExe,
            string configTarget,
            int mixedPort,
            int clashPort,
            string secret,
            string extraFlags,
            string outJsonPath)
        {
            if (string.IsNullOrEmpty(coreExe) || string.IsNullOrEmpty(configTarget) || string.IsNullOrEmpty(outJsonPath))
                return false;
            try
            {
                StringBuilder args = new StringBuilder();
                args.Append("build -c ").Append(QuoteArg(configTarget))
                    .Append(" --in-proxy-port ").Append(mixedPort.ToString(CultureInfo.InvariantCulture))
                    .Append(" --web-port ").Append(clashPort.ToString(CultureInfo.InvariantCulture))
                    .Append(" --web-secret ").Append(QuoteArg(secret))
                    .Append(" --log-level warn");
                if (!string.IsNullOrWhiteSpace(extraFlags))
                    args.Append(' ').Append(extraFlags.Trim());
                args.Append(" -o ").Append(QuoteArg(outJsonPath));

                return RunCoreTool(coreExe, args.ToString(), 15000) && File.Exists(outJsonPath);
            }
            catch { return false; }
        }

        static bool RunCoreTool(string coreExe, string arguments, int timeoutMs)
        {
            ProcessStartInfo psi = new ProcessStartInfo(coreExe, arguments);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.WorkingDirectory = Path.GetDirectoryName(coreExe);
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;

            using (Process p = new Process())
            {
                p.StartInfo = psi;
                p.OutputDataReceived += (s, e) => { };
                p.ErrorDataReceived += (s, e) => { };
                if (!p.Start()) return false;
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                if (!p.WaitForExit(timeoutMs))
                {
                    try { p.Kill(); p.WaitForExit(2000); } catch { }
                    return false;
                }
                p.WaitForExit();
                return p.ExitCode == 0;
            }
        }

        static HiddifyCandidateResult ProbeOneCandidate(
            string coreExe,
            HiddifyProfileInfo prof,
            string configTarget,
            HiddifyPreset preset,
            WatchdogConfig cfg,
            ref int nextPort,
            CancellationToken cancel)
        {
            HiddifyCandidateResult res = new HiddifyCandidateResult
            {
                ProfileId = prof.Id,
                ProfileName = prof.Name,
                ConfigPath = prof.ConfigPath,
                PresetName = preset.Name,
                OverQuota = prof.OverQuota,
                UpdatedUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
            };

            int mixedPort = FindFreeTcpPort(ref nextPort);
            int clashPort = FindFreeTcpPort(ref nextPort);
            if (mixedPort <= 0 || clashPort <= 0) return res;

            string secret = GenerateSecret(16);
            string probeDir = Path.Combine(Path.GetTempPath(), "VpnWatchdogProbe-" + Process.GetCurrentProcess().Id + "-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(Path.Combine(probeDir, "data"));
            string builtJson = Path.Combine(probeDir, "built.json");

            try
            {
                if (!BuildSingBoxConfig(coreExe, configTarget, mixedPort, clashPort, secret, preset.Args, builtJson))
                    return res;

                JobObject job = new JobObject();
                Process p = new Process();
                try
                {
                    string srunArgs = "srun -D " + QuoteArg(probeDir) + " -c " + QuoteArg(builtJson);
                    ProcessStartInfo psi = new ProcessStartInfo(coreExe, srunArgs);
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                    psi.WorkingDirectory = Path.GetDirectoryName(coreExe);
                    psi.RedirectStandardOutput = true;
                    psi.RedirectStandardError = true;
                    psi.EnvironmentVariables["ENABLE_DEPRECATED_LEGACY_DNS_RULE_STRATEGY"] = "true";

                    p.StartInfo = psi;
                    p.OutputDataReceived += (s, e) => { };
                    p.ErrorDataReceived += (s, e) => { };
                    if (!p.Start()) return res;
                    job.AddProcess(p);
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();

                    Stopwatch sw = Stopwatch.StartNew();
                    bool ready = false;
                    while (sw.ElapsedMilliseconds < 6000 && !cancel.IsCancellationRequested)
                    {
                        if (p.HasExited) break;
                        string ver = HiddifyClient.GetVersion("127.0.0.1", clashPort, secret, 500);
                        if (!string.IsNullOrEmpty(ver)) { ready = true; break; }
                        Thread.Sleep(200);
                    }
                    if (!ready || cancel.IsCancellationRequested) return res;

                    ClashProxiesState proxies = HiddifyClient.GetProxies("127.0.0.1", clashPort, secret, 2000);
                    if (!proxies.Ok || proxies.Nodes.Count == 0) return res;

                    int limit = Math.Min(proxies.Nodes.Count, 8);
                    string bestNode = "";
                    int bestDelay = int.MaxValue;
                    int working = 0;
                    for (int offset = 0; offset < limit && !cancel.IsCancellationRequested; offset += 2)
                    {
                        int count = Math.Min(2, limit - offset);
                        Task<int>[] delayTasks = new Task<int>[count];
                        for (int j = 0; j < count; j++)
                        {
                            string nodeName = proxies.Nodes[offset + j].Name;
                            delayTasks[j] = Task.Run(() =>
                                cancel.IsCancellationRequested
                                    ? -1
                                    : HiddifyClient.TestNodeDelay("127.0.0.1", clashPort, secret, nodeName, cfg.TestUrl, 2500));
                        }
                        Task.WaitAll(delayTasks, 3500);

                        for (int j = 0; j < count; j++)
                        {
                            int d = delayTasks[j].IsCompleted ? delayTasks[j].Result : -1;
                            if (d > 0 && d <= cfg.MaxHealthyDelayMs)
                            {
                                working++;
                                if (d < bestDelay)
                                {
                                    bestDelay = d;
                                    bestNode = proxies.Nodes[offset + j].Name;
                                }
                            }
                        }
                        if (working >= 2 && bestDelay <= 500) break;
                    }

                    if (working > 0 && !string.IsNullOrEmpty(bestNode))
                    {
                        HiddifyClient.SelectOutbound("127.0.0.1", clashPort, secret, "select", bestNode, 2000);
                        int e2e = HiddifyClient.ProbeViaProxyWithFallback("127.0.0.1", mixedPort, cfg.TestUrl, 4500);
                        if (e2e > 0)
                        {
                            res.BestNode = bestNode;
                            res.DelayMs = bestDelay;
                            res.WorkingNodes = working;
                            res.Score = ScoreCandidate(working, bestDelay, preset.Penalty, prof.OverQuota, cfg.MaxHealthyDelayMs);
                        }
                    }
                }
                finally
                {
                    job.Dispose();
                    try { if (!p.HasExited) p.WaitForExit(1500); } catch { }
                    p.Dispose();
                }
            }
            catch { }
            finally
            {
                for (int attempt = 0; attempt < 5; attempt++)
                {
                    try
                    {
                        if (!Directory.Exists(probeDir)) break;
                        Directory.Delete(probeDir, true);
                        break;
                    }
                    catch { Thread.Sleep(50); }
                }
            }
            return res;
        }

        public static void SaveCache(string cachePath, List<HiddifyCandidateResult> ranked)
        {
            if (string.IsNullOrEmpty(cachePath) || ranked == null) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(cachePath));
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("# VpnWatchdog ranked Hiddify candidates (no URLs, secrets, or IPs)");
                for (int i = 0; i < ranked.Count; i++)
                {
                    HiddifyCandidateResult c = ranked[i];
                    sb.AppendLine("[candidate_" + i.ToString(CultureInfo.InvariantCulture) + "]");
                    sb.AppendLine("ProfileId=" + c.ProfileId);
                    sb.AppendLine("ConfigPath=" + c.ConfigPath);
                    sb.AppendLine("Preset=" + c.PresetName);
                    sb.AppendLine("BestNode=" + c.BestNode);
                    sb.AppendLine("DelayMs=" + c.DelayMs.ToString(CultureInfo.InvariantCulture));
                    sb.AppendLine("WorkingNodes=" + c.WorkingNodes.ToString(CultureInfo.InvariantCulture));
                    sb.AppendLine("OverQuota=" + (c.OverQuota ? "1" : "0"));
                    sb.AppendLine("Score=" + c.Score.ToString(CultureInfo.InvariantCulture));
                    sb.AppendLine("UpdatedUtc=" + c.UpdatedUtc);
                }
                File.WriteAllText(cachePath, sb.ToString(), Encoding.UTF8);
            }
            catch { }
        }

        public static List<HiddifyCandidateResult> LoadCache(string cachePath)
        {
            List<HiddifyCandidateResult> list = new List<HiddifyCandidateResult>();
            if (string.IsNullOrEmpty(cachePath) || !File.Exists(cachePath)) return list;
            try
            {
                HiddifyCandidateResult cur = null;
                foreach (string raw in File.ReadAllLines(cachePath, Encoding.UTF8))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line[0] == '#') continue;
                    if (line.StartsWith("[candidate_", StringComparison.OrdinalIgnoreCase) && line.EndsWith("]", StringComparison.Ordinal))
                    {
                        cur = new HiddifyCandidateResult();
                        list.Add(cur);
                        continue;
                    }
                    if (cur == null) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim();
                    string v = line.Substring(eq + 1).Trim();
                    if (k == "ProfileId") cur.ProfileId = v;
                    else if (k == "ConfigPath") cur.ConfigPath = v;
                    else if (k == "Preset") cur.PresetName = v;
                    else if (k == "BestNode") cur.BestNode = v;
                    else if (k == "DelayMs") int.TryParse(v, out cur.DelayMs);
                    else if (k == "WorkingNodes") int.TryParse(v, out cur.WorkingNodes);
                    else if (k == "OverQuota") cur.OverQuota = (v == "1");
                    else if (k == "Score") int.TryParse(v, out cur.Score);
                    else if (k == "UpdatedUtc") cur.UpdatedUtc = v;
                }
                list.Sort((a, b) => a.Score.CompareTo(b.Score));
            }
            catch { }
            return list;
        }

        public static int FindFreeTcpPort(ref int startPort)
        {
            for (int p = startPort; p < 65000; p++)
            {
                if (IsPortFree(p))
                {
                    startPort = p + 1;
                    return p;
                }
            }
            return -1;
        }

        public static bool IsPortFree(int port)
        {
            if (port <= 0 || port > 65535) return false;
            try
            {
                TcpListener l = new TcpListener(IPAddress.Loopback, port);
                l.Start();
                l.Stop();
                return true;
            }
            catch { return false; }
        }

        public static string GenerateSecret(int len)
        {
            const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
            byte[] buf = new byte[len];
            using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider()) rng.GetBytes(buf);
            char[] outChars = new char[len];
            for (int i = 0; i < len; i++) outChars[i] = chars[buf[i] % chars.Length];
            return new string(outChars);
        }

        static string QuoteArg(string value)
        {
            if (string.IsNullOrEmpty(value)) return "\"\"";
            return "\"" + value.Replace("\"", "\\\"") + "\"";
        }

        // Dynamic native SQLite reader via Hiddify's shipped sqlite3.dll / e_sqlite3.dll
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr LoadLibraryW(string lpLibFileName);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate int SqliteOpenV2Fn(byte[] filename, out IntPtr db, int flags, IntPtr vfs);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate int SqliteBusyTimeoutFn(IntPtr db, int ms);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate int SqlitePrepareV2Fn(IntPtr db, byte[] sql, int nByte, out IntPtr stmt, out IntPtr tail);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate int SqliteStepFn(IntPtr stmt);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate IntPtr SqliteColumnTextFn(IntPtr stmt, int col);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate int SqliteColumnBytesFn(IntPtr stmt, int col);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate long SqliteColumnInt64Fn(IntPtr stmt, int col);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate int SqliteFinalizeFn(IntPtr stmt);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate int SqliteCloseV2Fn(IntPtr db);

        static List<HiddifyProfileInfo> ReadProfilesFromSqlite(string dbPath, string hiddifyDataDir, string hiddifyInstallDir)
        {
            List<HiddifyProfileInfo> rows = new List<HiddifyProfileInfo>();
            if (string.IsNullOrEmpty(hiddifyInstallDir)) return rows;

            IntPtr mod = IntPtr.Zero;
            foreach (string dllName in new[] { "sqlite3.dll", "e_sqlite3.dll" })
            {
                string dllPath = Path.Combine(hiddifyInstallDir, dllName);
                if (File.Exists(dllPath))
                {
                    mod = LoadLibraryW(dllPath);
                    if (mod != IntPtr.Zero) break;
                }
            }
            if (mod == IntPtr.Zero) return rows;

            try
            {
                IntPtr pOpen = GetProcAddress(mod, "sqlite3_open_v2");
                IntPtr pBusy = GetProcAddress(mod, "sqlite3_busy_timeout");
                IntPtr pPrep = GetProcAddress(mod, "sqlite3_prepare_v2");
                IntPtr pStep = GetProcAddress(mod, "sqlite3_step");
                IntPtr pText = GetProcAddress(mod, "sqlite3_column_text");
                IntPtr pBytes = GetProcAddress(mod, "sqlite3_column_bytes");
                IntPtr pInt64 = GetProcAddress(mod, "sqlite3_column_int64");
                IntPtr pFin = GetProcAddress(mod, "sqlite3_finalize");
                IntPtr pClose = GetProcAddress(mod, "sqlite3_close_v2");
                if (pOpen == IntPtr.Zero || pPrep == IntPtr.Zero || pStep == IntPtr.Zero || pText == IntPtr.Zero || pBytes == IntPtr.Zero || pInt64 == IntPtr.Zero || pFin == IntPtr.Zero || pClose == IntPtr.Zero)
                    return rows;

                SqliteOpenV2Fn fnOpen = (SqliteOpenV2Fn)Marshal.GetDelegateForFunctionPointer(pOpen, typeof(SqliteOpenV2Fn));
                SqliteBusyTimeoutFn fnBusy = pBusy != IntPtr.Zero ? (SqliteBusyTimeoutFn)Marshal.GetDelegateForFunctionPointer(pBusy, typeof(SqliteBusyTimeoutFn)) : null;
                SqlitePrepareV2Fn fnPrep = (SqlitePrepareV2Fn)Marshal.GetDelegateForFunctionPointer(pPrep, typeof(SqlitePrepareV2Fn));
                SqliteStepFn fnStep = (SqliteStepFn)Marshal.GetDelegateForFunctionPointer(pStep, typeof(SqliteStepFn));
                SqliteColumnTextFn fnText = (SqliteColumnTextFn)Marshal.GetDelegateForFunctionPointer(pText, typeof(SqliteColumnTextFn));
                SqliteColumnBytesFn fnBytes = (SqliteColumnBytesFn)Marshal.GetDelegateForFunctionPointer(pBytes, typeof(SqliteColumnBytesFn));
                SqliteColumnInt64Fn fnInt64 = (SqliteColumnInt64Fn)Marshal.GetDelegateForFunctionPointer(pInt64, typeof(SqliteColumnInt64Fn));
                SqliteFinalizeFn fnFin = (SqliteFinalizeFn)Marshal.GetDelegateForFunctionPointer(pFin, typeof(SqliteFinalizeFn));
                SqliteCloseV2Fn fnClose = (SqliteCloseV2Fn)Marshal.GetDelegateForFunctionPointer(pClose, typeof(SqliteCloseV2Fn));

                IntPtr db = IntPtr.Zero;
                byte[] pathUtf8 = Encoding.UTF8.GetBytes(dbPath + "\0");
                const int SQLITE_OPEN_READONLY = 1;
                if (fnOpen(pathUtf8, out db, SQLITE_OPEN_READONLY, IntPtr.Zero) != 0 || db == IntPtr.Zero)
                {
                    if (db != IntPtr.Zero) fnClose(db);
                    return rows;
                }
                try
                {
                    if (fnBusy != null) fnBusy(db, 1000);
                    const string sql = "SELECT id, name, url, active, pinned, COALESCE(total,0), COALESCE(upload,0), COALESCE(download,0) FROM profile_entries ORDER BY active DESC, pinned DESC";
                    byte[] sqlUtf8 = Encoding.UTF8.GetBytes(sql);
                    IntPtr stmt, tail;
                    if (fnPrep(db, sqlUtf8, sqlUtf8.Length, out stmt, out tail) == 0 && stmt != IntPtr.Zero)
                    {
                        try
                        {
                            const int SQLITE_ROW = 100;
                            while (fnStep(stmt) == SQLITE_ROW)
                            {
                                string id = ReadUtf8Col(fnText, fnBytes, stmt, 0);
                                string name = ReadUtf8Col(fnText, fnBytes, stmt, 1);
                                string url = ReadUtf8Col(fnText, fnBytes, stmt, 2);
                                bool active = fnInt64(stmt, 3) != 0;
                                bool pinned = fnInt64(stmt, 4) != 0;
                                long total = fnInt64(stmt, 5);
                                long upload = fnInt64(stmt, 6);
                                long download = fnInt64(stmt, 7);
                                if (string.IsNullOrEmpty(id)) continue;

                                string cfgPath = Path.Combine(hiddifyDataDir, "configs", id + ".json");
                                rows.Add(new HiddifyProfileInfo
                                {
                                    Id = id,
                                    Name = name,
                                    ConfigPath = File.Exists(cfgPath) ? cfgPath : "",
                                    Url = url,
                                    Active = active,
                                    Pinned = pinned,
                                    OverQuota = total > 0 && (upload + download) >= total
                                });
                            }
                        }
                        finally { fnFin(stmt); }
                    }
                }
                finally { fnClose(db); }
            }
            catch { }
            return rows;
        }

        static string ReadUtf8Col(SqliteColumnTextFn fnText, SqliteColumnBytesFn fnBytes, IntPtr stmt, int col)
        {
            IntPtr ptr = fnText(stmt, col);
            if (ptr == IntPtr.Zero) return "";
            int len = fnBytes(stmt, col);
            if (len <= 0) return "";
            byte[] buf = new byte[len];
            Marshal.Copy(ptr, buf, 0, len);
            return Encoding.UTF8.GetString(buf);
        }
    }
}
