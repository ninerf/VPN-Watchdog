# Inspected Interfaces — Hiddify 5.9.15, Windscribe, and Claude

## Hiddify (Installed `5.9.15+50915`)

- **Install directory**: `C:\Program Files\Hiddify` (`Hiddify.exe`, `HiddifyCore.exe`, `HiddifyCoreEngine.exe`, `sqlite3.dll`).
- **User data directory**: `%APPDATA%\Hiddify\hiddify`
  - `db.sqlite` (`profile_entries` table: `id`, `type`, `active`, `name`, `url`, `total`, `upload`, `download`, `pinned`) — opened read-only via `sqlite3.dll` (`SQLITE_OPEN_READONLY`) with fallback scanning of `configs\*.json` (skipping `*.tmp.json`).
  - `data\current-config.json` (`experimental.clash_api.external_controller`, `secret`, `inbounds` `mixed`/`tun`).
- **Local Clash API (`sing-box 1.15.0-alpha.13`)**:
  - `GET /version`, `GET /proxies`, `GET /proxies/{node}/delay?timeout=...&url=...`, `PUT /proxies/select` (`{"name":"..."}`).
  - All local Clash HTTP requests bypass Windows system proxy (`WebRequest.Proxy = null`) so a broken system proxy never blocks local inspection or recovery.
- **Isolated Probing & Managed Failover (`HiddifyCore.exe build` + `srun`)**:
  - `HiddifyCore.exe run` binds gRPC `127.0.0.1:17078`, which collides with a running `Hiddify.exe` GUI. To avoid interfering with the live GUI or port `17078`, background probes and managed failover first compile a sing-box config via `HiddifyCore.exe build -c ... --in-proxy-port ... --web-port ... --web-secret ...` and then execute `HiddifyCore.exe srun -D <dir> -c <built.json>` (with `<dir>\data` present and `ENABLE_DEPRECATED_LEGACY_DNS_RULE_STRATEGY=true` in the child environment).
  - Managed failover binds dedicated ports (`ManagedMixedPort=12336`, `ManagedClashPort=16758`), stages `managed.next.json` before stopping any active core, merges existing `ProxyOverride` entries on activation and restores them on stop, and excludes GUI ports (`12334`/`16756`) so Hiddify GUI can connect at any time without `bind: 12334` conflicts; when Hiddify GUI reconnects, `VpnWatchdog` automatically yields and stops its managed core (only clearing `ProxyEnable` if registry `ProxyServer` still points to the stopped managed port).
  - End-to-end HTTP checks try `TestUrl` with fallback to `cp.cloudflare.com/generate_204` and `connectivitycheck.gstatic.com/generate_204`; background probing is manual-only by default (`AutoBgProbe=0`) with bounded concurrency (`<= 2` nodes per batch) and fast-first emergency failover checks live GUI health immediately before starting managed core.
  - Subscription refresh uses `HttpWebRequest` (`SubUpdateRetries=3` attempts) + `HiddifyCore.exe parse <raw> -o <outJson>` into `%LOCALAPPDATA%\VpnWatchdog\data\subs\<id>.json` without modifying Hiddify's files or logging subscription URLs.
  - Hiddify and Windscribe process checks use `OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)` + `QueryFullProcessImageNameW` so elevated VPN processes in the same Windows session are detected accurately from the unelevated watchdog.
  - Background probes always use temporary `-D <tempProbeDir>`, free ephemeral ports, a random per-probe Clash secret, and **omit** `--system-proxy` and `--tun` inside a Win32 Job Object (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`).
  - Traffic wiring checks inspect `HKCU\Software\Microsoft\Windows\CurrentVersion\Internet Settings` (`ProxyEnable` + `ProxyServer`) for `system-proxy` mode or active non-Windscribe tunnel adapters for `tun` mode, followed by an HTTP 204/200 check strictly routed through the local mixed proxy (`AllowAutoRedirect = false`).

## Windscribe (`2.x`)

- Discovered via Uninstall registry (`DisplayName = "Windscribe"`).
- Inspected via `windscribe-cli.exe status` (`QT_LOGGING_RULES=*=false` child-only), SCM (`WindscribeService`), and `Windscribe.exe` process check.
- Fixes applied from `%LOCALAPPDATA%\WindscribeWatchdog\data\logs\watchdog.log(.1)`:
  1. `Login state: Logging in` treated as transient sign-in rather than `"Login required"`.
  2. Cold-start & persisted city recovery plan enabled for configured `City`/`Country` unless a different city was explicitly selected.
  3. CLI contention (`CliBusy`) and transient errors separated from unrecognized output format.
  4. Rolling 15-minute `actions` queue and `cooldownUntil` cleared after 30 seconds of stable tunnel connection.

## Claude Targets

- **Claude Desktop (MSIX / local)**: `claude.exe` under `\WindowsApps\Claude_...`, `\AnthropicClaude\`, or `\AppData\Local\Claude\`.
- **Claude Code CLI**: standalone `claude.exe` (e.g., `%USERPROFILE%\.local\bin\claude.exe`) and `node.exe` processes whose PEB command line references `@anthropic-ai/claude-code` or `claude-code\cli.js` (read via `NtQueryInformationProcess` + `ReadProcessMemory` on x64).
- **Protected processes**: VPN executables (`Hiddify*`, `Windscribe*`, `xray`, `wxray`), the watchdog itself, and Windows shell/system processes are excluded on a hard-coded allowlist.
