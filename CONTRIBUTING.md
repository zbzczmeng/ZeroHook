# Contributing

Bugs, false-positive reports, and new bloat/overlay requests go in [Issues](../../issues) (attach **Diagnostics → Save Report** for bugs, or a **Share System Scan** zip for new bloat/hooks). Security vulnerabilities go through [SECURITY.md](SECURITY.md) privately — never a public issue or pull request.

## Design Rules

Changes must follow ZeroHook's core principles:
- **Never delete or edit third-party files:** blocks use Windows file permissions (Deny Read & Execute), registry values, service start types, scheduled task states, or moving startup shortcuts to `%ProgramData%\ZeroHook\StartupBackup`.
- **100% reversible:** every new block or opt-in tweak must record its prior state in the undo record and restore cleanly via **Restore Selected**, **Restore Everything**, or unticking the option. Never change items that were already off before ZeroHook saw them.
- **No background daemon or polling timer:** ZeroHook has no tray icon, no resident service, and no periodic timer tasks. Auto-Run runs once after sign-in and exits; `ZeroHook_LauncherReapply` is event-triggered on launcher start and exits.
- **Never touch:** Windows Game Mode's global switch, anti-cheat drivers or services, Windows controller services (`XboxGipSvc`, `GameInputSvc`), or hardware fan/pump controllers unless explicitly opt-in and clearly documented.
- **Privacy first:** never write personal usernames, profile folder names, PC names, emails, or raw user scan paths into code, comments, or documentation.

## Code Requirements (`ZeroHook.ps1` and `launcher/`)

- **Windows PowerShell 5.1 compatible:** do not use PowerShell 7-only syntax (`??`, `&&`, `||`, ternary `? :`, or .NET Core-only APIs without a .NET Framework 4.8 path).
- **Encoding and line endings:** keep `ZeroHook.ps1` and files under `launcher/` **ASCII-only** with **CRLF** line endings.
- **Headless branch ordering:** any function called by `-AutoBlock`, `-RgbTest`, or `-ReapplyLaunchers` must be defined **above** those top-level branches in `ZeroHook.ps1`.
- **Windows Defender (AMSI) safety:** keep diagnostic logging on standard PowerShell cmdlets and avoid patterns previously flagged by Defender AMSI (`[IO.File]::AppendAllText` in diagnostic log writers, `$ProgressPreference = 'SilentlyContinue'`, `Schedule.Service` COM, or `[IO.File]::GetAccessControl`).
- **Keep scope tight:** one clear fix or feature per pull request, tested on a real Windows 10/11 machine.

## How Pull Requests Are Handled

Pull requests are reviewed in public on GitHub. Accepted changes are merged (or applied to `main` for the next release with your authorship credited) and thanked in the release notes.

By submitting a pull request, you confirm that you wrote the change or have the right to contribute it under ZeroHook's licence: **GNU General Public License, version 3** (`GPL-3.0-only`, see [LICENSE](LICENSE)). Using `git commit -s` (`Signed-off-by:`) is welcome.

## Building Locally

All of ZeroHook's logic lives in `ZeroHook.ps1`, and `ZeroHook.exe` embeds it inside the small native x64 C# launcher (`launcher/ZeroHookLauncher.cs`) alongside pre-compiled Win32 helpers (`launcher/ZeroHookNative.cs`).

To run the script directly (PowerShell 5.1 as Administrator):
```powershell
.\ZeroHook.ps1
```

To build `ZeroHook.exe` locally (uses modern Roslyn from the .NET SDK or Visual Studio if installed, falling back to Windows' built-in .NET Framework `csc.exe`):
```powershell
.\Build-ZeroHook.ps1
```
Or double-click `Build-ZeroHook.cmd`. Official release binaries are built from tagged source by GitHub Actions (`.github/workflows/release.yml`) with `-RequireRoslyn`.
