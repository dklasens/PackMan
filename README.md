# PackMan

A desktop app that scans for outdated software across multiple package managers and updates them from one place.

PackMan has two native streams sharing one repo:

- **`windows/`** — PackMan for Windows, built with WPF on .NET 10
- **`macos/`** — SwiftUI (native macOS app)

## Latest releases: Windows v1.11 and macOS v1.10

Windows 1.11 asks for administrator approval once per update run, overlaps updates to finish sooner, shows live progress, and adds Microsoft Store and Rustup sources. It also adds opt-in APT package management inside Ubuntu and Debian WSL2 distributions ([implementation notes](IMPLEMENTATION_1.10_WSL.md)). macOS 1.10 protects history recovery from manager-environment changes and ambiguous package identities, refreshes manager capabilities between updates, and explains ignored, manual, and skipped-only scans. It also consolidates cache cleanup and adds a second Xcode CI lane with compiler warnings treated as errors.

See the [Windows v1.11 release notes and downloads](https://github.com/dklasens/PackMan/releases/tag/v1.11), [macOS v1.10 release notes and downloads](https://github.com/dklasens/PackMan/releases/tag/v1.10), or [changelog](CHANGELOG.md).

## What it does

Pick which sources to include, hit **Scan**, select the packages you want, and click **Update Selected**. Progress and command output are shown in a built-in log.

See the [Mac v1.10 design and validation notes](MACOS_IMPLEMENTATION_1.10.md) for these changes, or the [Mac 1.9 implementation notes](MACOS_IMPLEMENTATION_1.9.md) for the underlying features.

### macOS sources

- **Homebrew** (formulae)
- **Homebrew Casks** (GUI apps)
- **Mac App Store** (via [mas](https://github.com/mas-cli/mas))
- **npm** (global packages)
- **pip** (Python packages)
- **pipx** (Python CLI tools; native checks where supported, otherwise limited public PyPI estimates)
- **.NET Tools** (dotnet global tools, checked against nuget.org)

### Windows sources

- **winget** (Windows Package Manager)
- **Chocolatey**
- **Scoop**
- **npm** (global packages)
- **pip** (Python packages)
- **pipx** (isolated Python CLI tools)
- **.NET Tools** (dotnet global tools, checked against nuget.org)
- **Microsoft Store** (from 1.11, through the Store's preview command line)
- **Rustup** (from 1.11, Rust toolchains and rustup itself)
- **APT in WSL2** (from 1.11, Ubuntu and Debian, off until enabled in Sources)

## Download

### macOS

Grab `PackMan-macOS.dmg` (or `PackMan-macOS.zip`) from the [macOS v1.10 release](https://github.com/dklasens/PackMan/releases/tag/v1.10). Open the disk image and drag PackMan to Applications, or unzip the archive. Requires macOS 14+ and supports Apple Silicon and Intel Macs.

The app is ad-hoc signed and cannot be notarized because this project does not use a paid Apple Developer account. macOS will therefore warn that Apple cannot check it for malicious software. After attempting to open it, go to **System Settings → Privacy & Security**, scroll to Security, choose **Open Anyway**, and confirm. Apple documents this override in [Safely open apps on your Mac](https://support.apple.com/102445). Only override Gatekeeper when you trust the downloaded release; each archive ships with a `.sha256` file that can be checked with `shasum -a 256 -c PackMan-macOS.zip.sha256`.

> Homebrew is the only required dependency. For the full experience: `brew install mas pipx`, plus the [.NET SDK](https://dotnet.microsoft.com/download) if you use global tools.
>
> App Store updates are detected automatically, but macOS ties App Store commerce to your logged-in session, so PackMan cannot install them itself. Choose **Copy Terminal Update Command** from an App Store row's context menu and paste it into Terminal (one `sudo mas update --force <id>` prompt), or choose **Open in App Store**.
>
> The App Store source needs mas 4 or newer (`brew upgrade mas`) and an Apple Account signed in to the App Store. Update detection depends on Spotlight indexing and Apple's catalog, so fresh releases can take a while to appear, and apps that are not Spotlight-indexed or were installed via Apple Business Manager cannot be updated through mas; use **Open in App Store** instead. On macOS 14 (Sonoma) the mas wrapper also needs `jq` (`brew install jq`); macOS 15 and later ship it.
>
> **Mac 1.9.1:** Click a package name, or press **⌘I**, for full identity, tool paths, observed/requested versions, warnings, verification evidence, and attempt output. **Update / retry install** runs the manager; **Verify again** only checks installed inventory. App Store rows have a manual handoff and are excluded from automatic selection.
>
> **Activity → Update History** (**⇧⌘H**) keeps the latest 500 attempts in `~/Library/Application Support/PackMan/update-history.json`, including interrupted and not-started packages. Diagnostics are redacted and previewed before saving; review the preview before sharing it.
>
> **Package Caches…** opens configured locations, estimated sizes, and cleanup scope. **Clear Selected…** refreshes the preview and asks for confirmation. Homebrew formulae/casks share cleanup, which can also remove old installed versions. NuGet global-package removal requires its separate option. App Store caches remain managed by macOS.
>
> **Sources** can recheck installed managers without changing your selections, show their environment, and optionally include self-updating Homebrew casks. Existing source choices are preserved. Source/status/search filters affect visibility; update actions operate on checked, visible, automatic updates, with visible and total selections shown separately. Window and table-column preferences persist.

Updates can be ignored for one version or for a package entirely from the table's context menu, then restored from **Sources → Ignored Updates**.

In **v1.10**, History recovery checks the recorded manager path and runtime search paths before installing or verifying. If the environment changed, select the original executable in Sources and scan again. Ambiguous identities stay blocked through History as well as the main table. Scans with only ignored, manual, or skipped results explain those counts instead of reporting zero available updates.

> PackMan checks GitHub once a day for a newer release and shows a banner when one is available. **Install and Restart** downloads `PackMan-macOS.zip`, verifies the checksum, bundle identity, version, architecture and signature, then stages a recoverable replacement and relaunches it. The helper retains a result log in `~/Library/Application Support/PackMan/self-update.log`. **Skip** hides that version; **PackMan → Check for Updates…** checks immediately. The first time you open a browser-downloaded zip or disk image you may still need **Open Anyway**.

### Windows

Grab the latest `PackMan-Windows-x64.zip` (or the standalone `PackMan-Windows-x64.exe`) from the [Windows v1.11 release](https://github.com/dklasens/PackMan/releases/tag/v1.11). Extract the zip, then run `PackMan.exe`. Requires the .NET 10 Desktop Runtime; if it is missing, Windows offers to download it on first launch.

> **Windows 1.9.2:** Search by package name, ID, source or status; choose visible or all updates. Search does not change the checked packages. Source configuration changes invalidate stale scan results, and new ignore rules distinguish WinGet repositories. See the [release notes](.github/release-notes/v1.9.2.md) for the full release.

> PackMan checks GitHub once a day for a newer release and shows a banner when one is available. **Install and Restart** downloads the release zip, verifies it against the published SHA-256 checksum, then replaces the app and restarts it; administrator approval is only requested when PackMan lives in a protected folder such as Program Files. A version can be skipped from the banner, and **Help → Check for Updates** checks immediately.

> Requires Windows 10/11 (x64). PackMan scans as the current user and requests administrator approval only when an update needs it: Chocolatey upgrades always run elevated, and updates that fail with an administrator-style error are retried once with elevation automatically (one UAC prompt per batch). From 1.11, PackMan works out which updates need approval first and asks once at the start of the run. You can also retry any update manually as administrator from the context menu. Updates you hide with **Ignore** can be managed in the Sources window.

> **Windows 1.9:** Open **Activity → Package details** (or a row's context menu) for the full package identity, repository, executable path, warnings, verification evidence, and that package's command output. **Update / retry install** runs the installer; **Verify again** only checks the installed state. WinGet also offers an **Interactive installer** and publisher/release links when its metadata supplies them.
>
> **Activity → Update history** keeps the latest 500 attempts on this computer, including actual observed versions, failed or cancelled attempts, packages not started, and reboot requirements. History is stored in `%LOCALAPPDATA%\PackMan\update-history.json`. **Export redacted diagnostics** saves history and the current log with common credentials and user-profile paths removed. An interrupted attempt is marked as such on the next launch; verify it before retrying.
>
> WinGet packages whose installed version is unknown are excluded by default. Enable **Sources → Include WinGet packages with an unknown installed version**, then scan again, to permit their selected updates; these may reinstall an already-current app. WinGet repository identity is retained through the update, and truncated IDs are resolved from its structured installed inventory only when the match is unique. Unresolved IDs stay visible but cannot be updated. Ignored updates are counted separately from actionable updates.
>
> Missing package managers can be installed directly from **Sources**: when a source is not available, an **Install** button downloads and installs it for you (Chocolatey and Scoop via their official scripts, pipx via your Python, Node.js/Python/.NET SDK via WinGet, WinGet itself via App Installer), prompting for elevation only when the installer requires it. The install runs only after PackMan has confirmed the manager is genuinely absent, and the source is re-checked afterwards. Optional sources can also be installed manually: [Chocolatey](https://chocolatey.org/install), [Scoop](https://scoop.sh/), Node.js/npm, Python/pip, pipx, and the [.NET SDK](https://dotnet.microsoft.com/download).
>
> If an installer download is stale or corrupt, open **Sources → Package Cache**, choose the sources, and use **Preview selected caches** to inspect their locations and estimated space. **Clear Selected** refreshes the preview before confirmation and reports each source's result. Estimates may overlap where caches are shared; inaccessible paths are reported as partial measurements. Chocolatey cleanup may request administrator approval. Cleared files are downloaded again when needed; clearing NuGet's global packages also means projects need to restore them again.

## Building from source

### macOS

Requirements: macOS 14+ and full Xcode 16.4 or newer. Command Line Tools alone cannot create the complete app bundle.

```
cd macos/PackMan
swift test                 # unit and integration tests
xcodebuild test -project PackMan.xcodeproj -scheme PackMan -destination 'platform=macOS'
./make-app.sh              # creates the app, release zip, disk image, and checksums
```

`make-app.sh` builds a universal Release app, applies an ad-hoc signature, verifies the bundle, and writes `dist/PackMan.app`, `dist/PackMan-macOS.zip`, `dist/PackMan-macOS.dmg`, and a `.sha256` checksum for each archive. Override release metadata with `PACKMAN_VERSION=1.2.3` and `PACKMAN_BUILD_NUMBER=123`.

Pushing a tag such as `v1.10` builds only platforms whose declared version matches that tag, runs their tests, and publishes their artifacts to a GitHub Release. Mac v1.10 therefore produced only the universal ZIP, DMG, and checksums, and Windows v1.11 only the Windows files. macOS CI tests Xcode 16.4 and 26.6, with compiler warnings treated as errors. The **PackMan Release** workflow can also be run manually (`workflow_dispatch`) to rebuild one or both matching platforms and attach the artifacts to an existing tag without retagging. The workflow needs only the repository-provided `GITHUB_TOKEN`; it does not require signing certificates, Apple credentials, or repository secrets.

### Windows

Requirements: .NET 10 SDK (Windows).

```
cd windows
dotnet restore PackMan.sln
dotnet build PackMan.sln
dotnet test tests/PackMan.Tests/PackMan.Tests.csproj    # unit and integration tests
dotnet publish src/PackMan/PackMan.csproj /p:PublishProfile=FolderProfile
```

The published single-file exe lands in `windows/src/PackMan/bin/Publish/`. The WPF UI tests in `tests/PackMan.UiTests` need a published executable; point `PACKMAN_UI_TEST_EXE` at it (as CI does) before running them. Existing source selections are migrated once from `%APPDATA%\UpdateManager` to `%APPDATA%\PackMan`.

## Security model

- On macOS, PackMan scans and updates as the current user and never elevates privileges itself. App Store updates are handed to you as a one-line `sudo mas update --force <id>` Terminal command (or the App Store app), because macOS ties App Store commerce to your logged-in session and cannot service it from a background or elevated process. Self-updates download `PackMan-macOS.zip` from GitHub, verify the published SHA-256 checksum, then replace the running app from a staging folder under `$TMPDIR/PackMan` after you confirm **Install and Restart**.
- On Windows, PackMan scans as the current user and never elevates silently: administrator approval is requested through UAC only when an update or installer needs it, and only after you confirm or the update fails in a way that requires it. The self-updater asks for approval only when the install folder is protected.
- Windows self-updates download the release archive from GitHub and verify it against the published SHA-256 checksum before anything is replaced. The replacement runs in a short-lived helper that only overwrites PackMan's own executable from a staging folder under `%TEMP%\PackMan`, then relaunches the app. The ZIP's canonical `PackMan.exe` entry can update the standalone download or a renamed executable. Because the helper runs from the executable it is replacing, the old build is renamed with an `.old` suffix and restored if the swap fails. The leftover is removed on the next launch, or by the next update's helper when the folder is protected. An elevated helper relaunches PackMan through Explorer; if that fails, it asks you to reopen PackMan manually instead of starting it with administrator privileges. Details are retained in `%TEMP%\PackMan\update-error.log`.
- npm 12 stops running package install scripts unless the package is allowlisted, and several CLIs ship a placeholder launcher that their `postinstall` replaces with the real binary — a blocked script leaves an unrunnable command behind while npm still exits successfully. When PackMan updates an npm package on npm 12 or newer it allows install scripts for that one package only (`--allow-scripts=<package>`); every other package's scripts stay blocked. If npm blocks them regardless, the update is reported as failed instead of silently succeeding.
- Settings are stored in `~/Library/Application Support/PackMan/settings.json` (macOS) or `%APPDATA%\PackMan\settings.json` (Windows), kept private to your user. They can contain custom executable locations, so other local accounts must not be able to modify them.
- The app is not sandboxed because it must run your package managers; it only executes tools it discovers or that you choose in Sources.

## Tech

- **macOS**: SwiftUI, Swift concurrency, SwiftPM. Scans run concurrently with per-source progress, cancellation, and partial-result handling; updates are verified afterwards. `brew outdated --json=v2`, npm/pip/pipx JSON output, and the PyPI/nuget.org JSON APIs keep parsing robust. The app self-updates from GitHub Releases: the latest release is checked daily, the zip is SHA-256-verified, and a helper script swaps `PackMan.app` after exit.
- **Windows**: WPF on .NET 10, [WPF UI](https://wpfui.lepo.co/) (Fluent/Mica design), CommunityToolkit.Mvvm. Scans run concurrently with per-source health, cancellation, partial-result handling, and post-update verification. Updates that need administrator rights run through a single-session elevated helper with a verified client identity, which accepts only PackMan's own package-manager commands. The app self-updates from GitHub Releases: the latest release is checked daily, the download is SHA-256-verified, and a helper process swaps the executable after exit.
