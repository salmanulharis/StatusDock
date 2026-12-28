# StatusDock test report (0.1.2, updated for 0.1.3 and 0.1.4)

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

`dotnet test tests/StatusDock.Core.Tests`: **157 passed, 0 failed** (0.1.4; 142 in 0.1.3).

| Area | What is covered |
|---|---|
| Session state machine | Running → Waiting → Running → Responded; Responded ≠ Completed; Completed only when the turn's own task list is done; background tasks update on any hook and clear on session end or process death; a task without a status is not counted as running; an unknown or missing CLI status becomes Unknown and never overrides hook evidence; an open but idle chat is Idle; a CLI-busy session shows its current activity time; no inferred interrupt without hooks; restart restore; liveness; subagents |
| Privacy filter | Prompts, tool input/output, messages and transcript paths are dropped; per-user pipe |
| HRM | Documented response shapes; **only `me/status`, `attendance` and `attendance/punches` are ever requested, and any other path is refused**; Bearer key, `/api/v1`, GET only, HTTPS only; 401/403/404/429/5xx mapping; worked time = settled pairs + the open period (never time since the first punch-in), including **overnight shifts**; latest punch-out from `/me/status` when punch rows aren't permitted, but never yesterday's; full history only every 30 min; missing `attendance.read` notified once with a 30-min retry; punch-history permission re-checked after 6 h; disconnect forgets cached data; prompt retry after network restore; yesterday's cache never shown as today |
| Claude settings integration | **Preview writes nothing and matches what Install writes**; Install refuses if `settings.json` changed after the review; missing file shown as "created"; already-installed shows no change; unrelated settings and hooks preserved; byte-exact backup and rollback; a user status line is chained and restored |
| Taskbar strip layout | Placed exactly in the gap between the app buttons and the tray; gaps scale with DPI; width capped; hidden when the content doesn't fit, for full-screen apps, an auto-hidden taskbar, a vertical or missing taskbar, or an unknown layout; settings keep the four sections once, in the user's order; new settings show all four; schema-2 strip settings migrate once, keeping sections the user had hidden hidden; worked time uses `H:MM`; appearance defaults reproduce the approved design, older files get defaults, invalid values are clamped, overall scale multiplies each size, Claude and Codex sizes are independent, sizes too tall for the taskbar are clamped (rounded down), tighter spacing exists for every spacing choice |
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

## 5. Live monitoring fixes (0.1.3)

**Root causes found:**
- **Usage stopped updating.** Usage arrived only through the status line. The Cursor / VS Code panel never runs the status line, so values updated only when Claude Code was used in a terminal, and showed "Last updated 1h 11m ago".
- **Session corrections waited for the next poll.** With hooks enabled, `claude agents` was polled only every 60–300 s, so anything a hook missed waited that long; for example, a permission prompt answered without a tool event.
- **"0 Running" beside "1 running in the background".** The background count is the task list Claude Code reports when a turn ends. It belongs to sessions that are no longer *Running*, and the popup labelled it as "running in the background". Live subagents were also counted as "tasks", with the task list's report age.
- **Times didn't describe the current state.** Session rows showed the time since the last hook, so a session working through a long tool call read "5m ago". A StatusDock restart also reset "working since" times.
- **Stale usage looked like a general fault.** The overall status said "Some data is stale" whenever usage was old, even when attendance and sessions were current.

