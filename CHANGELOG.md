# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.4.1] - 2026-12-24

### Changed

- The app starts without local administrator rights and without a UAC prompt, also for local administrators. Only Firewall, Local GPO, Security Policy and Disk Mgmt start elevated, through UAC and without the domain sign-in. Changes to the local PC in the other tools need "Run as administrator" on the app
- "Run as administrator" while the app runs normally shows a message that asks to exit it first

## [1.4.0] - 2026-12-21

### Added

- Local mode - "Use on this PC without sign-in" on the login window starts the tools as the current Windows user, without a domain account. The choice is remembered for the next start and cleared by a domain sign-in. The LAPS tile is hidden, and the lock screen does not offer the mode because the app runs elevated

### Changed

- Target framework is .NET 10, because .NET 9 is out of support since 10 November 2026
- The installer includes the .NET runtime, so no separate runtime install is needed. It grows from about 4 MB to about 50 MB
- The RSAT options are not offered on Windows Home, which does not support RSAT. The Local Users tile is hidden there too
- `System.DirectoryServices.Protocols` 10.0.16

### Fixed

- Closing the login window left a hidden process that blocked every later start. The app now exits
- Starting the app while it was already running crashed the second process in the background
- Closing the login window during the domain check no longer continues the sign-in
- Installer showed German texts in the English setup
- Tool tiles and dashboard buttons have names for screen readers
- README named the wrong silent-install task for the file services tools; it is `rsat\filesvcs`

## [1.3.1] - 2026-10-12

### Fixed

- LAPS window failed in installed builds with "Could not load file or assembly 'System.DirectoryServices.Protocols'". The publish output kept the Windows build of that assembly under `runtimes\win\`, which the installer does not copy. The project now builds for `win-x64` (still framework-dependent), so the assembly lands next to the exe

## [1.3.0] - 2026-10-12

### Added

- LAPS tile and window - search AD computers as you type, see each Windows LAPS expiry, read the password, and expire it (same effect as `Set-LapsADPasswordExpirationTime`, with a confirmation prompt)
- Get password decrypts `msLAPS-EncryptedPassword` with `NCryptUnprotectSecret` under a `LOGON32_LOGON_NEW_CREDENTIALS` token from the stored admin credentials, then copies it to the clipboard. The password is masked on screen with a reveal toggle
- Decryption falls back to the logged-on Windows user when the admin account is not an authorized LAPS decryptor; that user can already run `Get-LapsADPassword`, so no right is gained
- Copied passwords are flagged so Windows keeps them out of clipboard history and cloud clipboard, and are cleared after 30 seconds if still on the clipboard
- LDAP traffic is signed and sealed (Kerberos/Negotiate); native plaintext buffers are zeroed before they are freed
- New dependency: `System.DirectoryServices.Protocols` 9.0.20

### Changed

- The LAPS window closes when the toolbox is locked, exits, or is sent to the tray
- Em dashes in UI texts, comments and docs replaced with hyphens

## [1.2.0] - 2026-08-19

### Added

- Credential verification at sign-in - the password is now confirmed against a domain controller before the dashboard opens, instead of only being checked when a tool was launched. Uses `DsGetDcName` to locate a DC, then `LogonUser` with `LOGON32_LOGON_NETWORK` (Kerberos/NTLM, no clear text, no cached-credential fallback, so an unreachable DC fails closed)
- Sign-in throttle - after three rejected passwords each further attempt is delayed, and the delay is not reset by locking the session, so the app cannot drive a domain admin account into AD lockout
- Unknown domains, local machine accounts, and usernames without a domain are rejected by the DC lookup before any logon attempt, so they never touch an account's lockout counter
- Busy indicator on the login window while the domain controller is contacted

### Note

- Windows reports every network-logon rejection as `ERROR_LOGON_FAILURE`, so a failed check cannot tell a wrong password apart from a locked, disabled, or expired account. The error message names all of them.

## [1.1.1] - 2026-04-07

### Fixed
- Fixed a managed memory leak in `LoginWindow` where `PasswordBox.Password` allocated a string on the managed heap. Reverted back to explicit extraction since `wpf-ui` obscures `SecurePassword`.
- Replaced the 'X' Window close behavior so the app hides smoothly into the notification area (system tray) to prevent accidental exits. Explicit lock and close events securely wipe the credentials.

## [1.1.0] - 2025-07-23

### Changed

- Migrated UI framework from ModernWpfUI 0.9.6 (unmaintained) to [WPF UI (Lepo)](https://github.com/lepoco/wpfui) 4.2.0
- Windows now use `FluentWindow` with native title bar controls (minimize, maximize, close)
- Updated theme resources to WPF UI `ThemesDictionary` and `ControlsDictionary`

### Added

- Single-instance enforcement - launching the shortcut while the app is already running (even when minimized to tray) brings the existing window to the foreground instead of opening a new process
- Remember last used username across sessions (stored in `%LOCALAPPDATA%\AdminToolbox\`)
- Double-click protection on tool tiles - buttons are temporarily disabled for 2 seconds after click to prevent duplicate launches

## [1.0.0] - 2025-07-22

### Added

- WPF desktop dashboard with Fluent Design (WPF UI) for launching Windows admin tools
- Domain admin credential vault using SecureString with in-memory-only storage
- P/Invoke `CreateProcessWithLogonW` for launching MMC snap-ins under alternate credentials
- 10 RSAT tools: AD Users & Computers, AD Domains & Trusts, AD Sites & Services, DHCP, DNS, Group Policy Management, Print Management, Certificate Authority, Certification Authority Web Enrollment, File Server Resource Manager
- 11 built-in Windows admin tools: Computer Management, Disk Management, Event Viewer, Services, Task Scheduler, Performance Monitor, Device Manager, Local Security Policy, Windows Firewall, Hyper-V Manager, iSCSI Initiator
- Dynamic tool detection based on installed `.msc` snap-ins
- Refresh button to re-scan available tools at runtime
- System tray integration with lock and exit controls
- Smooth lerp-based scrolling for tool tile list
- Inno Setup 6 installer with selectable RSAT feature checkboxes (AD, DHCP, DNS, GPO, Print, Certificates, File Services)
- Silent installation support via `/VERYSILENT /TASKS=...` switches
- PowerShell RSAT capability installer script
- UAC elevation via application manifest (`requireAdministrator`)
- Build script for automated publish and installer generation

[1.1.0]: https://github.com/IT-BAER/admin-toolbox/compare/v1.0.0...v1.1.0
[1.0.0]: https://github.com/IT-BAER/admin-toolbox/releases/tag/v1.0.0
[1.1.1]: https://github.com/IT-BAER/admin-toolbox/compare/v1.1.0...v1.1.1
