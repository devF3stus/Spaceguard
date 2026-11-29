# SpaceGuard

A Windows recovery and disk-space tool. SpaceGuard does two jobs:

1. **Recover space** — review and remove temporary files, browser caches, developer/package caches, old installers and other space hogs.
2. **Remove stubborn software** — starting with a deep, verified uninstall of **Cold Turkey Blocker**, including the persistence mechanisms its own uninstaller leaves behind.

Both jobs share one safety model: nothing is deleted unless SpaceGuard can positively prove what it is.

> **Project status:** SpaceGuard provides reviewed medium/deep cleanup, read-only duplicate and storage analysis, and verified Cold Turkey removal in the Windows desktop app.

---

## Table of Contents

1. [Current Capability](#1-current-capability)
2. [Quick Start](#2-quick-start)
3. [Option A — Run the Prebuilt Executable](#3-option-a--run-the-prebuilt-executable)
4. [Option B — Build From Source](#4-option-b--build-from-source)
5. [How to Use It Today](#5-how-to-use-it-today)
6. [Command Line Usage](#6-command-line-usage)
7. [What Cold Turkey Removal Removes](#7-what-cold-turkey-removal-removes)
8. [Safety Model](#8-safety-model)
9. [Continuous Integration](#9-continuous-integration)
10. [Roadmap](#10-roadmap)
11. [Testing](#11-testing)
12. [Project Structure](#12-project-structure)
13. [Download & Install](#13-download--install)
14. [Compatibility](#14-compatibility)
15. [Updates](#15-updates)
16. [Uninstall](#16-uninstall)
17. [License](#17-license)

---

## 1. Current Capability

| Feature | Status |
| --- | --- |
| Cold Turkey Blocker deep removal | ✅ Implemented, tested |
| Feature registry and mode abstraction | ✅ Implemented |
| Medium cleanup (temporary files and caches) | ✅ Implemented in the GUI |
| Deep cleaning (developer and package-manager caches) | ✅ Implemented in the GUI |
| CLI (`--scan`, `--dry-run`, `--remove`) | ✅ Implemented, tested |
| Audit logging | ✅ Implemented |
| Verified-ownership safety model | ✅ Implemented, tested |
| Three-way home screen with category-based review | ✅ Implemented |
| Exact duplicate grouping for photos and general files | ✅ Implemented in the GUI |
| Storage analysis (largest folders and files) | ✅ Implemented in the GUI |
| Installer, icon, and prompted auto-update | ✅ Implemented; release assets are produced by the tag workflow |

**Naming:** as of Phase 1 the solution, projects, namespaces and executable are all named `SpaceGuard`. The built executable is `SpaceGuard.exe`.

---

## 2. Quick Start

**Want the desktop app?** Install it from [GitHub Releases](https://github.com/devF3stus/Spaceguard/releases), then launch SpaceGuard from the Start Menu. For a source build, use the steps in [Build From Source](#4-option-b--build-from-source).

**Just want Cold Turkey gone?**

```powershell
git clone <repository-url>
cd spaceguard
powershell -ExecutionPolicy Bypass -File build\build.ps1
.\build\release\SpaceGuard.exe
```

Then press **🔍 Scan for Cold Turkey**, review what it found, and press **🗑 Remove Cold Turkey**.

Prefer not to build? Use [Option A](#3-option-a--run-the-prebuilt-executable).

> **Requirements:** Windows 10 or Windows 11 (64-bit). Nothing else — the published executable is self-contained and bundles the .NET runtime.

---

## 3. Option A — Run the Prebuilt Executable

For the installed app, see [Download & Install](#13-download--install). To use the portable build:

1. Download `SpaceGuard.exe` from the [Releases](https://github.com/devF3stus/Spaceguard/releases) page.
2. Keep it in a folder you can find and launch it. The app may request administrator access for removal tasks.
3. Press **🔍 Scan for Cold Turkey**.

No .NET installation is required.

> **SmartScreen.** The executable is unsigned, so Windows may show a warning. Only continue when you obtained the file from the project's Releases page, or build it yourself from source.

**No Cold Turkey installed?** The scan reports nothing and changes nothing. Scanning is completely read-only.

---

## 4. Option B — Build From Source

### Prerequisites

- Windows 10/11 (64-bit)
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) **or** [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)

Check what you have:

```powershell
dotnet --list-sdks
```

### Build, test, and publish

One command runs the full test suite, compiles in Release, and publishes a single-file executable:

```powershell
powershell -ExecutionPolicy Bypass -File build\build.ps1
```

The script:

1. Runs all 14 unit tests (aborts if any fail)
2. Compiles the solution in `Release`
3. Publishes `build\release\SpaceGuard.exe`

> **Note:** the published executable is **self-contained** — it bundles the .NET 8 runtime, so people who run it do not need .NET installed. That is why it is large (~155 MB).

Skip the test suite while iterating:

```powershell
powershell -ExecutionPolicy Bypass -File build\build.ps1 -SkipTests
```

### Manual commands

```powershell
dotnet restore SpaceGuard.slnx
dotnet build SpaceGuard.slnx -c Release
dotnet test tests\SpaceGuard.Tests\SpaceGuard.Tests.csproj -c Release
```

### Run without publishing

```powershell
dotnet run --project src\SpaceGuard.UI -c Release
```

---

## 5. How to Use It Today

### GUI (default — no arguments)

```powershell
.\build\release\SpaceGuard.exe
```

The home screen offers three cleanup/removal modes and two read-only analysis tools:

- **Medium** — review known temporary/cache locations grouped by category, inspect paths and estimated sizes, adjust checkboxes, then clean or run a dry run.
- **Deep** — scan Medium targets plus common project folders for `node_modules`, package-manager caches, old installers in Downloads, and `Windows.old`.
- **Cold Turkey Blocker** — inspect verified components and choose high-confidence items by category before removal.
- **Find exact duplicates** — choose folders, compare same-size files with SHA-256, group exact matches, and mark a copy to keep. This scan never deletes or modifies files.
- **Analyze storage** — choose folders and view the 100 largest folders and files without changing them.

The Cold Turkey flow:

```text
  Welcome
     │  🔍 Scan for Cold Turkey
     ▼
  Scanning  ──►  Results (every component + confidence badge)
     │
     │  🗑 Remove Cold Turkey
     ▼
  Confirmation  ──►  Executing (live step-by-step log)
     │
     ▼
  Finished  ──►  verification report
```

**On the Results screen** each item shows a confidence badge:

| Badge | Meaning |
| --- | --- |
| **High** | Positively verified as Cold Turkey. Eligible for removal. |
| **Medium** | Partial match. Shown for review, **never** auto-removed. |
| **Low** | Not attributable to Cold Turkey, or a protected Windows component. Skipped. |

**Dry run** — tick this in the header to simulate cleanup or the Cold Turkey teardown without touching anything. Recommended before your first real cleanup.

### Medium cleanup scope

The cleaner scans the current user's temporary files; Chrome, Edge and Firefox cache directories; thumbnail cache files; user error report queues; Windows temporary files; Windows Update downloads; Windows error reports; and the Delivery Optimization cache. Each result shows its category, full path, file count and estimated size. Only user-level temporary files, browser caches, thumbnail cache and the current user's error reports are selected by default. System-wide locations and the Recycle Bin require an explicit selection. Emptying the Recycle Bin is permanent and must be explicitly selected and confirmed. Cleanup files are permanently deleted. Files that are locked or unavailable are skipped and logged.

### Deep cleanup scope

Deep scans also include npm, pnpm, Yarn, NuGet and pip cache locations; `node_modules` under common local project folders (cloud sync folders and `.git` directories are skipped); `.exe` and `.msi` installers in Downloads older than 30 days; and `Windows.old`. Package caches are selected by default because they can be restored or downloaded again. Project dependencies, old installers and `Windows.old` are unchecked and show a review notice. Removing `Windows.old` can remove the ability to roll back to the previous Windows installation. Deep scans run in the background and can be canceled; canceling a cleanup may leave some earlier files deleted, and those deletions are not restored.

### Duplicate scan

Choose one or more folders to scan. SpaceGuard groups files only when both their size and SHA-256 content hash match, and labels image-only groups as Photos. Each group displays every full path and lets you mark a copy to keep for your review. This choice is temporary and does not delete or modify any file. Near-duplicate image matching is not included.

### Storage analysis

Choose one or more folders and SpaceGuard calculates aggregate sizes for each folder and individual files. Results show the 100 largest folders and files, their full paths, and file counts for folders. Analysis streams through the selected trees in the background, reports progress, and can be canceled. It is read-only and does not delete or modify files.

**Administrator** — removal needs elevation to stop services, delete scheduled tasks, and clear `Program Files`. Scanning works without it. The header shows your privilege level and offers **Relaunch as Admin**.

### What you'll see in the log

Every action is written to:

```text
%LOCALAPPDATA%\SpaceGuard\SpaceGuard.log
```

Open it via **Open Audit Log**, or read it directly. Example:

```text
[2026-09-17 09:35:30.141] [INFO] [AUDIT] Action: DisableService | Target: Power_a17007 | Result: Success
[2026-09-17 09:35:30.142] [INFO] [AUDIT] Action: TerminateProcess | Target: PID 17092 (ServiceHub.Helper.exe) | Result: Success
```

The log never records passwords, tokens, cookies, or unrelated personal files.

---

## 6. Command Line Usage

| Argument | Description |
| --- | --- |
| *(none)* | Launch the graphical interface (default) |
| `--scan` | Scan and print all detected components. **Read-only.** |
| `--dry-run` | Full detection + simulated teardown, **zero system changes** |
| `--remove` | Perform live removal from the terminal |
| `--no-elevate` | Skip the startup UAC prompt |
| `--help`, `-h` | Show usage |

```powershell
# What's on this machine? (read-only, safe to run any time)
.\SpaceGuard.exe --scan

# What would removal do? (still makes no changes)
.\SpaceGuard.exe --dry-run

# Actually remove it (prompts for elevation)
.\SpaceGuard.exe --remove
```

Example `--scan` output:

```text
-------------------------------------------------------------------------------
                          COLD TURKEY DETECTION RESULTS
-------------------------------------------------------------------------------
Primary Installation Directory: C:\Program Files\Cold Turkey
Running Processes:              3 verified
Windows Services:               1 verified
Scheduled Tasks:                0 verified
Browser Integrations:           8 verified
Persistence / Run entries:      1 verified
Total Items Eligible for Cleanup: 16
Unverified / Ignored Items:       0
```

---

## 7. What Cold Turkey Removal Removes

| Category | Targets |
| --- | --- |
| **Install folders** | `C:\Program Files\Cold Turkey`, `C:\Program Files (x86)\Cold Turkey`, registry uninstall key `{6498E673-B9C2-4544-A722-1E854B5B573E}_is1` |
| **Data & databases** | `C:\ProgramData\Cold Turkey` — `data-app.db`, `data-browser.db`, `data-helper.db`, `data-service.db`, `locked` |
| **Processes** | `Cold Turkey Blocker.exe`, `CTServiceInstaller.exe`, `CTHostInstaller.exe`, `CTMsgHostChrome/Edge/Firefox.exe`, `ServiceHub.Helper.exe`, `ServiceHub.Power.exe` |
| **Windows services** | Services whose binary path points into the verified install folder (e.g. randomly-named `Power_a17007` → `ServiceHub.Power.exe`) |
| **Scheduled tasks** | Task Scheduler entries whose action points at Cold Turkey binaries |
| **Startup / Run keys** | `HKLM` and `HKCU` `...\CurrentVersion\Run`, Start Menu shortcuts in `Programs\Cold Turkey Software` |
| **Browser native hosts** | `com.coldturkey.coldturkey` registered in Chrome, Edge, Firefox |
| **Browser extensions** | Chrome `pganeibhckoanndahmnfggfoeofncnii`, `efnolkfmdbinpkbnfigocgfglnhahldj` · Edge `jfphahkinplobmabmgjmjgflbhjjddeb` · Firefox `coldturkey@getcoldturkey.com` |

Browser **profiles, bookmarks, history and other extensions are never touched** — only the Cold Turkey extension folders are removed.

### Teardown order

Cold Turkey's watchdog revives anything killed out of order, so removal runs in strict phases:

```mermaid
flowchart TD
    A["1. Freeze persistence<br/>(disable scheduled tasks)"] --> B["2. Disable services"]
    B --> C["3. Terminate processes"]
    C --> D["4. Stop services"]
    D --> E["5. Delete task registrations"]
    E --> F["6. Delete service registrations"]
    F --> G["7. Unregister browser hosts & Run keys"]
    G --> H["8. Run official uninstaller / remove files"]
    H --> I["9. Watchdog rescan"]
    I --> J["10. Final verification"]
```

Step 9 immediately rescans: if a component resurrected itself, the tool logs which process did it and runs a second termination pass.

---

## 8. Safety Model

The tool operates on a **Verified Ownership** model. Nothing is modified unless it is positively attributed with **High** confidence.

### The `Power` trap

Cold Turkey creates randomly-named services such as `Power_a17007`. A naive uninstaller matching the word `Power` would destroy the critical built-in Windows **Power** service (`svchost.exe -k DcomLaunch -p`) and break the machine.

SpaceGuard protects system components with multi-factor validation:

```csharp
string binaryExe = ExtractExecutableFromCommandLine(service.BinaryPath);

// STRICT PROTECTION: If binary is svchost or in Windows System32 -> REJECT IMMEDIATELY
if (IsUnderProtectedSystemDirectory(binaryExe) ||
    binaryExe.Contains("svchost.exe", StringComparison.OrdinalIgnoreCase))
{
    component.ErrorMessage = "Service binary points to protected Windows system binary";
    component.Confidence = ConfidenceLevel.Low;
    return component;
}
```

### Guarantees

- **High confidence only.** Medium/Low items are reported but never removed.
- **Windows components are protected.** Anything under `C:\Windows` or `System32`, and anything running via `svchost.exe`, is rejected outright.
- **No blind deletion.** Installation folders must contain **multiple** known signature files before they qualify — a single stray file is not enough.
- **No UAC bypass, no Defender tampering.** The tool never disables security software or modifies Windows security policies.
- **Dry run first.** Simulate the entire operation before committing.
- **Full audit trail.** Every action is logged with target, result, and detail.
- **Duplicate scans are read-only.** They hash selected files to find exact matches and never alter or delete them.
- **Storage analysis is read-only.** It only inventories paths you selected; it never changes their contents.

The cleanup engine uses a separate allowlist of known cache and temporary locations. It skips reparse points, rechecks the reviewed file list before deletion, leaves locked files in place, and does not change file attributes to force deletion. System-wide folders and Recycle Bin emptying are unchecked by default. Emptying the Recycle Bin is permanent and requires explicit selection and confirmation.

---

## 9. Continuous Integration

The repository ships a single workflow: [`.github/workflows/ci.yml`](.github/workflows/ci.yml).

It runs on every push to `main`, on every pull request targeting `main`, and on demand.

**What it does:**

1. Restores, builds and tests the solution on `windows-latest`
2. Uploads the `.trx` test results as an artifact
3. On pull requests, **compares the branch against its base** and writes a change summary (added / modified / deleted / renamed counts plus a file-by-file table) to the workflow run summary

**What it deliberately does not do:** it never creates, approves or merges a pull request. It has read-only repository permissions (`contents: read`). Opening a PR and deciding to merge stays entirely with you.

The workflow discovers the solution and test project automatically, so it keeps working when the project is renamed.

### Suggested contribution flow

```text
create branch ──► commit ──► open pull request
                                  │
                                  ▼
                        CI builds + tests + summarises
                                  │
                     you review the summary and the code
                                  │
                                  ▼
                        you merge (or ask for changes)
```

---

## 10. Roadmap

Work is split into phases. Each phase is verified before the next begins.

| Phase | Scope | Status |
| --- | --- | --- |
| **0** | CI workflow, README rewrite, phase plan | ✅ Done |
| **1** | Rename solution/projects/namespaces/exe to SpaceGuard; fix `build.ps1` self-contained switch | ✅ Done |
| **2** | Introduce a feature/mode layer; move Cold Turkey behind it without changing behaviour | ✅ Done |
| **3** | **Medium cleaning** — temp files, browser caches, Recycle Bin, Windows Update leftovers, thumbnails, error reports | ✅ Done |
| **4** | **Deep cleaning** — hidden `node_modules`/pnpm stores, package-manager caches, old installers, `Windows.old` | ✅ Done |
| **5** | Three-way home screen (Medium / Deep / Cold Turkey) with pre-selected checkboxes grouped by category | ✅ Done |
| **6** | Duplicate file grouping (photos and general files), read-only exact matching | ✅ Done |
| **7** | Storage analysis (largest folders and files), read-only | ✅ Done |
| **8** | Blue-S icon, per-user installer, prompted GitHub Releases updates, release workflow | ✅ Implemented; first release awaits a version tag |

### Cleaning levels

- **Medium cleaning** — scans known temporary and cache paths, groups results by category, and lets you review and select exact locations before deleting files. Riskier system locations and the Recycle Bin are opt-in.
- **Deep cleaning** — everything Medium does, plus dependency folders, common package-manager caches, old installers and `Windows.old`. Full paths and review notices are shown; risky locations are unchecked by default.
- **Cold Turkey removal** — the existing deep uninstall, kept as its own dedicated feature.
- **Duplicate scan** — a read-only tool to group exact matches in selected folders and mark a keeper copy.
- **Storage analysis** — a read-only inventory of the largest folders and files under selected roots.

The three cleanup/removal modes provide a review step with pre-selected checkboxes grouped by category. Cold Turkey checkboxes include only high-confidence components; Medium and Deep results show full paths and sizes. Dry run remains available for each mode. Duplicate scanning and storage analysis are separate and read-only.

---

## 11. Testing

14 xUnit tests cover the safety-critical logic:

```powershell
dotnet test tests\SpaceGuard.Tests\SpaceGuard.Tests.csproj -c Release
```

```text
Passed!  - Failed: 0, Passed: 14, Skipped: 0, Total: 14
```

| Area | What is asserted |
| --- | --- |
| **False-positive prevention** | The Windows `Power` service (`svchost.exe`), `AudioSrv`, system tasks, `System32` binaries, generic `Helper.exe`, and Defender's native host are all **rejected** |
| **Attribution** | Randomized `Power_a17007` services, `CTServiceInstaller.exe` tasks, and verified CT processes are matched with **High** confidence |
| **Phased ordering** | Tasks and persistence are queued for disabling *before* services and processes are stopped |
| **Directory signatures** | A folder needs multiple known signature files before it qualifies as an install |
| **End-to-end detection** | The full detection pipeline discovers verified items through mocked system operations |

These 14 tests cover the original Cold Turkey pipeline. The cleanup, duplicate, and storage engines build successfully, but automated test cases for those newer features have not yet been added.

> **Known issue:** the test suite uses a real `LoggerService`, so running tests appends synthetic entries to the production audit log. Harmless to behaviour, but it means the log can contain fabricated events. Planned to be fixed.

---

## 12. Project Structure

```text
spaceguard/
│
├── .github/
│   └── workflows/
│       ├── ci.yml                           # build + test + PR change summary
│       └── release.yml                      # tag builds, packages, and publishes release assets
│
├── assets/
│   └── SpaceGuard.ico                       # multi-resolution blue S application icon
│
├── installer/
│   └── SpaceGuard.iss                       # per-user Inno Setup installer definition
│
├── src/
│   ├── SpaceGuard.Core/                     # All logic — no UI dependencies
│   │   ├── Abstractions/                     # Interfaces (ISystemOperations, ISafetyVerifier, …)
│   │   ├── Common/                          # Constants (signatures), NativeMethods (Win32 P/Invoke)
│   │   ├── Engine/
│   │   │   ├── DetectionEngine.cs           # Scans processes, services, tasks, registry, browsers
│   │   │   ├── SafetyVerifier.cs            # Confidence scoring + ownership attribution
│   │   │   ├── RemovalEngine.cs             # Phased teardown + watchdog rescan
│   │   │   ├── VerificationEngine.cs        # Post-removal audit
│   │   │   ├── CleanupEngine.cs             # Curated temporary/cache scan and cleanup
│   │   │   ├── DuplicateScanner.cs          # Read-only exact duplicate grouping
│   │   │   └── StorageAnalyzer.cs           # Read-only largest-folder/file inventory
│   │   ├── Features/                        # Feature interface, registry, Cold Turkey adapter
│   │   ├── Models/                          # DetectionResult, RemovalPlan, VerifiedComponent, …
│   │   └── Services/                        # SystemOperations (Win32), LoggerService
│   │
│   └── SpaceGuard.UI/                       # WPF presentation layer
│       ├── ViewModels/                      # MVVM: grouped component, cleanup, duplicate and storage review
│       ├── Helpers/                         # ElevationHelper (UAC relaunch)
│       ├── Converters/                      # Confidence/status → colour
│       ├── Services/                        # GitHub release update check and SHA256 installer verification
│       ├── Views/                           # MainWindow (all screens) + prompted update dialog
│       └── App.xaml.cs                      # GUI + CLI entry point
│
├── tests/
│   └── SpaceGuard.Tests/                    # 14 xUnit tests + MockSystemOperations
│
├── build/
│   ├── build.ps1                            # test → build → publish single-file EXE
│   ├── release/                             # generated portable release output (gitignored)
│   └── installer/                           # generated setup executable (gitignored)
│
├── SpaceGuard.slnx                           # Solution
├── LICENSE                                  # MIT
└── README.md
```

**Architecture:** `Core` contains every bit of detection and removal logic behind interfaces, so it is fully testable with `MockSystemOperations` — the test suite never touches your real system. `UI` is a thin MVVM shell over it.

> Directory and file names in this tree match the Phase 1 rename to SpaceGuard.

---

## 13. Download & Install

Download **SpaceGuard-Setup.exe** from the [GitHub Releases](https://github.com/devF3stus/Spaceguard/releases) page and run it. The installer is per-user and installs to `%LOCALAPPDATA%\Programs\SpaceGuard`; administrator rights are not needed to install or update the app. A desktop shortcut is optional in the installer, and a Start Menu shortcut is created by default.

Windows SmartScreen may show a warning because release installers are not currently code-signed. Confirm the publisher/source and choose **Run anyway** only if you downloaded it from the project's Releases page. SpaceGuard may ask for administrator rights when launched because its verified software-removal actions need elevated access; cleanup, duplicate scanning, and storage analysis can be used without elevation.

The portable `SpaceGuard.exe` is also available on each release. It does not install shortcuts; keep it in a folder you can find again.

## 14. Compatibility

- Windows 10 version 1607 or later, and Windows 11.
- 64-bit x64 Windows only. ARM64, macOS, and Linux are not supported.
- The release executable is self-contained, so the .NET runtime does not need to be installed.
- Building from source requires the .NET 8 SDK (the repository CI also installs .NET 10).
- Administrator access is needed for some verified removal operations, not for per-user installation or updates.

## 15. Updates

SpaceGuard checks GitHub Releases once per day and prompts when a newer version is available. The prompt includes the release notes. **Update now** downloads the per-user installer, verifies its SHA256 checksum, then applies the verified update silently when SpaceGuard closes. Choose **Later** to defer it. Use **Check for updates** in the footer to check manually. The last check and available release are cached under `%LOCALAPPDATA%\SpaceGuard\update-check.json`; a GitHub rate limit falls back to that cached result.

The updater only installs the `SpaceGuard-Setup.exe` release asset and refuses to proceed if the matching `.sha256` file is missing or does not match. The release workflow creates the installer and portable executable on version tags; it has `contents: write` only because it must create a GitHub Release and upload assets. The normal CI workflow remains read-only.

## 16. Uninstall

For the installed app, open **Windows Settings → Apps → Installed apps**, select **SpaceGuard**, and choose **Uninstall**. For the portable version, close SpaceGuard and delete the folder containing `SpaceGuard.exe`. The app's audit log and update-check cache are kept under `%LOCALAPPDATA%\SpaceGuard` after uninstall.

## 17. License

MIT — see [LICENSE](LICENSE).
