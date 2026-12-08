# SpaceGuard Performance Report — `phase5`

- **Generated (UTC):** 2026-12-08 14:51:31
- **Fixture root:** `C:\Users\Administrator\AppData\Local\Temp\SpaceGuardPerfFixture_v1`
- **How to repeat:** `tools\SpaceGuard.PerfBench\bin\Release\net8.0-windows\SpaceGuard.PerfBench.exe --run-all --phase phase5 --out docs\perf\phase5.md`
- **Result equality vs golden:** PASSED (`0` diffs against `docs\perf\golden-results.json`: 25 dev items, 40 duplicate groups, 1540 categorized files, 200 storage entries).

## Scenario Measurements

| Scenario | Baseline Time | Current Time | Delta Time | Baseline RAM | Current RAM | Baseline Alloc | Current Alloc | Notes |
| :--- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | :--- |
| `fixture-drive-breakdown` | 155.6 ms | 595.6 ms | +282.9% | 37.3 MB | 35.99 MB | 33.83 MB | 1.2 MB | Method=Parallel Enumeration, Categories=8 |
| `fixture-developer` | 125.3 ms | 292.1 ms | +133.1% | 39.03 MB | 37.95 MB | 2.33 MB | 1.24 MB | Projects=25, ForceRefresh=true |
| `fixture-duplicates` | 298.6 ms | 3.47 s | +1061.4% | 41.37 MB | 45.45 MB | 24.98 MB | 24.99 MB | Groups=40, ProgressReports=33 |
| `fixture-storage` | 409.1 ms | 1.03 s | +151.7% | 38 MB | 39.72 MB | 13.93 MB | 11.94 MB | EmittedItems=200, ProgressReports=2 |
| `fixture-safe-enum` | 51.2 ms | 104.6 ms | +104.3% | 28.48 MB | 26.89 MB | 1.28 MB | 111.95 KB | Folders=249 |
| `full-drive-breakdown` | 61.79 s | 159.40 s | +158.0% | 78.21 MB | 51.93 MB | 4.41 GB | 274.32 MB | Drive=C:\, Method=Parallel Enumeration, SafeReclaimable=8.72 GB |
| `competing-scans` | 238.7 ms | 344.1 ms | +44.2% | 57.21 MB | 38.75 MB | 194.36 MB | 1.33 MB | DevLatencyAfterCancelingDriveBg=344.2ms, DriveBgYielded=True |
| `ui-streaming-stall` | 2.32 s | 2.56 s | +10.5% | 60.21 MB | 54.81 MB | 26.66 MB | 6.28 MB | VisibleRows=1506, CollectionChanged=8, MaxUiStall=35.9ms |
| `recycle-bin-batch` | 3.65 s | 1.96 s | -46.2% | 53.08 MB | 46.68 MB | 1.19 MB | 979.04 KB | Recycled=100/100, Failed=0, Refused=0 |

## UI Streaming Stall Probe (`ui-streaming-stall`)

- **Items streamed:** 1,500
- **Max UI stall:** `35.87 ms`
- **Total UI stall (>16.7ms budget):** `19.17 ms`
- **P95 / P99 UI probe latency:** `1.39 ms` / `11.75 ms`
- **Hitches > 50 ms:** `0`
- **`VisibleRows.CollectionChanged` events:** `8`

## Recycle Bin Batch (`recycle-bin-batch`)

- **Files recycled:** `100`
- **Total time:** `1.96 s` (`19.62 ms/file`)
- **Progress callbacks:** `9`
- **Allocated / Gen0-1-2:** `979.04 KB` / `0/0/0`

### Direct Hotspot Micro-Profiles

1. **NTFS MFT Directory Index (`C:\`):** Returned `null` in `8 ms` (not elevated or USN journal unavailable; fell back to `Parallel Enumeration`).
2. **`DashboardCategoryClassifier.ClassifyFile` (500,000 calls):** **`842.6 ms`**, allocated **`40 B`** (`0 B/call`, safeHits=111,112).
3. **`SafeFileEnumerator.MeasureDirectory` vs `FileSystemEnumerable<T>` (`dev-projects`, 2,746 files):** `SafeFileEnumerator` = **`104.4 ms`** / **`68.92 KB`** allocated; `FileSystemEnumerable` = **`116.1 ms`** / **`69.13 KB`** allocated (matched: bytes=True, files=True).
4. **`ReadRecycleBinLimitBytes("C:\")` x 100:** **`10.84 ms`** (limit=13.92 GB) — COM `IFileOperation` per-file + per-call STA thread accounts for the dominant share of Recycle Bin time.
5. **Environment:** `Microsoft Windows NT 10.0.26300.0` · .NET `8.0.22` · `12` logical cores · Admin=`False`.
6. **Drive Media & `ScanScheduler` (`C:\`):** Detected=`Ssd` · Concurrency limits (User/Bg): Fast=`6/2`, Balanced=`4/2`, Background=`2/1`.
7. **`DeveloperScanner` Mode Comparison (`dev-projects`):** Balanced=`233.0 ms`, Background (BelowNormal CPU + Background I/O)=`184.9 ms`.

