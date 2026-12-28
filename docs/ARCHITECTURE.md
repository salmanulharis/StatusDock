# StatusDock architecture

## Components

```
 Claude Code (Cursor extension / CLI)                 HRM server (HTTPS)
   │ hooks (async, exec form)  │ statusLine            ▲  GET /api/v1/me/status, /attendance, /attendance/punches
   ▼                           ▼                       │  Bearer hrm_<prefix>_<secret>  (read-only)
 statusdock-bridge.exe  ── allowlist filter ──┐        │
   (Native AOT, ≤1.5 s deadline, exit 0)       │ named pipe (per-user, CurrentUserOnly)
                                               ▼        │
 ┌──────────────────────── StatusDock.exe (WPF) ──────────────────────────────┐
 │ BridgeServer ─► SessionTracker ◄─ ClaudeCli (`claude agents --json --all`)   │
 │              └► UsageTracker                                                │
 │ HrmMonitor ◄─ HrmClient ◄─ CredentialStore (Windows Credential Manager)      │
 │ AppHost: scheduling, persistence, power events, notifications              │
 │ MainViewModel ─► PopupWindow (tray hover) / DashboardWindow (6 pages)       │
 │ TrayIcon (Shell_NotifyIcon v4) + TrayIconRenderer (dynamic progress icon)    │
 └─────────────────────────────────────────────────────────────────────────────┘
```

- **`StatusDock.Core`** holds all logic and has no UI or Windows dependencies. It is fully unit-tested.
- **`StatusDock.Bridge`** is a single small executable invoked by Claude Code. It deliberately does very little:
  1. parse stdin;
  2. keep only the allowlisted metadata;
  3. send it to the pipe, giving up after 200 ms if no one is listening;
  4. for the status line, print one line and cache the latest `rate_limits` to disk so StatusDock has them even if it wasn't running.
- **`StatusDock.App`** is the shell. It holds platform services (tray, credentials, autostart, single instance, liveness) and the views.

## Taskbar status strip

Windows has no supported API for drawing text inside the taskbar, so the strip is StatusDock's own small window. It uses no Explorer injection and doesn't modify the taskbar:

- **Windows** (`TaskbarStrips`, one `TaskbarStripWindow` per wanted display): transparent (layered), topmost, non-activating tool windows. Each spans its own taskbar's free gap and its content is right-aligned against that taskbar's tray or clock. Fully transparent pixels are click-through, so only the stats themselves take the mouse. All windows show the same view models: a second display adds a window, never a second monitor, request or helper process.
- **Displays** (`StripMonitors` in Core, unit-tested): all displays with a Windows taskbar, the primary one, or selected ones (stored by device interface path, so they survive restarts and re-ordering). If none of the selected displays is connected, the primary one is used. A taskbar belongs to the display whose docking edge it touches, which stays right for an auto-hidden bar with another display below it. Full screen is judged per display from the window z-order.
- **Measurement** (`TaskbarProbe`):
  - Win32, on notifications (foreground changes, taskbar moves, shell-hook messages, display and setting changes, `TaskbarCreated`) with a 2 s safety tick: `Shell_TrayWnd` / `Shell_SecondaryTrayWnd` and tray rectangles, DPI per monitor, auto-hide state and covering windows.
  - UI Automation on a background thread, shortly after a window opens or closes, repeated until the layout is steady, and every 30 s as a safety net: where the taskbar's own buttons end, and where the clock starts on secondary taskbars. Windows 11 draws those in XAML, so Win32 rectangles don't reveal it. `UiaReader` calls the native COM API with a cache request. A measurement still costs 10–30 ms of CPU and about 200 pipe operations for two taskbars, so don't run it on a short timer.