| Check | Result |
|---|---|
| 19 new unit tests: a cached repeat of the usage report is not shown as fresh; /usage report parsing (including that its text output is never kept), refresh policy (gap, backoff, on view, after a turn, on reset), reconciliation of a missed or answered prompt, one state per session, tasks vs subagents vs background agents, restart keeps start times | **SIMULATED ✅** |
| `claude -p /usage` (Claude Code 2.1.333) | **LIVE ✅** handled locally: `num_turns` 0, `total_cost_usd` 0, structured `usage_report` with 5-hour and weekly percentages and reset times; no hooks fired (`--setting-sources ""`); about 4–7 s wall time and about 4 s CPU at below-normal priority |
| Usage refresh in the app | **LIVE ✅** refreshed after turns ended and when the popup was opened, even for one second (refresh finished 5 s later); the popup showed fresh 5-hour and weekly values ("Updated 1m ago") with no terminal session |
| Session status latency, 6 minutes across several Cursor sessions (Claude Code's own status timestamps vs StatusDock's transition log) | **LIVE ✅** 12 of 12 changes reflected; hook-driven changes in 0.07–0.4 s; a permission prompt answered without a hook event was corrected by reconciliation in 0.6 s |
| StatusDock's own /usage run during that window | **LIVE ✅** its short-lived session never appeared in the session list |
| Subagent in a Cursor session | **LIVE ✅** start and stop tracked; shown as a subagent, separately from background tasks |
| Restart while a session was working | **LIVE ✅** the session showed "working 9m 24s" (its real start), not the time since StatusDock restarted |
| Overall status with older usage values | **SIMULATED ✅** shows "Last known values" on the usage widget only |
| Demo mode (0.1.3) | **REAL ✅** no watcher, no /usage run, no child processes, 0 outbound connections; real settings, Claude settings and HRM credential unchanged |
| No inference tokens (pre-release check, the exact command StatusDock runs) | **LIVE ✅** `num_turns` 0, `total_cost_usd` 0, input/output/cache tokens 0, no model usage, 0 ms API time |
| Network blocked (dead proxy, unresolvable proxy) | **LIVE ✅** no error, no tokens; Claude Code answers from its **cached** report (identical values and reset timestamps to the microsecond). Found before release and fixed: a cached repeat now keeps its original update time, so it is never shown as just updated, and repeats back off up to 16 min |
| Memory and CPU, 10 minutes with several active Cursor sessions | **LIVE ✅** private memory flat at 288–293 MB (no growth); working set trimmed back to 36–63 MB; handles 865–916; threads 47–53; CPU 1.13 % of one core |
| Settings, HRM key, Claude integration, taskbar preferences after the update | **LIVE ✅** `settings.json` not rewritten; HRM key present and attendance syncing; Claude `settings.json` unchanged (14 hooks plus status line); strip on, Compact, same items and order |
| Resource use, 3 minutes steady state | **LIVE** 2.25 % of one core for StatusDock itself over 3 minutes, including a popup open; the usage report adds about 4 s of CPU per run in a separate low-priority process, which works out to under 1 % of a core while Claude is in use |

## 5b. Claude usage synchronisation (0.1.4)

**Root cause of the stale values in 0.1.3**, from the app log of 1–2 Dec:
- Checks succeeded every few minutes until 09:26.
- At 09:43:19 one `/usage` run returned no report. Claude Code rewrote its sign-in file 17 s later, so the miss coincided with a sign-in renewal.
- 0.1.3 treated any single miss as "this Claude Code version doesn't support the report" and paused usage checks for 24 hours, so the strip stayed at 42 %.
- Separately, the Refresh button never ran a usage check.

**The accidental cost reported during the investigation:**
- Two manual test runs typed in Git Bash (not StatusDock) had `/usage` rewritten by MSYS into `C:/Program Files/Git/usage`. Claude Code received that as a prompt and ran a real model turn: `num_turns` 1, $0.110 and $0.101 at API-equivalent rates.
- StatusDock passes its arguments without a shell and was not involved. In every StatusDock check where the output was examined, `num_turns` was 0 and the cost 0.
- 0.1.4 adds safeguards so that even an accidental prompt cannot be processed (below).

