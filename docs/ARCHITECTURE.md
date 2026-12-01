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

Polling cadence for `claude agents` is adaptive (5 s / 15 s / 60 s / 120 s) and runs at below-normal priority. It is also triggered when the popup or dashboard opens. Each call takes about 0.3–0.6 s, measured.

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
