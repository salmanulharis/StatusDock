# StatusDock

**Everything important. One glance.**

StatusDock is a lightweight native Windows 11 taskbar companion. Your most important live numbers sit **directly on the taskbar**, next to the clock, so you don't need to open anything:

![Taskbar strip](docs/screenshots/00-taskbar-strip.png)

The screenshot shows invented demo data (`StatusDock --demo`): on shift with 6 h 40 min worked, weekly Claude usage 34 %, two Claude Code sessions working and one waiting for you (⏸, amber). After you punch out, the attendance part becomes an amber **⚠ PUNCHED OUT** badge (**⚠ OUT** when space is short). Hover over the strip (or the tray icon) for a compact summary; click for the full dashboard.

It ships with three integrations:

| Integration | What you see | How StatusDock gets the data |
|---|---|---|
| **HRM attendance** | On/off shift, live worked hours, progress toward your daily target, expected finish time, first punch-in / latest punch-in / latest punch-out, punch history, recent days | The HRM public REST API (`/api/v1`), called **read-only** with a personal API key, using only the three personal endpoints (`/me/status`, `/attendance`, `/attendance/punches`) |
| **Claude usage** | 5-hour and weekly subscription usage, reset countdowns, per-session model / context / estimated cost | Claude Code's local `/usage` report (no prompt, no tokens) and its status-line `rate_limits` data (see [how usage stays up to date](#how-claude-usage-stays-up-to-date)) |
| **Claude Code projects** | Every Claude Code session grouped by project: Running, Busy, Waiting for you, Idle, Responded, Completed, Background, Interrupted, Disconnected, Unknown | Claude Code hooks for events, plus the documented `claude agents --json --all` session list |

StatusDock is built so more integrations can be added later (GitHub, cloud, system stats and so on). See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

---

## Install

Download the latest ZIP from the repository's **Releases** page, extract it, and run one of the two programs inside. Neither needs .NET or administrator rights. Step-by-step instructions, including checksum verification, are in [docs/INSTALL.md](docs/INSTALL.md).

| ZIP | For |
|---|---|
| `StatusDock-v0.1.5-win-x64.zip` | Most Windows PCs (Intel or AMD) |
| `StatusDock-v0.1.5-win-arm64.zip` | Windows on ARM |

| Program in the ZIP | Use it when |
|---|---|
| `StatusDock-Setup.exe` | **Recommended.** Installs for the current Windows user under `%LOCALAPPDATA%\StatusDock`. It creates Start-menu and desktop shortcuts, starts StatusDock when you sign in (you can turn this off), supports in-app updates, and appears in *Settings › Apps* for a clean uninstall. |
| `StatusDock-Portable.exe` | A single file you can run from anywhere. It never registers itself to start with Windows unless you enable that in Settings. It can't update itself. |

The ARM64 ZIP contains the same two programs with an `-arm64` suffix.

Windows SmartScreen may warn that the publisher is unknown, because the builds are **not code-signed**. Choose **More info › Run anyway**. Each release includes `SHA256SUMS.txt` so you can check the download first.

Supported systems: Windows 11, and Windows 10 1809 or later (x64 or ARM64). Version 0.1.5 is a pre-release: it has been tested on Windows 11 x64 only.

## First-time setup (about 2 minutes, all steps optional)

When StatusDock starts for the first time it opens **Connections**.

1. **Claude Code: click *Enable / repair…*.** A dialog shows exactly what will change, what stays the same and where the backup goes. Nothing is written unless you click *Enable integration*; *Cancel* leaves every file untouched.
   - **What it adds:** StatusDock's asynchronous hooks and status line, written to your Claude Code user settings (`~/.claude/settings.json`).
   - **What it keeps:** every other setting and hook. A backup is made first, and an existing status line of yours keeps working, because StatusDock runs it for you.
   - **How to undo:** *Remove* takes out only StatusDock's entries. *Restore last backup* puts the file back exactly as it was before StatusDock's last change.
   - **When it takes effect:** new Claude Code sessions pick it up. A session that was already open may need restarting.
