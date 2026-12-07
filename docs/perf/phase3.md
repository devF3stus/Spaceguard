# SpaceGuard Performance Report — `phase3`

- **Generated (UTC):** 2026-12-07 20:19:09
- **Fixture root:** `C:\Users\Administrator\AppData\Local\Temp\SpaceGuardPerfFixture_v1`
- **How to repeat:** `tools\SpaceGuard.PerfBench\bin\Release\net8.0-windows\SpaceGuard.PerfBench.exe --run-all --phase phase3 --out docs\perf\phase3.md`
- **Result equality vs golden:** PASSED (`0` diffs against `docs\perf\golden-results.json`: 25 dev items, 40 duplicate groups, 1540 categorized files, 200 storage entries).

## Scenario Measurements

| Scenario | Baseline Time | Current Time | Delta Time | Baseline RAM | Current RAM | Baseline Alloc | Current Alloc | Notes |
| :--- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | :--- |
| `fixture-drive-breakdown` | 155.6 ms | 194.4 ms | +25.0% | 37.3 MB | 35.3 MB | 33.83 MB | 1.16 MB | Method=Parallel Enumeration, Categories=8 |
| `fixture-developer` | 125.3 ms | 128.9 ms | +2.9% | 39.03 MB | 37.85 MB | 2.33 MB | 1.23 MB | Projects=25, ForceRefresh=true |
| `fixture-duplicates` | 298.6 ms | 438.7 ms | +46.9% | 41.37 MB | 40.2 MB | 24.98 MB | 24.71 MB | Groups=40, ProgressReports=148 |
| `fixture-storage` | 409.1 ms | 583.3 ms | +42.6% | 38 MB | 39.62 MB | 13.93 MB | 11.91 MB | EmittedItems=200, ProgressReports=2 |
| `fixture-safe-enum` | 51.2 ms | 39.4 ms | -23.0% | 28.48 MB | 26.65 MB | 1.28 MB | 107.33 KB | Folders=249 |
| `full-drive-breakdown` | 61.79 s | 65.00 s | +5.2% | 78.21 MB | 52.29 MB | 4.41 GB | 266.08 MB | Drive=C:\, Method=Parallel Enumeration, SafeReclaimable=8.72 GB |
| `competing-scans` | 238.7 ms | 117.4 ms | -50.8% | 57.21 MB | 38.69 MB | 194.36 MB | 1.45 MB | DevLatencyAfterCancelingDriveBg=117.4ms, DriveBgYielded=True |
| `ui-streaming-stall` | 2.32 s | 2.08 s | -10.1% | 60.21 MB | 59.42 MB | 26.66 MB | 27.11 MB | VisibleRows=1506, CollectionChanged=31394, MaxUiStall=30.1ms |
| `recycle-bin-batch` | 3.65 s | 3.20 s | -12.4% | 53.08 MB | 52.71 MB | 1.19 MB | 1.15 MB | Recycled=100/100, Failed=0, Refused=0 |

## UI Streaming Stall Probe (`ui-streaming-stall`)

- **Items streamed:** 1,500
- **Max UI stall:** `30.06 ms`
- **Total UI stall (>16.7ms budget):** `19.88 ms`
- **P95 / P99 UI probe latency:** `9.52 ms` / `23.22 ms`
- **Hitches > 50 ms:** `0`
- **`VisibleRows.CollectionChanged` events:** `31,394`

## Recycle Bin Batch (`recycle-bin-batch`)

- **Files recycled:** `100`
- **Total time:** `3.20 s` (`31.96 ms/file`)
- **Progress callbacks:** `100`
- **Allocated / Gen0-1-2:** `1.15 MB` / `1/0/0`

### Direct Hotspot Micro-Profiles

1. **NTFS MFT Directory Index (`C:\`):** Returned `null` in `2 ms` (not elevated or USN journal unavailable; fell back to `Parallel Enumeration`).
2. **`DashboardCategoryClassifier.ClassifyFile` (500,000 calls):** **`518.4 ms`**, allocated **`40 B`** (`0 B/call`, safeHits=111,112).
3. **`SafeFileEnumerator.MeasureDirectory` vs `FileSystemEnumerable<T>` (`dev-projects`, 2,746 files):** `SafeFileEnumerator` = **`33.8 ms`** / **`68.92 KB`** allocated; `FileSystemEnumerable` = **`39.3 ms`** / **`69.13 KB`** allocated (matched: bytes=True, files=True).
4. **`ReadRecycleBinLimitBytes("C:\")` x 100:** **`4.31 ms`** (limit=13.92 GB) — COM `IFileOperation` per-file + per-call STA thread accounts for the dominant share of Recycle Bin time.
5. **Environment:** `Microsoft Windows NT 10.0.26300.0` · .NET `8.0.22` · `12` logical cores · Admin=`False`.
6. **Drive Media & `ScanScheduler` (`C:\`):** Detected=`Ssd` · Concurrency limits (User/Bg): Fast=`6/2`, Balanced=`4/2`, Background=`2/1`.
7. **`DeveloperScanner` Mode Comparison (`dev-projects`):** Balanced=`84.4 ms`, Background (BelowNormal CPU + Background I/O)=`63.0 ms`.

