using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace VpnWatchdog
{
    public sealed class WatchdogConfig
    {
        // [general]
        public VpnSelection ActiveVpn = VpnSelection.Hiddify;
        public VpnBackendKind Primary = VpnBackendKind.Hiddify;
        public bool FailoverEnabled = true;
        public int CheckIntervalSec = 10;
        public int ConfirmDelaySec = 2;

        // [hiddify]
        public HiddifyControlMode HiddifyControl = HiddifyControlMode.Auto;
        public HiddifyServiceMode HiddifyService = HiddifyServiceMode.SystemProxy;
        public int HiddifyMixedPort = 12334;
        public int HiddifyClashPort = 16756;
        public int HiddifyManagedMixedPort = 12336;
        public int HiddifyManagedClashPort = 16758;
        public int SubUpdateRetries = 3;
        public int SubUpdateRetryDelayMs = 1500;
        public bool PinSingleNode = true;
        public int MinNodeDwellSec = 1800;
        public int MinSubDwellSec = 3600;
        public int NodeFailThreshold = 3;
        public int SubFailThreshold = 2;
        public int BetterNodeMinImprovementPct = 40;
        public int BetterNodeMinDeltaMs = 150;
        public int MaxHealthyDelayMs = 4500;
        public bool AutoBgProbe = false;
        public int BgProbeIntervalSec = 1800;
        public int DisconnectConfirmChecks = 4;
        public string TestUrl = "http://www.gstatic.com/generate_204";
        public bool AutoDiscoverProfiles = true;
        public string Presets = "direct,fragment-fast,fragment-deep,fragment-padding,doh-fragment";
        public string HiddifyInstallDir = "";

        // [hiddify_subs]
        public readonly List<string> ExtraSubs = new List<string>();

        // [windscribe]
        public string WindscribeCity = "Philadelphia";
        public string WindscribeCountry = "US";
        public string WindscribeInstallDir = "";

        // [claude_guard]
        public bool ClaudeGuardEnabled = true;
        public ClaudeScope ClaudeScope = ClaudeScope.All;
        public int ClaudeGraceSec = 5;
        public bool KillImmediatelyOnHardDown = true;
        public ClaudeKillMethod ClaudeMethod = ClaudeKillMethod.Terminate;
        public bool MatchNodeClaudeCode = true;
        public readonly List<string> ExtraProcesses = new List<string>();
        public bool GuardWhenPaused = true;
        public bool ClaudeDryRun = false;

        public WatchdogConfig Clone()
        {
            WatchdogConfig copy = (WatchdogConfig)MemberwiseClone();
            return copy;
        }

        public static WatchdogConfig Load(string iniPath, string legacyRecoveryPath = null)
        {
            WatchdogConfig cfg = new WatchdogConfig();
            if (!string.IsNullOrEmpty(iniPath) && File.Exists(iniPath))
            {
                try { cfg.ParseIniText(File.ReadAllText(iniPath, Encoding.UTF8)); return cfg; }
                catch { }
            }
            if (!string.IsNullOrEmpty(legacyRecoveryPath) && File.Exists(legacyRecoveryPath))
            {
                try
                {
                    RecoveryPlan legacy = RecoveryPlan.Load(legacyRecoveryPath);
                    cfg.WindscribeCity = legacy.City;
                    cfg.WindscribeCountry = legacy.Country;
                }
                catch { }
            }
            return cfg;
        }

        public static WatchdogConfig Parse(string text)
        {
            WatchdogConfig cfg = new WatchdogConfig();
            cfg.ParseIniText(text ?? "");
            return cfg;
        }

        public void ParseIniText(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            string section = "";
            bool clearedExtraSubs = false;
            bool clearedExtraProcs = false;
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;
                if (line[0] == '[' && line[line.Length - 1] == ']')
                {
                    section = line.Substring(1, line.Length - 2).Trim();
                    continue;
                }
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line.Substring(0, eq).Trim();
                string val = line.Substring(eq + 1).Trim();

                if (EqualsCi(section, "general"))
                {
                    if (EqualsCi(key, "ActiveVpn") || EqualsCi(key, "Mode"))
                    {
                        if (EqualsCi(val, "hiddify") || EqualsCi(val, "hiddify-only")) ActiveVpn = VpnSelection.Hiddify;
                        else if (EqualsCi(val, "windscribe") || EqualsCi(val, "windscribe-only")) ActiveVpn = VpnSelection.Windscribe;
                        else if (EqualsCi(val, "auto") || EqualsCi(val, "dual")) ActiveVpn = VpnSelection.Auto;
                    }
                    else if (EqualsCi(key, "Primary"))
                    {
                        if (EqualsCi(val, "hiddify")) Primary = VpnBackendKind.Hiddify;
                        else if (EqualsCi(val, "windscribe")) Primary = VpnBackendKind.Windscribe;
                    }
                    else if (EqualsCi(key, "FailoverEnabled")) FailoverEnabled = ParseBool(val, FailoverEnabled);
                    else if (EqualsCi(key, "CheckIntervalSec")) CheckIntervalSec = Clamp(ParseInt(val, CheckIntervalSec), 2, 300);
                    else if (EqualsCi(key, "ConfirmDelaySec")) ConfirmDelaySec = Clamp(ParseInt(val, ConfirmDelaySec), 1, 30);
                }
                else if (EqualsCi(section, "hiddify"))
                {
                    if (EqualsCi(key, "ControlMode"))
                    {
                        if (EqualsCi(val, "auto")) HiddifyControl = HiddifyControlMode.Auto;
                        else if (EqualsCi(val, "gui")) HiddifyControl = HiddifyControlMode.Gui;
                        else if (EqualsCi(val, "managed")) HiddifyControl = HiddifyControlMode.Managed;
                    }
                    else if (EqualsCi(key, "ServiceMode"))
                    {
                        if (EqualsCi(val, "system-proxy")) HiddifyService = HiddifyServiceMode.SystemProxy;
                        else if (EqualsCi(val, "tun")) HiddifyService = HiddifyServiceMode.Tun;
                    }
                    else if (EqualsCi(key, "MixedPort")) HiddifyMixedPort = Clamp(ParseInt(val, HiddifyMixedPort), 1, 65535);
                    else if (EqualsCi(key, "ClashPort")) HiddifyClashPort = Clamp(ParseInt(val, HiddifyClashPort), 1, 65535);
                    else if (EqualsCi(key, "ManagedMixedPort")) HiddifyManagedMixedPort = Clamp(ParseInt(val, HiddifyManagedMixedPort), 1, 65535);
                    else if (EqualsCi(key, "ManagedClashPort")) HiddifyManagedClashPort = Clamp(ParseInt(val, HiddifyManagedClashPort), 1, 65535);
                    else if (EqualsCi(key, "SubUpdateRetries")) SubUpdateRetries = Clamp(ParseInt(val, SubUpdateRetries), 1, 10);
                    else if (EqualsCi(key, "SubUpdateRetryDelayMs")) SubUpdateRetryDelayMs = Clamp(ParseInt(val, SubUpdateRetryDelayMs), 0, 30000);
                    else if (EqualsCi(key, "PinSingleNode")) PinSingleNode = ParseBool(val, PinSingleNode);
                    else if (EqualsCi(key, "MinNodeDwellSec")) MinNodeDwellSec = Clamp(ParseInt(val, MinNodeDwellSec), 0, 86400);
                    else if (EqualsCi(key, "MinSubDwellSec")) MinSubDwellSec = Clamp(ParseInt(val, MinSubDwellSec), 0, 86400);
                    else if (EqualsCi(key, "NodeFailThreshold")) NodeFailThreshold = Clamp(ParseInt(val, NodeFailThreshold), 1, 20);
                    else if (EqualsCi(key, "SubFailThreshold")) SubFailThreshold = Clamp(ParseInt(val, SubFailThreshold), 1, 20);
                    else if (EqualsCi(key, "BetterNodeMinImprovementPct")) BetterNodeMinImprovementPct = Clamp(ParseInt(val, BetterNodeMinImprovementPct), 5, 95);
                    else if (EqualsCi(key, "BetterNodeMinDeltaMs")) BetterNodeMinDeltaMs = Clamp(ParseInt(val, BetterNodeMinDeltaMs), 10, 5000);
                    else if (EqualsCi(key, "MaxHealthyDelayMs")) MaxHealthyDelayMs = Clamp(ParseInt(val, MaxHealthyDelayMs), 200, 15000);
                    else if (EqualsCi(key, "AutoBgProbe")) AutoBgProbe = ParseBool(val, AutoBgProbe);
                    else if (EqualsCi(key, "BgProbeIntervalSec")) BgProbeIntervalSec = Clamp(ParseInt(val, BgProbeIntervalSec), 60, 86400);
                    else if (EqualsCi(key, "DisconnectConfirmChecks")) DisconnectConfirmChecks = Clamp(ParseInt(val, DisconnectConfirmChecks), 1, 20);
                    else if (EqualsCi(key, "TestUrl") && ValidHttpUrl(val)) TestUrl = val;
                    else if (EqualsCi(key, "AutoDiscoverProfiles")) AutoDiscoverProfiles = ParseBool(val, AutoDiscoverProfiles);
                    else if (EqualsCi(key, "Presets") && val.Length > 0) Presets = val;
                    else if (EqualsCi(key, "InstallDir")) HiddifyInstallDir = val;
                }
                else if (EqualsCi(section, "hiddify_subs"))
                {
                    if (!clearedExtraSubs) { ExtraSubs.Clear(); clearedExtraSubs = true; }
                    if (key.StartsWith("Sub", StringComparison.OrdinalIgnoreCase) && val.Length > 0 && ExtraSubs.Count < 32)
                        ExtraSubs.Add(val);
                }
                else if (EqualsCi(section, "windscribe") || section.Length == 0)
                {
                    if (EqualsCi(key, "City")) WindscribeCity = val;
                    else if (EqualsCi(key, "Country")) WindscribeCountry = val.ToUpperInvariant();
                    else if (EqualsCi(key, "InstallDir")) WindscribeInstallDir = val;
                }
                else if (EqualsCi(section, "claude_guard"))
                {
                    if (EqualsCi(key, "Enabled")) ClaudeGuardEnabled = ParseBool(val, ClaudeGuardEnabled);
                    else if (EqualsCi(key, "Scope"))
                    {
                        if (EqualsCi(val, "all")) ClaudeScope = ClaudeScope.All;
                        else if (EqualsCi(val, "cli")) ClaudeScope = ClaudeScope.Cli;
                        else if (EqualsCi(val, "desktop")) ClaudeScope = ClaudeScope.Desktop;
                    }
                    else if (EqualsCi(key, "GraceSec")) ClaudeGraceSec = Clamp(ParseInt(val, ClaudeGraceSec), 0, 300);
                    else if (EqualsCi(key, "KillImmediatelyOnHardDown")) KillImmediatelyOnHardDown = ParseBool(val, KillImmediatelyOnHardDown);
                    else if (EqualsCi(key, "Method"))
                    {
                        if (EqualsCi(val, "terminate")) ClaudeMethod = ClaudeKillMethod.Terminate;
                        else if (EqualsCi(val, "graceful_then_terminate")) ClaudeMethod = ClaudeKillMethod.GracefulThenTerminate;
                    }
                    else if (EqualsCi(key, "MatchNodeClaudeCode")) MatchNodeClaudeCode = ParseBool(val, MatchNodeClaudeCode);
                    else if (EqualsCi(key, "ExtraProcesses"))
                    {
                        if (!clearedExtraProcs) { ExtraProcesses.Clear(); clearedExtraProcs = true; }
                        foreach (string item in val.Split(','))
                        {
                            string t = item.Trim();
                            if (t.Length > 0 && ExtraProcesses.Count < 16) ExtraProcesses.Add(t);
                        }
                    }
                    else if (EqualsCi(key, "GuardWhenPaused")) GuardWhenPaused = ParseBool(val, GuardWhenPaused);
                    else if (EqualsCi(key, "DryRun")) ClaudeDryRun = ParseBool(val, ClaudeDryRun);
                }
            }
            if (!RecoveryPlan.SafeLocation(WindscribeCity) || !RecoveryPlan.SafeCountry(WindscribeCountry))
            {
                WindscribeCity = "";
                WindscribeCountry = "";
            }
            if (HiddifyManagedMixedPort == HiddifyMixedPort)
                HiddifyManagedMixedPort = HiddifyMixedPort <= 65533 ? HiddifyMixedPort + 2 : HiddifyMixedPort - 2;
            if (HiddifyManagedClashPort == HiddifyClashPort)
                HiddifyManagedClashPort = HiddifyClashPort <= 65533 ? HiddifyClashPort + 2 : HiddifyClashPort - 2;
        }

        public string SerializeIni()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("# VPN Watchdog configuration.");
            sb.AppendLine("# This file belongs to VpnWatchdog only; it is NOT a Hiddify or Windscribe preference file.");
            sb.AppendLine();
            sb.AppendLine("[general]");
            sb.AppendLine("ActiveVpn=" + ActiveVpn.ToString().ToLowerInvariant());
            sb.AppendLine("Primary=" + Primary.ToString().ToLowerInvariant());
            sb.AppendLine("FailoverEnabled=" + (FailoverEnabled ? "1" : "0"));
            sb.AppendLine("CheckIntervalSec=" + CheckIntervalSec.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("ConfirmDelaySec=" + ConfirmDelaySec.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine();
            sb.AppendLine("[hiddify]");
            sb.AppendLine("ControlMode=" + HiddifyControl.ToString().ToLowerInvariant());
            sb.AppendLine("ServiceMode=" + (HiddifyService == HiddifyServiceMode.Tun ? "tun" : "system-proxy"));
            sb.AppendLine("MixedPort=" + HiddifyMixedPort.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("ClashPort=" + HiddifyClashPort.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("ManagedMixedPort=" + HiddifyManagedMixedPort.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("ManagedClashPort=" + HiddifyManagedClashPort.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("SubUpdateRetries=" + SubUpdateRetries.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("SubUpdateRetryDelayMs=" + SubUpdateRetryDelayMs.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("PinSingleNode=" + (PinSingleNode ? "1" : "0"));
            sb.AppendLine("MinNodeDwellSec=" + MinNodeDwellSec.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("MinSubDwellSec=" + MinSubDwellSec.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("NodeFailThreshold=" + NodeFailThreshold.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("SubFailThreshold=" + SubFailThreshold.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("BetterNodeMinImprovementPct=" + BetterNodeMinImprovementPct.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("BetterNodeMinDeltaMs=" + BetterNodeMinDeltaMs.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("MaxHealthyDelayMs=" + MaxHealthyDelayMs.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("AutoBgProbe=" + (AutoBgProbe ? "1" : "0"));
            sb.AppendLine("BgProbeIntervalSec=" + BgProbeIntervalSec.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("DisconnectConfirmChecks=" + DisconnectConfirmChecks.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("TestUrl=" + TestUrl);
            sb.AppendLine("AutoDiscoverProfiles=" + (AutoDiscoverProfiles ? "1" : "0"));
            sb.AppendLine("Presets=" + Presets);
            sb.AppendLine("InstallDir=" + HiddifyInstallDir);
            sb.AppendLine();
            sb.AppendLine("[hiddify_subs]");
            for (int i = 0; i < ExtraSubs.Count; i++)
                sb.AppendLine("Sub" + (i + 1).ToString(CultureInfo.InvariantCulture) + "=" + ExtraSubs[i]);
            sb.AppendLine();
            sb.AppendLine("[windscribe]");
            sb.AppendLine("City=" + WindscribeCity);
            sb.AppendLine("Country=" + WindscribeCountry);
            sb.AppendLine("InstallDir=" + WindscribeInstallDir);
            sb.AppendLine();
            sb.AppendLine("[claude_guard]");
            sb.AppendLine("Enabled=" + (ClaudeGuardEnabled ? "1" : "0"));
            sb.AppendLine("Scope=" + ClaudeScope.ToString().ToLowerInvariant());
            sb.AppendLine("GraceSec=" + ClaudeGraceSec.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("KillImmediatelyOnHardDown=" + (KillImmediatelyOnHardDown ? "1" : "0"));
            sb.AppendLine("Method=" + (ClaudeMethod == ClaudeKillMethod.GracefulThenTerminate ? "graceful_then_terminate" : "terminate"));
            sb.AppendLine("MatchNodeClaudeCode=" + (MatchNodeClaudeCode ? "1" : "0"));
            sb.AppendLine("ExtraProcesses=" + string.Join(",", ExtraProcesses));
            sb.AppendLine("GuardWhenPaused=" + (GuardWhenPaused ? "1" : "0"));
            sb.AppendLine("DryRun=" + (ClaudeDryRun ? "1" : "0"));
            return sb.ToString();
        }

        public bool Save(string iniPath)
        {
            if (string.IsNullOrEmpty(iniPath)) return false;
            try
            {
                string dir = Path.GetDirectoryName(iniPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string tmp = iniPath + ".tmp";
                File.WriteAllText(tmp, SerializeIni(), Encoding.UTF8);
                if (File.Exists(iniPath)) File.Delete(iniPath);
                File.Move(tmp, iniPath);
                return true;
            }
            catch { return false; }
        }

        public bool PresetEnabled(string name)
        {
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(Presets)) return false;
            foreach (string part in Presets.Split(','))
                if (EqualsCi(part.Trim(), name)) return true;
            return false;
        }

        public RecoveryPlan ToWindscribeRecoveryPlan()
        {
            return new RecoveryPlan { City = WindscribeCity, Country = WindscribeCountry };
        }

        static bool EqualsCi(string a, string b) { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
        static int Clamp(int v, int lo, int hi) { return v < lo ? lo : v > hi ? hi : v; }
        static bool ParseBool(string val, bool def)
        {
            if (val == "1" || EqualsCi(val, "true") || EqualsCi(val, "yes") || EqualsCi(val, "on")) return true;
            if (val == "0" || EqualsCi(val, "false") || EqualsCi(val, "no") || EqualsCi(val, "off")) return false;
            return def;
        }
        static int ParseInt(string val, int def)
        {
            int parsed;
            return int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed) ? parsed : def;
        }
        static bool ValidHttpUrl(string val)
        {
            if (string.IsNullOrEmpty(val)) return false;
            if (!val.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !val.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return false;
            foreach (char c in val) if (c <= 0x20 || c == '"' || c == '\'' || c == '\\') return false;
            return true;
        }
    }

    public sealed class RecoveryPlan
    {
        public string City = "", Country = "";

        public static RecoveryPlan Load(string file)
        {
            RecoveryPlan plan = new RecoveryPlan();
            try
            {
                foreach (string raw in File.ReadAllLines(file))
                {
                    string line = raw.Trim();
                    if (line.StartsWith("City=", StringComparison.Ordinal)) plan.City = line.Substring(5).Trim();
                    if (line.StartsWith("Country=", StringComparison.Ordinal)) plan.Country = line.Substring(8).Trim().ToUpperInvariant();
                }
            }
            catch { }
            if (!SafeLocation(plan.City) || !SafeCountry(plan.Country)) { plan.City = ""; plan.Country = ""; }
            return plan;
        }

        public static bool SafeLocation(string value)
        {
            return value != null &&
                   Regex.IsMatch(value, "^[A-Za-z][A-Za-z0-9 .'-]{0,63}$") &&
                   !string.Equals(value, "best", StringComparison.OrdinalIgnoreCase);
        }

        public static bool SafeCountry(string value)
        {
            return value != null && Regex.IsMatch(value, "^[A-Z]{2}$");
        }

        public string Command(int previousConnectAttempts, string lastObservedCity, string persistedCity = "")
        {
            if (!SafeLocation(City) || !SafeCountry(Country ?? "")) return "connect -n";
            // Disable configured fallback only when a DIFFERENT city was explicitly observed.
            string effectiveCity = !string.IsNullOrEmpty(lastObservedCity) ? lastObservedCity : (persistedCity ?? "");
            if (!string.IsNullOrEmpty(effectiveCity) && !string.Equals(City, effectiveCity, StringComparison.OrdinalIgnoreCase))
                return "connect -n";
            if (previousConnectAttempts < 2) return "connect -n";
            if (previousConnectAttempts < 4) return "connect -n \"" + City + "\"";
            return "connect -n \"" + Country + "\"";
        }

        public static bool SafeCommand(string command)
        {
            if (command == "status" || command == "connect -n") return true;
            const string prefix = "connect -n \"";
            return command != null &&
                   command.Length > prefix.Length &&
                   command.StartsWith(prefix, StringComparison.Ordinal) &&
                   command.EndsWith("\"", StringComparison.Ordinal) &&
                   SafeLocation(command.Substring(prefix.Length, command.Length - prefix.Length - 1));
        }
    }
}
