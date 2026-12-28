# Changelog

All notable changes to StatusDock are listed here. Versions follow [Semantic Versioning](https://semver.org/).

## [0.2.1] - 2026-12-28

### Added

- **Taskbar strip on every monitor.** *Settings › Taskbar strip › Show on*: all monitors (default), primary only, or selected ones. Each strip has its own placement, free space and scaling; the popup opens on the display you use; a full-screen app hides only its own display's strip.

### Changed

- **Much lighter in the background:** about half the private memory, two thirds less CPU and a third of the threads. Details and measurements are in the [v0.2.1 notes](docs/releases/v0.2.1.md).
- Smaller installer, and about 37 % less disk space once installed. The installer's leftover package copy is removed after the first start.
- The update prompt now selects **No** by default, so a stray Enter or Space can't start an update.
- Claude usage is checked every 6 minutes instead of 3 while Claude isn't used on this PC and no StatusDock window is open.

### Fixed

- **Claude usage was treated as failed when it simply hadn't changed.** Recent Claude Code versions (seen since 2.1.352) report reset times in whole seconds, so an unchanged answer looked like an old saved copy. StatusDock then checked less and less often, showed a false "couldn't reach the usage service" message and dimmed the values.
- Exiting took 3 seconds because shutdown waited for itself.
- The state file was rewritten every minute even when nothing had changed.
- `SHA256SUMS.txt` now also works with `sha256sum -c`.

## [0.2.0] - 2026-12-07

### Added

- OpenAI Codex usage: 5-hour and weekly quota, reset countdowns, model-specific limits, credits and reset credits. Read from Codex's own App Server over local stdio (no model requests, no credential access), refreshed every 3 minutes, after resets, on live updates and on demand.
- Codex sessions in Projects, with a provider filter (All, Claude, Codex). A repository used with both tools appears once. Running subagents appear as background work.
- Optional background Codex approval hooks (preview, backup, removal) so chats waiting for approval show as Waiting.
- Codex on the taskbar strip, a popup card, a Codex usage page with diagnostics, and Settings switches.
- Taskbar strip settings: a live preview and an on/off switch for each section.
- Taskbar strip appearance: overall scale, text size, separate Claude and Codex icon sizes, attendance and running icon sizes, spacing, and Reset to defaults. Applied instantly; sizes are limited to the taskbar's height.
- `--demo-scenario` (default, punched-out, busy, empty) for screenshots and UI checks; demos include invented Codex data.

### Changed

- **Redesigned taskbar strip**: `● 3:45 │ [Claude] 2% │ [Codex] 18% │ ▶ 3`. Worked time as `H:MM`; the Claude and Codex marks instead of text labels; one running count for Claude and Codex together; punched out is a steady amber **⚠ OUT** without a badge. Tighter spacing comes before dropping sections. Existing strip choices are migrated (the separate Claude 5-hour, Codex 5-hour and Codex session items are folded into the four sections; anything you had hidden stays hidden).
- The bridge accepts hook input that starts with a UTF-8 byte order mark.
- **Taskbar strip alignment.** Icons, values, the ⚠ warning, status dots and separators now share one optical centre, the same line the Windows tray icons use, at every text size, icon size and scale. Previously the Codex mark and ▶ sat 1 px low, the ⚠ up to 5 px low, and icon-to-value gaps ranged from 4 to 8 px. They are now an even 5 px at default spacing. The Settings preview uses the same rendering.

### Fixed

- **Settings kept saving while open.** Each save re-applied the unchanged theme, which rebuilt the page; the rebuilt checkboxes then scheduled another save. With Settings open this rewrote `settings.json` about twice a second, used up to half a CPU core and jumped the page back to the top. The theme is now applied only when it actually changes.

See the [v0.2.0 notes and verification results](docs/releases/v0.2.0.md).

## [0.1.5] - 2026-12-02

First public release. The source is now available under the MIT License.

### Changed
- **No built-in HRM address.** StatusDock no longer assumes a particular HRM site. Enter your HRM site's address in *Connections* when you add your key. Existing installs keep the address they already saved.
- The *Open HRM* buttons ask for an address first instead of opening an empty link.

### Added
- `LICENSE` (MIT) and `SECURITY.md` with private vulnerability reporting.

## [0.1.4] - 2026-12-02

### Fixed
- **Claude usage stopped updating for a day.** If one usage check returned no report, StatusDock decided that Claude Code didn't support the report and paused checks for 24 hours. A single miss is usually temporary: on 2 Dec it happened while Claude Code was renewing its sign-in. Checks are never paused now. A failed check is retried after 1, 2, 4, 8 and then every 15 minutes until it works.
- **Refresh didn't refresh usage.** The Refresh button in the popup and the tray menu now runs a real usage check. It runs immediately unless a check finished within the last minute; in that case it runs as soon as that minute is over, because Claude Code reuses its last answer for about a minute. It doesn't wait out a failure backoff.
- **An older usage response could replace newer values.** Each usage response is identified by its exact percentages and reset timestamps, which carry a sub-second offset unique to each fetch. A response StatusDock has already seen, including after a restart, never replaces values or makes them look newer. A changed percentage is always taken as new. A new response replaces all usage-report windows, so limits that no longer apply (for example after switching accounts) disappear. Newer values from a terminal status line are kept.

### Changed
- **Usage is checked every 3 minutes, account-wide.** Usage from Cursor, a terminal, the desktop app or the browser all counts. Every 15 minutes while Windows is locked, with an immediate check on unlock and after resume.
- **Recovery after a failure:** when Claude Code renews its sign-in, a Claude Code session starts, or the network comes back, a failing check is retried at once. StatusDock notices the sign-in renewal only from the sign-in file's change notification; it never opens or reads the file.
- **No paid requests, ever:**
  - The usage check names a model that doesn't exist (`--model statusdock-local-command-only`). `/usage` is local and ignores it, but anything accidentally sent as a prompt is refused by the API before any tokens are processed.
  - The output is checked line by line, and the process is stopped at the first sign of anything other than the local command.
  - The arguments are constants, passed without a shell.
- **Lighter checks:** no MCP servers are connected and no tools are loaded during the check (`--strict-mcp-config --tools ""`), and it runs at Idle priority. On the development PC that is 2.8 s wall time and 2.7 s CPU instead of 5.5 s and 4.3 s.
- Values not renewed for 12 minutes (previously 30) are dimmed as stale. When the last check failed, the dashboard says *Showing last fetched values* and when the next try is.
- Sign-in problems ("not logged in", expired sign-in) are recognised and reported. StatusDock still never reads Claude credentials.

## [0.1.3] - 2026-12-01

### Fixed
- **Stale Claude usage:** usage now refreshes automatically from Claude Code's local `/usage` report. It sends no prompt and uses no tokens, so a terminal session is no longer needed. Refreshes happen while Claude is in use, when you open StatusDock, after a response, and when a window resets, but never more than once every 2 minutes.
- **Slow or missed session updates:** a session status change now triggers the official `claude agents` list within about 1–2 seconds. This catches answered permission prompts and other missed hook events.
- **Contradictory counts:** "0 Running" next to "1 running in the background" no longer appears. Background work is counted as tasks, subagents and background agents, separately from session states, and one shared calculation feeds the summary, filters, project rows, popup and taskbar strip.
- **Unclear times:** ongoing sessions show how long they've been working or waiting, and finished ones show when they were last active. A restart no longer resets these times.
- **Cached usage shown as fresh:** Claude Code can answer the usage report from its own cache, also when offline. A repeated cached copy keeps its original update time, so it is never shown as just updated.
- **Overall status:** older Claude usage values no longer turn the overall status to "Some data is stale". Each integration's freshness is shown on its own.

## [0.1.2] - 2026-12-01

First public build (pre-release).

### Added
- **Taskbar status strip** in the free taskbar space left of the tray: attendance, Claude weekly usage (bare percentage), sessions working and waiting. Compact and Expanded modes; choose and reorder items; choose which usage window to show (Weekly, 5-hour, Both, None). It adapts to narrow space step by step, and hides for full-screen apps, hidden auto-hide taskbars and vertical taskbars. Hover opens the summary popup, click keeps it open.
- **Punched-out warning:** after you punch out, the attendance part of the strip becomes an amber `⚠ PUNCHED OUT` badge (`⚠ OUT` when narrow), based on the real HRM punch state.
- **HRM attendance** through the HRM public API with a personal, read-only API key stored in Windows Credential Manager. Only the personal endpoints `/me/status`, `/attendance` and `/attendance/punches` are allowed.
- **Claude Code integration** with a preview and confirmation dialog before anything is written, automatic backup, *Remove* and *Restore last backup*.
- **Projects page:** Busy vs Running, a Background badge and filter, grey Idle, Unknown when there is no evidence, and an empty state for recent activity.
- **Isolated demo mode** (`--demo`): temporary folder, in-memory dummy credentials, no network, no Claude Code access, no autostart or updates. Aborts instead of falling back to real data.
- Builds for Windows x64 and ARM64: Velopack installer and single-file portable exe, self-contained.

### Changed
- The strip shows **weekly** Claude usage by default; existing settings are migrated once.
- HRM polling fetches only yesterday and today, with full history every 30 minutes; it backs off on errors and refreshes when the network returns.
- Claude Code session polling is adaptive, so idle CPU use stays low.

### Security
- Removed the `STATUSDOCK_DATA_DIR` override. An earlier internal demo setup based on it could read real HRM data; demo mode is now a separate, isolated profile covered by regression tests.

## [0.1.1] and [0.1.0] - 2026-12-01

Internal test builds, not published.
