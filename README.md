# VPN Watchdog (Hiddify + Windscribe + Claude Guard)

> Repository: `ninerf/VPN-Watchdog` (expanded from Windscribe Watchdog). Unofficial community tool; not affiliated with or endorsed by Hiddify or Windscribe Limited.

Lightweight Windows tray watchdog built on `.NET Framework 4.8` and Windows Forms (`app\VpnWatchdog.exe`, zero bundled runtime, no administrator elevation required). Supports **Hiddify (v5.9.15)** and **Windscribe**, lets you switch your active VPN directly from the tray/config/CLI, prevents rapid Hiddify IP rotation, probes subscriptions & anti-DPI settings in isolated background workers, and stops Claude tasks whenever the VPN is not verified active.

## Key Features

- **Selectable Active VPN + Auto Failover**: Choose `Hiddify`, `Windscribe`, or `Auto (Primary + Failover)` from the tray menu (`Active VPN`), `watchdog.ini`, or `--vpn-hiddify` / `--vpn-windscribe` / `--vpn-auto`.
- **Hiddify Always-On + Sticky IP (`PinSingleNode=1`)**:
  - Detects when Hiddify's `select` outbound points to a rotating balancer/URLTest group (such as `balance` or `lowest`) and pins it to the currently active concrete proxy node first (`RotatingGroupCurrentNode` + e2e verification with automatic rollback on failure), avoiding IP changes and multi-node probe bursts.
  - Verifies Windows proxy/TUN wiring and end-to-end HTTP 204/200 traffic with multi-endpoint fallback (`TestUrl` -> Cloudflare -> Google connectivitycheck) so a single flaky check URL never causes false disconnects.
  - Confirms GUI disconnects for `DisconnectConfirmChecks=4` ticks before launching managed failover, re-checks live GUI health immediately before starting managed core, preserves `ProxyOverride` rules during managed failover, and only switches nodes after `NodeFailThreshold=3` confirmed failures.
- **Isolated Background Subscription Refresh & Anti-DPI Prober**:
  - Discovers local Hiddify profiles from `%APPDATA%\Hiddify\hiddify\db.sqlite` (read-only) and `configs/*.json`, plus any custom entries in `[hiddify_subs]`.
  - Refreshes subscription payloads up to `SubUpdateRetries=3` times (`HttpWebRequest` + `HiddifyCore.exe parse` into `%LOCALAPPDATA%\VpnWatchdog\data\subs\<id>.json`, never modifying Hiddify's files or logging URLs) before probing/failover.
  - Background probes run on manual tray/CLI trigger by default (`AutoBgProbe=0` so healthy connections stay undisturbed), testing in bounded concurrency batches inside isolated temporary `-D` directories (`22410+`, no `--system-proxy`, no `--tun`, Job Object cleanup).
  - If Hiddify stays disconnected or unreachable past confirmation checks, runs fast-first emergency failover (`HiddifyCore.exe` staged-then-swapped on dedicated ports `12336`/`16758`), and automatically yields back to Hiddify GUI as soon as GUI reconnects.
- **Claude Task Guard (`[claude_guard]`)**:
  - Monitors the active Windows session for Claude Desktop (`claude.exe`), Claude Code CLI (`claude.exe`), and Node-launched `@anthropic-ai/claude-code` processes (`node.exe` command-line inspection via PEB).
  - Terminates matching Claude processes immediately on hard VPN down (`KillImmediatelyOnHardDown=1`) or after `GraceSec` (default `5s`) on degraded states, including while recovery is paused (`GuardWhenPaused=1` by default).
  - Strictly protects VPN processes (`Hiddify*`, `Windscribe*`), the watchdog itself, and OS processes.
- **Windscribe Bug Fixes Resolved from Production Logs**:
  - `Login state: Logging in` is no longer misclassified as `Login required` on startup/wake.
  - Configured `[windscribe]` `City`/`Country` fallback works on cold disconnected startup and persists `last_city.txt` while still disabling fallback if you manually connect to a different city.
  - `windscribe-cli.exe` contention (`CliBusy`) defers briefly without logging false `"Status unavailable or unsupported"` errors or consuming retry budget.
  - Rolling 15-minute `actions` retry queue and `cooldownUntil` now clear properly after 30 seconds of stable tunnel connection.

## Build, Run, and Install

From this directory in PowerShell:

```powershell
# Build app\VpnWatchdog.exe and run the test suite:
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -RunTests

# Install to %LOCALAPPDATA%\VpnWatchdog\app and register Startup shortcut:
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\install.ps1
```

Options for `install.ps1`: `-NoStartup`, `-NoStart`.

### CLI & Control Switches

Because `VpnWatchdog.exe` is a Windows GUI tray executable, pipe synchronous CLI output in PowerShell (`| Out-String`) so PowerShell waits and captures stdout:

- `--status` — Read-only status check across Hiddify, Windscribe, and Claude Guard (`.\app\VpnWatchdog.exe --status | Out-String`; no IPs/secrets printed)
- `--probe-once` — Refresh Hiddify subscriptions (`SubUpdateRetries` tries) and run one isolated profile/preset ranking pass (`.\app\VpnWatchdog.exe --probe-once | Out-String`)
- `--release-failover` — Stop managed failover core and return control to Hiddify GUI
- `--vpn-hiddify` / `--vpn-windscribe` / `--vpn-auto` — Switch active VPN on a running instance
- `--claude-guard-on` / `--claude-guard-off` — Toggle Claude Guard on a running instance
- `--reconnect`, `--probe-now`, `--pause15`, `--pause60`, `--resume`, `--exit`

## Uninstall or Disable Startup

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\startup.ps1 -Remove
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\uninstall.ps1
# Or preserve config/logs:
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\uninstall.ps1 -KeepLogs
```

## Privacy & Exposure Caveats

- **No zero-exposure promise**: Polling checks run on a timer (`CheckIntervalSec=10` / `ConfirmDelaySec=2`) and process termination happens after a drop is observed. Brief packet leaks before detection or before Claude exits are still possible in `system-proxy` mode. For strict leak prevention, enable Hiddify **TUN** mode or OS firewall rules.
- **Zero-secret logging**: Rotating logs (`%LOCALAPPDATA%\VpnWatchdog\data\logs\watchdog.log`, 4 × 128 KiB) record fixed status labels and timestamps only. Subscription URLs, Clash API secrets, IPs, and raw Windscribe CLI output are never logged or committed.
