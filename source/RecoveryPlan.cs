using System;
using System.IO;
using System.Text.RegularExpressions;

namespace WindscribeWatchdog
{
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
            if (!SafeLocation(plan.City) || !Regex.IsMatch(plan.Country, "^[A-Z]{2}$")) { plan.City = ""; plan.Country = ""; }
            return plan;
        }
        public static bool SafeLocation(string value) { return value != null && Regex.IsMatch(value, "^[A-Za-z][A-Za-z0-9 .'-]{0,63}$") && !string.Equals(value, "best", StringComparison.OrdinalIgnoreCase); }
        public string Command(int previousConnectAttempts, string lastObservedCity)
        {
            // Never infer a country from arbitrary status text. Country fallback is enabled
            // only after a healthy connection in the configured city has been observed.
            if (!SafeLocation(City) || !Regex.IsMatch(Country ?? "", "^[A-Z]{2}$") || !string.Equals(City, lastObservedCity, StringComparison.OrdinalIgnoreCase)) return "connect -n";
            if (previousConnectAttempts < 2) return "connect -n";
            if (previousConnectAttempts < 4) return "connect -n \"" + City + "\"";
            return "connect -n \"" + Country + "\"";
        }
        public static bool SafeCommand(string command)
        {
            if (command == "status" || command == "connect -n") return true;
            const string prefix = "connect -n \"";
            return command != null && command.Length > prefix.Length && command.StartsWith(prefix, StringComparison.Ordinal) && command.EndsWith("\"", StringComparison.Ordinal) && SafeLocation(command.Substring(prefix.Length, command.Length - prefix.Length - 1));
        }
    }
}
