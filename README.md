# Windscribe Watchdog

> Unofficial community tool. Not affiliated with or endorsed by Windscribe Limited.

Small Windows tray app for the installed Windscribe **2.24.13**. Uses Windows Forms and the system .NET Framework 4.8; no Electron, browser, bundled runtime, credentials, or administrator requirement. Compiled binaries are not included; build them with `build.ps1` (below) first.

**Reconnection cannot guarantee zero IP exposure while the VPN is down.** A running process, a polling check, and even Windscribe's “Connected” report do not prove every flow is protected. LAN and split-tunnel exclusions intentionally bypass the VPN. “Never without VPN” cannot be guaranteed by this watchdog. Your existing Always On firewall setting was preserved; its interaction with bypass traffic was not verified.

## Run, install, build

Run `app\WindscribeWatchdog.exe` for the tray. Right-click it for status, reconnect, pause 15 minutes/1 hour, resume, logs, or exit. Pausing/exiting leaves Windscribe's current connection alone. Pause before manually disconnecting; otherwise recovery is requested.

From this folder in ordinary PowerShell:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\install.ps1
```

This installs under `%LOCALAPPDATA%\WindscribeWatchdog\app` and creates a shortcut in **this user's Startup folder**. It starts after Windows sign-in, including after a reboot; it does not connect before sign-in. Options: `-NoStartup`, `-NoStart`. Nothing changes the system execution policy.

Build and test, using the compiler supplied with Windows' .NET Framework:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -RunTests
```

Close the watchdog before building over a running copy. The generated app is an unsigned managed Windows executable. Source is in `source/`; tests and repeatable resource measurement are in `tests/`.

## Recovery and pinned locations

One serialized check runs approximately 10 seconds after the previous check completes. Windows network/address events and sleep/resume events request an earlier, coalesced check. No interface probing, public-IP lookup, HTTP traffic, route changes, or firewall commands are used by the watchdog.

`windscribe-cli status` supplies the tunnel and tunnel-test state. Pending tests, network interference, connecting, and disconnecting are never treated as healthy tested connections. An active attempt is allowed to finish; after five minutes it can generate a notification, but it is not forcibly restarted. Unknown/translated status causes observation to stop controlling the VPN until usable status returns.

If the GUI exits, it is launched separately with a hidden-window request. Windscribe may still show its own UI or a login prompt. A stopped/failed helper service requires user attention; the watchdog never elevates or restarts services.

The first two connection requests use **`connect -n`**, retaining Windscribe's remembered location, protocol, and normal saved-pin behavior. Windscribe itself applies saved pins and handles pin failure; pin matching is not independently verified. Ordinary pinned IPs are not the CLI's paid `static` IP targets. The watchdog does not read or rank your complete favorite-IP list.

For the observed **Philadelphia – Sunny** connection, attempts 3–4 can request **Philadelphia**, and attempts 5–6 can request **US**. A country command selects a random matching location, **not the closest**. Fallbacks engage only after a healthy connection in the configured city is observed in that run; a different manually selected city disables these fallbacks. Cold startup without an observed connected city uses the remembered location only. No explicit global `best` fallback is sent; Windscribe's bare-connect command itself uses best if it has no remembered location.

Edit the watchdog's own `%LOCALAPPDATA%\WindscribeWatchdog\data\recovery.ini`, then restart the watchdog, to change or disable city/country fallback. Use only a verified city and its matching ISO country code. This file is **not** a Windscribe preference file. Fallback requests can change Windscribe's remembered location as a normal connection command would.

Requests get at least 90 seconds of connection grace; launch requests at least 30 seconds. Exponential delay grows to 300 seconds. At most six recovery actions occur in a batch and rolling 15-minute window, followed by a full 15-minute cooldown before a new batch. No requests occur while Windscribe reports no Internet. A CLI busy/unissued request gets a short retry instead of connection grace. “Reconnect now” restarts a connected tunnel at your request, resets the retry budget, and still does not interrupt an active attempt.

## Settings, privacy, and Iran bypass

The app writes only its own pause timestamp, configuration, and diagnostic logs. It never writes Windscribe settings or supplies protocol/port overrides, logs in/out, rotates IPs, edits routes/firewall rules, or disables split tunneling. Existing LAN and 47 website exclusions are left in place; **their traffic paths have not been verified**.

Logs contain fixed status labels and timestamps only, with four files of about 128 KiB each. Raw CLI output, locations, IPs, account data, tokens, and browsing are not saved. Documented Qt `QT_LOGGING_RULES=*=false` applies only to watchdog-launched CLI children, suppressing Windscribe CLI status logging. Windscribe still opens/rotates an empty CLI log. The GUI/service's own independent logging remains Windscribe's responsibility. Notifications are limited to persistent failures or required action, at most once per hour.

**Automatic Iran-wide bypass is not installed.** Windscribe's documented Windows CLI has no country-exclusion/rule-import control. Destination-country IP routing also differs from “Iranian websites,” and raw Windows routes may conflict with your existing Always On firewall. Implementing it here through undocumented preference edits or firewall changes would violate the requested constraints. Your 47 exclusions remain the current bypass policy.

## Reverse startup or uninstall

```powershell
# Disable only watchdog startup:
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\startup.ps1 -Remove
# Enable it again:
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\startup.ps1
# Stop/remove installed app, startup shortcut, its configuration, pause state, and logs:
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\uninstall.ps1
# Or preserve its data/logs for diagnosis:
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\uninstall.ps1 -KeepLogs
```

The installed `app\uninstall.ps1` also works. Uninstall leaves Windscribe, its service, connection, and settings alone. The delivered source/package folder is not deleted; delete that folder separately if desired. Control switches also work on the EXE: `--pause15`, `--pause60`, `--resume`, `--reconnect`, `--exit`.

See `VALIDATION.md`, `INTERFACES.md`, and the JSON reports for measured results and limits. Live disconnect recovery is **unproven**: the user manually reconnected during the test. Remaining disruptive tests were stopped to keep this chat reachable.
