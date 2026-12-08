using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using SpaceGuard.Core.Dashboard;
using SpaceGuard.Core.Safety;
using SpaceGuard.Core.Scanning;
using SpaceGuard.UI.ViewModels;

namespace SpaceGuard.PerfBench;

public static class Scenarios
{
    public static readonly string[] AllScenarioNames =
    {
        "fixture-drive-breakdown",
        "fixture-developer",
        "fixture-duplicates",
        "fixture-storage",
        "fixture-safe-enum",
        "full-drive-breakdown",
        "competing-scans",
        "ui-streaming-stall",
        "recycle-bin-batch"
    };

    public static ScenarioMetrics RunScenario(string name, FixtureLayout fixture)
    {
        return name switch
        {
            "fixture-drive-breakdown" => RunFixtureDriveBreakdown(fixture),
            "fixture-developer" => RunFixtureDeveloper(fixture),
            "fixture-duplicates" => RunFixtureDuplicates(fixture),
            "fixture-storage" => RunFixtureStorage(fixture),
            "fixture-safe-enum" => RunFixtureSafeEnum(fixture),
            "full-drive-breakdown" => RunFullDriveBreakdown(),
            "competing-scans" => RunCompetingScans(fixture),
            "ui-streaming-stall" => RunUiStreamingStall(fixture),
            "recycle-bin-batch" => RunRecycleBinBatch(),
            _ => throw new ArgumentException($"Unknown scenario: {name}")
        };
    }

    private static ScenarioMetrics RunFixtureDriveBreakdown(FixtureLayout fixture)
    {
        var logger = new GoldenSnapshot.SilentLogger();
        string cacheDir = Path.Combine(Path.GetTempPath(), $"sg-bench-cache-{Guid.NewGuid():N}");
        Directory.CreateDirectory(cacheDir);
        try
        {
            var svc = new DriveBreakdownService(
                new DashboardCategoryClassifier(new DashboardClassifierOptions
                {
                    UserTempDirectory = Path.Combine(fixture.CategoriesRoot, "Temp"),
                    LocalAppDataDirectory = Path.Combine(fixture.Root, "_isolated_localappdata"),
                    DownloadsDirectory = Path.Combine(fixture.CategoriesRoot, "Downloads")
                }),
                new DashboardCacheStore(cacheDir),
                logger);

            // Warm small code path once
            return ProcessMeasurement.Measure("fixture-drive-breakdown", () =>
            {
                DriveBreakdownSnapshot snap = svc.ScanDirectoryAsSyntheticDriveAsync(fixture.Root, 200L * 1024 * 1024).GetAwaiter().GetResult();
                long files = snap.Categories.Sum(c => c.FileCount);
                return (files, snap.UsedBytes, $"Method={snap.ScanMethod}, Categories={snap.Categories.Count(c => c.FileCount > 0)}");
            });
        }
        finally
        {
            try { Directory.Delete(cacheDir, true); } catch { }
        }
    }

    private static ScenarioMetrics RunFixtureDeveloper(FixtureLayout fixture)
    {
        var logger = new GoldenSnapshot.SilentLogger();
        var classifier = CreateFixtureTierClassifier(fixture);
        string cacheFile = Path.Combine(Path.GetTempPath(), $"sg-dev-cache-{Guid.NewGuid():N}.json");

        try
        {
            var scanner = new DeveloperScanner(classifier, logger, new DeveloperScannerOptions
            {
                SearchRoots = new[] { fixture.DevProjectsRoot },
                IncludeDefaultGlobalCaches = false,
                CacheFilePath = cacheFile
            });

            int progressReports = 0;
            var progress = new SyncProgress<ScanProgress>(_ => Interlocked.Increment(ref progressReports));

            ScenarioMetrics m = ProcessMeasurement.Measure("fixture-developer", () =>
            {
                int count = 0;
                long bytes = 0;
                RunAsync(async () =>
                {
                    await foreach (CleanupItem item in scanner.ScanAsync(
                                       new ScanRequest { TargetRoots = new[] { fixture.DevProjectsRoot }, IncludeProtectedItems = false, ForceRefresh = true },
                                       progress))
                    {
                        count++;
                        bytes += item.SizeBytes;
                    }
                });
                return (count, bytes, $"Projects={count}, ForceRefresh=true");
            });

            return m with { ProgressReportCount = progressReports };
        }
        finally
        {
            try { if (File.Exists(cacheFile)) File.Delete(cacheFile); } catch { }
        }
    }

