# Installing StatusDock

## 1. Download

Open the repository's **Releases** page and download the ZIP for your PC:

| Your Windows | Download |
|---|---|
| Most PCs (Intel or AMD) | `StatusDock-v0.2.0-win-x64.zip` |
| Windows on ARM (for example Snapdragon laptops) | `StatusDock-v0.2.0-win-arm64.zip` |

Not sure which one? Open *Settings › System › About* and look at **System type**: "x64-based processor" means x64, "ARM-based processor" means ARM64.

Requirements: Windows 11, or Windows 10 1809 or later. No .NET installation and no administrator rights are needed.

## 2. Check the download (optional, recommended)

Download `SHA256SUMS.txt` from the same release, then run this in PowerShell in your Downloads folder:

```powershell
Get-FileHash .\StatusDock-v0.2.0-win-x64.zip -Algorithm SHA256
```

The hash must match the line for that file in `SHA256SUMS.txt` (the comparison is not case-sensitive).

## 3. Extract and choose installer or portable

Right-click the ZIP, choose **Extract All…**, and open the extracted folder. It contains two programs:

| | Installer (`StatusDock-Setup*.exe`) | Portable (`StatusDock-Portable*.exe`) |
|---|---|---|
| Where it lives | Installs for your Windows user in `%LOCALAPPDATA%\StatusDock` | Runs from wherever you put the file |
| Shortcuts | Start menu and desktop | None |
| Starts with Windows | Yes by default (you can turn it off in Settings) | Only if you turn it on in Settings |
| Updates | Can update itself from an update feed | Replace the file manually |
| Uninstall | *Settings › Apps › StatusDock › Uninstall* | Run `StatusDock-Portable.exe --cleanup-integrations`, then delete the file |

Both keep settings in `%LOCALAPPDATA%\StatusDock.Data` and your HRM key in Windows Credential Manager. Use one or the other, not both at the same time.

## 4. Windows SmartScreen

StatusDock is **not code-signed** yet, so Windows may show "Windows protected your PC" the first time. Click **More info**, check the file name, then click **Run anyway**. If your organisation blocks unsigned apps, ask your IT team.

## 5. First run

StatusDock opens **Connections**. Every step is optional:

1. **Claude Code:** click *Enable / repair…*, review the preview of exactly what will change in `~/.claude/settings.json`, then confirm. A backup is made first.
2. **HRM:** in your HRM site open *Account › Integrations & API*, create a key with only the `attendance.read` scope (add `attendance.punches.read` for the punch list), enter your HRM site's address in StatusDock, paste the key and click *Verify & save*.
3. **Settings:** set your daily target hours and choose what the taskbar strip shows.

The live numbers then appear on the taskbar next to the tray. If Windows hides the tray icon behind **^**, drag it onto the taskbar.

## Try it without your accounts

`StatusDock-Portable.exe --demo` starts an isolated demo with invented data. It never reads your settings or credentials and makes no network requests.
