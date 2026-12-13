using System;
using System.IO;

namespace VpnWatchdog
{
    public sealed class DiagnosticLog
    {
        readonly string directory;
        readonly object gate = new object();

        public DiagnosticLog(string path) { directory = path; }

        // Callers supply fixed program messages and policy labels only; never secrets, IPs, URLs, or raw CLI data.
        public void Write(string message)
        {
            if (string.IsNullOrEmpty(message) || string.IsNullOrEmpty(directory)) return;
            try
            {
                string clean = message.Replace('\r', ' ').Replace('\n', ' ');
                lock (gate)
                {
                    Directory.CreateDirectory(directory);
                    string path = Path.Combine(directory, "watchdog.log");
                    if (File.Exists(path) && new FileInfo(path).Length >= 131072)
                    {
                        string oldest = path + ".3";
                        if (File.Exists(oldest)) File.Delete(oldest);
                        for (int i = 2; i >= 1; i--)
                        {
                            string src = path + "." + i;
                            string dst = path + "." + (i + 1);
                            if (File.Exists(src)) File.Move(src, dst);
                        }
                        File.Move(path, path + ".1");
                    }
                    File.AppendAllText(path, DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ") + " " + clean + Environment.NewLine);
                }
            }
            catch { } // Read-only/full disk must not stop recovery.
        }
    }
}