2. **HRM: connect with a read-only key.**
   1. In HRM, open **Account › Integrations & API**.
   2. Create a key with only the **`attendance.read`** scope. You can also add `attendance.punches.read` to see your punch list.
   3. In StatusDock, enter your HRM site's address (for example `https://hrm.example.com`), paste the key and click **Verify & save**.
   - StatusDock checks the key with a read-only request before saving it.
   - The key is stored in **Windows Credential Manager**, never in a file.
   - StatusDock never punches in or out.
3. **Settings: set your daily target hours.** The default is 8 h.

If you skip a step, the related widget says so. Every other part of StatusDock still works.

## Using it

### Taskbar strip

- **Where:** in the free taskbar space just left of the system tray. It reads the taskbar's own layout, so it never covers app buttons, the tray or the clock.
- **Interacting:** hover over it to open the summary popup; move away to close it; click to keep the popup open. Right-click shows the StatusDock menu, including *Hide taskbar strip*.
- **Items:** attendance (dot + worked today), Claude **weekly** usage as a bare percentage (`34%`), and Claude Code sessions working (▷) and waiting for you (⏸, amber). *Settings › Taskbar strip › Claude usage on the strip* switches between Weekly (7d), 5-hour (5h), Both or None; the popup and dashboard always show both windows with reset times. Choose items, order, and *Compact* or *Expanded* (a label above each value) there too.
- **Punched out:** when HRM reports you OUT after a punch today, the attendance section is replaced by a steady amber **⚠ PUNCHED OUT** badge (**⚠ OUT** in the narrow layout). It is the last thing dropped when space runs out and it doesn't flash. Missing data and days without punches stay neutral (●  —). Worked hours and punch details remain in the popup and dashboard.
- **When space is short** it shrinks step by step: narrow layout, then fewer items (unavailable items first, then the last in your order). It hides only when not even one item fits, while a full-screen app is active, while an auto-hide taskbar is hidden, or with a vertical taskbar. *Settings › Taskbar strip* tells you why.
- Windows 11 hides new tray icons behind **^**. A one-time hint explains how to drag StatusDock's icon onto the taskbar; StatusDock never changes your taskbar settings.

### Tray icon, popup and dashboard

- **Hover** over the tray icon to see the popup. **Click** the icon to keep the popup open. **Double-click** opens the dashboard. **Right-click** shows the menu, including Exit.
- **Click any widget in the popup** to open its detailed page.
- **Tray icon:** the ring shows today's attendance progress. A dot shows session state: amber means a session needs you, green means a session is running, red means an integration needs attention.
- `StatusDock.exe --popup` toggles the popup. You can bind it to a keyboard shortcut.
- **Closing the dashboard** keeps StatusDock running in the tray. Use **Exit** in the tray menu to quit.

### What the session states mean

StatusDock never infers more than the evidence supports:

- **Running:** Claude is working on a prompt or running tools (confirmed by hook events).
- **Busy:** Claude Code reports a turn in progress, but without hooks StatusDock can't tell working from waiting for your approval. An open chat that isn't doing anything is *Idle*, never Busy.
- **Waiting for you:** a permission prompt, a question, or another input request.
- **Background:** background tasks or subagents still running (reported by hooks), or a background agent session.
- **Responded:** the current turn finished. This does **not** mean the task or project is done.
- **Completed:** the turn finished **and** Claude's own task list for that turn is fully ticked off.
- **Interrupted:** Claude reported an error (`StopFailure`). With the **~** marker, it means the session went idle without a completion event, which usually means you pressed Esc.
- **Disconnected:** the Claude Code process is gone and no end event arrived.
- **Unknown / ?:** StatusDock just started and hasn't confirmed this session yet.

Projects are never marked complete. They show counts of their sessions' states.

### How Claude usage stays up to date

StatusDock reads your account-wide 5-hour and weekly usage from two documented Claude Code outputs, and shows whichever is newest:

