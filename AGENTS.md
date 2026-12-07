# StatusDock: agent instructions

StatusDock is a .NET 10 WPF Windows tray and taskbar companion with HRM, Claude Code and OpenAI Codex integrations.

Read [docs/HANDOVER.md](docs/HANDOVER.md) first. It holds the working agreement, the current state and the pending work. Update its "Current state" section before you stop.

Essentials:

- Do not commit, push, tag or release without the maintainer's explicit approval.
- Tests: `dotnet test tests/StatusDock.Core.Tests`. App: `dotnet build src/StatusDock.App`.
- Never modify the user's real StatusDock data, `~/.claude` or `~/.codex` without a preview, a backup and approval. Use `--demo` for screenshots.
- Never start Claude or Codex model turns for testing. Never add an employer name or HRM host (public repository).