    private static ScenarioMetrics RunFixtureDuplicates(FixtureLayout fixture)
    {
        var logger = new GoldenSnapshot.SilentLogger();
        var classifier = CreateFixtureTierClassifier(fixture);
        var scanner = new DuplicateFileScanner(classifier, logger);
        int progressReports = 0;
        var progress = new SyncProgress<ScanProgress>(_ => Interlocked.Increment(ref progressReports));

        ScenarioMetrics m = ProcessMeasurement.Measure("fixture-duplicates", () =>
        {
            int groups = 0;
            long waste = 0;
            RunAsync(async () =>
            {
                await foreach (CleanupItem item in scanner.ScanAsync(
                                   new ScanRequest { TargetRoots = new[] { fixture.DuplicatesRoot }, IncludeProtectedItems = false },
                                   progress))
                {
                    groups++;
                    waste += item.SizeBytes;
                }
            });
            return (groups, waste, $"Groups={groups}, ProgressReports={progressReports}");
        });

        return m with { ProgressReportCount = progressReports };
    }

    private static ScenarioMetrics RunFixtureStorage(FixtureLayout fixture)
    {
        var logger = new GoldenSnapshot.SilentLogger();
        var classifier = CreateFixtureTierClassifier(fixture);
        var scanner = new StorageAnalyzerScanner(classifier, logger);
        int progressReports = 0;
        var progress = new SyncProgress<ScanProgress>(_ => Interlocked.Increment(ref progressReports));

        ScenarioMetrics m = ProcessMeasurement.Measure("fixture-storage", () =>
        {
            int items = 0;
            long topFileBytes = 0;
            RunAsync(async () =>
            {
                await foreach (CleanupItem item in scanner.ScanAsync(
                                   new ScanRequest { TargetRoots = new[] { fixture.DeepTreeRoot }, IncludeProtectedItems = false },
                                   progress))
                {
                    items++;
                    if (!item.IsDirectory)
                        topFileBytes += item.SizeBytes;
                }
            });
            return (items, topFileBytes, $"EmittedItems={items}, ProgressReports={progressReports}");
        });

        return m with { ProgressReportCount = progressReports };
    }

    private static ScenarioMetrics RunFixtureSafeEnum(FixtureLayout fixture)
    {
        return ProcessMeasurement.Measure("fixture-safe-enum", () =>
        {
            DirectoryStats stats = SafeFileEnumerator.MeasureDirectory(fixture.DevProjectsRoot);
            return (stats.FileCount, stats.SizeBytes, $"Folders={stats.FolderCount}");
        });
    }

    private static ScenarioMetrics RunFullDriveBreakdown()
    {
        string sysDrive = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ?? "C:\\";
        var logger = new GoldenSnapshot.SilentLogger();
        string cacheDir = Path.Combine(Path.GetTempPath(), $"sg-fulldrive-cache-{Guid.NewGuid():N}");
        Directory.CreateDirectory(cacheDir);

        try
        {
            var svc = new DriveBreakdownService(new DashboardCategoryClassifier(), new DashboardCacheStore(cacheDir), logger);
            int progressReports = 0;
            var progress = new SyncProgress<string>(_ => Interlocked.Increment(ref progressReports));

            ScenarioMetrics m = ProcessMeasurement.Measure("full-drive-breakdown", () =>
            {
                DriveBreakdownSnapshot snap = svc.ScanDriveAsync(sysDrive, progress).GetAwaiter().GetResult();
                long totalFiles = snap.Categories.Sum(c => c.FileCount);
                long measuredBytes = snap.Categories.Sum(c => c.SizeBytes);
                return (totalFiles, measuredBytes, $"Drive={sysDrive}, Method={snap.ScanMethod}, SafeReclaimable={FormatBytes(snap.SafeReclaimableBytes)}");
            });

            return m with { ProgressReportCount = progressReports };
        }
        finally
        {
            try { Directory.Delete(cacheDir, true); } catch { }
        }
    }

