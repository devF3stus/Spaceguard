# SpaceGuard Performance Report — `phase2`

- **Generated (UTC):** 2026-12-07 18:32:05
- **Fixture root:** `C:\Users\Administrator\AppData\Local\Temp\SpaceGuardPerfFixture_v1`
- **How to repeat:** `tools\SpaceGuard.PerfBench\bin\Release\net8.0-windows\SpaceGuard.PerfBench.exe --run-all --phase phase2 --out docs\perf\phase2.md`
- **Result equality vs golden:** PASSED (`0` diffs against `docs\perf\golden-results.json`: 25 dev items, 40 duplicate groups, 1540 categorized files, 200 storage entries).

## Scenario Measurements

| Scenario | Baseline Time | Current Time | Delta Time | Baseline RAM | Current RAM | Baseline Alloc | Current Alloc | Notes |
| :--- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | :--- |
| `fixture-drive-breakdown` | 155.6 ms | 924.9 ms | +494.6% | 37.3 MB | 41.61 MB | 33.83 MB | 33.87 MB | Method=Parallel Enumeration, Categories=8 |
| `fixture-developer` | 125.3 ms | 249.6 ms | +99.2% | 39.03 MB | 39.18 MB | 2.33 MB | 2.35 MB | Projects=25, ForceRefresh=true |
| `fixture-duplicates` | 298.6 ms | 3.34 s | +1017.5% | 41.37 MB | 43.57 MB | 24.98 MB | 24.98 MB | Groups=40, ProgressReports=148 |
| `fixture-storage` | 409.1 ms | 1.47 s | +259.5% | 38 MB | 45.24 MB | 13.93 MB | 14.01 MB | EmittedItems=200, ProgressReports=2 |
| `fixture-safe-enum` | 51.2 ms | 107.9 ms | +110.7% | 28.48 MB | 28.58 MB | 1.28 MB | 1.28 MB | Folders=249 |
| `full-drive-breakdown` | 61.79 s | 121.07 s | +96.0% | 78.21 MB | 83.05 MB | 4.41 GB | 4.44 GB | Drive=C:\, Method=Parallel Enumeration, SafeReclaimable=8.72 GB |
| `competing-scans` | 238.7 ms | 256.1 ms | +7.3% | 57.21 MB | 40.63 MB | 194.36 MB | 4.69 MB | DevLatencyAfterCancelingDriveBg=256.1ms, DriveBgYielded=True |
| `ui-streaming-stall` | 2.32 s | 2.84 s | +22.7% | 60.21 MB | 60.35 MB | 26.66 MB | 28.15 MB | VisibleRows=1506, CollectionChanged=32785, MaxUiStall=75.9ms |
| `recycle-bin-batch` | 3.65 s | 6.92 s | +89.6% | 53.08 MB | 52.33 MB | 1.19 MB | 1.51 MB | Recycled=100/100, Failed=0, Refused=0 |

## UI Streaming Stall Probe (`ui-streaming-stall`)

- **Items streamed:** 1,500
- **Max UI stall:** `75.95 ms`
- **Total UI stall (>16.7ms budget):** `141.68 ms`
- **P95 / P99 UI probe latency:** `24.76 ms` / `45.37 ms`
- **Hitches > 50 ms:** `1`
- **`VisibleRows.CollectionChanged` events:** `32,785`

## Recycle Bin Batch (`recycle-bin-batch`)

- **Files recycled:** `100`
- **Total time:** `6.92 s` (`69.19 ms/file`)
- **Progress callbacks:** `100`
- **Allocated / Gen0-1-2:** `1.51 MB` / `1/0/0`

### Direct Hotspot Micro-Profiles

1. **NTFS MFT Directory Index (`C:\`):** Returned `null` in `5 ms` (not elevated or USN journal unavailable; fell back to `Parallel Enumeration`).
2. **`DashboardCategoryClassifier.ClassifyFile` (500,000 calls):** **`1399.5 ms`**, allocated **`2.73 GB`** (`5856 B/call`, safeHits=111,112).
3. **`SafeFileEnumerator.MeasureDirectory` vs `FileSystemEnumerable<T>` (`dev-projects`, 2,746 files):** `SafeFileEnumerator` = **`88.9 ms`** / **`1.24 MB`** allocated; `FileSystemEnumerable` = **`82.1 ms`** / **`69.16 KB`** allocated (matched: bytes=True, files=True).
4. **`ReadRecycleBinLimitBytes("C:\")` x 100:** **`8.68 ms`** (limit=13.92 GB) — COM `IFileOperation` per-file + per-call STA thread accounts for the dominant share of Recycle Bin time.
5. **Environment:** `Microsoft Windows NT 10.0.26300.0` · .NET `8.0.22` · `12` logical cores · Admin=`False`.
6. **Drive Media & `ScanScheduler` (`C:\`):** Detected=`Ssd` · Concurrency limits (User/Bg): Fast=`6/2`, Balanced=`4/2`, Background=`2/1`.
7. **`DeveloperScanner` Mode Comparison (`dev-projects`):** Balanced=`163.5 ms`, Background (BelowNormal CPU + Background I/O)=`138.6 ms`.

