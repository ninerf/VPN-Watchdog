# Inspected interfaces — 6 October 2026

Local inspection found Windscribe GUI and CLI **2.24.13** at `C:\Program Files\Windscribe`, with `WindscribeService` running and Automatic. The CLI has a valid Windscribe Limited Authenticode signature. .NET Framework release 533320 and its compiler were present; no .NET SDK was required.

Installed `windscribe-cli.exe --help` explicitly advertises:

- `status`: login, connection and account information.
- `connect [options]`: last connected location; best if there is no history.
- Named city/nickname/region/ISO-country connection requests; matching location selection can be random.
- `-n`: nonblocking connection/disconnection control.
- `locations fav`: favorites; GUI builds open the GUI rather than expose a usable terminal list.
- Firewall, login/logout, static IP, IP rotation and log-upload operations: present, but **never used by the watchdog**.

Read-only installed status showed logged in, connected to Philadelphia – Sunny, IKEv2:500, and Always On firewall. Public/VPN IP and account-output fields were not saved to deliverables.

Chosen control interface: bundled CLI, with its documented command grammar. Chosen status: its reported tunnel state, including the tunnel-test marker and network-interference suffix. No supported public status-event subscription was found. NetworkChange and Microsoft.Win32.SystemEvents provide Windows network/wake hints; the fallback timer still queries actual client tunnel state. Process presence is used only to decide whether to launch the GUI.

SCM `ServiceController` reads helper-service status. No helper-service control or direct Windscribe IPC protocol is used. Launching `Windscribe.exe` is the normal application entry point; hiding is a Windows launch hint, not a guarantee that Windscribe will never display UI.

The vendor's published frontend source applies favorite pinned hostname/IP data on normal connection requests. This supports leaving pin handling to Windscribe; exact pinned-IP selection and failover were not live-tested. There is no supported CLI mode for “try these ordinary pinned IPs in order, remove the pin temporarily, then choose nearest server within a country.” No undocumented pin edits are performed.

Windscribe's CLI source normally logs status, including address fields. A child-only Qt logging rule suppresses those messages while preserving stdout for parsing. Local validation produced a zero-byte current CLI log. CLI startup still opens/rotates that log, so its disk use is low rather than zero. Existing GUI/service diagnostics are not modified or collected.

The parser currently supports the installed English output format. Future changes or another language yield unknown status and require attention; it does not change the user's language or guess tunnel protection.

Primary references:

- [Windscribe CLI documentation](https://github.com/Windscribe/Desktop-App/blob/master/skills/windscribe-cli/SKILL.md)
- [CLI status strings](https://github.com/Windscribe/Desktop-App/blob/master/src/windscribe-cli/strings.cpp)
- [CLI command dispatch](https://github.com/Windscribe/Desktop-App/blob/master/src/client/frontend/frontend-common/localipcserver/localipcserver.cpp)
- [Saved-pin connection path](https://github.com/Windscribe/Desktop-App/blob/master/src/client/frontend/frontend-common/backend/backend.cpp)
- [CLI logging](https://github.com/Windscribe/Desktop-App/blob/master/src/windscribe-cli/main.cpp)
- [Qt logging environment rules](https://doc.qt.io/qt-6/qloggingcategory.html)
- [Windscribe Windows split tunneling](https://windscribe.com/knowledge-base/articles/how-to-enable-split-tunneling-on-windows)

Online source inspection used public master source as corroboration, not a version-exact binary audit. Installed help/status observations govern the commands used here.
