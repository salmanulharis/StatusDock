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

**v0.2.0 (Codex integration + taskbar strip redesign): implemented, built and running on the real profile. Uncommitted, awaiting maintainer approval of the strip UI and the remaining live checks.**

History: Codex implemented the first draft on 2026-12-07 and stopped at its final report when its usage limit ran out. Claude Code then reviewed and completed the work. Requirements: the maintainer's "Codex integration" brief (usage, sessions, taskbar, popup, dashboard, settings, security, testing). The status of each item is in [releases/v0.2.0.md](releases/v0.2.0.md).

Changes made in the Claude Code review pass:

1. Hooks are now `async: true` and installed only on `PermissionRequest` and `PostToolUse`. The draft used synchronous `PermissionRequest`/`PostToolUse`/`PreModelRequest`/`Stop`/`Interrupt` handlers, which would have delayed every Codex model request and tool call by a PowerShell start. Waiting is now cleared by rollout activity instead. Repair removes the older handlers.
2. Sparse `account/rateLimits/updated` merges no longer drop a bucket's other window or wipe credits.
3. Rollout reading moved to Core (`CodexRolloutReader`): first discovery of an 8 MB thread dropped from about 30 s to 0.5 s. Only lifecycle records are parsed. The sessions tree rescan is throttled.
4. Finished subagents are hidden after 2 minutes. The Codex taskbar item shows waiting sessions like the Claude one. The Codex connection row is coloured by status. The Codex page shows diagnostics (executable, server version, last and next check).
5. Projects page regressions fixed: the Claude "running/busy" wording and tooltip, the "(needs hooks)" label and the provider-specific empty state.
6. Session-monitor CPU cut from 1.47% to 0.22% of a core: Restart Manager queries (about 100 ms each) were running every 30 s per lock. Rollout reads no longer allocate when nothing is new. Process liveness uses `OpenProcess` instead of `Process.GetProcessById`.
7. The bridge strips a UTF-8 BOM from stdin. Without that, hook input from such hosts was silently dropped. A log line records each Codex approval request.
8. The popup Codex block is now a card in the established style. The taskbar strip gained a compact-prefix fit level (`CL`/`CX`) and drops idle session counts before real values. The Projects source line follows the provider filter.
9. 8 new unit tests.

Second batch (same session, maintainer's "final taskbar strip" spec and "independent section visibility" requirement):

10. Strip redesigned to four fixed sections `● H:MM │ [Claude] n% │ [Codex] n% │ ▶ n` (templates in `Themes/Strip.xaml`, shared with the Settings preview). Punched out = amber ⚠ OUT, no badge. `▶` = Claude Running + Codex foreground Running. Brand marks are bundled vectors (Claude from the Claude Code extension's `claude-logo.svg`, Codex from the Codex extension's `CodexIcon`).
11. Settings schema 3: `TaskbarStripUsage`/`StripUsage` removed; items are `hrm`, `claude-week`, `codex-week`, `sessions`; one-time migration keeps hidden sections hidden. Settings → Taskbar strip: live preview + per-section switches (apply instantly), master switch and reorder kept. All sections off → strip hidden (`StripHiddenReason.NoSections`).
12. Fixed a pre-existing save loop: every Settings save called `ThemeService.Set`, which re-applied the unchanged theme, regenerated item templates, fired `Checked` and scheduled another save (settings.json rewritten ~2×/s, up to 58% CPU, page scroll reset). `ThemeService.Apply` now acts only on a real change.
13. Demo: `--demo-scenario default|punched-out|busy|empty`, and invented Codex usage/sessions in demos (`DemoData.CodexUsage/CodexSessions`). Screenshots for the README come from this.
14. Strip appearance (third batch): `AppSettings.TaskbarStripAppearance` (`StripAppearance`, `StripMetrics` in Core) with scale, text, Claude/Codex/attendance/running icon sizes and spacing; Settings → Taskbar strip → Appearance (sliders with values, spacing, Reset to defaults). One shared `StripLook` drives the strip and the preview; slider changes apply instantly and save debounced (one write per drag). No schema bump: missing values = defaults.
15. 185 unit tests pass.
16. Alignment pass (fourth batch, maintainer's "fix the visual alignment" request): one optical centre for all strip elements, at every size and in the Settings preview. See ARCHITECTURE "Alignment" and the "Strip alignment" row in the release notes. When verifying with screenshots, **stop the real app first**: the demo and the real strip sit in the same place next to the tray and overlap in a capture.

Build state: `artifacts/review-x64/portable/StatusDock.exe` (rebuilt with the alignment fix on 2026-12-07) is running on the real profile with Codex usage and session monitoring enabled. Settings backups: `StatusDock.Data\data\backups\settings.before-v0.2.0-test.*.json` and `settings.before-strip-redesign.*.json` (schema 2, taken just before the schema-3 migration), `settings.before-alignment*.json`. `artifacts/v0.2.0/` holds Codex's earlier draft packages and is **superseded**: do not ship it. Codex's verification scratch is in `src/StatusDock.App/bin/codex-verification/` (gitignored).

**Pending (need the maintainer or a live condition):**

- Approval → Waiting transition in a real Cursor session. Requires enabling the hooks (Codex usage → Preview enable or repair), trusting them in Codex, then triggering an approval prompt. Not done, because it changes `~/.codex/hooks.json` and needs a model turn.
- Running → Responded transition while StatusDock runs. The 5-hour Codex limit was at 100% until 15:26 on 2026-12-07 (reset observed live; turns possible again since). The draft's probe observed it earlier; the reader logic is unit-tested.
- Strip at other DPI scale factors (only 100% tested live).
- Sleep/resume and token renewal (the code path restarts the App Server child on any failure and on resume).
- ARM64 execution and installer/update smoke test.

**Next steps:** maintainer approves the strip UI and does the live Codex checks (enable/trust hooks, a prompt and an approval prompt after the reset) → approve the commit → rebuild release artifacts from the commit → publish v0.2.0.
