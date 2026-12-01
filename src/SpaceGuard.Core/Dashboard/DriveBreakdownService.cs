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
    private readonly int _maxParallelism;

    public DriveBreakdownService(
        DashboardCategoryClassifier? classifier = null,
        DashboardCacheStore? cacheStore = null,
        ILoggerService? logger = null)
    {
        _classifier = classifier ?? new DashboardCategoryClassifier();
        _cacheStore = cacheStore ?? new DashboardCacheStore();
        _logger = logger ?? new NullLogger();
        _maxParallelism = Math.Clamp(Environment.ProcessorCount, 2, 6);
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
        CancellationToken cancellationToken = default)
    {
        string normalizedRoot = Path.GetPathRoot(driveRoot) ?? driveRoot;
        if (!normalizedRoot.EndsWith('\\'))
            normalizedRoot += "\\";

        return await Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            var driveInfo = new DriveInfo(normalizedRoot);
            long totalBytes = driveInfo.IsReady ? Math.Max(0, driveInfo.TotalSize) : 0;
            long freeBytes = driveInfo.IsReady ? Math.Max(0, driveInfo.AvailableFreeSpace) : 0;
            long usedBytes = Math.Max(0, totalBytes - freeBytes);
            string label = driveInfo.IsReady ? driveInfo.VolumeLabel : string.Empty;

            progress?.Report($"Reading MFT index for {normalizedRoot}…");
            IReadOnlyList<string>? mftDirs = NtfsMftDirectoryIndex.TryEnumerateDirectories(normalizedRoot, cancellationToken);

            string method;
            ThreadLocal<ThreadLocalAccumulator> tls = new(() => new ThreadLocalAccumulator(), trackAllValues: true);
            int processedDirs = 0;

            if (mftDirs is { Count: > 0 })
            {
                method = "NTFS MFT";
                progress?.Report($"Scanning {mftDirs.Count:N0} NTFS directories on {normalizedRoot}…");

                Parallel.ForEach(
                    mftDirs,
                    new ParallelOptions { MaxDegreeOfParallelism = _maxParallelism, CancellationToken = cancellationToken },
                    dir =>
                    {
                        ScanImmediateFiles(dir, tls.Value!);
                        int count = Interlocked.Increment(ref processedDirs);
                        if (count % 4000 == 0)
                            progress?.Report($"Analyzing {normalizedRoot} ({count:N0} / {mftDirs.Count:N0} folders)…");
                    });
            }
            else
            {
                method = "Parallel Enumeration";
                progress?.Report($"Enumerating {normalizedRoot} (fallback mode)…");
                EnumerateParallelFallback(normalizedRoot, tls, ref processedDirs, progress, cancellationToken);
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
                tls.Values);

            tls.Dispose();
            _cacheStore.Save(snapshot);
            _logger.LogInfo($"Dashboard breakdown for {normalizedRoot} finished via {method} in {sw.ElapsedMilliseconds} ms.");
            return snapshot;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<DriveBreakdownSnapshot> ScanDirectoryAsSyntheticDriveAsync(
        string rootPath,
        long syntheticTotalBytes,
        CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            using var tls = new ThreadLocal<ThreadLocalAccumulator>(() => new ThreadLocalAccumulator(), trackAllValues: true);
            int processedDirs = 0;

            EnumerateParallelFallback(rootPath, tls, ref processedDirs, progress: null, cancellationToken);
            sw.Stop();

            long observedBytes = tls.Values.Sum(a => a.Categories.Values.Sum(c => c.Bytes));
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
                tls.Values);

            _cacheStore.Save(snapshot);
            return snapshot;
        }, cancellationToken).ConfigureAwait(false);
    }

    private void EnumerateParallelFallback(
        string rootPath,
        ThreadLocal<ThreadLocalAccumulator> tls,
        ref int processedDirs,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(rootPath))
            return;

        // Seed level-1 directories for bounded-parallel workers.
        var rootSubdirs = new List<string>();
        ScanDirectoryEntries(rootPath, tls.Value!, subdirsOut: rootSubdirs);
        Interlocked.Increment(ref processedDirs);

        int count = 0;
        Parallel.ForEach(
            rootSubdirs,
            new ParallelOptions { MaxDegreeOfParallelism = _maxParallelism, CancellationToken = cancellationToken },
            topDir =>
            {
                var stack = new Stack<string>();
                stack.Push(topDir);
                ThreadLocalAccumulator acc = tls.Value!;

                while (stack.Count > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string current = stack.Pop();
                    var children = new List<string>();
                    ScanDirectoryEntries(current, acc, children);

                    foreach (string child in children)
                        stack.Push(child);

                    int localCount = Interlocked.Increment(ref count);
                    if (localCount % 2000 == 0)
                        progress?.Report($"Scanning {rootPath} ({localCount:N0} folders checked)…");
                }
            });

        Interlocked.Add(ref processedDirs, count);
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
