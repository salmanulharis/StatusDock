# StatusDock 0.1.2 test report

**Test machine:**
- Windows 11 Pro (build 26300), x64, with two 1920×1080 monitors at 100 %.
- Bottom taskbar on the primary monitor, with centred app buttons.
- Claude Code 2.1.333, used through the Cursor extension.
- .NET SDK 10.0.404.

Every result carries one of these labels:

- **LIVE**: checked on the real system with real services and real data.
- **REAL**: run on the real system, but with test input (for example demo sessions, or a test full-screen window).
- **SIMULATED**: unit tests with recorded or synthetic data. These prove the logic only, not the integration.
- **NOT TESTED**: needs other hardware, other Windows settings, or a user action that was not performed.

## 1. Automated tests (SIMULATED)

`dotnet test tests/StatusDock.Core.Tests`: **123 passed, 0 failed**.

| Area | What is covered |
|---|---|
| Session state machine | Running → Waiting → Running → Responded; Responded ≠ Completed; Completed only when the turn's own task list is done; background tasks update on any hook and clear on session end or process death; a task without a status is not counted as running; an unknown or missing CLI status becomes Unknown and never overrides hook evidence; an open but idle chat is Idle; a CLI-busy session shows its current activity time; no inferred interrupt without hooks; restart restore; liveness; subagents |
| Privacy filter | Prompts, tool input/output, messages and transcript paths are dropped; per-user pipe |
| HRM | Documented response shapes; **only `me/status`, `attendance` and `attendance/punches` are ever requested, and any other path is refused**; Bearer key, `/api/v1`, GET only, HTTPS only; 401/403/404/429/5xx mapping; worked time = settled pairs + the open period (never time since the first punch-in), including **overnight shifts**; latest punch-out from `/me/status` when punch rows aren't permitted, but never yesterday's; full history only every 30 min; missing `attendance.read` notified once with a 30-min retry; punch-history permission re-checked after 6 h; disconnect forgets cached data; prompt retry after network restore; yesterday's cache never shown as today |
| Claude settings integration | **Preview writes nothing and matches what Install writes**; Install refuses if `settings.json` changed after the review; missing file shown as "created"; already-installed shows no change; unrelated settings and hooks preserved; byte-exact backup and rollback; a user status line is chained and restored |
| Taskbar strip layout | Placed exactly in the gap between the app buttons and the tray; gaps scale with DPI; width capped; hidden when the content doesn't fit, for full-screen apps, an auto-hidden taskbar, a vertical or missing taskbar, or an unknown layout; settings keep every item once, in the user's order; weekly usage is the default strip item; an older configuration showing 5-hour is migrated once to weekly in the same position, with every other setting unchanged; Weekly / 5-hour / Both / None choice |
| Usage, settings | No data versus not provided, stale data, reset passed, alerts; a corrupt settings file falls back to defaults |

## 2. Real Windows checks

| # | Check | Result |
|---|---|---|
| R1 | **Taskbar strip on the real taskbar** | **REAL ✅** Placed exactly in the free gap; the measured layout matched UI Automation. After a tray icon was pinned and more apps opened, the gap shrank from 171 px to 139 px and the strip switched to the narrow layout instead of hiding (it had hidden in the previous build). |
| R2 | Strip interactions with injected mouse input | **REAL ✅** Hover opens the popup (about 0.3 s); moving away closes it (about 0.6 s); a click pins it; a second click closes it. |
| R3 | Strip hides for a full-screen window and returns afterwards | **REAL ✅** Hidden while the test window was active (logged as `FullScreen`), back within 3 s. |
| R4b | Punched-out badge (demo instance with an invented punched-out record for a fake host; the temporary dummy credential was removed afterwards) | **REAL ✅** **⚠ PUNCHED OUT** on an amber background when there is room; **⚠ OUT** in the narrow layout alongside the other items; steady, with no animation. Detection is unit-tested: OUT after a punch today → warning; on shift → normal; no data or no punch today → neutral. |
| R4 | Expanded strip layout, and fallback to compact when it doesn't fit | **REAL ✅** |
| R5 | Resource use, final 0.1.2 build running in the background with the strip | **REAL ✅** About 1.2 % of one core; working set about 65 MB; one process; no duplicate processes after a second launch. |
| R6 | `StatusDock-Setup.exe --silent` (0.1.2 pre-release, x64) | **REAL ✅** Per user, no admin prompt, about 3 s; autostart entry, Start-menu and desktop shortcuts, Apps entry. |
| R7 | In-app update, 0.1.2-beta.1 → beta.2 from a local feed | **REAL ✅** Updated and restarted; a marker setting was preserved. |
| R8 | Silent uninstall | **REAL ✅** App, data, autostart entry, shortcuts and Apps entry removed; HRM credential removed; Claude `settings.json` byte-identical. |
| R9 | Enable dialog → **Cancel** | **REAL ✅** `settings.json` hash and timestamp unchanged; no backup, manifest or chain file written. |
| R10 | ARM64 packages | **REAL ✅** for the files themselves: `StatusDock.exe`, `statusdock-bridge.exe` and `coreclr.dll` are ARM64 and self-contained. Running them is **NOT TESTED** (no ARM device). |
| R11 | Dashboard closed → app keeps running in the tray, popup still works | **REAL ✅** |
| R12 | Real `claude -p` → hooks → bridge → StatusDock (0.1.0 cycle) | **REAL ✅** |

## 3. Live verification with the user's accounts

