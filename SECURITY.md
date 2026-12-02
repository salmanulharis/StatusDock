# Security policy

## Reporting a vulnerability

Please **don't open a public issue** for security problems. Report them privately through GitHub instead: open the repository's **Security** tab and choose **Report a vulnerability**.

Include what you found, the StatusDock version (shown at the bottom of the dashboard), and the steps to reproduce it. You should get a first reply within a week.

## Supported versions

StatusDock is a pre-release. Only the latest release gets security fixes.

## What is in scope

StatusDock handles sensitive things on your PC, so these are especially worth reporting:

- the HRM API key leaving Windows Credential Manager, or being written to a file or log;
- HRM requests other than the three read-only personal endpoints;
- prompts, code or tool input/output reaching StatusDock through the Claude Code hooks or status line;
- the background usage check turning into a paid model request;
- changes to `~/.claude/settings.json` made without the preview and backup;
- demo mode (`--demo`) reading real settings, credentials or data, or using the network.
