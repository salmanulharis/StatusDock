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
- Before a release build, commit (the build embeds the commit hash), then run `build/build-release.ps1`.

## Where things are

| Topic | Read |
|---|---|
| User-facing behaviour | [README.md](../README.md) |
| Design, data flow, Codex internals | [ARCHITECTURE.md](ARCHITECTURE.md) (section "Codex integration") |
| Test method and past results | [TESTING.md](TESTING.md), [releases/](releases/) |
| Install and packaging | [INSTALL.md](INSTALL.md), `build/build-release.ps1` |

Running the app from source: `dotnet build src/StatusDock.App`, then stop the installed instance (single-instance lock) and start `src/StatusDock.App/bin/Debug/net10.0-windows/StatusDock.exe`. It uses the same real data folder as the installed app.

## Current state (2026-12-07, Claude Code session)

**v0.2.0 released** (approved by the maintainer): code commit `8008bc6`, release binaries built from it, tag `v0.2.0` on the docs commit that follows. GitHub release with x64/ARM64 installers, portable EXEs, ZIPs, release notes and `SHA256SUMS.txt`. Installed locally with `StatusDock-Setup.exe` over 0.1.4 (Velopack, `%LOCALAPPDATA%\StatusDock`), running on the real profile; the sign-in entry points to the installed app. Results: [releases/v0.2.0.md](releases/v0.2.0.md).

History: Codex drafted the integration on 2026-12-07; Claude Code reviewed and completed it, then redesigned the taskbar strip (four sections, per-section switches, appearance settings, pixel alignment). Details of each fix are in the release notes and in ARCHITECTURE ("Codex integration", "Alignment").

Things a future session should know:

- Settings schema 3 (`taskbarStripItems`: `hrm`, `claude-week`, `codex-week`, `sessions`; `taskbarStripAppearance`). The strip templates live in `Themes/Strip.xaml` and are shared with the Settings preview; one `StripLook` drives both.
- `ThemeService.Apply` must stay a no-op when the theme is unchanged (otherwise the Settings page re-templates and saves in a loop).
- Text centring measures rendered glyphs (`StripLook.ExactShift`, Display formatting). When checking alignment with screenshots, stop the real app first: the demo strip and the real one overlap next to the tray.
- Settings backups from this work: `StatusDock.Data\data\backups\settings.before-*.json`.

**Not verified yet (need the maintainer):**

- Codex approval → *Waiting* in a real session: enable the hooks (Codex usage → Preview enable or repair → confirm), trust them in Codex (`/hooks`), then trigger an approval prompt.
- Live Codex turn transitions (In progress → Responded → Idle) and the combined ▶ count on the final build: just use Codex normally while StatusDock runs.
- Other display scale factors (only 100 % tested), sleep/resume and token renewal, ARM64 execution.

**Next steps:** the maintainer runs the Codex checks above; fix anything found in a 0.2.1.