    private static ScenarioMetrics RunCompetingScans(FixtureLayout fixture)
    {
        string sysDrive = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ?? "C:\\";
        var logger = new GoldenSnapshot.SilentLogger();
        var classifier = CreateFixtureTierClassifier(fixture);
        string cacheDir = Path.Combine(Path.GetTempPath(), $"sg-compete-cache-{Guid.NewGuid():N}");
        Directory.CreateDirectory(cacheDir);

        try
        {
            var sharedScheduler = new ScanScheduler(SpaceGuard.Core.Services.ScanResourceMode.Balanced);
            var breakdownSvc = new DriveBreakdownService(new DashboardCategoryClassifier(), new DashboardCacheStore(cacheDir), logger, sharedScheduler);
            var devScanner = new DeveloperScanner(classifier, logger, new DeveloperScannerOptions
            {
                SearchRoots = new[] { fixture.DevProjectsRoot },
                IncludeDefaultGlobalCaches = false,
                CacheFilePath = Path.Combine(cacheDir, "dev-cache.json")
            }, sharedScheduler);
            var coordinator = new DashboardRefreshCoordinator(idleDelay: TimeSpan.Zero);

            double devElapsedMs = 0;
            int devProjects = 0;
            long devBytes = 0;
            bool bgCompletedNormally = false;

            ScenarioMetrics m = ProcessMeasurement.Measure("competing-scans", () =>
            {
                Task<bool> bgTask = coordinator.RunBackgroundRefreshAsync(
                    isManual: false,
                    cachedSnapshot: null,
                    cacheTtl: TimeSpan.FromMinutes(30),
                    scanAction: async ct =>
                    {
                        await breakdownSvc.ScanDriveAsync(sysDrive, null, ct).ConfigureAwait(false);
                    });

                // Allow the background C:\ drive scan to spin up briefly before the user launches Developer scan.
                Thread.Sleep(50);

                var devSw = Stopwatch.StartNew();
                using (coordinator.BeginExplicitScanScope())
                {
                    RunAsync(async () =>
                    {
                        await foreach (CleanupItem item in devScanner.ScanAsync(
                                           new ScanRequest { TargetRoots = new[] { fixture.DevProjectsRoot }, IncludeProtectedItems = false, ForceRefresh = true },
                                           null,
                                           CancellationToken.None))
                        {
                            devProjects++;
                            devBytes += item.SizeBytes;
                        }
                    });
                }
                devSw.Stop();
                devElapsedMs = devSw.Elapsed.TotalMilliseconds;

                bgTask.Wait(TimeSpan.FromSeconds(5));
                bgCompletedNormally = bgTask.IsCompletedSuccessfully && bgTask.Result;

                return (devProjects, devBytes, $"DevLatencyAfterCancelingDriveBg={devElapsedMs:F1}ms, DriveBgYielded={!bgCompletedNormally}");
            });

            return m with { ElapsedMs = Math.Round(devElapsedMs, 2) };
        }
        finally
        {
            try { Directory.Delete(cacheDir, true); } catch { }
        }
    }

