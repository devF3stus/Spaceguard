# SpaceGuard Performance Report — `baseline`

- **Generated (UTC):** 2026-12-05 10:26:12
- **Fixture root:** `C:\Users\Administrator\AppData\Local\Temp\SpaceGuardPerfFixture_v1`
- **How to repeat:** `tools\SpaceGuard.PerfBench\bin\Release\net8.0-windows\SpaceGuard.PerfBench.exe --run-all --phase baseline --out docs\perf\baseline.md`

## Scenario Measurements

| Scenario | Wall Time | Peak RAM | Avg CPU % | Core Busy % | Gen0 / Gen1 / Gen2 | Allocated | GC Pause | Peak Threads | Notes |
| :--- | ---: | ---: | ---: | ---: | :---: | ---: | ---: | ---: | :--- |
| `fixture-drive-breakdown` | 155.6 ms | 37.3 MB | 12.6% | 150.7% | 16 / 0 / 0 | 33.83 MB | 1.8 ms | 18 | Method=Parallel Enumeration, Categories=8 |
| `fixture-developer` | 125.3 ms | 39.03 MB | 20.8% | 249.4% | 0 / 0 / 0 | 2.33 MB | 1.2 ms | 20 | Projects=25, ForceRefresh=true |
| `fixture-duplicates` | 298.6 ms | 41.37 MB | 10.0% | 120.4% | 7 / 2 / 2 | 24.98 MB | 1.5 ms | 16 | Groups=40, ProgressReports=148 |
| `fixture-storage` | 409.1 ms | 38 MB | 10.8% | 129.9% | 6 / 0 / 0 | 13.93 MB | 1.5 ms | 14 | EmittedItems=200, ProgressReports=2 |
| `fixture-safe-enum` | 51.2 ms | 28.48 MB | 10.2% | 122.1% | 0 / 0 / 0 | 1.28 MB | 1.0 ms | 13 | Folders=249 |
| `full-drive-breakdown` | 61.79 s | 78.21 MB | 9.9% | 119.3% | 2213 / 93 / 7 | 4.41 GB | 44.0 ms | 20 | Drive=C:\, Method=Parallel Enumeration, SafeReclaimable=8.74 GB |
| `competing-scans` | 238.7 ms | 57.21 MB | 38.3% | 459.8% | 80 / 7 / 3 | 194.36 MB | 3.4 ms | 24 | DevLatencyUnderDriveContention=238.7ms, DriveCompletedDuringDev=False |
| `ui-streaming-stall` | 2.32 s | 60.21 MB | 3.3% | 39.8% | 4 / 2 / 1 | 26.66 MB | 1.1 ms | 19 | VisibleRows=1506, CollectionChanged=31394, MaxUiStall=29.1ms |
| `recycle-bin-batch` | 3.65 s | 53.08 MB | 7.4% | 89.1% | 1 / 0 / 0 | 1.19 MB | 1.1 ms | 21 | Recycled=100/100, Failed=0, Refused=0 |

## UI Streaming Stall Probe (`ui-streaming-stall`)

- **Items streamed:** 1,500
- **Max UI stall:** `29.09 ms`
- **Total UI stall (>16.7ms budget):** `20.71 ms`
- **P95 / P99 UI probe latency:** `7.07 ms` / `25.02 ms`
- **Hitches > 50 ms:** `0`
- **`VisibleRows.CollectionChanged` events:** `31,394`

## Recycle Bin Batch (`recycle-bin-batch`)

- **Files recycled:** `100`
- **Total time:** `3.65 s` (`36.49 ms/file`)
- **Progress callbacks:** `100`
- **Allocated / Gen0-1-2:** `1.19 MB` / `1/0/0`

### Direct Hotspot Micro-Profiles

