using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SpaceGuard.Core.Abstractions;
using SpaceGuard.Core.Common;
using SpaceGuard.Core.Scanning;

namespace SpaceGuard.Core.Dashboard;

/// <summary>
/// Computes per-drive storage breakdown across the 10 dashboard categories.
/// Uses NTFS MFT directory indexing when available (elevated), with parallel Win32 enumeration fallback.
/// </summary>
public sealed class DriveBreakdownService
{
    private const int RecallOnDataAccessAttribute = 0x00400000;
    private const int RecallOnOpenAttribute = 0x00040000;
    private const int TopPathsPerCategory = 25;

    private sealed class CategoryAccumulator
    {
        public long Bytes;
        public long Files;
        public readonly Dictionary<string, long> FolderBytes = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class ThreadLocalAccumulator
    {
        public readonly Dictionary<string, CategoryAccumulator> Categories = new(StringComparer.OrdinalIgnoreCase);
        public long SafeReclaimableBytes;
    }

    private readonly DashboardCategoryClassifier _classifier;
    private readonly DashboardCacheStore _cacheStore;
    private readonly ILoggerService _logger;
    private readonly ScanScheduler _scheduler;

    public DriveBreakdownService(
        DashboardCategoryClassifier? classifier = null,
        DashboardCacheStore? cacheStore = null,
        ILoggerService? logger = null,
        ScanScheduler? scheduler = null)
    {
        _classifier = classifier ?? new DashboardCategoryClassifier();
        _cacheStore = cacheStore ?? new DashboardCacheStore();
        _logger = logger ?? new NullLogger();
        _scheduler = scheduler ?? ScanScheduler.Default;
    }