| Check | Result |
|---|---|
| 15 new unit tests: <br>• response fingerprints, including after a restart <br>• an older copy never replacing newer values <br>• a changed percentage with an identical reset timestamp counted as new <br>• the same percentage from a new fetch counted as fresh <br>• account switch <br>• 3-minute, locked and on-view cadence <br>• backoff of 1, 2, 4, 8, 15 min and never longer <br>• Refresh skipping the backoff but respecting the 65-s gap <br>• sign-in classification <br>• safety check on a replay of the accidental model turn <br>• constant arguments <br>• scheduler consistency over 20,000 random states | **SIMULATED ✅** |
| Claude Code's saved answer (2.1.333) | **LIVE ✅** reused for about a minute: 30 s after a fetch the response was reused; 103 s after, it was fetched again. It is stored in `~/.claude.json` with `fetchedAtMs`. The Cursor extension did not refresh it in 6 minutes of active use, so StatusDock has to ask |
| Each fetch has its own sub-second offset in `resets_at` | **LIVE ✅** 7 consecutive fetches, all different. Two fetches with identical percentages (15/45/4) were both recognised as fresh |
| `--model statusdock-local-command-only` with `/usage` | **LIVE ✅** report unchanged; init reports the safeguard model |
| `--model statusdock-local-command-only` with a non-command prompt (simulated accident) | **LIVE ✅** API refused it: `unrecognized_model` (HTTP 404), 0 input and 0 output tokens |
| Lighter check (`--strict-mcp-config --tools ""`) | **LIVE ✅** CPU per check 4.3 s → 2.7 s and wall time 5.5 s → 2.8 s; 24 claude.ai connectors no longer contacted. `--bare` was rejected: it drops the plan limits |
| The command StatusDock actually runs (captured from the live process) | **LIVE ✅** `claude -p /usage --output-format stream-json --verbose --no-session-persistence --setting-sources "" --strict-mcp-config --tools "" --model statusdock-local-command-only`, at Idle priority |
| Automatic sync, 0.1.4 (first build, 10:27–10:39), 5 cycles | **LIVE ✅** every 3 min; 5-hour 7 → 12 → 13 → 15 → 15 %, weekly 44 → 45 %; values and reset times identical to Claude Code's own data each time; each a genuine new fetch |
| Automatic sync, final build `454e287` (11:00–11:06) | **LIVE ✅** checks at 11:00:48, 11:03:48 and 11:06:48 (exactly 3:00 apart, 2.6–3.0 s each); 23/46/4 → 23/46/4 → 24/46/4 %, identical to Claude Code's data and reset times; no warnings |
| Refresh pressed 23 s after a check (popup button, via UI Automation) | **LIVE ✅** genuine check started at the end of the 65-s gap (10:56:19.6) and finished at 10:56:22.4. In the first build it was up to 15 s late; fixed in `454e287` |
| Refresh pressed 89 s after a check | **LIVE ✅** genuine check immediately: pressed 10:57:45.6, finished 10:57:48.5 |
| Resource use, 10 minutes, final build | **LIVE ✅** StatusDock itself 0.85 % of one core; private memory 246 → 242 MB; working set 43 MB. Plus one 2.6–3.0 s Idle-priority check every 3 min |
| Settings and connections after upgrading 0.1.3 → 0.1.4 (installer) | **LIVE ✅** `settings.json` and the integration manifest byte-identical; Claude settings unchanged (14 hooks plus status line); HRM credential present and HRM synced at 10:55:37 after the restart; autostart entry unchanged |
| Sign-in expiry, network loss, sign-in renewal triggering an immediate retry | **NOT TESTED** live: it would mean signing you out of Claude Code or cutting the network. Unit-tested. Without the trigger, the capped backoff still recovers within 15 min |

## 6. Not yet tested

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

## 7. Release packaging (v0.1.2)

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

## StatusDock v0.2.0

Results are in the [v0.2.0 notes](releases/v0.2.0.md#verification-windows-11-x64-codex-01740-alpha17-bundled-with-cursor).

How to verify Codex without side effects:

- **Quota and sessions:** run `CodexUsageMonitor` and `CodexSessionMonitor` in a small console probe that references `src/StatusDock.App/bin/Debug/net10.0-windows/StatusDock.dll`. Both are read-only.
- **Failure paths:** pass a locator to `new CodexUsageMonitor(cache, () => path)`: `null` (missing), a fake `codex.exe` that answers `initialize` and returns -32601 (unsupported), or any non-App-Server executable.
- **Hooks:** generate `hooks.json` with `CodexHooksIntegration` in a temporary folder, start `codex app-server` with `CODEX_HOME` set to it, and call `hooks/list`. Never edit `~/.codex` for tests.
- **Bridge path:** pipe a synthetic payload into the exact hook command. The log shows `Codex PermissionRequest for <id>`.
- **CPU:** compare against an idle .NET control process. A Restart Manager query costs about 100 ms of CPU, so watch how often it runs.

## StatusDock v0.2.1

Results and measurements are in the [v0.2.1 notes](releases/v0.2.1.md#verification).

How to measure: build `tools/Bench` in Release, then run `sdbench <exe> --warmup 30 --sample 200 --label x -- --background`. Stop the running app first. On the real profile use only the installed exe, because any other copy rewrites the startup entry; otherwise add `--demo`. Compare private memory, not the working set.
