# Validation and practical limits

Performed on this Windows PC on **6 October 2026**, against Windscribe **2.24.13**. This is a useful recovery helper, with incomplete live outage validation. It is not a traffic-protection guarantee.

| Behavior | Evidence | Result |
|---|---|---|
| Installed version/interfaces | Local version metadata, installed CLI help/status, SCM, vendor documentation/source | Verified |
| Actual client tunnel status | Live connected status; parser cases for connecting, disconnecting, pending test, interference, errors, duplicates and unknown format | Live observation + simulations passed |
| Disconnect recovery | Deliberate disconnect initially attempted; test observer competed with the CLI; user manually reconnected | **Unproven. The 45.12-second observation is not watchdog recovery** |
| Contention handling | Changed unissued requests to a 10-second defer without charging 90-second connection grace; policy tests passed | Fix tested in simulation; no subsequent live disconnect performed |
| Windscribe GUI exit/crash recovery | Absent-GUI snapshot schedules normal GUI launch; stopped service schedules attention | Policy tested; live crash test stopped before execution |
| Sleep/wake | PowerModeChanged suspend/resume handlers wired; active attempts remain untouched; pause recalculated on wake | Policy/source validation only; no Windows suspend/resume performed |
| Physical network loss/restoration | No Internet suppresses requests; restored Internet permits recovery, still subject to budget | Policy simulation only; physical adapter was not disabled |
| Windows startup | Startup shortcut launched the installed app; single-instance enforcement checked | Shortcut verified; full Windows reboot/sign-in not performed |
| Pause 15 minutes/1 hour; resume | Real control events set/clear persisted pause; startup shortcut restart preserves pause; early-startup pause checked | Passed without dropping VPN |
| Pause expiry | Exact policy time boundaries exercised | Simulated; no one-hour waiting test |
| Single-instance lock and exit | Second executable leaves one instance; exit removes tray process | Passed |
| Rotating logs | Boundary writes exercise rotation and four-file cap | Passed |
| Setup/uninstall | Startup addition/removal, uninstall with retained logs, reinstall | Passed; installed app running afterward |
| LAN and 47 split-tunnel sites | No specific endpoints supplied; no connection-rule/preference mutations exist in the implementation | **Traffic paths unverified; no proof of settings equivalence through a GUI export** |
| Login/protocol/last location/firewall | Initial and later read-only status both showed logged in, Philadelphia – Sunny, IKEv2:500, Always On | Observed unchanged during the completed checks; fallback switching not live-tested |
| Saved pins | Vendor source normally reads saved pin data on a normal connection request | Source-backed expectation; exact pins and unavailable-pin failover unverified |
| City/country fallback | Saved connection twice, configured city twice, country twice; other manually selected city disables fallback; unknown startup city does not infer a country | Simulated; no live server switching |
| Public IP/account logging | Raw output never written by watchdog; child-only Qt rule produces empty CLI status log | Verified on installed version; independent Windscribe GUI/service logs not audited |

The console policy suite reports **62 passing checks**. See `SETUP-VALIDATION.json` for the completed live setup/control checks. Source review also confirms that only normal connection requests can change Windscribe's remembered location; there are no firewall, route, split-rule, credential, protocol, logout, IP-rotation, or log-upload commands in the runtime.

The initial live test had an observer querying Windscribe separately every two seconds. Windscribe allows one CLI instance, so that observer could win the race between the watchdog's status and connect request. The original build charged an unissued request as an attempt and delayed retry. That was corrected. Since the user's manual reconnect restored this chat, the remainder of disruptive live tests was deliberately stopped. Those cases remain unproven rather than being reported as passing.

Measured over **121.08 seconds** of healthy connected idle time: watchdog CPU **1.0312 seconds**, averaging **0.8509% of one logical core**; sampled peak working set **60.88 MiB**, private memory **37.52 MiB**, and **0 bytes** of diagnostic-log growth. The executable is **29 KiB**. Five separate live status commands used a mean **0.0875 CPU seconds** each, with sampled working sets up to **12.83 MiB**. At a ten-second interval, their estimated additional CPU duty is **0.875% of one core**; this is an estimate, not a combined live-process measurement. Each sampled command completed successfully in about **0.14–0.25 seconds**.

`RESOURCE-USAGE.json` records the watchdog interval. `CLI-RESOURCE-USAGE.json` records the separate CLI measurements, taken with the watchdog paused and then resumed. CLI memory is transient and additive. These reports exclude the existing Windscribe GUI/service CPU and traffic; measurements are specific to this PC. Zero log growth does not mean zero disk I/O: the CLI opens/rotates an empty log on every invocation.

For a complete user-supervised acceptance test, use local observation that remains available without VPN, and do not run a competing Windscribe CLI while waiting for recovery. Observe the watchdog log and Windscribe GUI, then confirm `status` after recovery. Repeat a manual disconnect, GUI exit, real sleep/wake, physical network loss/restoration and Windows restart. Before and after, verify LAN connectivity to an actual local service and an excluded Iranian app/site through a suitable route/packet inspection method. Mere site loading, a connected status, or process presence is insufficient to establish the traffic path. No browsing/packet history should be added to diagnostic logs.

**Remaining interface limits:** English text parsing; no documented stream of tunnel events; no CLI access to rank all ordinary saved pins; country selection is random rather than nearest; country fallback requires a healthy observation of its configured city in the current run; an indefinitely stuck active attempt generates attention instead of being interrupted. The watchdog starts after user sign-in, not before it. Windscribe may show UI when launched.

**No zero-exposure promise:** status can be stale, checks have gaps, startup/reconnection takes time, and intended LAN/split exclusions bypass the tunnel. Existing Always On firewall was neither enabled nor disabled by this work, and its bypass semantics were not independently validated. Automatic Iran-wide bypass was not implemented through unsupported settings/routing changes.
