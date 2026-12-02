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

- **Window** (`TaskbarStripWindow`): transparent (layered), topmost, non-activating tool window. It spans the free gap and its content is right-aligned against the tray. Fully transparent pixels are click-through, so only the stats themselves take the mouse.
- **Measurement** (`TaskbarProbe`):
  - Win32 every second (250 ms with an auto-hide taskbar): `Shell_TrayWnd` and `TrayNotifyWnd` rectangles, monitor DPI, auto-hide state (`SHAppBarMessage`), and full-screen state (`SHQueryUserNotificationState`).
  - UI Automation on a background thread, about every 3 s and soon after any foreground-window change: where the taskbar's own buttons end. Windows 11 draws those in XAML, so Win32 rectangles don't reveal it. About 15 ms per query.
- **Placement** (`StripLayout`, pure and unit-tested): keeps 6 DIPs clear of the buttons and the tray, caps the width at 320 DIPs, and hides for vertical, auto-hidden or missing taskbars and for full-screen apps.
- **Fit:** expanded → compact → narrow (no separators or prefixes) → fewer items (unavailable first, then the last in the user's order). It hides only when one item doesn't fit. The fit is re-evaluated only when the gap or the content changes.
- **Z-order:** clicking the taskbar raises it above other topmost windows. The strip re-asserts TOPMOST only when the taskbar is actually above it, so it doesn't fight other windows.
- **Explorer restart:** the taskbar handle is looked up on every tick, and a changed handle triggers a fresh measurement.
- **Cost:** about 1 % of one core with everything running, measured on the development PC.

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
| Normal | Check every 3 min, regardless of local Claude activity, because plan usage is account-wide |
| Windows locked | Every 15 min; check immediately on unlock and after resume |
| Popup or dashboard opened | Check if the values are more than 2 min old |
| Refresh pressed | Real check now, or right after the 65-s minimum gap; skips the failure backoff |
| Failure (no report, sign-in problem, safety stop, timeout), or a response already seen | Back off 1, 2, 4, 8, then 15 min; never paused for longer |
| Sign-in file change notification, Claude Code `SessionStart` or network back, while failing | Retry at once (after the minimum gap). The sign-in file is never opened |
| Response fingerprint (percentages plus exact `resets_at` strings) already seen | Ignored: values and time unchanged. Fingerprints are kept across restarts |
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
