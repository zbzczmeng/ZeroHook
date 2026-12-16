# Security Policy

## Supported Versions

Only the latest release of ZeroHook receives security fixes:

| Version | Supported |
| --- | --- |
| Latest release (`1.4.x`) | Yes |
| Older releases | No |

## Reporting a Vulnerability

Please report security issues **privately** instead of opening a public GitHub issue or pull request:

1. Go to this repository's **Security** tab → **Advisories** → **Report a vulnerability** (`https://github.com/GS-ZeroHook/ZeroHook/security/advisories/new`).
2. Include the affected ZeroHook version, clear reproduction steps, and the security impact.

I will review the report, work on a fix privately, and credit you in the advisory and release notes unless you prefer to stay anonymous.

## In Scope

Examples of issues that belong in a private security report:
- Privilege escalation, symlink/junction/reparse-point attacks, or ACL weaknesses involving `C:\ProgramData\ZeroHook` (including `StartupBackup`, `Temp`, and `Profiles`), Auto-Run (`ZeroHook_AutoBlock`), or `ZeroHook_LauncherReapply`.
- Bypassing update download verification (SHA-256, file validation, or version checks).
- Command injection or unsafe argument handling across user-controlled paths, registry values, or profile imports.
- Privacy or redaction leaks in **Save Report**, **Share System Scan**, or log files (user name, account email, display name, or PC name).

## Out of Scope

- Windows SmartScreen or third-party antivirus false-positive warnings on unsigned builds (see [Code Signing Policy](README.md#code-signing-policy)).
- Requiring Administrator privileges to run ZeroHook (required by design to manage services, scheduled tasks, registry policies, file permissions, and Defender exclusions).
- Crashes or bugs inside Windows or third-party games and vendor apps.