    private static ScenarioMetrics RunUiStreamingStall(FixtureLayout fixture)
    {
        double totalStallMs = 0;
        double maxStallMs = 0;
        double p95 = 0;
        double p99 = 0;
        int hitchOver50 = 0;
        int collectionChangedCount = 0;
        int visibleRowCount = 0;

        ScenarioMetrics m = ProcessMeasurement.Measure("ui-streaming-stall", () =>
        {
            var done = new ManualResetEventSlim(false);
            Exception? threadError = null;
            int emittedCount = 0;
            long totalBytes = 0;

            var sta = new Thread(() =>
            {
                try
                {
                    if (Application.Current == null)
                    {
                        _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    }

                    Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
                    SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));

                    var logger = new GoldenSnapshot.SilentLogger();
                    var safeDeleter = new SafeDeleter(logger);
                    var vm = new ScanResultsViewModel(
                        safeDeleter,
                        logger,
                        () => true,
                        () => { },
                        _ => { });

                    vm.VisibleRows.CollectionChanged += (_, e) =>
                    {
                        Interlocked.Increment(ref collectionChangedCount);
                    };

                    var probeLatencies = new List<double>(512);
                    var probeLock = new object();
                    using var probeCts = new CancellationTokenSource();

                    Task probeTask = Task.Run(async () =>
                    {
                        while (!probeCts.IsCancellationRequested)
                        {
                            long startTicks = Stopwatch.GetTimestamp();
                            try
                            {
                                await dispatcher.InvokeAsync(() => { }, DispatcherPriority.Input, probeCts.Token).Task.ConfigureAwait(false);
                                double ms = (Stopwatch.GetTimestamp() - startTicks) * 1000.0 / Stopwatch.Frequency;
                                lock (probeLock) probeLatencies.Add(ms);
                                await Task.Delay(10, probeCts.Token).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException)
                            {
                                break;
                            }
                            catch
                            {
                                break;
                            }
                        }
                    });

                    var scanner = new SyntheticBurstScanner(1500, fixture.CategoriesRoot);

                    dispatcher.BeginInvoke(async () =>
                    {
                        try
                        {
                            await vm.RunScanAsync(scanner, new ScanRequest { DriveRoot = "C:\\" });
                            emittedCount = scanner.EmittedCount;
                            totalBytes = scanner.EmittedBytes;
                            visibleRowCount = vm.VisibleRows.Count;
                        }
                        catch (Exception ex)
                        {
                            threadError = ex;
                        }
                        finally
                        {
                            probeCts.Cancel();
                            try { await probeTask; } catch { }

                            lock (probeLock)
                            {
                                if (probeLatencies.Count > 0)
                                {
                                    probeLatencies.Sort();
                                    maxStallMs = probeLatencies[^1];
                                    totalStallMs = probeLatencies.Sum(l => Math.Max(0, l - 16.7));
                                    hitchOver50 = probeLatencies.Count(l => l > 50.0);
                                    p95 = probeLatencies[(int)Math.Min(probeLatencies.Count - 1, Math.Floor(probeLatencies.Count * 0.95))];
                                    p99 = probeLatencies[(int)Math.Min(probeLatencies.Count - 1, Math.Floor(probeLatencies.Count * 0.99))];
                                }
                            }

                            dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal);
                        }
                    });

                    Dispatcher.Run();
                }
                catch (Exception ex)
                {
                    threadError = ex;
                }
                finally
                {
                    done.Set();
                }
            });

            sta.SetApartmentState(ApartmentState.STA);
            sta.IsBackground = true;
            sta.Start();
            done.Wait();

            if (threadError != null)
                throw new InvalidOperationException("UI streaming benchmark failed.", threadError);

