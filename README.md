# StatusDock

**Everything important. One glance.**

StatusDock is a lightweight Windows 11 tray companion. It keeps live status from the services you work with in the notification area, so you don't have to keep their windows open. Hover over the icon to see a compact summary, or click it to open the full dashboard.

It ships with three integrations:

| Integration | What you see | How StatusDock gets the data |
|---|---|---|
| **HRM attendance** | On/off shift, live worked hours, progress toward your daily target, expected finish time, first in / last in / last out, punch history, recent days | The HRM public REST API (`/api/v1`), called **read-only** with a personal API key |
| **Claude usage** | 5-hour and weekly subscription usage, reset countdowns, per-session model / context / estimated cost | Claude Code's documented status-line `rate_limits` data |
| **Claude Code projects** | Every Claude Code session grouped by project: Running, Waiting for you, Idle, Responded, Completed, Interrupted, Disconnected, Unknown | Claude Code hooks for events, plus the documented `claude agents --json --all` session list |

StatusDock is built so more integrations can be added later (GitHub, cloud, system stats and so on). See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

---

## Install

Download one of these. Neither needs .NET or administrator rights.

| File | Use it when |
|---|---|
| `StatusDock-Setup.exe` | **Recommended.** Installs for the current Windows user under `%LOCALAPPDATA%\StatusDock`. It creates Start-menu and desktop shortcuts, starts StatusDock when you sign in (you can turn this off), supports in-app updates, and appears in *Settings › Apps* for a clean uninstall. |
| `StatusDock-Portable.exe` | A single file you can run from anywhere. It never registers itself to start with Windows unless you enable that in Settings. It can't update itself. |
| `*-arm64.exe` | The same two files for Windows on ARM. |

Windows SmartScreen may warn that the publisher is unknown, because the builds are not code-signed yet. Choose **More info › Run anyway**.

Supported systems: Windows 11, and Windows 10 1809 or later (x64 or ARM64).

## First-time setup (about 2 minutes, all steps optional)

When StatusDock starts for the first time it opens **Connections**.

1. **Claude Code: click *Enable / repair*.**
   - **What it adds:** StatusDock's asynchronous hooks and status line, written to your Claude Code user settings (`~/.claude/settings.json`).
   - **What it keeps:** every other setting and hook. A backup is made first, and an existing status line of yours keeps working, because StatusDock runs it for you.
   - **How to undo:** *Remove* takes out only StatusDock's entries. *Restore last backup* puts the file back exactly as it was before StatusDock's last change.
   - **When it takes effect:** new Claude Code sessions pick it up. A session that was already open may need restarting.
2. **HRM: connect with a read-only key.**
   1. In HRM, open **Account › Integrations & API**.
   2. Create a key with only the **`attendance.read`** scope. You can also add `attendance.punches.read` to see your punch list.
   3. Paste the key into StatusDock and click **Verify & save**.
   - StatusDock checks the key with a read-only request before saving it.
   - The key is stored in **Windows Credential Manager**, never in a file.
   - StatusDock never punches in or out.
3. **Settings: set your daily target hours.** The default is 8 h.

If you skip a step, the related widget says so. Every other part of StatusDock still works.

## Using it

- **Hover** over the tray icon to see the popup. **Click** the icon to keep the popup open. **Double-click** opens the dashboard. **Right-click** shows the menu, including Exit.
- **Click any widget in the popup** to open its detailed page.
- **Tray icon:** the ring shows today's attendance progress. A dot shows session state: amber means a session needs you, green means a session is running, red means an integration needs attention.
- `StatusDock.exe --popup` toggles the popup. You can bind it to a keyboard shortcut.
- **Closing the dashboard** keeps StatusDock running in the tray. Use **Exit** in the tray menu to quit.

### What the session states mean

StatusDock never infers more than the evidence supports:

- **Running:** Claude is working on a prompt or running tools.
- **Waiting for you:** a permission prompt, a question, or another input request.
- **Responded:** the current turn finished. This does **not** mean the task or project is done.
- **Completed:** the turn finished **and** Claude's own task list for that turn is fully ticked off.
- **Interrupted:** Claude reported an error (`StopFailure`). With the **~** marker, it means the session went idle without a completion event, which usually means you pressed Esc.
- **Disconnected:** the Claude Code process is gone and no end event arrived.
- **Unknown / ?:** StatusDock just started and hasn't confirmed this session yet.

Projects are never marked complete. They show counts of their sessions' states.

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

## Building from source

Requirements: the .NET 10 SDK, and Visual Studio 2022 Build Tools with the C++ workload (for the Native AOT bridge on x64).

```powershell
dotnet test tests/StatusDock.Core.Tests                                  # unit tests
powershell -ExecutionPolicy Bypass -File build/build-release.ps1         # x64 + arm64 → dist\
powershell -ExecutionPolicy Bypass -File build/build-release.ps1 -Version 0.2.0 -Runtimes win-x64
```

`dist\` then contains:
- `StatusDock-Setup*.exe` and `StatusDock-Portable*.exe`
- `update-feed\<rid>\`: host these files, or share the folder, and put that URL or path in *Settings › Update feed* to enable in-app updates
- `SHA256SUMS.txt`

Repository layout:

```
src/StatusDock.Core     provider logic: session state machine, usage, HRM client, settings integration (no UI)
src/StatusDock.Bridge   statusdock-bridge.exe — tiny Native AOT hook/status-line handler
src/StatusDock.App      WPF shell: tray icon, popup, dashboard, services
tests/                  unit tests (simulated data — see docs/TESTING.md)
build/                  release script (Velopack installer + portable exe)
tools/                  icon generator
```