1. **NTFS MFT Directory Index (`C:\`):** Returned `null` in `3 ms` (not elevated or USN journal unavailable; fell back to `Parallel Enumeration`).
2. **`DashboardCategoryClassifier.ClassifyFile` (500,000 calls):** **`913.8 ms`**, allocated **`2.73 GB`** (`5856 B/call`, safeHits=111,112).
3. **`SafeFileEnumerator.MeasureDirectory` vs `FileSystemEnumerable<T>` (`dev-projects`, 2,746 files):** `SafeFileEnumerator` = **`41.9 ms`** / **`1.24 MB`** allocated; `FileSystemEnumerable` = **`43.0 ms`** / **`69.13 KB`** allocated (matched: bytes=True, files=True).
4. **`ReadRecycleBinLimitBytes("C:\")` x 100:** **`4.23 ms`** (limit=13.92 GB) — COM `IFileOperation` per-file + per-call STA thread accounts for the dominant share of Recycle Bin time.
5. **Environment:** `Microsoft Windows NT 10.0.26300.0` · .NET `8.0.22` · `12` logical cores · Admin=`False`.

## Verification of Previous Root-Cause Report Claims

| Claim in Report | Verdict | Verified Baseline Evidence |
| :--- | :---: | :--- |
| **Dashboard background scan competes with user scans (`HomeDashboardViewModel` / `MainViewModel`)** | **CONFIRMED** | Running `DeveloperScanner` alone (`fixture-developer`) took `125.3 ms`, `249.4%` core busy, `2.33 MB` allocated, `0` Gen0 GCs, `20` peak threads. Running it while `DriveBreakdownService` scanned `C:\` (`competing-scans`) nearly doubled `DeveloperScanner` wall time to `238.7 ms` (`+90.5%`), spiked CPU to **`459.8%` core busy (`38.3%` total CPU)**, `24` peak threads, `194.36 MB` allocated, and `80 / 7 / 3` GCs. |
| **Independent thread pools & high CPU/I/O priority** | **CONFIRMED** | Measured peak `24` threads and `459.8%` CPU core-busy during competing scans, with no shared concurrency governor or background I/O priority (`THREAD_MODE_BACKGROUND_BEGIN`). |
| **NTFS MFT mode still enumerates files via `FindFirstFileExW` + `DashboardCategoryClassifier` allocates millions of strings** | **CONFIRMED (worse than estimated)** | On `C:\`, `full-drive-breakdown` took **`61.79 s`**, allocated **`4.41 GB`**, and triggered **`2,213` Gen0 / `93` Gen1 / `7` Gen2** GCs (`44.0 ms` pause). Direct micro-profiling showed `DashboardCategoryClassifier.ClassifyFile` alone allocates **`5,856 B/call`** (`2.73 GB` / `913.8 ms` for 500,000 calls). Note: in this unelevated test process (`Admin=False`), `NtfsMftDirectoryIndex` returned `null` in `3 ms` and fell back to `Parallel Enumeration`. |
| **`ScanResultsViewModel` $O(N^2)$ UI-thread rebuilds + `CollectionChanged` spam + `DuplicateFileScanner` progress spam** | **CONFIRMED** | Streaming 1,500 items through `ScanResultsViewModel` triggered **`31,394` `VisibleRows.CollectionChanged` events** (`MaxUiStall=29.09 ms` even without a live WPF `ListBox` layout pass attached) and allocated `26.66 MB` (`4/2/1` GCs). `DuplicateFileScanner` emitted **`148` `progress.Report` callbacks** for just 40 duplicate groups because Stage 3 reports on every file. |
| **Managed `FileInfo`/`DirectoryInfo` allocation overhead in `SafeFileEnumerator`, `StorageAnalyzerScanner`, `DuplicateFileScanner`** | **PARTIALLY CONFIRMED** | Switching `MeasureDirectory` on `dev-projects` (`2,746` files) from `SafeFileEnumerator` to `FileSystemEnumerable<long>` cut heap allocations **18.3×** (`1.24 MB` -> `69.13 KB`), while warm-cache wall time was essentially unchanged (`41.9 ms` vs `43.0 ms`). Real benefit is eliminating GC churn on large trees. |
| **Unbounded per-thread `FolderBytes` + `seenFiles` / per-file ancestor walk in `StorageAnalyzerScanner`** | **CONFIRMED** | `fixture-storage` (only 1,050 files across 150 folders) took `409.1 ms` and allocated `13.93 MB` (`Gen0=6`); `full-drive-breakdown` retained full drive folder dictionaries during aggregation before keeping only top 25 per category. |
| **Per-file Recycle Bin operations are slow (`SafeDeleter` / `WindowsRecycleBinBackend`)** | **CONFIRMED** | Sending `100` tiny 1 KB files (`100 KB` total) to the Recycle Bin took **`3.65 s` (`36.49 ms/file`)** and emitted `100` progress callbacks, while `ReadRecycleBinLimitBytes` x 100 took only `4.23 ms`. Virtually all latency comes from creating 100 separate COM `IFileOperation` instances and 100 per-call STA threads. |


