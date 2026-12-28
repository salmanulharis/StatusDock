# Development handover

Development of StatusDock alternates between Claude Code and OpenAI Codex. Both read this file through their entry points (`CLAUDE.md`, `AGENTS.md`). Update the **Current state** section at the end of every working session, before the session's usage runs out.

## Working agreement

- **Never commit, push, tag or publish a release without the maintainer's explicit approval.** Build artifacts go to `artifacts/` and `release/`, both gitignored.
- Work in batches: implement → `dotnet test tests/StatusDock.Core.Tests` → build → live check → document. Label verification results as described in [TESTING.md](TESTING.md) (**LIVE**, **REAL**, **SIMULATED**, **BUILD**, **NOT TESTED**).
- Preserve the user's real data: `%LOCALAPPDATA%\StatusDock.Data` (settings, caches, backups), Windows Credential Manager (HRM key), `~/.claude/settings.json`, `~/.codex/`. Back up `settings.json` before changing it. Write JSON with a real serializer, never with shell string escapes.
- Screenshots and demos only with `StatusDock.exe --demo` (isolated, invented data). Never point a demo at real data.
- The repository is public. Never add an employer's name or HRM host. The HRM origin default stays empty.
- Claude usage: never run `claude -p /usage` from Git Bash. MSYS rewrites `/usage` into a path, and that becomes a real, billed model turn. Use PowerShell, or `MSYS_NO_PATHCONV=1`.
- Codex: never start a model turn, and never resume, interrupt or answer an existing thread to test something. Read quotas only through `account/rateLimits/read`. Test hooks in an isolated `CODEX_HOME` with `hooks/list`.
- Before a release build, commit (the build embeds the commit hash), then run `build/build-release.ps1` in a clean clone of that commit. The two architectures can be built at the same time in separate clones.
- Never open a test prompt on the maintainer's desktop: they may answer it. Start the test process on its own desktop (`CreateDesktop`, `STARTUPINFO.lpDesktop`) and post input only to the prompt it finds there.

## Where things are

| Topic | Read |
|---|---|
| User-facing behaviour | [README.md](../README.md) |
| Design, data flow, Codex internals | [ARCHITECTURE.md](ARCHITECTURE.md) (section "Codex integration") |
| Test method and past results | [TESTING.md](TESTING.md), [releases/](releases/) |
| Install and packaging | [INSTALL.md](INSTALL.md), `build/build-release.ps1` |

Running the app from source: `dotnet build src/StatusDock.App`, then stop the installed instance (single-instance lock) and start `src/StatusDock.App/bin/Debug/net10.0-windows/StatusDock.exe`. It uses the same real data folder as the installed app.

## Current state (2026-12-28, Claude Code session)

**0.2.1 is released** (tag `v0.2.1`, built from commit `5c37777`) and installed on the maintainer's PC. No uncommitted work remains.

What changed: strips on several displays, a lighter background footprint and a smaller install. Measurements and verification: [releases/v0.2.1.md](releases/v0.2.1.md). Design: ARCHITECTURE, "Taskbar status strip" and "Staying light in the background".

Things a future session should know:

- `TaskbarStrips` owns all strip windows and Windows notifications. `TaskbarStripWindow` only places one strip. `vm.Strip` is the primary display's strip and the Settings preview.
- WPF fixes its default font size at first use: 14 with Fluent loaded, otherwise 12. Fluent now loads late, so new windows and menus must set `FontSize="14"`.
- `MainViewModel.Refresh(details: false)` is the background path. Anything the tray or strip shows must be computed there.
- Don't remove more runtime files without opening every window. WPF needs `System.Windows.Controls.Ribbon` and `D3DCompiler_47_cor3` although nothing references them, and the Windows Performance Toolkit on a developer's PATH hides a missing D3DCompiler.
- Claude Code (seen since 2.1.352) reports `resets_at` in whole seconds, so unchanged usage repeats the previous fingerprint. `UsageTracker.ConfirmUnchanged` accepts that as a successful check. Don't treat it as a failure again.
- To test Codex sessions without Codex: run `CodexSessionMonitor` with `CODEX_HOME` set to an invented folder and let a helper named `codex.exe` hold the `.lock` file.
- Closing Explorer for a test: an open folder window keeps an `explorer.exe` alive without a taskbar. Check for `Shell_TrayWnd`, not for the process.
- `ThemeService.Apply` must stay a no-op when the theme is unchanged (otherwise the Settings page re-templates and saves in a loop).
- Text centring measures rendered glyphs (`StripLook.ExactShift`). For strip screenshots, stop the real app first: the demo and real strips overlap.
- Never install a test package with another `packId`: its uninstall hook deletes the real `StatusDock.Data`.
- Settings backups: `StatusDock.Data\data\backups\settings.before-*.json`.

**Not verified yet (need the maintainer or other hardware):**

- A real sleep and resume, start after a reboot, physically unplugging a monitor, ARM64 execution.
- Codex approval → *Waiting* in a real session, and live Codex turn transitions (no Codex chat was open; only simulated).

**Next steps:** none pending. Worth doing when possible: the unverified checks above.