- **Claude Code's usage report.** StatusDock runs `claude -p /usage` in the background. This is the local `/usage` command: it sends no prompt to Claude, uses no tokens, and doesn't touch your sessions or settings. StatusDock reads only the structured percentages and reset times from it. It runs:
  - about every 10 minutes while you're using Claude, and every 25 minutes otherwise
  - when you open the popup or dashboard and the values are older than 2 minutes
  - shortly after a response finishes
  - when a usage window resets

  It never runs more often than every 2 minutes, and each run costs a few seconds of CPU at low priority. Turn it off in *Settings › Claude usage*.
- **Claude Code's status line,** whenever Claude Code runs in a terminal. The Cursor / VS Code chat panel doesn't run status lines.

Values always show when they were last updated. Older values are labelled *Last known values*, and that never makes attendance or sessions look stale. StatusDock never reads your Claude login, calls private endpoints, or estimates numbers.

### How sessions stay up to date

- **Hooks:** hook events update a session the moment they arrive.
- **Status changes:** Claude Code rewrites a small status file whenever a session's status changes. StatusDock watches only for the change itself, never reading the file, and then re-reads the official `claude agents --json` list within about 1–2 seconds. This catches missed events, such as an answered permission prompt or an interrupt.
- **Safety-net poll:** every 1–5 minutes, depending on activity.
- **Times:** ongoing states show how long they've been going (*working 2m 05s*, *waiting 40s*), and finished ones show *last active … ago*. These update every second while the popup or dashboard is open.
- **Background work** is counted as tasks, subagents and background agents, never as running sessions. A session can have finished responding while a background task it started keeps running. Claude Code reports background tasks when a turn ends, so the popup says how long ago that was.

## Configuration

Everything is set in the dashboard; there are no configuration files to edit.

| Where | What |
|---|---|
| **Connections** | Enable, repair or remove the Claude Code integration; connect or disconnect HRM (address and API key) |
| **Settings › General** | Launch at sign-in, notifications, theme |
| **Settings › Taskbar & popup** | Hover delay and popup behaviour |
| **Settings › Taskbar strip** | Show or hide the strip, Compact or Expanded, which items and in what order, which Claude usage window to show |
| **Settings › Attendance (HRM)** | Daily target hours, sync interval, attendance notifications |
| **Settings › Claude usage, Claude Code projects** | Usage alerts and session display options |
| **Settings › About & updates** | Version and update feed (installed copy only) |

Command-line switches:

