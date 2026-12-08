# SpaceGuard Performance Report — `phase1`

- **Generated (UTC):** 2026-12-06 19:41:36
- **Fixture root:** `C:\Users\Administrator\AppData\Local\Temp\SpaceGuardPerfFixture_v1`
- **How to repeat:** `tools\SpaceGuard.PerfBench\bin\Release\net8.0-windows\SpaceGuard.PerfBench.exe --run-all --phase phase1 --out docs\perf\phase1.md`
- **Result equality vs golden:** PASSED (`0` diffs against `docs\perf\golden-results.json`: 25 dev items, 40 duplicate groups, 1540 categorized files, 200 storage entries).

## Scenario Measurements

| Scenario | Baseline Time | Current Time | Delta Time | Baseline RAM | Current RAM | Baseline Alloc | Current Alloc | Notes |
| :--- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | :--- |
| `fixture-drive-breakdown` | 155.6 ms | 225.9 ms | +45.2% | 37.3 MB | 37.27 MB | 33.83 MB | 33.84 MB | Method=Parallel Enumeration, Categories=8 |
| `fixture-developer` | 125.3 ms | 122.2 ms | -2.5% | 39.03 MB | 39.02 MB | 2.33 MB | 2.34 MB | Projects=25, ForceRefresh=true |
| `fixture-duplicates` | 298.6 ms | 1.43 s | +378.6% | 41.37 MB | 45.11 MB | 24.98 MB | 25.08 MB | Groups=40, ProgressReports=148 |
| `fixture-storage` | 409.1 ms | 525.4 ms | +28.4% | 38 MB | 38.21 MB | 13.93 MB | 13.94 MB | EmittedItems=200, ProgressReports=2 |
| `fixture-safe-enum` | 51.2 ms | 50.7 ms | -1.0% | 28.48 MB | 28.35 MB | 1.28 MB | 1.28 MB | Folders=249 |
| `full-drive-breakdown` | 61.79 s | 50.21 s | -18.7% | 78.21 MB | 79.83 MB | 4.41 GB | 4.43 GB | Drive=C:\, Method=Parallel Enumeration, SafeReclaimable=8.72 GB |
| `competing-scans` | 238.7 ms | 113.5 ms | -52.5% | 57.21 MB | 41.11 MB | 194.36 MB | 26.88 MB | DevLatencyAfterCancelingDriveBg=113.5ms, DriveBgYielded=True |
| `ui-streaming-stall` | 2.32 s | 2.11 s | -8.7% | 60.21 MB | 59.95 MB | 26.66 MB | 26.78 MB | VisibleRows=1506, CollectionChanged=31394, MaxUiStall=26.0ms |
| `recycle-bin-batch` | 3.65 s | 3.20 s | -12.4% | 53.08 MB | 52.93 MB | 1.19 MB | 1.15 MB | Recycled=100/100, Failed=0, Refused=0 |

## UI Streaming Stall Probe (`ui-streaming-stall`)

- **Items streamed:** 1,500
- **Max UI stall:** `25.97 ms`
- **Total UI stall (>16.7ms budget):** `17.45 ms`
- **P95 / P99 UI probe latency:** `7.87 ms` / `24.88 ms`
- **Hitches > 50 ms:** `0`
- **`VisibleRows.CollectionChanged` events:** `31,394`

## Recycle Bin Batch (`recycle-bin-batch`)

- **Files recycled:** `100`
- **Total time:** `3.20 s` (`31.96 ms/file`)
- **Progress callbacks:** `100`
- **Allocated / Gen0-1-2:** `1.15 MB` / `0/0/0`

### Direct Hotspot Micro-Profiles

1. **NTFS MFT Directory Index (`C:\`):** Returned `null` in `2 ms` (not elevated or USN journal unavailable; fell back to `Parallel Enumeration`).
2. **`DashboardCategoryClassifier.ClassifyFile` (500,000 calls):** **`726.7 ms`**, allocated **`2.73 GB`** (`5856 B/call`, safeHits=111,112).
3. **`SafeFileEnumerator.MeasureDirectory` vs `FileSystemEnumerable<T>` (`dev-projects`, 2,746 files):** `SafeFileEnumerator` = **`40.1 ms`** / **`1.24 MB`** allocated; `FileSystemEnumerable` = **`39.8 ms`** / **`69.16 KB`** allocated (matched: bytes=True, files=True).
4. **`ReadRecycleBinLimitBytes("C:\")` x 100:** **`4.07 ms`** (limit=13.92 GB) — COM `IFileOperation` per-file + per-call STA thread accounts for the dominant share of Recycle Bin time.
5. **Environment:** `Microsoft Windows NT 10.0.26300.0` · .NET `8.0.22` · `12` logical cores · Admin=`False`.