- **Placement** (`StripLayout`, pure and unit-tested): keeps 6 DIPs clear of the buttons and the tray, caps the width at 320 DIPs, and hides for vertical, auto-hidden or missing taskbars and for full-screen apps.
- **Content** (`TaskbarStripViewModel`, templates in `Themes/Strip.xaml`): four sections, `hrm`, `claude-week`, `codex-week` and `sessions`, built from the same view models as the popup. `sessions` is Claude's live Running count plus Codex foreground threads in `Running`; Waiting and Idle are excluded. The Claude and Codex marks are vector paths bundled in `Strip.xaml` (the Codex mark is filled with the taskbar text brush). The Settings preview uses the same templates and item view models, so it always matches the strip.
- **Settings** (`AppSettings.TaskbarStripItems`, schema 3): id, order and visibility per section. The one-time migration from schema 2 folds the older items (`claude-5h`, `codex-5h`, `codex-sessions`) into the four sections; a section stays hidden only if every item it replaces was hidden. With no visible section the window hides (`NoSections`).
- **Appearance** (`AppSettings.TaskbarStripAppearance`, `StripMetrics` in Core, unit-tested): user sizes × overall scale, rounded to half DIPs and clamped to the usable taskbar height (taskbar px ÷ taskbar scale − 8 DIPs, so no double DPI scaling; text by its line height). One `StripLook` object holds the rendered sizes; every strip item, the window and the Settings preview bind to it. A change raises `LookChanged`, and the window re-measures at once (the fit cache key includes `LookVersion`). Sliders apply on every step; saving uses the page's 400 ms debounce. The expanded layout is skipped when it is taller than the taskbar.
- **Alignment** (`Themes/Strip.xaml`, `StripLook`): every compact section is a fixed-height row (the usable taskbar height in whole DIPs), so all elements centre on one line. Icons are `Stretch="Uniform"` paths sized by height only: they fit the geometry's own bounds, so the padding in the source vectors (the Codex mark's origin was offset) no longer shifts them. Separators have even heights. Values and the ⚠ use `BlockLineHeight` with an even, whole line height, then a whole-DIP, render-only `TranslateTransform` that centres their **rendered** ink. `StripLook.ExactShift` renders the sample glyphs with the strip's settings (`TextFormattingMode.Display`, grayscale, like the transparent strip window) and measures the rows of clearly visible ink. Outline geometry was not enough: hinting moves small digits by a pixel. It also uses ink bounds rather than a weighted centre, so the triangle ⚠ centres like an icon. This is recomputed only when the appearance changes, and the strip log line includes the chosen line heights and shifts.
- **Fit:** expanded → compact → compact with tighter spacing (dividers 5 DIPs apart instead of 8) → fewer sections (unavailable first, then an idle running count, then the last in the user's order; the punch-out warning is kept). It hides only when one section doesn't fit. The fit is re-evaluated only when the gap or the content changes.
- **Z-order:** clicking the taskbar raises it above other topmost windows. The strip re-asserts TOPMOST only when the taskbar is actually above it, so it doesn't fight other windows.
- **Explorer restart:** `TaskbarCreated` and changed handles trigger a new discovery, new hooks and a fresh measurement.
- **Cost:** the whole app uses about 0.4 s of CPU per minute with two strips (0.7 % of one core), measured on the development PC. See [releases/v0.2.1.md](releases/v0.2.1.md).

## Session state machine

There are three signal sources, in priority order. Each state records its **basis** (Event, Reconciled, Inferred or Restored) so the UI never presents an inference as a fact.

| Source | Documented? | Used for |
|---|---|---|
| Hook events | yes | immediate transitions: Running, Waiting, Responded/Completed, Interrupted (StopFailure), Ended, task and subagent completion |
| `claude agents --json --all` | yes | which sessions exist, busy/idle/waiting, recovering missed events, startup after a crash |
| OS process liveness (PID + creation time) | n/a | Disconnected when a process dies without SessionEnd (detects PID reuse) |

Rules:
- **Turn finished is not task finished.**
  - `Stop` means **Responded**.
  - **Completed** requires the turn's own task list to be fully completed (`TaskCreated`/`TaskCompleted`), with no running background tasks.
- **Interrupt:**
  - `StopFailure` is an Interrupted *event*.
  - "Busy → idle without `Stop`" is an *inferred* interrupt, but only after a 4-second grace period, and **only for sessions that are sending hook events**.
  - Without hooks, a finished turn and an interrupt look identical, so StatusDock shows Idle.
- **No timeouts:** a long-running turn stays Running as long as Claude Code reports busy.
- **Restart:** sessions restored after a StatusDock restart are *Unknown* until reconciled.

Each `claude agents` call costs 0.4–1.2 s of CPU in a child process (measured), so polling is adaptive and runs at below-normal priority:

| Situation | Interval |
|---|---|
| Hooks active, session busy | 60 s |
| Hooks active, sessions idle | 180 s |
| Hooks active, no sessions | 300 s |
| No hooks, session busy | 30 s |
| No hooks, sessions idle | 60 s |
| No hooks, no sessions | 120 s |
| No hooks, a window open | 10 s |
| Confirming a possible interrupt | 5 s |

It also runs when the popup or dashboard opens.

## Staying light in the background

- **Rendering:** `RenderMode.SoftwareOnly` for the process. Hardware rendering adds about 50 MB and 30 driver threads for a few small static windows. `D3DCompiler_47_cor3.dll` must still ship: WPF loads it anyway.
- **On demand:** the Fluent theme, popup and dashboard load when first opened. The dashboard is released a minute after closing, the popup after ten. One compacting GC runs after startup and after each release; the working set is never trimmed artificially.
- **Refresh:** with no window open, only what the tray and strips show is recomputed. Trackers raise `Changed` only for real changes, and state files are written only when dirty.
- **`claude agents`:** costs about a second of CPU per run. It runs when a session's status file changes and no turn hook already explains the change (`StatusChangeFilter`), plus a safety poll (2–10 min when hooks and the file watcher both work).
- **Codex:** with no chat open, the monitor waits for a new writer-lock file (15 s fallback). Open chats are still read every 2 s.
- **Shutdown:** background tasks must not resume on the UI thread (`ConfigureAwait(false)`), because `OnExit` waits for them.
- **Package:** `LeaveOutUnusedRuntimeFiles` in the app project removes whole runtime files. After changing that list, open every window, on a PC without the Windows Performance Toolkit on its PATH.
- **Measuring:** `tools/Bench` (`sdbench`) runs the app in a job object and reports CPU, memory, I/O and processes, including helpers that have already exited.

## Claude plan usage

StatusDock gets usage from Claude Code's documented local `/usage` command:
- It runs `claude -p /usage --output-format stream-json --verbose --no-session-persistence --setting-sources "" --strict-mcp-config --tools "" --model statusdock-local-command-only`.
- The run happens in StatusDock's own `claude-probe` folder, at Idle priority.
- It reads only `usage_report.rate_limits.limits` from the output.
- No model turn runs and no tokens are used.
- Claude Code handles its own sign-in, token renewal and account. StatusDock never reads Claude credentials.

**Safeguards against a paid request:**
- The arguments are constants, passed as an argument list with no shell. A shell such as Git Bash can rewrite `/usage` into a path, which turns it into an ordinary prompt.
- The model name doesn't exist, so a prompt sent by mistake is refused by the API (404, 0 tokens).
- `UsageReport.SafetyViolation` checks each output line as it arrives. It kills the process if the session reports any other model, has no `/usage` command, or shows thinking, a model reply, streamed events, a rate-limit event or a turn.

Measured with Claude Code 2.1.333:
- **Cost:** 2.8 s of wall time and 2.7 s of CPU per check. Without `--strict-mcp-config --tools ""` it was 4.3 s of CPU, because all claude.ai connectors were contacted.
- **Saved answer:** Claude Code reuses its last usage response for about a minute (between 40 and 90 s), and longer when it can't reach the usage service.
- **Cursor panel:** it does not refresh usage on its own, so StatusDock has to ask.

Rules (`UsageRefreshPolicy`, `UsageTracker.ApplyReport`):

| Situation | Behaviour |
|---|---|
| Normal | Check every 3 min |
| Claude not used on this PC since at least 2 min before the last successful check, and no StatusDock window open | Every 6 min. Plan usage is account-wide, so usage from another device can show up to 6 min later |
| Windows locked | Every 15 min; check immediately on unlock and after resume |
| Popup or dashboard opened | Check if the values are more than 2 min old |
| Refresh pressed | Real check now, or right after the 65-s minimum gap; skips the failure backoff |
| Failure (no report, sign-in problem, safety stop, timeout), or an older response | Back off 1, 2, 4, 8, then 15 min; never paused for longer |
| Sign-in file change notification, Claude Code `SessionStart` or network back, while failing | Retry at once (after the minimum gap). The sign-in file is never opened |
| Same as the latest response, `resets_at` in whole seconds, no reset passed | "Checked, no change": normal cadence, no failure. Claude Code (seen since 2.1.352) gives no other sign of freshness. The observation time stays; the values count as confirmed (`UsageTracker.ConfirmUnchanged`), but for at most 30 min of local Claude activity |
| Any other response fingerprint (percentages plus exact `resets_at` strings) already seen | Ignored as a saved copy: values and time unchanged. Fingerprints are kept across restarts |
| New response | Replaces all usage-report windows. Windows with a newer status-line observation are kept |

Values older than 12 min are shown as stale. The taskbar strip, popup and dashboard all read one `UsageViewModel` built from one `UsageTracker`, so they always show the same values.

## HRM polling

HRM is polled every 5 minutes for `/me/status` and yesterday + today. The 14-day history is fetched every 30 minutes, and punch rows only if the key allows them. Retries back off from 1 to 30 minutes. A revoked key or a missing permission is checked every 30 minutes. HRM retries about 5 s after the network comes back, and again after resume from sleep.

## Adding an integration

1. Put the logic in `StatusDock.Core/<Name>/`: a client, a monitor that owns its state, health and events, and tests.
2. Expose the provider's health as `ProviderHealth` (see `Providers.cs`) and raise `ProviderNotification`s. `NotificationGate` handles de-duplication and rate limiting.
3. In the app:
   - add a view model section;
   - add a popup widget `DataTemplate` keyed `Widget.<id>` in `PopupWindow.xaml`;
   - add a dashboard page;
   - register the widget id in `AppSettings.Widgets`.
4. Put secrets in `CredentialStore` and settings in `AppSettings`. Nothing else needs to change.

## Data and settings

| What | Where |
|---|---|
| Install (Velopack-managed) | `%LOCALAPPDATA%\StatusDock\` (`current\`, `Update.exe`) |
| Settings, caches, backups, logs, stable bridge copy | `%LOCALAPPDATA%\StatusDock.Data\` |
| HRM API key | Windows Credential Manager, target `StatusDock/HRM/<host>` |
| Claude Code integration | entries in `~/.claude/settings.json` (or `$CLAUDE_CONFIG_DIR`), each recognised by the `statusdock-bridge.exe` command path; backups in `StatusDock.Data\data\backups` |
| Autostart | `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\StatusDock` |
| Codex usage cache | `StatusDock.Data\data\codex-usage.json` (quota percentages and reset times only) |
| Codex approval hooks (optional) | `$CODEX_HOME\hooks.json` (default `%USERPROFILE%\.codex`), recognised by the exact bridge command; backups in `StatusDock.Data\data\backups` |

## Codex integration (v0.2.0)

Codex code is kept separate from the Claude code so more AI tools can be added the same way. Pure logic lives in `StatusDock.Core/Codex` and is unit-tested. Process, file-system and Win32 work lives in `StatusDock.App/Services/Codex*Monitor.cs`.

| Piece | File | Role |
|---|---|---|
| Quota model | `Core/Codex/CodexUsage.cs` | Parses `account/rateLimits/read` and merges sparse `account/rateLimits/updated` notifications. Windows are keyed by `(limitId, windowDurationMins)`, never by primary/secondary slot. The canonical account windows are bucket `codex` at 300 and 10,080 minutes. Each window keeps its own observation time. A window is stale after 12 minutes or once its reset time passes. |
| Session model | `Core/Codex/CodexSessions.cs` | `CodexRolloutReader` reads one rollout file incrementally (read-only, shared). It fully parses only `session_meta` and `event_msg` records (`task_started`, `task_complete`, `turn_aborted`). Other records only advance the last-activity time, taken from the line prefix. `CodexApprovals` applies the approval-hook rules. |
| Usage monitor | `App/Services/CodexUsageMonitor.cs` | Starts one long-lived `codex app-server --disable plugins -c analytics.enabled=false` child over stdio. It sends only `initialize`, `initialized` and `account/rateLimits/read`, and accepts the `account/rateLimits/updated` notification. Schedule: every 3 minutes, 3 s after the nearest reset, on manual refresh (with a 15 s floor between reads), on network restore and on resume. A failure restarts the child, with backoff of 30 s, 60 s, 120 s, 240 s, then a 300 s cap. The last snapshot is cached in `StatusDock.Data\data\codex-usage.json`. |
| Session monitor | `App/Services/CodexSessionMonitor.cs` | Polls every 2 s. A thread counts as **open** only while a `codex` process holds its `$CODEX_HOME/thread-writer-locks/<id>.lock`, checked with the Windows Restart Manager without opening or locking the file. A Restart Manager query costs about 100 ms of CPU, so it runs once for each new lock file and then only as a safety recheck (10 min for held locks, 60 s for unheld ones). Codex deletes a thread's lock file when the thread closes, and the owner's exit is caught on every poll by a cheap `OpenProcess` + image-name check. Historical rollouts and threads whose host has exited therefore never appear. StatusDock's own App Server never creates threads, so it is never counted. Rollouts for open threads are found under `sessions/` (a rescan happens only when the set changes, or every 10 s). Finished subagents are hidden after 2 minutes. |
| Approval hooks (optional) | `Core/Integration/CodexHooksIntegration.cs`, bridge `codex-hook` mode | Adds `PermissionRequest` and `PostToolUse` command handlers with `"async": true`, so Codex never waits for them. Each runs `statusdock-bridge.exe codex-hook` through a PowerShell `-EncodedCommand` wrapper. The wrapper works however Codex launches the command, and the bridge path can contain spaces. The bridge forwards only `session_id`, `hook_event_name`, `turn_id`, `tool_use_id` and `tool_name`, and writes no output, so it never decides a request. Preview, confirmation, a hash check against concurrent edits, a backup and removal follow the same pattern as the Claude integration. Removal recognises StatusDock's handler under any event by its exact command. |

**State rules.** `task_started` → In progress. `task_complete` → Responded, which is shown as Idle after the user's "responded shown as idle" minutes. `turn_aborted` → Interrupted. No turn yet → Idle. An open `PermissionRequest` for the current turn shows **Waiting**. It is answered by a `PostToolUse` for the same tool, or by any rollout model or event record more than 1 s after the request. That rule also covers a denied request, which has no `PostToolUse`.

**What cannot be observed** (verified on Codex 0.174.0-alpha.17): a separate App Server sees only its own threads (`thread/loaded/list` returned 0 while Cursor and the desktop app had open threads). Approval and question prompts belong to the host process. Rollouts don't record pending approvals or structured-input questions, so questions always show as In progress. Remote or cloud tasks, and threads under a `CODEX_HOME` other than the one StatusDock sees, are not shown. The writer-lock layout and rollout record types are Codex implementation details. A future Codex version could change them, which would reduce what StatusDock shows but never cause wrong writes.

**Presentation.** Codex sessions are mapped onto `SessionInfo` with `Provider = "Codex"` for the Projects page only. They never enter the Claude `SessionTracker`, its notifications or its persistence. Projects merge by normalised repository root, so a repository used with both tools appears once. Demo mode creates neither Codex loop and never discovers Codex files or processes.

References: [App Server](https://learn.chatgpt.com/docs/app-server), [Hooks](https://learn.chatgpt.com/docs/hooks), [Codex source](https://github.com/openai/codex).