| Switch | Effect |
|---|---|
| `--popup` | Toggle the summary popup (bind it to a keyboard shortcut) |
| `--background` | Start without opening the dashboard |
| `--demo` | Start an isolated demo with invented data (see [Demo mode](#demo-mode)) |
| `--cleanup-integrations` | Remove StatusDock's Claude Code hooks and status line, then exit |

## Troubleshooting

| Problem | What to do |
|---|---|
| The taskbar strip isn't visible | Open *Settings › Taskbar strip*: it says why (no free space, full-screen app, auto-hide or vertical taskbar). Closing a few pinned apps frees space; the strip also hides itself rather than cover anything. |
| The tray icon is missing | Windows 11 hides new icons behind **^** on the taskbar. Drag StatusDock's icon onto the taskbar. |
| Claude usage says *Unavailable* | Check that *Settings › Claude usage › Keep usage up to date automatically* is on, and that Claude Code is signed in with a claude.ai subscription. Plan usage isn't reported for API-key billing. See [How Claude usage stays up to date](#how-claude-usage-stays-up-to-date). |
| Sessions show **Busy** instead of Running or Waiting | The Claude Code integration isn't enabled, or the session started before it was. Enable it in *Connections* and start a new Claude Code session. |
| HRM says *Unauthorized* or *Forbidden* | The key was revoked or lacks `attendance.read`. Create a new key in HRM and paste it in *Connections*. |
| HRM shows *Offline* | StatusDock retries automatically and refreshes as soon as the network returns; the last values stay visible. |
| Windows says "Windows protected your PC" | The app isn't code-signed. Choose **More info › Run anyway**, after verifying the checksum if you want. |
| Something else | Logs are in `%LOCALAPPDATA%\StatusDock.Data\logs` (kept 7 days; they never contain keys or prompts). |

## Privacy and security

- **No server.** StatusDock has no backend and sends nothing to anyone. The only network traffic is HTTPS requests to *your* HRM server.
- **Claude Code data stays minimal.** Hooks pass only metadata to StatusDock: session id, event type, folder, tool *name*, timestamps and usage numbers. Prompts, code, tool inputs and outputs, and Claude's replies are dropped inside the bridge before anything is sent. Data travels over a named pipe that only your Windows user account can open.
- **No Claude credentials.** StatusDock never reads Claude login tokens or calls private Anthropic endpoints. When Claude Code doesn't report a value, StatusDock shows it as unavailable and never estimates it.
- **Local storage:**
  - Settings and cache: `%LOCALAPPDATA%\StatusDock.Data`
  - HRM key: Windows Credential Manager
  - Logs: kept 7 days, never contain keys or prompts

## Uninstall

- **Installed copy:** use *Settings › Apps › StatusDock › Uninstall*. This removes:
  - the app and its data folder
  - StatusDock's Claude Code hooks and status line (your own entries stay, and a chained status line is restored)
  - the autostart entry
  - the stored HRM key
- **Portable copy:** first run `StatusDock-Portable.exe --cleanup-integrations`, then delete the exe and `%LOCALAPPDATA%\StatusDock.Data`.

## Demo mode

`StatusDock.exe --demo` starts a fully isolated instance with invented data, used for screenshots and walkthroughs. It runs next to the real app and:

- uses a fresh temporary folder (deleted on exit), never `%LOCALAPPDATA%\StatusDock.Data`;
- never reads Windows Credential Manager, and holds only a dummy key in memory;
- makes no network requests: HRM data comes from a built-in handler for `hrm.demo.invalid`, and any other address is refused;
- never starts Claude Code, listens for hooks, or reads or changes `~/.claude/settings.json`;
- never touches autostart or updates, and shows **Demo data (isolated)** in the popup and dashboard.

If the demo can't be set up, for example because `--demo-dir` points at the real data folder, it stops with a message. It never falls back to your real data.

## Building from source

Requirements: the .NET 10 SDK, and Visual Studio 2022 Build Tools with the C++ workload (for the Native AOT bridge on x64).

```powershell
dotnet test tests/StatusDock.Core.Tests                                  # unit tests
powershell -ExecutionPolicy Bypass -File build/build-release.ps1         # x64 + arm64 → dist\
powershell -ExecutionPolicy Bypass -File build/build-release.ps1 -Version 0.2.0 -Runtimes win-x64
```

`dist\` then contains:
- `StatusDock-Setup*.exe` and `StatusDock-Portable*.exe`
- `update-feed\<rid>\`: host these files, or share the folder, and put that URL or path in *Settings › About & updates* to enable in-app updates
- `SHA256SUMS.txt`

Releases are packaged from `dist` into the per-architecture ZIPs described above. Release history is in [CHANGELOG.md](CHANGELOG.md).

Repository layout:

```
src/StatusDock.Core     provider logic: session state machine, usage, HRM client, settings integration (no UI)
src/StatusDock.Bridge   statusdock-bridge.exe — tiny Native AOT hook/status-line handler
src/StatusDock.App      WPF shell: taskbar strip, tray icon, popup, dashboard, services
tests/                  unit tests (simulated data — see docs/TESTING.md)
build/                  release script (Velopack installer + portable exe)
.github/workflows/      CI: unit tests and build on every push and pull request
tools/                  icon generator
```

## Contributing and security

Issues and pull requests are welcome. Run `dotnet test tests/StatusDock.Core.Tests` before opening a pull request; CI runs the same tests. Please report security problems privately, as described in [SECURITY.md](SECURITY.md).

## License

StatusDock is released under the [MIT License](LICENSE).

StatusDock is an independent project. It is not affiliated with or endorsed by Anthropic; Claude and Claude Code are Anthropic's products.
