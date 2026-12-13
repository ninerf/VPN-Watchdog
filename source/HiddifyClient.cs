using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace VpnWatchdog
{
    public static class HiddifyClient
    {
        static readonly HashSet<string> MetaTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "GLOBAL", "select", "balance", "lowest", "direct", "direct-fragment", "block", "dns", "bypass"
        };

        static readonly HashSet<string> MetaTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Selector", "Balancer", "URLTest", "Fallback", "Direct", "Reject", "Compatible", "Pass", "DNS"
        };

        static readonly HashSet<string> RotatingTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Balancer", "URLTest", "Fallback"
        };

        static JavaScriptSerializer CreateSerializer()
        {
            return new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
        }

        public static HiddifyConfigInfo ParseCurrentConfigFile(string path)
        {
            HiddifyConfigInfo info = new HiddifyConfigInfo();
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return info;
            try
            {
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (StreamReader sr = new StreamReader(fs, Encoding.UTF8))
                {
                    return ParseCurrentConfigJson(sr.ReadToEnd());
                }
            }
            catch { return info; }
        }

        public static HiddifyConfigInfo ParseCurrentConfigJson(string json)
        {
            HiddifyConfigInfo info = new HiddifyConfigInfo();
            if (string.IsNullOrWhiteSpace(json)) return info;
            try
            {
                Dictionary<string, object> root = CreateSerializer().DeserializeObject(json) as Dictionary<string, object>;
                if (root == null) return info;

                Dictionary<string, object> exp = GetDict(root, "experimental");
                Dictionary<string, object> clash = GetDict(exp, "clash_api");
                if (clash != null)
                {
                    string ctrl = GetStr(clash, "external_controller");
                    string sec = GetStr(clash, "secret");
                    if (!string.IsNullOrEmpty(ctrl))
                    {
                        int colon = ctrl.LastIndexOf(':');
                        if (colon > 0 && colon + 1 < ctrl.Length)
                        {
                            info.ClashHost = ctrl.Substring(0, colon);
                            int p;
                            if (int.TryParse(ctrl.Substring(colon + 1), out p) && p >= 1 && p <= 65535)
                                info.ClashPort = p;
                        }
                    }
                    if (!string.IsNullOrEmpty(sec)) info.ClashSecret = sec;
                }

                object[] inbounds = GetArray(root, "inbounds");
                if (inbounds != null)
                {
                    foreach (object item in inbounds)
                    {
                        Dictionary<string, object> ib = item as Dictionary<string, object>;
                        if (ib == null) continue;
                        string t = GetStr(ib, "type");
                        if (string.Equals(t, "tun", StringComparison.OrdinalIgnoreCase))
                        {
                            info.HasTun = true;
                        }
                        else if ((string.Equals(t, "mixed", StringComparison.OrdinalIgnoreCase) ||
                                  string.Equals(t, "socks", StringComparison.OrdinalIgnoreCase) ||
                                  string.Equals(t, "http", StringComparison.OrdinalIgnoreCase)) && info.MixedPort == 0)
                        {
                            int lp = GetInt(ib, "listen_port", 0);
                            if (lp >= 1 && lp <= 65535) info.MixedPort = lp;
                        }
                    }
                }
                info.Ok = info.ClashPort > 0 || info.MixedPort > 0 || info.HasTun;
                return info;
            }
            catch { return new HiddifyConfigInfo(); }
        }

        public static ClashProxiesState ParseClashProxiesJson(string json)
        {
            ClashProxiesState state = new ClashProxiesState();
            if (string.IsNullOrWhiteSpace(json)) return state;
            try
            {
                Dictionary<string, object> root = CreateSerializer().DeserializeObject(json) as Dictionary<string, object>;
                Dictionary<string, object> proxies = GetDict(root, "proxies");
                if (proxies == null) return state;

                Dictionary<string, object> sel = GetDict(proxies, "select") ?? GetDict(proxies, "GLOBAL");
                if (sel != null) state.SelectNow = GetStr(sel, "now");

                if (!string.IsNullOrEmpty(state.SelectNow))
                {
                    Dictionary<string, object> cur = GetDict(proxies, state.SelectNow);
                    string curType = cur != null ? GetStr(cur, "type") : "";
                    if (RotatingTypes.Contains(curType) ||
                        string.Equals(state.SelectNow, "balance", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(state.SelectNow, "lowest", StringComparison.OrdinalIgnoreCase))
                    {
                        state.RotatingGroupActive = true;
                        string innerNow = cur != null ? GetStr(cur, "now") : "";
                        if (!string.IsNullOrEmpty(innerNow) && !IsMetaTag(innerNow))
                            state.RotatingGroupCurrentNode = innerNow;
                    }
                }

                object[] all = sel != null ? GetArray(sel, "all") : null;
                if (all != null)
                {
                    foreach (object item in all)
                    {
                        string name = item as string;
                        if (string.IsNullOrEmpty(name) || IsMetaTag(name)) continue;
                        Dictionary<string, object> pobj = GetDict(proxies, name);
                        if (pobj == null) continue;
                        AddNodeIfConcrete(state, name, pobj);
                    }
                }
                else
                {
                    foreach (KeyValuePair<string, object> kv in proxies)
                    {
                        if (IsMetaTag(kv.Key)) continue;
                        Dictionary<string, object> pobj = kv.Value as Dictionary<string, object>;
                        if (pobj == null) continue;
                        AddNodeIfConcrete(state, kv.Key, pobj);
                    }
                }

                state.Ok = true;
                return state;
            }
            catch { return new ClashProxiesState(); }
        }

        public static int ParseClashDelayJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return -1;
            try
            {
                Dictionary<string, object> root = CreateSerializer().DeserializeObject(json) as Dictionary<string, object>;
                if (root == null || !root.ContainsKey("delay")) return -1;
                int d = GetInt(root, "delay", -1);
                return (d > 0 && d < 65000) ? d : -1;
            }
            catch { return -1; }
        }

        public static string ParseClashVersionJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return "";
            try
            {
                Dictionary<string, object> root = CreateSerializer().DeserializeObject(json) as Dictionary<string, object>;
                return root != null ? GetStr(root, "version") : "";
            }
            catch { return ""; }
        }

        public static string GetVersion(string host, int port, string secret, int timeoutMs = 1500)
        {
            string body;
            int status = HttpLocal("GET", host, port, "/version", secret, null, timeoutMs, out body);
            if (status != 200) return "";
            return ParseClashVersionJson(body);
        }

        public static ClashProxiesState GetProxies(string host, int port, string secret, int timeoutMs = 2000)
        {
            string body;
            int status = HttpLocal("GET", host, port, "/proxies", secret, null, timeoutMs, out body);
            if (status != 200) return new ClashProxiesState();
            return ParseClashProxiesJson(body);
        }

        public static int TestNodeDelay(string host, int port, string secret, string nodeName, string testUrl, int timeoutMs = 3500)
        {
            if (string.IsNullOrEmpty(nodeName) || string.IsNullOrEmpty(testUrl)) return -1;
            string escapedNode = Uri.EscapeDataString(nodeName);
            string escapedUrl = Uri.EscapeDataString(testUrl);
            string path = "/proxies/" + escapedNode + "/delay?timeout=" + timeoutMs + "&url=" + escapedUrl;
            string body;
            int status = HttpLocal("GET", host, port, path, secret, null, timeoutMs + 1500, out body);
            if (status != 200) return -1;
            return ParseClashDelayJson(body);
        }

        public static bool SelectOutbound(string host, int port, string secret, string groupName, string targetName, int timeoutMs = 2000)
        {
            if (string.IsNullOrEmpty(groupName) || string.IsNullOrEmpty(targetName)) return false;
            string payload = CreateSerializer().Serialize(new Dictionary<string, object> { { "name", targetName } });
            string body;
            int status = HttpLocal("PUT", host, port, "/proxies/" + Uri.EscapeDataString(groupName), secret, payload, timeoutMs, out body);
            return status == 204 || status == 200;
        }

        public static string[] BuildProbeUrls(string primaryUrl)
        {
            List<string> urls = new List<string>(3);
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string p = (primaryUrl ?? "").Trim();
            if (!string.IsNullOrEmpty(p) && seen.Add(p)) urls.Add(p);
            foreach (string fb in new[] { "http://cp.cloudflare.com/generate_204", "http://connectivitycheck.gstatic.com/generate_204" })
            {
                if (seen.Add(fb)) urls.Add(fb);
            }
            return urls.ToArray();
        }

        public static int ProbeViaProxyWithFallback(string proxyHost, int proxyPort, string primaryUrl, int timeoutMs = 4500)
        {
            if (string.IsNullOrEmpty(proxyHost) || proxyPort <= 0) return -1;
            string[] urls = BuildProbeUrls(primaryUrl);
            for (int i = 0; i < urls.Length; i++)
            {
                int d = ProbeViaProxy(proxyHost, proxyPort, urls[i], i == 0 ? timeoutMs : Math.Min(timeoutMs, 3500));
                if (d > 0) return d;
            }
            return -1;
        }

        public static int ProbeDirectThroughTunWithFallback(string primaryUrl, int timeoutMs = 4500)
        {
            string[] urls = BuildProbeUrls(primaryUrl);
            for (int i = 0; i < urls.Length; i++)
            {
                int d = ProbeDirectThroughTun(urls[i], i == 0 ? timeoutMs : Math.Min(timeoutMs, 3500));
                if (d > 0) return d;
            }
            return -1;
        }

        public static int ProbeViaProxy(string proxyHost, int proxyPort, string testUrl, int timeoutMs = 4000)
        {
            if (string.IsNullOrEmpty(proxyHost) || proxyPort <= 0 || string.IsNullOrEmpty(testUrl)) return -1;
            try
            {
                Stopwatch sw = Stopwatch.StartNew();
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(testUrl);
                req.Method = "GET";
                req.Proxy = new WebProxy(proxyHost, proxyPort);
                req.KeepAlive = false;
                req.AllowAutoRedirect = false;
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                req.UserAgent = "VpnWatchdog/1.0";
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                {
                    int code = (int)resp.StatusCode;
                    if (code == 204 || code == 200)
                        return Math.Max(1, (int)sw.ElapsedMilliseconds);
                }
            }
            catch { }
            return -1;
        }

        public static int ProbeDirectThroughTun(string testUrl, int timeoutMs = 4000)
        {
            if (string.IsNullOrEmpty(testUrl)) return -1;
            try
            {
                Stopwatch sw = Stopwatch.StartNew();
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(testUrl);
                req.Method = "GET";
                req.Proxy = null;
                req.KeepAlive = false;
                req.AllowAutoRedirect = false;
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                req.UserAgent = "VpnWatchdog/1.0";
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                {
                    int code = (int)resp.StatusCode;
                    if (code == 204 || code == 200)
                        return Math.Max(1, (int)sw.ElapsedMilliseconds);
                }
            }
            catch { }
            return -1;
        }

        public static bool IsProxyWired(bool hasTun, int mixedPort)
        {
            if (hasTun)
            {
                try
                {
                    foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                    {
                        if (ni.OperationalStatus != OperationalStatus.Up) continue;
                        string desc = ni.Description ?? "";
                        string name = ni.Name ?? "";
                        if (name.IndexOf("Windscribe", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                        if (ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel ||
                            (int)ni.NetworkInterfaceType == 53 ||
                            desc.IndexOf("Wintun", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            desc.IndexOf("sing-box", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            name.IndexOf("Hiddify", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            return true;
                        }
                    }
                }
                catch { }
                return false;
            }

            if (mixedPort <= 0) return false;
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings"))
                {
                    if (key == null) return false;
                    object enabledObj = key.GetValue("ProxyEnable");
                    int enabled = enabledObj is int ? (int)enabledObj : 0;
                    if (enabled != 1) return false;
                    string server = key.GetValue("ProxyServer") as string ?? "";
                    return ProxyServerMatchesPort(server, mixedPort);
                }
            }
            catch { return false; }
        }

        public static bool ProxyServerMatchesPort(string server, int port)
        {
            if (string.IsNullOrEmpty(server) || port <= 0) return false;
            string pStr = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            foreach (string host in new[] { "127.0.0.1:", "localhost:" })
            {
                string needle = host + pStr;
                int idx = 0;
                while ((idx = server.IndexOf(needle, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
                {
                    int end = idx + needle.Length;
                    if (end == server.Length || !char.IsDigit(server[end]))
                        return true;
                    idx = end;
                }
            }
            return false;
        }

        public static string MergeProxyOverride(string existing, string saved)
        {
            List<string> merged = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string src in new[] { existing, saved })
            {
                if (string.IsNullOrWhiteSpace(src)) continue;
                foreach (string raw in src.Split(';'))
                {
                    string item = raw.Trim();
                    if (item.Length > 0 && seen.Add(item))
                        merged.Add(item);
                }
            }
            return string.Join(";", merged.ToArray());
        }

        static int HttpLocal(string method, string host, int port, string path, string secret, string body, int timeoutMs, out string responseBody)
        {
            responseBody = "";
            if (string.IsNullOrEmpty(host) || port <= 0) return 0;
            try
            {
                string url = "http://" + host + ":" + port + path;
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = method;
                req.Proxy = null; // NEVER loop localhost Clash API through system proxy.
                req.AllowAutoRedirect = false;
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                if (!string.IsNullOrEmpty(secret))
                    req.Headers["Authorization"] = "Bearer " + secret;
                if (!string.IsNullOrEmpty(body))
                {
                    byte[] data = Encoding.UTF8.GetBytes(body);
                    req.ContentType = "application/json";
                    req.ContentLength = data.Length;
                    using (Stream reqStream = req.GetRequestStream()) reqStream.Write(data, 0, data.Length);
                }
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                {
                    using (Stream rs = resp.GetResponseStream())
                    using (StreamReader sr = rs != null ? new StreamReader(rs, Encoding.UTF8) : null)
                    {
                        if (sr != null) responseBody = sr.ReadToEnd();
                    }
                    return (int)resp.StatusCode;
                }
            }
            catch (WebException ex)
            {
                HttpWebResponse errResp = ex.Response as HttpWebResponse;
                if (errResp != null)
                {
                    try
                    {
                        using (Stream rs = errResp.GetResponseStream())
                        using (StreamReader sr = rs != null ? new StreamReader(rs, Encoding.UTF8) : null)
                        {
                            if (sr != null) responseBody = sr.ReadToEnd();
                        }
                        return (int)errResp.StatusCode;
                    }
                    catch { }
                    finally { errResp.Dispose(); }
                }
                return 0;
            }
            catch { return 0; }
        }

        static void AddNodeIfConcrete(ClashProxiesState state, string name, Dictionary<string, object> pobj)
        {
            string ptype = GetStr(pobj, "type");
            if (MetaTypes.Contains(ptype)) return;
            int delay = ExtractLastDelay(pobj);
            bool alive = GetBool(pobj, "alive", delay > 0);
            state.Nodes.Add(new ClashNodeInfo
            {
                Name = name,
                Type = ptype,
                LastDelayMs = delay,
                Alive = alive
            });
        }

        static int ExtractLastDelay(Dictionary<string, object> pobj)
        {
            object[] hist = GetArray(pobj, "history");
            if (hist == null || hist.Length == 0) return -1;
            Dictionary<string, object> last = hist[hist.Length - 1] as Dictionary<string, object>;
            if (last == null) return -1;
            int d = GetInt(last, "delay", -1);
            return (d > 0 && d < 65000) ? d : -1;
        }

        static bool IsMetaTag(string name)
        {
            if (string.IsNullOrEmpty(name)) return true;
            if (MetaTags.Contains(name)) return true;
            return name.IndexOf("§hide§", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        static Dictionary<string, object> GetDict(Dictionary<string, object> d, string key)
        {
            object val;
            return (d != null && d.TryGetValue(key, out val)) ? val as Dictionary<string, object> : null;
        }

        static object[] GetArray(Dictionary<string, object> d, string key)
        {
            object val;
            if (d == null || !d.TryGetValue(key, out val)) return null;
            object[] arr = val as object[];
            if (arr != null) return arr;
            ArrayList list = val as ArrayList;
            return list != null ? list.ToArray() : null;
        }

        static string GetStr(Dictionary<string, object> d, string key)
        {
            object val;
            return (d != null && d.TryGetValue(key, out val)) ? (val as string ?? "") : "";
        }

        static int GetInt(Dictionary<string, object> d, string key, int def)
        {
            object val;
            if (d == null || !d.TryGetValue(key, out val) || val == null) return def;
            try { return Convert.ToInt32(val); } catch { return def; }
        }

        static bool GetBool(Dictionary<string, object> d, string key, bool def)
        {
            object val;
            if (d == null || !d.TryGetValue(key, out val) || val == null) return def;
            try { return Convert.ToBoolean(val); } catch { return def; }
        }
    }
}
