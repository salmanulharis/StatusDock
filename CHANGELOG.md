# Changelog

All notable changes to StatusDock are listed here. Versions follow [Semantic Versioning](https://semver.org/).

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
