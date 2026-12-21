# PackMan 1.10 for Windows — WSL2 APT implementation

**Status: shipped in Windows 1.11.** The 1.10.1 candidate described below was not published separately.

**Development candidate: Windows 1.10.1.** The v1.10 GitHub tag is already the macOS release, so the Windows WSL2 candidate uses 1.10.1. It is based on Windows 1.9.2. The macOS source and existing release tags are unchanged.

## Scope

The initial WSL2 integration supports Ubuntu and Debian distributions managed by APT. It deliberately does not install WSL, upgrade a Linux distribution to a new release, update the WSL kernel, mount or modify a virtual disk, or add DNF, pacman, Zypper, Snap, Flatpak or language-tool sources inside WSL.

## User workflow

1. Open **Sources → WSL2 distributions → Discover WSL2 distributions**. Enumeration does not start a distribution. The detected WSL2 rows are disabled until selected. WSL1 and known managed/internal distributions are excluded.
2. Enable the Ubuntu or Debian distribution(s) to manage. A fresh scan re-enumerates WSL when an opted-in source exists; ordinary Windows-only scans do not pay this discovery cost. Scanning an enabled stopped distribution can start it.
3. Choose **Refresh APT indexes** beside a selected distribution to check for current versions. PackMan opens a visible Linux terminal using the distribution's configured default user. The terminal handles sudo or other Linux interactions. Refresh does not upgrade packages. PackMan records a successful refresh during the current session; existing indexes are explicitly marked as potentially stale otherwise.
4. Scan. Packages are labelled by distribution and package manager, and dpkg architecture is visible in package details. APT simulation respects configured sources, pins and holds; kept-back or incomplete results are reported rather than called current.
5. Select updates and click **Update Selected**. One transaction preview is shown for each distro, with selected package targets and solver-added dependencies. Approval opens the distribution-specific Linux terminal, never Windows UAC. APT performs the final privileged transaction and can prompt the user. PackMan does not capture passwords or terminal output.
6. PackMan checks the installed inventory using dpkg and compares Debian package versions natively. Attempts are recorded separately in history. After a failed or interrupted terminal transaction, check the terminal and use Verify again before retrying.

## Design

- `SourceInstanceKey` identifies a manager and execution environment. Existing Windows managers retain their identity; WSL APT includes the exact registered distribution name. Scan state, settings, ignore rules, update grouping, verification and history are instance-scoped.
- Settings schema 7 preserves the Windows settings and repository ignore rules from 1.9.2. New WSL rules include the distro identity. Enabled WSL distributions are explicitly stored; WSL tool contexts are re-probed rather than cached across sessions.
- `WslDiscoveryService` invokes Windows' system WSL launcher directly. The process runner recognises WSL UTF-16LE and UTF-8 output without changing Windows package-manager decoding.
- `WslAptSource` probes `/etc/os-release`, APT, Linux UID and machine identity. It parses simulation records together with the dpkg installed inventory. Before execution and verification, it reconfirms the registered WSL2 distro and execution identity.
- Selected packages are constrained to installed-package upgrades with explicit targets; the plan is simulated again after Run confirmation. Removals, downgrades, holds and unexpected configuration changes are rejected. No unattended yes flag, held-package override, forced downgrade or signature-check bypass is used.
- The terminal runner never kills an interactive Linux transaction when PackMan cancels waiting. It tracks the active console and blocks another PackMan transaction for that distro until the process exits. Native APT locking remains in force; PackMan never removes lock files.
- History retains the APT distro, package architecture, requested and observed versions, plan preview and outcome. Old Windows history files remain readable.

## Validation

The read-only Windows host check found one registered WSL2 distro, Ubuntu, initially stopped. No real package changes are part of the automated validation. The test fixtures exercise absent/access-denied WSL, UTF-8/UTF-16 inventories, Unicode and space-containing names, managed/WSL1 filtering, independent distro opt-ins, duplicate package identities, cached index state, partial/malformed APT output, dependency plan changes, declined approval, interrupted waiting, missing packages and dpkg verification.

- Release solution build: zero compiler warnings and zero errors, .NET SDK 10.0.404.
- Windows unit/integration suite: **227 passed, 0 failed, 0 skipped**.
- Published-executable WPF UI suite: **9 passed, 0 failed, 0 skipped**, including the WSL2 discovery UI.
- Local candidate executable file version: **1.10.1.0**. The ZIP includes both the canonical and standalone executable filenames, whose bytes match the published build. SHA-256 checksums are provided.
- Local candidate packages: `windows/dist/1.10.1/PackMan-Windows-x64.exe` and `windows/dist/1.10.1/PackMan-Windows-x64.zip`. The GitHub release has not been published as part of this development step.

The release candidate requires additional real Ubuntu and Debian smoke testing, particularly the interactive console/sudo flow and APT locking and cancellation. The fixture-based tests do not replace this validation.
