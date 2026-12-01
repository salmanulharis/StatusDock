# Changelog

All notable changes to StatusDock are listed here. Versions follow [Semantic Versioning](https://semver.org/).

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