            return (emittedCount, totalBytes, $"VisibleRows={visibleRowCount}, CollectionChanged={collectionChangedCount}, MaxUiStall={maxStallMs:F1}ms");
        });

        return m with
        {
            UiTotalStallMs = Math.Round(totalStallMs, 2),
            UiMaxStallMs = Math.Round(maxStallMs, 2),
            UiP95LatencyMs = Math.Round(p95, 2),
            UiP99LatencyMs = Math.Round(p99, 2),
            UiHitchCountOver50Ms = hitchOver50,
            CollectionChangedCount = collectionChangedCount
        };
    }

    private static ScenarioMetrics RunRecycleBinBatch()
    {
        const int fileCount = 100;
        string dir = Path.Combine(Path.GetTempPath(), $"SpaceGuardPerfRecycle_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        byte[] payload = new byte[1024];
        new Random(99).NextBytes(payload);

        var requests = new List<SafeDeleteRequest>(fileCount);
        for (int i = 0; i < fileCount; i++)
        {
            string file = Path.Combine(dir, $"recycle-test-{i:000}.tmp");
            File.WriteAllBytes(file, payload);
            requests.Add(new SafeDeleteRequest(file, "Temp", SafetyTier.Safe, payload.Length));
        }

        var logger = new GoldenSnapshot.SilentLogger();
        var deleter = new SafeDeleter(logger);
        int progressReports = 0;
        var progress = new SyncProgress<SafeDeleteProgress>(_ => Interlocked.Increment(ref progressReports));

        SafeDeleteBatchResult? result = null;
        try
        {
            ScenarioMetrics m = ProcessMeasurement.Measure("recycle-bin-batch", () =>
            {
                result = deleter.DeleteBatchAsync(requests, new SafeDeleteOptions(DryRun: false), progress).GetAwaiter().GetResult();
                return (result.RecycledCount, result.MovedToRecycleBinBytes, $"Recycled={result.RecycledCount}/{fileCount}, Failed={result.FailedCount}, Refused={result.RefusedCount}");
            });

            if (result == null || result.RecycledCount != fileCount)
                throw new InvalidOperationException($"Expected {fileCount} files recycled, got {result?.RecycledCount ?? 0}.");

            return m with
            {
                RecycleCount = result.RecycledCount,
                RecycleMsPerFile = Math.Round(m.ElapsedMs / fileCount, 2),
                ProgressReportCount = progressReports
            };
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    public static string RunHotspotProfiles(FixtureLayout fixture)
    {
        var sb = new StringBuilder();
        sb.AppendLine("### Direct Hotspot Micro-Profiles");
        sb.AppendLine();

        // 1. NtfsMftDirectoryIndex timing on C:\
        string sysDrive = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ?? "C:\\";
        var swMft = Stopwatch.StartNew();
        IReadOnlyList<string>? mftDirs = NtfsMftDirectoryIndex.TryEnumerateDirectories(sysDrive);
        swMft.Stop();
        sb.AppendLine($"1. **NTFS MFT Directory Index (`{sysDrive}`):** " +
                      (mftDirs != null
                          ? $"`{mftDirs.Count:N0}` directories enumerated in **`{swMft.ElapsedMilliseconds:N0} ms`** (MFT step succeeds; remaining time in `full-drive-breakdown` is `FindFirstFileExW` + per-file `ClassifyFile` across all folders)."
                          : $"Returned `null` in `{swMft.ElapsedMilliseconds:N0} ms` (not elevated or USN journal unavailable; fell back to `Parallel Enumeration`)."));

        // 2. DashboardCategoryClassifier per-file allocation profile (500k synthetic C:\ paths)
        var classifier = new DashboardCategoryClassifier();
        string[] samplePaths =
        {
            @"C:\Windows\System32\drivers\etc\hosts",
            @"C:\Program Files\Common Files\Microsoft Shared\ink\TabTip.exe",
            @"C:\Users\Administrator\AppData\Local\Temp\build-12345.tmp",
            @"C:\Users\Administrator\AppData\Local\Google\Chrome\User Data\Default\Cache\Cache_Data\f_0001a2",
            @"C:\Users\Administrator\Projects\app\node_modules\lodash\index.js",
            @"C:\Users\Administrator\Downloads\installer-setup.exe",
            @"C:\Users\Administrator\Pictures\2025\vacation.jpg",
            @"C:\Users\Administrator\Documents\report.pdf",
            @"C:\Data\archive\blob_001.bin"
        };
        string[] sampleNames = samplePaths.Select(Path.GetFileName).ToArray()!;

        // Warmup
        for (int i = 0; i < 1000; i++)
            _ = classifier.ClassifyFile(samplePaths[i % samplePaths.Length], sampleNames[i % sampleNames.Length]);

        long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
        var swCls = Stopwatch.StartNew();
        const int classifyIterations = 500_000;
        int safeCount = 0;
        for (int i = 0; i < classifyIterations; i++)
        {
            int idx = i % samplePaths.Length;
            var res = classifier.ClassifyFile(samplePaths[idx], sampleNames[idx]);
            if (res.IsSafeReclaimable) safeCount++;
        }
        swCls.Stop();
        long allocCls = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
        sb.AppendLine($"2. **`DashboardCategoryClassifier.ClassifyFile` (500,000 calls):** **`{swCls.Elapsed.TotalMilliseconds:F1} ms`**, allocated **`{FormatBytes(allocCls)}`** (`{allocCls / (double)classifyIterations:F0} B/call`, safeHits={safeCount:N0}).");

        // 3. SafeFileEnumerator (FileInfo/DirectoryInfo) vs FileSystemEnumerable<long> on fixture.DevProjectsRoot
        _ = SafeFileEnumerator.MeasureDirectory(fixture.DevProjectsRoot); // warm OS/code

        long enumAllocBefore = GC.GetTotalAllocatedBytes(precise: true);
        var swSafe = Stopwatch.StartNew();
        DirectoryStats sfeStats = SafeFileEnumerator.MeasureDirectory(fixture.DevProjectsRoot);
        swSafe.Stop();
        long enumAlloc = GC.GetTotalAllocatedBytes(precise: true) - enumAllocBefore;

        long fseAllocBefore = GC.GetTotalAllocatedBytes(precise: true);
        var swFse = Stopwatch.StartNew();
        (long fseBytes, int fseFiles, int fseDirs) = MeasureWithFileSystemEnumerable(fixture.DevProjectsRoot);
        swFse.Stop();
        long fseAlloc = GC.GetTotalAllocatedBytes(precise: true) - fseAllocBefore;

        sb.AppendLine($"3. **`SafeFileEnumerator.MeasureDirectory` vs `FileSystemEnumerable<T>` (`dev-projects`, {sfeStats.FileCount:N0} files):** " +
                      $"`SafeFileEnumerator` = **`{swSafe.Elapsed.TotalMilliseconds:F1} ms`** / **`{FormatBytes(enumAlloc)}`** allocated; " +
                      $"`FileSystemEnumerable` = **`{swFse.Elapsed.TotalMilliseconds:F1} ms`** / **`{FormatBytes(fseAlloc)}`** allocated (matched: bytes={fseBytes == sfeStats.SizeBytes}, files={fseFiles == sfeStats.FileCount}).");

        // 4. Recycle Bin limit lookup cost x100 vs total DeleteBatchAsync cost
        var rb = new WindowsRecycleBinBackend();
        _ = rb.ReadRecycleBinLimitBytes(sysDrive);
        var swRb = Stopwatch.StartNew();
        long? lastLimit = 0;
        for (int i = 0; i < 100; i++)
            lastLimit = rb.ReadRecycleBinLimitBytes(sysDrive);
        swRb.Stop();
        sb.AppendLine($"4. **`ReadRecycleBinLimitBytes(\"{sysDrive}\")` x 100:** **`{swRb.Elapsed.TotalMilliseconds:F2} ms`** (limit={FormatBytes(lastLimit ?? 0)}) — COM `IFileOperation` per-file + per-call STA thread accounts for the dominant share of Recycle Bin time.");

        // 5. Machine specs
        bool isAdmin = false;
        try
        {
            using WindowsIdentity id = WindowsIdentity.GetCurrent();
            isAdmin = new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { }

        sb.AppendLine($"5. **Environment:** `{Environment.OSVersion}` · .NET `{Environment.Version}` · `{Environment.ProcessorCount}` logical cores · Admin=`{isAdmin}`.");

        // 6. Drive media detection & ScanScheduler concurrency profile
        var detector = new WindowsDriveTypeDetector();
        StorageMediaKind sysMedia = detector.Detect(sysDrive);
        var fastSched = new ScanScheduler(SpaceGuard.Core.Services.ScanResourceMode.Fast, detector);
        var balSched = new ScanScheduler(SpaceGuard.Core.Services.ScanResourceMode.Balanced, detector);
        var bgSched = new ScanScheduler(SpaceGuard.Core.Services.ScanResourceMode.Background, detector);
        sb.AppendLine($"6. **Drive Media & `ScanScheduler` (`{sysDrive}`):** Detected=`{sysMedia}` · Concurrency limits (User/Bg): " +
                      $"Fast=`{fastSched.GetConcurrencyLimit(sysDrive, ScanPriority.User)}/{fastSched.GetConcurrencyLimit(sysDrive, ScanPriority.Background)}`, " +
                      $"Balanced=`{balSched.GetConcurrencyLimit(sysDrive, ScanPriority.User)}/{balSched.GetConcurrencyLimit(sysDrive, ScanPriority.Background)}`, " +
                      $"Background=`{bgSched.GetConcurrencyLimit(sysDrive, ScanPriority.User)}/{bgSched.GetConcurrencyLimit(sysDrive, ScanPriority.Background)}`.");

        TierClassifier devTierClassifier = CreateFixtureTierClassifier(fixture);
        var silentLogger = new GoldenSnapshot.SilentLogger();
        double devBalMs = TimeDeveloperScanWithMode(fixture, devTierClassifier, silentLogger, SpaceGuard.Core.Services.ScanResourceMode.Balanced, detector);
        double devBgMs = TimeDeveloperScanWithMode(fixture, devTierClassifier, silentLogger, SpaceGuard.Core.Services.ScanResourceMode.Background, detector);
        sb.AppendLine($"7. **`DeveloperScanner` Mode Comparison (`dev-projects`):** Balanced=`{devBalMs:F1} ms`, Background (BelowNormal CPU + Background I/O)=`{devBgMs:F1} ms`.");

        return sb.ToString();
    }

    private static double TimeDeveloperScanWithMode(
        FixtureLayout fixture,
        TierClassifier classifier,
        SpaceGuard.Core.Abstractions.ILoggerService logger,
        SpaceGuard.Core.Services.ScanResourceMode mode,
        IDriveTypeDetector detector)
    {
        string tmpCache = Path.Combine(Path.GetTempPath(), $"sg-mode-dev-{Guid.NewGuid():N}.json");
        try
        {
            var sched = new ScanScheduler(mode, detector);
            var scanner = new DeveloperScanner(classifier, logger, new DeveloperScannerOptions
            {
                SearchRoots = new[] { fixture.DevProjectsRoot },
                IncludeDefaultGlobalCaches = false,
                CacheFilePath = tmpCache
            }, sched);

            var sw = Stopwatch.StartNew();
            RunAsync(async () =>
            {
                await foreach (CleanupItem _ in scanner.ScanAsync(new ScanRequest
                {
                    TargetRoots = new[] { fixture.DevProjectsRoot },
                    IncludeProtectedItems = false,
                    ForceRefresh = true
                })) { }
            });
            sw.Stop();
            return sw.Elapsed.TotalMilliseconds;
        }
        finally
        {
            try { if (File.Exists(tmpCache)) File.Delete(tmpCache); } catch { }
        }
    }

    private static (long Bytes, int Files, int Dirs) MeasureWithFileSystemEnumerable(string root)
    {
        long bytes = 0;
        int files = 0;
        int dirs = 0;
        var options = new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true,
            RecurseSubdirectories = true,
            ReturnSpecialDirectories = false
        };

        var enumerable = new FileSystemEnumerable<long>(
            root,
            (ref FileSystemEntry entry) =>
            {
                if (SafeFileEnumerator.IsReparseOrPlaceholder(entry.Attributes))
                    return -1L;

                if (entry.IsDirectory)
                {
                    Interlocked.Increment(ref dirs);
                    return -1L;
                }

                Interlocked.Increment(ref files);
                return Math.Max(0L, entry.Length);
            },
            options)
        {
            ShouldRecursePredicate = (ref FileSystemEntry entry) =>
                !SafeFileEnumerator.IsReparseOrPlaceholder(entry.Attributes)
        };

        foreach (long len in enumerable)
        {
            if (len >= 0)
                bytes += len;
        }

        return (bytes, files, dirs + 1);
    }

    private static TierClassifier CreateFixtureTierClassifier(FixtureLayout fixture) =>
        new(
            new PathGuard(new WindowsPathSystem()),
            new TierClassifierOptions
            {
                UserTempDirectory = Path.Combine(fixture.CategoriesRoot, "Temp"),
                LocalAppDataDirectory = Path.Combine(fixture.Root, "_isolated_localappdata")
            });

    private static void RunAsync(Func<Task> fn) => Task.Run(fn).GetAwaiter().GetResult();

    public static string FormatBytes(long bytes) => StorageMetrics.FormatBytes(bytes);

    private sealed class SyncProgress<T> : IProgress<T>
    {
        private readonly Action<T> _callback;
        public SyncProgress(Action<T> callback) => _callback = callback;
        public void Report(T value) => _callback(value);
    }

    private sealed class SyntheticBurstScanner : IScanner
    {
        private readonly int _totalItems;
        private readonly string _basePath;
        public int EmittedCount { get; private set; }
        public long EmittedBytes { get; private set; }

        public SyntheticBurstScanner(int totalItems, string basePath)
        {
            _totalItems = totalItems;
            _basePath = basePath;
        }

        public string Id => "perf-synthetic";
        public string Name => "Synthetic UI Benchmark";
        public string Subtitle => "Streaming latency probe";
        public string Description => "Streams synthetic cleanup items for UI stall measurement.";
        public string EstimatedDuration => "~2 sec";
        public ScanRiskBadge RiskBadge => ScanRiskBadge.Low;
        public bool ShowWindowsSafetyBanner => false;
        public bool RequiresRootSelection => false;

        public async IAsyncEnumerable<CleanupItem> ScanAsync(
            ScanRequest request,
            IProgress<ScanProgress>? progress = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            string[] categories = { "Temporary files", "Browser caches", "Developer projects", "Global caches", "Installers", "Logs" };
            var fixedTime = new DateTime(2025, 6, 15, 12, 0, 0, DateTimeKind.Utc);

            for (int i = 0; i < _totalItems; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string cat = categories[i % categories.Length];
                long size = 50_000L + (i * 1024L);
                EmittedCount++;
                EmittedBytes += size;

                yield return new CleanupItem
                {
                    Id = $"syn-{i}",
                    Name = $"item-{i:0000}.tmp",
                    Path = Path.Combine(_basePath, cat, $"item-{i:0000}.tmp"),
                    SizeBytes = size,
                    IsDirectory = false,
                    Category = cat,
                    Tier = i % 5 == 0 ? SafetyTier.Caution : SafetyTier.Safe,
                    Reason = "Synthetic benchmark item",
                    LastModifiedUtc = fixedTime,
                    FileCount = 1
                };

                if (i % 15 == 14)
                {
                    progress?.Report(new ScanProgress
                    {
                        StatusText = $"Streaming item {i + 1}/{_totalItems}…",
                        FoldersChecked = i / 5,
                        ItemsFound = EmittedCount,
                        BytesFound = EmittedBytes,
                        PercentComplete = (i + 1) * 100.0 / _totalItems
                    });
                    await Task.Delay(12, cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }
}