| Item | Result |
|---|---|
| **HRM connection** (key entered by the user in Connections) | **LIVE ✅** Key verified with read-only GETs and stored in Credential Manager. The popup showed on shift, worked time, first and latest punch-in, latest punch-out, and the expected finish time, all updating live. *The user's comparison with the HRM dashboard is still pending.* |
| **Claude Code integration** (enabled by the user through the preview dialog) | **LIVE ✅** All 14 hooks and the status line were added. The user's own settings (`autoUpdatesChannel`, `theme`, `switchModelsOnFlag`) were kept, and a backup was made. |
| **Session states with hooks** | **LIVE ✅** Hook events arrive within seconds and states show as *Running* and *Responded* instead of *Busy*. Claude Code's busy/idle list and StatusDock agreed for all live sessions, and two sessions that closed were removed. |
| **"Busy" means a turn is in progress, not just an open chat** | **LIVE ✅** Sessions turned idle within 2 s of their conversation file's last write. Busy sessions kept writing to their conversation files (timestamps only were read). |
| **5-hour and weekly usage in the Cursor panel** | **LIVE: not available.** The status line was never run (0 calls) while hooks arrived. The Claude Code chat panel in Cursor/VS Code doesn't run custom status lines, and no other documented, non-interactive source exists. StatusDock shows *Unavailable* with this explanation and never estimates. Usage appears after Claude Code is used once in a terminal (not yet tried live). |
| **5-hour and weekly usage from a terminal Claude Code session** | **LIVE ✅** Received through the status line from a Claude Code session in a terminal: real 5-hour and weekly percentages with reset times, shown in the popup and dashboard and as a bare percentage on the strip. |
| **Strip usage switched to weekly on the user's real configuration** | **LIVE ✅** `schemaVersion` 1 → 2; Weekly took 5-hour's position; no other setting changed (compared before and after). The strip showed the live weekly value. |

## 4. Demo-mode isolation (release-blocking fix)

**Root cause of the two leaks.** "Demo" was only an environment variable that moved the data folder. Credentials (Windows Credential Manager is per user, not per folder), the network, the HRM address default, `~/.claude`, Claude Code discovery, the hook pipe and autostart all stayed real. A demo settings file that failed to load fell back to production defaults: the real HRM address, therefore the real key, therefore real requests.

**Fix.** That variable is gone. `--demo` builds a separate profile with an in-memory credential store (one dummy key), a network handler that serves only `hrm.demo.invalid` and throws for anything else, a fixed session list (no process started), a dummy Claude settings path, no bridge, autostart or updates, and its own single-instance name. Setup failures abort; there is no code path from a demo to the production profile.

| Check | Result |
|---|---|
| 16 regression tests: missing, corrupt or hostile demo settings; folder overlapping the real data; setup failure; credential isolation; network blocking; the HRM monitor pointed at the real host | **SIMULATED ✅** all pass |
| Demo running beside the real instance for 60 s | **REAL ✅** 0 outbound TCP connections; no child processes (no `claude.exe`); real settings, Claude `settings.json`, autostart entry, HRM credential and data files unchanged |
| `--demo --demo-dir <real data folder>` | **REAL ✅** refused with a message, exit code 2, nothing written to the real folder |
| Documentation screenshots | Regenerated with `--demo`; reviewed and contain only invented data. Screenshots showing other installed apps' tray icons were removed. |

## 5. Not yet tested

| Item | Why |
|---|---|
| HRM values compared with the HRM dashboard | Needs the user to compare the two side by side |
| Waiting-for-approval detection in the Cursor panel | Needs a real approval prompt |
| Hover over the **tray icon** with a physical mouse | Windows doesn't send tray hover events for injected input; strip hover was tested instead (R2) |
| Display scaling of 125–200 %, auto-hide taskbar, vertical taskbar, taskbar on another monitor | Would require changing the user's Windows settings; the placement rules are unit-tested |
| Explorer restart | Would close the user's File Explorer windows; the code looks up the taskbar again on every tick |
| Sleep/resume and network loss with HRM connected | Not done on the user's PC; the backoff and retry logic is unit-tested |
| Upgrade 0.1.1 → 0.1.2 and uninstall **after** connecting HRM and Claude | Intentionally not repeated: uninstalling would remove the user's live connections (the mechanism was tested in R6–R8) |
| ARM64 run, Windows 10 | No such hardware or OS available |

## 6. Release packaging (v0.1.2)

| Check | Result |
|---|---|
| Unit tests on the release source | **SIMULATED ✅** 123 passed, 0 failed |
| Binaries correspond to the committed source | **REAL ✅** no source file changed after the release build; only the default `Version` in `Directory.Build.props` and `build-release.ps1` was raised to 0.1.2, which the build already passed explicitly (`-Version 0.1.2`) |
| Executable architecture (PE header) | **REAL ✅** `StatusDock-Setup.exe` and `StatusDock-Portable.exe` are x64; the `-arm64` files are ARM64 |
| ZIPs extract and contain only the two programs plus `INSTALL.txt` | **REAL ✅** both ZIPs; extracted files are byte-identical to the build output |
| `SHA256SUMS.txt` | **REAL ✅** every ZIP and installer verified against it |
| Extracted x64 portable starts | **REAL ✅** started from the extracted ZIP in `--demo` mode, ran with 0 outbound connections, then closed |
| Packages contain no settings, credentials or personal data | **REAL ✅** the installer package holds only application files; binaries scanned for API keys, tokens, email addresses and private project names: none found |
| ARM64 executables run | **NOT TESTED** no ARM64 hardware |