    public IReadOnlyList<DriveInfoSummary> GetFixedDrives()
    {
        var drives = new List<DriveInfoSummary>();
        foreach (DriveInfo drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady || drive.DriveType != DriveType.Fixed)
                    continue;

                long total = Math.Max(0, drive.TotalSize);
                long free = Math.Max(0, drive.AvailableFreeSpace);
                long used = Math.Max(0, total - free);
                double usedPct = StorageMetrics.ComputePercent(used, total);
                double freePct = Math.Max(0, 100.0 - usedPct);

                drives.Add(new DriveInfoSummary(
                    drive.RootDirectory.FullName,
                    drive.VolumeLabel,
                    total,
                    used,
                    free,
                    usedPct,
                    freePct));
            }
            catch
            {
                // Ignore unready drives.
            }
        }
        return drives;
    }

    public DriveBreakdownSnapshot? LoadCached(string driveRoot) =>
        _cacheStore.Load(driveRoot);

    public async Task<DriveBreakdownSnapshot> ScanDriveAsync(
        string driveRoot,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default,
        ScanPriority priority = ScanPriority.Background)
    {
        string normalizedRoot = Path.GetPathRoot(driveRoot) ?? driveRoot;
        if (!normalizedRoot.EndsWith('\\'))
            normalizedRoot += "\\";

        var sw = Stopwatch.StartNew();
        var driveInfo = new DriveInfo(normalizedRoot);
        long totalBytes = driveInfo.IsReady ? Math.Max(0, driveInfo.TotalSize) : 0;
        long freeBytes = driveInfo.IsReady ? Math.Max(0, driveInfo.AvailableFreeSpace) : 0;
        long usedBytes = Math.Max(0, totalBytes - freeBytes);
        string label = driveInfo.IsReady ? driveInfo.VolumeLabel : string.Empty;

        progress?.Report($"Reading MFT index for {normalizedRoot}…");
        IReadOnlyList<string>? mftDirs = await _scheduler.RunWorkItemAsync(
            normalizedRoot,
            priority,
            () => NtfsMftDirectoryIndex.TryEnumerateDirectories(normalizedRoot, cancellationToken),
            cancellationToken).ConfigureAwait(false);

        string method;
        var accumulators = new ConcurrentBag<ThreadLocalAccumulator>();
        int processedDirs = 0;

        if (mftDirs is { Count: > 0 })
        {
            method = "NTFS MFT";
            progress?.Report($"Scanning {mftDirs.Count:N0} NTFS directories on {normalizedRoot}…");

            const int mftBatchSize = 256;
            var batchQueue = new ConcurrentQueue<ArraySegment<string>>();
            string[] mftArray = mftDirs as string[] ?? mftDirs.ToArray();
            for (int i = 0; i < mftArray.Length; i += mftBatchSize)
            {
                int count = Math.Min(mftBatchSize, mftArray.Length - i);
                batchQueue.Enqueue(new ArraySegment<string>(mftArray, i, count));
            }

            int workerCount = _scheduler.GetConcurrencyLimit(normalizedRoot, priority);
            var workerTasks = Enumerable.Range(0, workerCount).Select(async _ =>
            {
                var acc = new ThreadLocalAccumulator();
                accumulators.Add(acc);

                while (batchQueue.TryDequeue(out ArraySegment<string> batch))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await _scheduler.RunWorkItemAsync(normalizedRoot, priority, () =>
                    {
                        for (int idx = 0; idx < batch.Count; idx++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            ScanImmediateFiles(batch[idx], acc);
                            int count = Interlocked.Increment(ref processedDirs);
                            if (count % 4000 == 0)
                                progress?.Report($"Analyzing {normalizedRoot} ({count:N0} / {mftArray.Length:N0} folders)…");
                        }
                    }, cancellationToken).ConfigureAwait(false);
                }
            }).ToArray();

            await Task.WhenAll(workerTasks).ConfigureAwait(false);
        }
        else
        {
            method = "Parallel Enumeration";
            progress?.Report($"Enumerating {normalizedRoot} (fallback mode)…");
            await EnumerateParallelFallbackAsync(
                normalizedRoot,
                priority,
                accumulators,
                reportProgress: count => progress?.Report($"Scanning {normalizedRoot} ({count:N0} folders checked)…"),
                cancellationToken).ConfigureAwait(false);
        }

        sw.Stop();
        DriveBreakdownSnapshot snapshot = BuildSnapshot(
            normalizedRoot,
            label,
            totalBytes,
            usedBytes,
            freeBytes,
            method,
            sw.ElapsedMilliseconds,
            accumulators.ToArray());

        _cacheStore.Save(snapshot);
        _logger.LogInfo($"Dashboard breakdown for {normalizedRoot} finished via {method} in {sw.ElapsedMilliseconds} ms.");
        return snapshot;
    }

    public async Task<DriveBreakdownSnapshot> ScanDirectoryAsSyntheticDriveAsync(
        string rootPath,
        long syntheticTotalBytes,
        CancellationToken cancellationToken = default,
        ScanPriority priority = ScanPriority.User)
    {
        var sw = Stopwatch.StartNew();
        var accumulators = new ConcurrentBag<ThreadLocalAccumulator>();

        await EnumerateParallelFallbackAsync(
            rootPath,
            priority,
            accumulators,
            reportProgress: null,
            cancellationToken).ConfigureAwait(false);

        sw.Stop();

        ThreadLocalAccumulator[] collected = accumulators.ToArray();
        long observedBytes = collected.Sum(a => a.Categories.Values.Sum(c => c.Bytes));
        long total = Math.Max(syntheticTotalBytes, observedBytes);
        long used = observedBytes;
        long free = Math.Max(0, total - used);

        DriveBreakdownSnapshot snapshot = BuildSnapshot(
            rootPath,
            "Synthetic",
            total,
            used,
            free,
            "Parallel Enumeration",
            sw.ElapsedMilliseconds,
            collected);

        _cacheStore.Save(snapshot);
        return snapshot;
    }

    private async Task EnumerateParallelFallbackAsync(
        string rootPath,
        ScanPriority priority,
        ConcurrentBag<ThreadLocalAccumulator> accumulators,
        Action<int>? reportProgress,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(rootPath))
            return;

        var rootSubdirs = await _scheduler.RunWorkItemAsync(rootPath, priority, () =>
        {
            var acc = new ThreadLocalAccumulator();
            accumulators.Add(acc);
            var subdirs = new List<string>();
            ScanDirectoryEntries(rootPath, acc, subdirs);
            return subdirs;
        }, cancellationToken).ConfigureAwait(false);

        if (rootSubdirs.Count == 0)
            return;

        var workQueue = new ConcurrentQueue<string>(rootSubdirs);
        int processedCount = 1;
        int workerCount = _scheduler.GetConcurrencyLimit(rootPath, priority);
        const int maxDirsPerSlice = 128;

        var workerTasks = Enumerable.Range(0, workerCount).Select(async _ =>
        {
            var acc = new ThreadLocalAccumulator();
            accumulators.Add(acc);
            var localStack = new Stack<string>();
            var children = new List<string>(32);

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (localStack.Count == 0)
                {
                    if (!workQueue.TryDequeue(out string? nextDir))
                        break;
                    localStack.Push(nextDir);
                }

                await _scheduler.RunWorkItemAsync(rootPath, priority, () =>
                {
                    int sliceCount = 0;
                    while (localStack.Count > 0 && sliceCount < maxDirsPerSlice)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        string current = localStack.Pop();
                        children.Clear();
                        ScanDirectoryEntries(current, acc, children);
                        sliceCount++;

                        foreach (string child in children)
                            localStack.Push(child);

                        int totalDone = Interlocked.Increment(ref processedCount);
                        if (reportProgress != null && totalDone % 2000 == 0)
                            reportProgress(totalDone);
                    }

                    // Spill half of overflow to shared queue if other workers may be idle.
                    if (localStack.Count > 16 && workQueue.IsEmpty)
                    {
                        int spill = localStack.Count / 2;
                        for (int s = 0; s < spill; s++)
                            workQueue.Enqueue(localStack.Pop());
                    }
                }, cancellationToken).ConfigureAwait(false);
            }
        }).ToArray();

        await Task.WhenAll(workerTasks).ConfigureAwait(false);
    }

    private void ScanImmediateFiles(string directoryPath, ThreadLocalAccumulator acc) =>
        ScanDirectoryEntries(directoryPath, acc, subdirsOut: null);

    private void ScanDirectoryEntries(string directoryPath, ThreadLocalAccumulator acc, List<string>? subdirsOut)
    {
        string searchPattern = ToExtendedSearchPattern(directoryPath);
        IntPtr handle = NativeMethods.FindFirstFileExW(
            searchPattern,
            NativeMethods.FINDEX_INFO_LEVELS.FindExInfoBasic,
            out NativeMethods.WIN32_FIND_DATAW data,
            NativeMethods.FINDEX_SEARCH_OPS.FindExSearchNameMatch,
            IntPtr.Zero,
            NativeMethods.FIND_FIRST_EX_LARGE_FETCH);

        if (handle == NativeMethods.INVALID_HANDLE_VALUE || handle == IntPtr.Zero)
            return;

        try
        {
            do
            {
                string name = data.cFileName;
                if (string.IsNullOrEmpty(name) || name == "." || name == "..")
                    continue;

                uint attrs = data.dwFileAttributes;
                if (IsReparseOrPlaceholder(attrs))
                    continue;

                bool isDir = (attrs & (uint)FileAttributes.Directory) != 0;
                if (isDir)
                {
                    subdirsOut?.Add(CombinePreservingRoot(directoryPath, name));
                    continue;
                }

                long fileSize = ((long)data.nFileSizeHigh << 32) | data.nFileSizeLow;
                if (fileSize < 0) fileSize = 0;

                string fullPath = CombinePreservingRoot(directoryPath, name);
                DashboardFileClassification classification = _classifier.ClassifyFile(fullPath, name);

                if (!acc.Categories.TryGetValue(classification.Category, out CategoryAccumulator? cat))
                {
                    cat = new CategoryAccumulator();
                    acc.Categories[classification.Category] = cat;
                }

                cat.Bytes = StorageMetrics.AddSaturated(cat.Bytes, fileSize);
                cat.Files++;

                if (classification.IsSafeReclaimable)
                    acc.SafeReclaimableBytes = StorageMetrics.AddSaturated(acc.SafeReclaimableBytes, fileSize);

                if (fileSize > 0)
                {
                    cat.FolderBytes.TryGetValue(directoryPath, out long existing);
                    cat.FolderBytes[directoryPath] = StorageMetrics.AddSaturated(existing, fileSize);
                }
            }
            while (NativeMethods.FindNextFileW(handle, out data));
        }
        finally
        {
            NativeMethods.FindClose(handle);
        }
    }

    private static DriveBreakdownSnapshot BuildSnapshot(
        string driveRoot,
        string driveLabel,
        long totalBytes,
        long usedBytes,
        long freeBytes,
        string method,
        long durationMs,
        IList<ThreadLocalAccumulator> threadAccumulators)
    {
        var merged = new Dictionary<string, CategoryAccumulator>(StringComparer.OrdinalIgnoreCase);
        foreach (string catName in DashboardCategories.Ordered)
            merged[catName] = new CategoryAccumulator();

        long safeReclaimable = 0;

        foreach (ThreadLocalAccumulator tl in threadAccumulators)
        {
            safeReclaimable = StorageMetrics.AddSaturated(safeReclaimable, tl.SafeReclaimableBytes);

            foreach (var (catName, acc) in tl.Categories)
            {
                if (!merged.TryGetValue(catName, out CategoryAccumulator? target))
                {
                    target = new CategoryAccumulator();
                    merged[catName] = target;
                }

                target.Bytes = StorageMetrics.AddSaturated(target.Bytes, acc.Bytes);
                target.Files += acc.Files;

                foreach (var (folder, bytes) in acc.FolderBytes)
                {
                    target.FolderBytes.TryGetValue(folder, out long cur);
                    target.FolderBytes[folder] = StorageMetrics.AddSaturated(cur, bytes);
                }
            }
        }

        long measuredUsedTotal = merged.Values.Sum(c => c.Bytes);
        long denomUsed = usedBytes > 0 ? usedBytes : Math.Max(1, measuredUsedTotal);

        var categoryEntries = merged
            .Select(kvp =>
            {
                var topPaths = kvp.Value.FolderBytes
                    .OrderByDescending(f => f.Value)
                    .Take(TopPathsPerCategory)
                    .Select(f => new DashboardTopPath(f.Key, f.Value, IsDirectory: true))
                    .ToArray();

                return new DashboardCategoryEntry(
                    kvp.Key,
                    kvp.Value.Bytes,
                    kvp.Value.Files,
                    StorageMetrics.ComputePercent(kvp.Value.Bytes, Math.Max(1, measuredUsedTotal)),
                    totalBytes > 0 ? StorageMetrics.ComputePercent(kvp.Value.Bytes, totalBytes) : 0,
                    topPaths);
            })
            .OrderByDescending(c => c.SizeBytes)
            .ThenBy(c => c.Category, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        double usedPct = StorageMetrics.ComputePercent(usedBytes, totalBytes);
        double freePct = totalBytes > 0 ? Math.Max(0, 100.0 - usedPct) : 0;

        return new DriveBreakdownSnapshot(
            driveRoot,
            driveLabel,
            totalBytes,
            usedBytes,
            freeBytes,
            usedPct,
            freePct,
            safeReclaimable,
            DateTime.UtcNow,
            method,
            durationMs,
            categoryEntries);
    }

    private static bool IsReparseOrPlaceholder(uint attrs) =>
        (attrs & (uint)FileAttributes.ReparsePoint) != 0 ||
        (attrs & (uint)FileAttributes.Offline) != 0 ||
        (attrs & RecallOnDataAccessAttribute) != 0 ||
        (attrs & RecallOnOpenAttribute) != 0;

    private static string ToExtendedSearchPattern(string directoryPath)
    {
        string clean = directoryPath.TrimEnd('\\');
        if (clean.Length == 2 && clean[1] == ':')
            clean += "\\";

        string prefix = clean.StartsWith(@"\\?\", StringComparison.Ordinal)
            ? clean
            : @"\\?\" + clean;

        return prefix.EndsWith('\\') ? prefix + "*" : prefix + "\\*";
    }

    private static string CombinePreservingRoot(string directoryPath, string name) =>
        directoryPath.EndsWith('\\') ? directoryPath + name : directoryPath + "\\" + name;

    private sealed class NullLogger : ILoggerService
    {
        public string LogFilePath => string.Empty;
        public event Action<string>? OnLogMessage { add { } remove { } }
        public void LogInfo(string message) { }
        public void LogWarning(string message) { }
        public void LogError(string message, Exception? ex = null) { }
        public void LogAudit(string action, string target, string result, string details) { }
    }
}
