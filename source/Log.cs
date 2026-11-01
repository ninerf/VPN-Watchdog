using System;
using System.IO;

namespace WindscribeWatchdog
{
    public sealed class DiagnosticLog
    {
        readonly string directory;
        public DiagnosticLog(string path) { directory = path; }
        // Callers supply fixed program messages and policy labels only; never CLI data.
        public void Write(string message)
        {
            try
            {
                Directory.CreateDirectory(directory);
                string path = Path.Combine(directory, "watchdog.log");
                if (File.Exists(path) && new FileInfo(path).Length >= 131072)
                {
                    string oldest = path + ".3"; if (File.Exists(oldest)) File.Delete(oldest);
                    for (int i = 2; i >= 1; i--) if (File.Exists(path + "." + i)) File.Move(path + "." + i, path + "." + (i + 1));
                    File.Move(path, path + ".1");
                }
                File.AppendAllText(path, DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ") + " " + message + Environment.NewLine);
            }
            catch { } // Read-only/full disk must not stop recovery.
        }
    }
}
