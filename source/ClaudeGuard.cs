using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace VpnWatchdog
{
    public sealed class ClaudeGuardResult
    {
        public int Matched;
        public int Terminated;
        public int Failed;
    }

    public static class ClaudeGuard
    {
        static readonly HashSet<string> ProtectedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Hiddify", "HiddifyCore", "HiddifyCoreEngine", "HiddifyAdmin", "HiddifyN", "xray", "wxray",
            "Windscribe", "windscribe-cli", "WindscribeService",
            "VpnWatchdog", "WindscribeWatchdog",
            "System", "Idle", "smss", "csrss", "wininit", "services", "lsass", "svchost", "explorer", "dwm"
        };

        const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        const uint PROCESS_VM_READ = 0x0010;

        [StructLayout(LayoutKind.Sequential)]
        struct PROCESS_BASIC_INFORMATION
        {
            public IntPtr Reserved1;
            public IntPtr PebBaseAddress;
            public IntPtr Reserved2_0;
            public IntPtr Reserved2_1;
            public IntPtr UniqueProcessId;
            public IntPtr Reserved3;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct UNICODE_STRING_64
        {
            public ushort Length;
            public ushort MaximumLength;
            public uint Padding;
            public IntPtr Buffer;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref int lpdwSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool IsWow64Process(IntPtr hProcess, out bool Wow64Process);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, int dwSize, out IntPtr lpNumberOfBytesRead);

        [DllImport("ntdll.dll")]
        static extern int NtQueryInformationProcess(IntPtr processHandle, int processInformationClass, ref PROCESS_BASIC_INFORMATION processInformation, int processInformationLength, out int returnLength);

        public static bool IsProtectedProcessName(string processName)
        {
            if (string.IsNullOrEmpty(processName)) return true;
            string clean = StripExe(processName.Trim());
            return ProtectedNames.Contains(clean);
        }

        public static bool IsClaudeDesktopPath(string exePath)
        {
            if (string.IsNullOrEmpty(exePath)) return false;
            return exePath.IndexOf(@"\WindowsApps\Claude_", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   exePath.IndexOf(@"\AnthropicClaude\", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   exePath.IndexOf(@"\AppData\Local\Claude\", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static bool IsNodeClaudeCodeCommandLine(string cmdLine)
        {
            if (string.IsNullOrEmpty(cmdLine)) return false;
            return cmdLine.IndexOf("@anthropic-ai/claude-code", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   cmdLine.IndexOf("@anthropic-ai\\claude-code", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   cmdLine.IndexOf("claude-code\\cli.js", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   cmdLine.IndexOf("claude-code/cli.js", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static ClaudeGuardResult Enforce(WatchdogConfig cfg, DiagnosticLog log)
        {
            ClaudeGuardResult res = new ClaudeGuardResult();
            if (cfg == null) return res;

            int selfPid = Process.GetCurrentProcess().Id;
            int selfSession = Process.GetCurrentProcess().SessionId;

            HashSet<string> extraSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in cfg.ExtraProcesses)
            {
                string clean = StripExe(raw.Trim());
                if (clean.Length > 0 && !ProtectedNames.Contains(clean)) extraSet.Add(clean);
            }

            Process[] all = Process.GetProcesses();
            foreach (Process p in all)
            {
                using (p)
                {
                    try
                    {
                        if (p.Id == selfPid || p.SessionId != selfSession) continue;
                        string name = p.ProcessName ?? "";
                        if (ProtectedNames.Contains(name)) continue;

                        bool matched = false;
                        if (string.Equals(name, "claude", StringComparison.OrdinalIgnoreCase))
                        {
                            string path = TryGetProcessImagePath(p.Id);
                            bool isDesktop = IsClaudeDesktopPath(path);
                            if (cfg.ClaudeScope == ClaudeScope.All ||
                                (cfg.ClaudeScope == ClaudeScope.Desktop && isDesktop) ||
                                (cfg.ClaudeScope == ClaudeScope.Cli && !isDesktop))
                            {
                                matched = true;
                            }
                        }
                        else if (extraSet.Contains(name))
                        {
                            matched = true;
                        }
                        else if (cfg.MatchNodeClaudeCode &&
                                 cfg.ClaudeScope != ClaudeScope.Desktop &&
                                 string.Equals(name, "node", StringComparison.OrdinalIgnoreCase))
                        {
                            string cmd = TryGetProcessCommandLine(p.Id);
                            if (IsNodeClaudeCodeCommandLine(cmd)) matched = true;
                        }

                        if (!matched) continue;
                        res.Matched++;

                        if (cfg.ClaudeDryRun) continue;

                        if (TerminateTarget(p, cfg.ClaudeMethod)) res.Terminated++;
                        else res.Failed++;
                    }
                    catch { }
                }
            }

            if (log != null && res.Matched > 0)
            {
                log.Write(cfg.ClaudeDryRun
                    ? "Claude Guard dry-run matched=" + res.Matched
                    : "Claude Guard matched=" + res.Matched + " terminated=" + res.Terminated + " failed=" + res.Failed);
            }
            return res;
        }

        static bool TerminateTarget(Process p, ClaudeKillMethod method)
        {
            try
            {
                if (p.HasExited) return true;
                if (method == ClaudeKillMethod.GracefulThenTerminate)
                {
                    try
                    {
                        if (p.CloseMainWindow() && p.WaitForExit(500)) return true;
                    }
                    catch { }
                }
                if (!p.HasExited) p.Kill();
                return p.WaitForExit(2000);
            }
            catch
            {
                try { return p.HasExited; } catch { return false; }
            }
        }

        public static bool IsProcessRunningInSession(string processName, string expectedExe)
        {
            if (string.IsNullOrEmpty(processName) || string.IsNullOrEmpty(expectedExe)) return false;
            int session = Process.GetCurrentProcess().SessionId;
            string fullExpected;
            try { fullExpected = Path.GetFullPath(expectedExe); }
            catch { return false; }

            foreach (Process p in Process.GetProcessesByName(processName))
            {
                using (p)
                {
                    try
                    {
                        if (p.SessionId != session) continue;
                        string img = TryGetProcessImagePath(p.Id);
                        if (!string.IsNullOrEmpty(img) && string.Equals(Path.GetFullPath(img), fullExpected, StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                    catch { }
                }
            }
            return false;
        }

        public static string TryGetProcessImagePath(int pid)
        {
            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return "";
            try
            {
                StringBuilder sb = new StringBuilder(1024);
                int len = sb.Capacity;
                return QueryFullProcessImageNameW(h, 0, sb, ref len) ? sb.ToString(0, len) : "";
            }
            catch { return ""; }
            finally { CloseHandle(h); }
        }

        public static string TryGetProcessCommandLine(int pid)
        {
            if (IntPtr.Size != 8) return "";
            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_VM_READ, false, pid);
            if (h == IntPtr.Zero) return "";
            try
            {
                bool isWow64;
                if (IsWow64Process(h, out isWow64) && isWow64) return "";

                PROCESS_BASIC_INFORMATION pbi = new PROCESS_BASIC_INFORMATION();
                int retLen;
                if (NtQueryInformationProcess(h, 0, ref pbi, Marshal.SizeOf(typeof(PROCESS_BASIC_INFORMATION)), out retLen) != 0)
                    return "";
                if (pbi.PebBaseAddress == IntPtr.Zero) return "";

                // On x64 Windows, PEB.ProcessParameters pointer is at offset 0x20.
                IntPtr procParamsPtr = ReadIntPtr(h, IntPtr.Add(pbi.PebBaseAddress, 0x20));
                if (procParamsPtr == IntPtr.Zero) return "";

                // On x64 Windows, RTL_USER_PROCESS_PARAMETERS.CommandLine UNICODE_STRING is at offset 0x70.
                byte[] usBuf = new byte[Marshal.SizeOf(typeof(UNICODE_STRING_64))];
                IntPtr readBytes;
                if (!ReadProcessMemory(h, IntPtr.Add(procParamsPtr, 0x70), usBuf, usBuf.Length, out readBytes) || (int)readBytes < usBuf.Length)
                    return "";

                ushort byteLen = BitConverter.ToUInt16(usBuf, 0);
                IntPtr cmdPtr = new IntPtr(BitConverter.ToInt64(usBuf, 8));
                if (byteLen == 0 || cmdPtr == IntPtr.Zero) return "";
                int capped = Math.Min((int)byteLen, 8192);
                byte[] strBuf = new byte[capped];
                if (!ReadProcessMemory(h, cmdPtr, strBuf, capped, out readBytes) || (int)readBytes <= 0)
                    return "";
                return Encoding.Unicode.GetString(strBuf, 0, (int)readBytes);
            }
            catch { return ""; }
            finally { CloseHandle(h); }
        }

        static IntPtr ReadIntPtr(IntPtr hProcess, IntPtr address)
        {
            byte[] buf = new byte[8];
            IntPtr readBytes;
            if (!ReadProcessMemory(hProcess, address, buf, 8, out readBytes) || (int)readBytes != 8)
                return IntPtr.Zero;
            return new IntPtr(BitConverter.ToInt64(buf, 0));
        }

        static string StripExe(string name)
        {
            return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? name.Substring(0, name.Length - 4)
                : name;
        }
    }
}
