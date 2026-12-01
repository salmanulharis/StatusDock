# StatusDock 0.1 test report

Test machine: Windows 11 Pro (build 26300), x64, two 1920×1080 monitors at 100 %, Claude Code 2.1.333 (Cursor extension), .NET SDK 10.0.404.

Every result carries one of these labels:

- **REAL**: exercised end-to-end on the real system with real services.
- **SIMULATED**: unit tests with recorded or synthetic data. These prove the logic only, not the integration.
- **NOT YET TESTED**: needs the user, other hardware, or a real account action.

## 1. Automated tests (SIMULATED)

`dotnet test tests/StatusDock.Core.Tests`: **71 passed, 0 failed**.

| Area | What is covered |
|---|---|
| Session state machine (22 tests) | Running → Waiting → Running → Responded with permission prompts; elicitation versus idle_prompt; Responded ≠ Completed; Completed only when the turn's task list is done; background tasks block Completed; StopFailure; tool interrupt flag; several sessions per project with independent states; inferred interrupt only after the grace delay; a late Stop overrides an inference; a Stop inside the grace window prevents a false interrupt; **CLI-only sessions never get an inferred interrupt**; missed events recovered from the CLI; dead PID → Disconnected; unknown PID needs two absences; a live process is kept; liveness sweep; a 100-minute turn stays Running; events after SessionEnd ignored; restart restore → Unknown; history pruning; one transition per change; subagents |
| Privacy filter | Prompts, tool input/output, messages, task text and transcript paths are dropped; numbers kept; per-user pipe naming |
| `agents --json` parsing | The real observed shape; unknown fields; object and string `waitingFor`; non-array rejected |
| Worktrees | Linked worktrees grouped under the main repo; non-git and missing folders |
| Usage | No data versus not provided; independent windows; a passed reset is shown as reset (never 0 %); staleness; out-of-order updates; unknown windows labelled; persistence; bridge cache import; one threshold alert per period |
| HRM | Live worked minutes = settled + open period (breaks excluded); off-shift value; target, ETA and progress; voided punches; documented response shapes, plain and wrapped; client uses Bearer, `/api/v1`, **GET only, HTTPS only**; 401/403/5xx/404 mapping; missing key; shift start/end events (no event on first sync); target notified once; optional punch scope switches itself off after 403; auth failure notified once, data kept, slower retry; network backoff with a cap and staleness; yesterday's cache never shown as today |
| Claude settings integration | Unrelated settings and user hooks preserved; backup is byte-exact; idempotent; repair to a new path replaces only our entries; uninstall removes only our entries; nothing to remove → file byte-identical; user status line chained and restored; unparseable settings never overwritten; unexpected `hooks` shape refused; missing file created and rolled back; byte-exact rollback; quoting of paths with spaces |
| Settings | Corrupt file falls back to defaults and keeps a `.corrupt` copy; value normalisation |

## 2. Real end-to-end checks (REAL)

| # | Check | Result |
|---|---|---|
| R1 | Bridge invoked with payloads containing `SECRET` fields → per-user named pipe → listener | ✅ all hook and status-line messages delivered; **0** occurrences of `SECRET` |
| R2 | Bridge with no listener, invalid JSON, unknown mode | ✅ always exit 0, **no stdout** in hook mode; 86 ms average / 183 ms max wall time, including process start, with no listener; 73 ms with a listener |
| R3 | Bridge finds its owning `claude` process | ✅ walked the parent chain to the real Claude Code PID |
| R4 | **Real Claude Code** (2.1.333, headless, in a throwaway folder with project-local hooks) → bridge → StatusDock | ✅ dashboard showed *Session started → Finished responding → Session ended*; a real Windows notification "Claude finished responding" was sent |
| R5 | `claude agents --json --all` discovery on the real machine | ✅ found the Claude Code bundled with the Cursor extension automatically; listed 4–5 real sessions with correct folders; 127-sample timing: p50 351 ms, p90 608 ms, max 1171 ms |
| R6 | App start, tray icon, dashboard pages | ✅ Connections and Projects pages rendered with real data (dark theme); navigation driven through UI Automation, which also confirms accessible names |
| R7 | Popup | ✅ rendered with live data; placed 12 px above the taskbar, centred on the icon, inside the primary monitor's work area |
| R8 | Resource use (installed Release build, running in the background, 4 live sessions) | ✅ steady **0.65 % of one core**; ~133 MB private; working set trimmed to **~35 MB** when no window is open |
| R9 | `StatusDock-Setup.exe --silent` | ✅ per-user install, no admin prompt, Start-menu and desktop shortcuts, Apps entry, autostart pointing at the stable `current\` path |
| R10 | In-app update 0.1.0 → 0.1.1 from a local Velopack feed | ✅ updated, restarted automatically, settings preserved |
| R11 | Uninstall (`Update.exe uninstall --silent`) | ✅ app, data folder, shortcuts, autostart and Apps entry removed; Claude Code `settings.json` untouched |
| R12 | `StatusDock-Portable.exe` alone in an empty folder | ✅ ran, extracted the bridge from its embedded copy, **did not** register autostart |
| R13 | Dev and portable runs never register autostart; installed runs do | ✅ |

## 3. Not yet tested: needs you or other hardware

| Item | Why it isn't verified yet | How to verify |
|---|---|---|
| **HRM with your real account** | Needs your personal API key; I didn't create one on your behalf | Connections › HRM › paste a key with `attendance.read` › *Verify & save*, then compare worked hours with the HRM dashboard |
| **Status line inside the Cursor extension**, and therefore live 5-hour/weekly usage | Requires enabling the integration in your **global** Claude Code settings, which you should approve | Connections › *Enable / repair*, start a new Claude Code chat in Cursor and send a message, then check *Claude usage* |
| Waiting / permission detection **inside the Cursor extension** | Same as above (the docs say permission handling differs in the extension) | After enabling, ask Claude to run a command that needs approval; the project should show *Waiting for you* |
| Hover-to-open with a real mouse | Automation opened the popup through `--popup`; the hover path (NIN_POPUPOPEN) needs a person | Hover over the tray icon |
| Popup on a secondary or vertical taskbar, 125–200 % scaling | This machine's taskbar is on the primary monitor at 100 % | Move the taskbar or change scaling, then hover |
| Sleep/resume, sign-out/sign-in | Not exercised in this session | Sleep the PC with StatusDock running and check the log for "Resumed from sleep" |
| ARM64 builds | Built successfully, but this PC is x64 | Run on a Windows-on-ARM device |
| Windows 10 | No Windows 10 machine available | — |
| A killed `claude.exe` → Disconnected (REAL) | Deliberately not done (you asked me not to kill processes); covered by SIMULATED tests | Close a Claude Code session from Task Manager |

## 4. Housekeeping from testing

- The throwaway end-to-end test left one Claude Code transcript (one "reply OK" prompt):
  `~/.claude/projects/C--Users-USER-AppData-Local-Temp-claude-…-scratchpad-e2e-hooks/`. I've left it in place for you to delete if you want.
- All StatusDock installs, data folders and test folders created during testing were removed. Your Claude Code `settings.json` was never modified.
