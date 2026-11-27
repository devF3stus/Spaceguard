# Cold Turkey Removal Utility

A safe, conservative Windows desktop tool that finds and completely removes **Cold Turkey Blocker** — including the parts the official uninstaller leaves behind.

Cold Turkey installs session-0 background services, watchdog scheduled tasks that restart themselves, browser native-messaging hosts, and locked database files (`locked`, `data-app.db`). Standard uninstallation often fails or leaves orphaned services and locked blocklists behind. This tool detects every component, tears them down in the correct order, and verifies the result.

---

## Table of Contents

1. [Quick Start](#1-quick-start)
2. [Option A — Run the Prebuilt Executable](#2-option-a--run-the-prebuilt-executable)
3. [Option B — Build From Source](#3-option-b--build-from-source)
4. [How to Use It](#4-how-to-use-it)
5. [Command Line Usage](#5-command-line-usage)
6. [What It Removes](#6-what-it-removes)
7. [Safety Model — Why It Won't Damage Your PC](#7-safety-model--why-it-wont-damage-your-pc)
8. [Troubleshooting](#8-troubleshooting)
9. [Testing](#9-testing)
10. [Project Structure](#10-project-structure)
11. [License](#11-license)

---

## 1. Quick Start

**Just want Cold Turkey gone? Do this:**

```powershell
git clone <repository-url>
cd ColdTurkeyRemovalUtility
powershell -ExecutionPolicy Bypass -File build\build.ps1
.\build\release\ColdTurkeyRemovalUtility.UI.exe
```

Then press **🔍 Scan for Cold Turkey**, review what it found, and press **🗑 Remove Cold Turkey**.

Prefer not to build? Use [Option A](#2-option-a--run-the-prebuilt-executable).

> **Requirements:** Windows 10 or Windows 11 (64-bit). Nothing else — the published executable is self-contained.

---

## 2. Option A — Run the Prebuilt Executable

If a release build is attached to the GitHub release, download it and run it:

1. Download `ColdTurkeyRemovalUtility.exe` from the **Releases** page (the release asset is renamed from `ColdTurkeyRemovalUtility.UI.exe` for convenience).
2. Right-click it → **Run as administrator** (or double-click and accept the UAC prompt).
3. Press **🔍 Scan for Cold Turkey**.

The executable bundles the .NET runtime, so **no .NET installation is required**.

> ⚠️ **Get SmartScreen out of the way.** Because the EXE is unsigned, Windows SmartScreen may show *"Windows protected your PC"*. Click **More info → Run anyway**. If Windows Defender flags it, that is a false positive on an unsigned binary — you can verify the source yourself by building from source with Option B.

**No Cold Turkey installed?** The scan simply reports nothing and changes nothing. Scanning is completely read-only.

---

## 3. Option B — Build From Source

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
3. Publishes `build\release\ColdTurkeyRemovalUtility.UI.exe`

> **Note:** the published executable is **self-contained** — it bundles the .NET 8 runtime, so people who run it do not need .NET installed. It is large (~155 MB) for that reason.

Skip the test suite if you are iterating:

```powershell
powershell -ExecutionPolicy Bypass -File build\build.ps1 -SkipTests
```

### Manual commands

If you prefer to run the steps yourself:

```powershell
dotnet restore ColdTurkeyRemovalUtility.slnx
dotnet build ColdTurkeyRemovalUtility.slnx -c Release
dotnet test tests\ColdTurkeyRemovalUtility.Tests\ColdTurkeyRemovalUtility.Tests.csproj -c Release
```

### Run without publishing

```powershell
dotnet run --project src\ColdTurkeyRemovalUtility.UI -c Release
```

---

## 4. How to Use It

### GUI (default — no arguments)

```powershell
.\ColdTurkeyRemovalUtility.UI.exe
```

The flow:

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

**Dry Run (Scan Only)** — tick this in the header to simulate the entire teardown without touching anything. Recommended before your first real run.

**Administrator** — removal needs elevation to stop services, delete scheduled tasks, and clear `Program Files`. Scanning works fine without it. The header shows your current privilege level and offers **Relaunch as Admin**.

### What you'll see in the log

Every action is written to:

```text
%LOCALAPPDATA%\ColdTurkeyRemovalUtility\ColdTurkeyRemoval.log
```

Open it from the app via **Open Audit Log**, or from the CLI output. Example:

```text
[2026-09-17 09:35:30.141] [INFO] [AUDIT] Action: DisableService | Target: Power_a17007 | Result: Success
[2026-09-17 09:35:30.142] [INFO] [AUDIT] Action: TerminateProcess | Target: PID 17092 (ServiceHub.Helper.exe) | Result: Success
```

The log never records passwords, tokens, cookies, or unrelated personal files.

---

## 5. Command Line Usage

| Argument | Description |
| --- | --- |
| *(none)* | Launch the WPF graphical interface (default) |
| `--scan` | Scan and print all detected components to the terminal. **Read-only.** |
| `--dry-run` | Full detection + simulated teardown, **zero system changes** |
| `--remove` | Perform live removal from the terminal |
| `--no-elevate` | Skip the startup UAC prompt |
| `--help`, `-h` | Show usage |

```powershell
# What's on this machine? (read-only, safe to run any time)
.\ColdTurkeyRemovalUtility.UI.exe --scan

# What would removal do? (still makes no changes)
.\ColdTurkeyRemovalUtility.UI.exe --dry-run

# Actually remove it (prompts for elevation)
.\ColdTurkeyRemovalUtility.UI.exe --remove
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

## 6. What It Removes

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

Cold Turkey's watchdog revives anything you kill out of order, so removal runs in strict phases:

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

## 7. Safety Model — Why It Won't Damage Your PC

The tool operates on a **Verified Ownership** model. Nothing is modified unless it is positively attributed to Cold Turkey with **High** confidence.

### The `Power` trap

Cold Turkey creates randomly-named services such as `Power_a17007`. A naive uninstaller matching the word `Power` would destroy the critical built-in Windows **Power** service (`svchost.exe -k DcomLaunch -p`) and break your machine.

This tool protects system components with multi-factor validation:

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
- **No blind deletion.** Installation folders must contain **multiple** known Cold Turkey signature files before they qualify — a single stray file is not enough.
- **No UAC bypass, no Defender tampering.** The tool never disables security software or modifies Windows security policies.
- **Dry run first.** Simulate the entire operation before committing.
- **Full audit trail.** Every action is logged with target, result, and detail.

---

## 8. Troubleshooting

**"Access denied" or operations fail during removal**
Run elevated. Right-click the EXE → **Run as administrator**, or use the **Relaunch as Admin** button in the header.

**SmartScreen says "Windows protected your PC"**
Unsigned binary. Click **More info → Run anyway**.

**Scan finds nothing, but Cold Turkey still runs**
Close Cold Turkey's own UI first, then re-scan. If a component still won't verify, it will be listed with **Medium/Low** confidence and a reason in the `Details` column — check the audit log for the attribution decision.

**Something revived after removal**
Check the audit log for a `WatchdogReappearance` entry — it records which process resurrected the component. Run `--dry-run` then `--remove` again.

**Tests fail after changing code**
```powershell
dotnet test tests\ColdTurkeyRemovalUtility.Tests\ColdTurkeyRemovalUtility.Tests.csproj -c Release
```

---

## 9. Testing

14 xUnit tests cover the safety-critical logic:

```powershell
dotnet test tests\ColdTurkeyRemovalUtility.Tests\ColdTurkeyRemovalUtility.Tests.csproj -c Release
```

```text
Passed!  - Failed: 0, Passed: 14, Skipped: 0, Total: 14
```

| Area | What is asserted |
| --- | --- |
| **False-positive prevention** | The Windows `Power` service (`svchost.exe`), `AudioSrv`, system tasks, `System32` binaries, generic `Helper.exe`, and Defender's native host are all **rejected** |
| **Attribution** | Randomized `Power_a17007` services, `CTServiceInstaller.exe` tasks, and verified CT processes are matched with **High** confidence |
| **Phased ordering** | Tasks and persistence are queued for disabling *before* services and processes are stopped |
| **Directory signatures** | A folder needs multiple known signature files before it qualifies as a Cold Turkey install |
| **End-to-end detection** | The full detection pipeline discovers verified items through mocked system operations |

---

## 10. Project Structure

```text
ColdTurkeyRemovalUtility/
│
├── src/
│   ├── ColdTurkeyRemovalUtility.Core/        # All logic — no UI dependencies
│   │   ├── Abstractions/                     # Interfaces (ISystemOperations, ISafetyVerifier, …)
│   │   ├── Common/                          # Constants (signatures), NativeMethods (Win32 P/Invoke)
│   │   ├── Engine/
│   │   │   ├── DetectionEngine.cs           # Scans processes, services, tasks, registry, browsers
│   │   │   ├── SafetyVerifier.cs            # Confidence scoring + ownership attribution
│   │   │   ├── RemovalEngine.cs             # Phased teardown + watchdog rescan
│   │   │   └── VerificationEngine.cs        # Post-removal audit
│   │   ├── Models/                          # DetectionResult, RemovalPlan, VerifiedComponent, …
│   │   └── Services/                        # SystemOperations (Win32), LoggerService
│   │
│   └── ColdTurkeyRemovalUtility.UI/          # WPF presentation layer
│       ├── ViewModels/                      # MVVM: MainViewModel, ComponentViewModel
│       ├── Views/                           # MainWindow (all screens)
│       ├── Helpers/                         # ElevationHelper (UAC relaunch)
│       ├── Converters/                      # Confidence/status → colour
│       └── App.xaml.cs                      # GUI + CLI entry point
│
├── tests/
│   └── ColdTurkeyRemovalUtility.Tests/      # 14 xUnit tests + MockSystemOperations
│
├── build/
│   └── build.ps1                            # test → build → publish single-file EXE
│
├── ColdTurkeyRemovalUtility.slnx            # Solution
├── LICENSE                                  # MIT
└── README.md
```

**Architecture:** `Core` contains every bit of detection and removal logic behind interfaces, so it is fully testable with `MockSystemOperations` — the test suite never touches your real system. `UI` is a thin MVVM shell over it.

---

## 11. License

MIT — see [LICENSE](LICENSE).
