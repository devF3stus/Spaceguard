using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using SpaceGuard.Core.Abstractions;
using SpaceGuard.Core.Safety;

namespace SpaceGuard.Core.Scanning;

public sealed class TempFilesScannerOptions
{
    public string UserTempDirectory { get; init; } = Path.GetTempPath();
    public string WindowsDirectory { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    public string LocalAppDataDirectory { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    public string RoamingAppDataDirectory { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    public string ProgramDataDirectory { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
}

/// <summary>
/// Medium scan explorer: scans user temp, Windows temp, browser caches, thumbnail caches,
/// crash dumps/WER logs, and Windows Update downloads, streaming drillable <see cref="CleanupItem"/>s.
/// </summary>
public sealed class TempFilesScanner : IScanner
{
    private static readonly string[] ChromiumCacheLeafNames =
    {
        "Cache",
        "Code Cache",
        "GPUCache",
        "GrShaderCache",
        "ShaderCache"
    };

    private sealed record ScanTarget(string Category, string DisplayName, string Path, bool IsContainerOnly, bool IsBrowserCache = false);

    private readonly TierClassifier _classifier;
    private readonly ILoggerService _logger;
    private readonly TempFilesScannerOptions _options;
    private readonly ScanScheduler _scheduler;

    public TempFilesScanner(
        TierClassifier classifier,
        ILoggerService logger,
        TempFilesScannerOptions? options = null,
        ScanScheduler? scheduler = null)
    {
        _classifier = classifier ?? throw new ArgumentNullException(nameof(classifier));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _options = options ?? new TempFilesScannerOptions();
        _scheduler = scheduler ?? ScanScheduler.Default;
    }

    public string Id => "temp-files";
    public string Name => "Temporary files";
    public string Subtitle => "Medium cleanup · User temp, Windows temp, browser caches, thumbnails, crash dumps & logs";
    public string Description => "Explore and selectively clean user temporary files, Windows temp, browser caches, thumbnail caches, crash dumps, and Windows Update download caches.";
    public string EstimatedDuration => "~5–15 sec";
    public ScanRiskBadge RiskBadge => ScanRiskBadge.Low;
    public bool ShowWindowsSafetyBanner => false;
    public bool RequiresRootSelection => false;

    public async IAsyncEnumerable<CleanupItem> ScanAsync(
        ScanRequest request,
        IProgress<ScanProgress>? progress = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        using IDisposable userScope = _scheduler.BeginUserScanScope();

        var targets = BuildTargets();
        int totalTargets = Math.Max(1, targets.Count);
        int foldersChecked = 0;
        int itemsFound = 0;
        long bytesFound = 0;

        for (int i = 0; i < targets.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ScanTarget target = targets[i];

            progress?.Report(new ScanProgress
            {
                StatusText = $"Scanning {target.DisplayName}…",
                FoldersChecked = foldersChecked,
                ItemsFound = itemsFound,
                BytesFound = bytesFound,
                PercentComplete = StorageMetrics.ComputePercent(i, totalTargets)
            });

            CleanupItem? item = await _scheduler.RunWorkItemAsync(
                target.Path,
                ScanPriority.User,
                () => InspectContainerOrFolder(target, ref foldersChecked, cancellationToken),
                cancellationToken).ConfigureAwait(false);

            if (item != null)
            {
                itemsFound++;
                bytesFound = StorageMetrics.AddSaturated(bytesFound, StorageMetrics.SumEffectiveSize(item));
                yield return item;
            }
        }

        // Thumbnail & icon caches in Explorer folder (filtered by filename prefix).
        CleanupItem? thumbItem = await _scheduler.RunWorkItemAsync(
            _options.LocalAppDataDirectory,
            ScanPriority.User,
            () => InspectExplorerCaches(ref foldersChecked, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        if (thumbItem != null)
        {
            itemsFound++;
            bytesFound = StorageMetrics.AddSaturated(bytesFound, StorageMetrics.SumEffectiveSize(thumbItem));
            yield return thumbItem;
        }

        // Protected Windows system locations detected near cleanup targets (never selectable).
        if (request.IncludeProtectedItems)
        {
            foreach (CleanupItem protectedItem in BuildProtectedVisibilityItems())
            {
                cancellationToken.ThrowIfCancellationRequested();
                itemsFound++;
                yield return protectedItem;
            }
        }

        progress?.Report(new ScanProgress
        {
            StatusText = "Temporary files scan complete.",
            FoldersChecked = foldersChecked,
            ItemsFound = itemsFound,
            BytesFound = bytesFound,
            PercentComplete = 100
        });
    }

    private List<ScanTarget> BuildTargets()
    {
        var targets = new List<ScanTarget>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string category, string name, string? path, bool containerOnly, bool isBrowser = false)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;

            string full;
            try { full = Path.GetFullPath(path).TrimEnd('\\'); }
            catch { return; }

            if (!Directory.Exists(full) || SafeFileEnumerator.IsReparseOrPlaceholder(File.GetAttributes(full)))
                return;

            if (seenPaths.Add(full))
                targets.Add(new ScanTarget(category, name, full, containerOnly, isBrowser));
        }

        string userTemp = _options.UserTempDirectory;
        string localTemp = CombineSafe(_options.LocalAppDataDirectory, "Temp");
        string winTemp = CombineSafe(_options.WindowsDirectory, "Temp");
        string wuDownload = CombineSafe(_options.WindowsDirectory, "SoftwareDistribution", "Download");

        Add("Temporary files", "Your temporary files", userTemp, containerOnly: true);
        if (!string.Equals(Normalize(userTemp), Normalize(localTemp), StringComparison.OrdinalIgnoreCase))
            Add("Temporary files", "Local temporary files", localTemp, containerOnly: true);
        Add("Temporary files", "Windows temporary files", winTemp, containerOnly: true);

        AddChromiumBrowserTargets(Add, "Google Chrome", CombineSafe(_options.LocalAppDataDirectory, "Google", "Chrome", "User Data"));
        AddChromiumBrowserTargets(Add, "Microsoft Edge", CombineSafe(_options.LocalAppDataDirectory, "Microsoft", "Edge", "User Data"));
        AddChromiumBrowserTargets(Add, "Brave", CombineSafe(_options.LocalAppDataDirectory, "BraveSoftware", "Brave-Browser", "User Data"));

        string ffProfiles = CombineSafe(_options.RoamingAppDataDirectory, "Mozilla", "Firefox", "Profiles");
        if (!string.IsNullOrEmpty(ffProfiles) && Directory.Exists(ffProfiles))
        {
            foreach (FileSystemInfo entry in SafeFileEnumerator.EnumerateTopLevelSafe(ffProfiles))
            {
                if (entry is DirectoryInfo profileDir)
                {
                    Add("Browser caches", $"Firefox cache ({profileDir.Name})", Path.Combine(profileDir.FullName, "cache2"), containerOnly: false, isBrowser: true);
                }
            }
        }

        Add("Crash dumps & logs", "Application crash dumps", CombineSafe(_options.LocalAppDataDirectory, "CrashDumps"), containerOnly: true);
        Add("Crash dumps & logs", "Windows error reports (archive)", CombineSafe(_options.LocalAppDataDirectory, "Microsoft", "Windows", "WER", "ReportArchive"), containerOnly: true);
        Add("Crash dumps & logs", "Windows error reports (queue)", CombineSafe(_options.LocalAppDataDirectory, "Microsoft", "Windows", "WER", "ReportQueue"), containerOnly: true);

        Add("Windows cleanup", "Windows Update download cache", wuDownload, containerOnly: true);

        return targets;
    }

    private static void AddChromiumBrowserTargets(
        Action<string, string, string?, bool, bool> add,
        string browserName,
        string userDataRoot)
    {
        if (string.IsNullOrEmpty(userDataRoot) || !Directory.Exists(userDataRoot))
            return;

        foreach (FileSystemInfo entry in SafeFileEnumerator.EnumerateTopLevelSafe(userDataRoot))
        {
            if (entry is not DirectoryInfo profileDir)
                continue;

            foreach (string leaf in ChromiumCacheLeafNames)
            {
                string cacheDir = Path.Combine(profileDir.FullName, leaf);
                if (leaf == "Cache")
                {
                    string cacheData = Path.Combine(cacheDir, "Cache_Data");
                    if (Directory.Exists(cacheData))
                    {
                        add("Browser caches", $"{browserName} ({profileDir.Name} · Cache)", cacheData, false, true);
                        continue;
                    }
                }

                add("Browser caches", $"{browserName} ({profileDir.Name} · {leaf})", cacheDir, false, true);
            }
        }
    }

    private CleanupItem? InspectContainerOrFolder(ScanTarget target, ref int foldersChecked, CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyList<FileSystemInfo> topEntries = SafeFileEnumerator.EnumerateTopLevelSafe(target.Path);
            if (topEntries.Count == 0)
                return null;

            var children = new List<CleanupItem>();
            long totalSize = 0;
            int totalFiles = 0;
            DateTime latestUtc = DateTime.MinValue;

            foreach (FileSystemInfo entry in topEntries)
            {
                cancellationToken.ThrowIfCancellationRequested();

                long entryBytes = 0;
                int entryFiles = 1;
                DateTime modifiedUtc = entry.LastWriteTimeUtc;
                bool isDir = entry is DirectoryInfo;

                if (isDir)
                {
                    int localFolders = 0;
                    DirectoryStats stats = SafeFileEnumerator.MeasureDirectory(entry.FullName, cancellationToken, count => localFolders = count);
                    Interlocked.Add(ref foldersChecked, localFolders);

                    if (stats.FileCount == 0 && stats.SizeBytes == 0)
                    {
                        // Still include empty subdirectories if inside a user/Windows temp container?
                        // Skip empty folders with 0 bytes so results stay high-signal.
                        continue;
                    }

                    entryBytes = stats.SizeBytes;
                    entryFiles = stats.FileCount;
                    modifiedUtc = stats.LastModifiedUtc;
                }
                else if (entry is FileInfo file)
                {
                    entryBytes = Math.Max(0, file.Length);
                    Interlocked.Increment(ref foldersChecked);
                }

                TierClassification classification = _classifier.Classify(entry.FullName, new ClassificationContext(IsDirectory: isDir));

                children.Add(new CleanupItem
                {
                    Id = CleanupItem.BuildId(target.Category, entry.FullName),
                    Name = entry.Name,
                    Path = entry.FullName,
                    SizeBytes = entryBytes,
                    IsDirectory = isDir,
                    Category = target.Category,
                    Tier = classification.Tier,
                    Reason = classification.Reason,
                    RiskNotes = classification.RiskNotes,
                    LastModifiedUtc = modifiedUtc,
                    FileCount = entryFiles
                });

                totalSize = StorageMetrics.AddSaturated(totalSize, entryBytes);
                totalFiles += entryFiles;
                if (modifiedUtc > latestUtc)
                    latestUtc = modifiedUtc;
            }

            if (children.Count == 0)
                return null;

            var sortedChildren = children
                .OrderByDescending(c => c.SizeBytes)
                .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            TierClassification parentClass = target.IsContainerOnly
                ? DeriveContainerClassification(sortedChildren)
                : _classifier.Classify(target.Path, new ClassificationContext(IsDirectory: true));

            return new CleanupItem
            {
                Id = CleanupItem.BuildId(target.Category, target.Path),
                Name = target.DisplayName,
                Path = target.Path,
                SizeBytes = totalSize,
                IsDirectory = true,
                IsContainerOnly = target.IsContainerOnly,
                Category = target.Category,
                Tier = parentClass.Tier,
                Reason = parentClass.Reason,
                RiskNotes = parentClass.RiskNotes,
                LastModifiedUtc = latestUtc == DateTime.MinValue ? DateTime.UtcNow : latestUtc,
                FileCount = totalFiles,
                Children = sortedChildren
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"Failed to inspect '{target.Path}': {ex.Message}");
            return null;
        }
    }

    private CleanupItem? InspectExplorerCaches(ref int foldersChecked, CancellationToken cancellationToken)
    {
        string explorerDir = CombineSafe(_options.LocalAppDataDirectory, "Microsoft", "Windows", "Explorer");
        if (string.IsNullOrEmpty(explorerDir) || !Directory.Exists(explorerDir))
            return null;

        Interlocked.Increment(ref foldersChecked);

        var children = new List<CleanupItem>();
        long totalBytes = 0;
        DateTime latestUtc = DateTime.MinValue;

        foreach (FileSystemInfo entry in SafeFileEnumerator.EnumerateTopLevelSafe(explorerDir))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry is not FileInfo file)
                continue;

            string name = file.Name;
            bool isCacheDb = (name.StartsWith("thumbcache_", StringComparison.OrdinalIgnoreCase) ||
                              name.StartsWith("iconcache_", StringComparison.OrdinalIgnoreCase)) &&
                             name.EndsWith(".db", StringComparison.OrdinalIgnoreCase);

            if (!isCacheDb)
                continue;

            long len = Math.Max(0, file.Length);
            if (len == 0)
                continue;

            TierClassification classification = _classifier.Classify(file.FullName, new ClassificationContext(IsDirectory: false));
            children.Add(new CleanupItem
            {
                Id = CleanupItem.BuildId("Thumbnails", file.FullName),
                Name = file.Name,
                Path = file.FullName,
                SizeBytes = len,
                IsDirectory = false,
                Category = "Thumbnails",
                Tier = classification.Tier,
                Reason = classification.Reason,
                LastModifiedUtc = file.LastWriteTimeUtc,
                FileCount = 1
            });

            totalBytes = StorageMetrics.AddSaturated(totalBytes, len);
            if (file.LastWriteTimeUtc > latestUtc)
                latestUtc = file.LastWriteTimeUtc;
        }

        if (children.Count == 0)
            return null;

        var sorted = children.OrderByDescending(c => c.SizeBytes).ToArray();
        return new CleanupItem
        {
            Id = CleanupItem.BuildId("Thumbnails", explorerDir),
            Name = "Windows thumbnail & icon cache",
            Path = explorerDir,
            SizeBytes = totalBytes,
            IsDirectory = true,
            IsContainerOnly = true,
            Category = "Thumbnails",
            Tier = SafetyTier.Safe,
            Reason = "Windows Explorer thumbnail and icon caches; regenerated automatically as needed.",
            LastModifiedUtc = latestUtc == DateTime.MinValue ? DateTime.UtcNow : latestUtc,
            FileCount = sorted.Length,
            Children = sorted
        };
    }

    private IEnumerable<CleanupItem> BuildProtectedVisibilityItems()
    {
        var candidates = new[]
        {
            ("Windows System32", CombineSafe(_options.WindowsDirectory, "System32")),
            ("Windows Component Store (WinSxS)", CombineSafe(_options.WindowsDirectory, "WinSxS")),
            ("Windows Logs", CombineSafe(_options.WindowsDirectory, "Logs")),
            ("System Error Reports (ProgramData\\Microsoft)", CombineSafe(_options.ProgramDataDirectory, "Microsoft", "Windows", "WER")),
            ("Delivery Optimization (ProgramData\\Microsoft)", CombineSafe(_options.ProgramDataDirectory, "Microsoft", "Windows", "DeliveryOptimization"))
        };

        foreach (var (name, path) in candidates)
        {
            if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
                continue;

            TierClassification classification = _classifier.Classify(path, new ClassificationContext(IsDirectory: true));
            if (classification.Tier != SafetyTier.Protected)
                continue;

            yield return new CleanupItem
            {
                Id = CleanupItem.BuildId("Protected Windows locations", path),
                Name = name,
                Path = path,
                SizeBytes = 0,
                IsDirectory = true,
                Category = "Protected Windows locations",
                Tier = SafetyTier.Protected,
                Reason = classification.Reason,
                LastModifiedUtc = Directory.GetLastWriteTimeUtc(path)
            };
        }
    }

    private static TierClassification DeriveContainerClassification(IReadOnlyList<CleanupItem> children)
    {
        if (children.All(c => c.Tier == SafetyTier.Safe))
            return new TierClassification(SafetyTier.Safe, children[0].Reason);

        var caution = children.FirstOrDefault(c => c.Tier == SafetyTier.Caution);
        if (caution != null)
            return new TierClassification(SafetyTier.Caution, caution.Reason, caution.RiskNotes);

        return new TierClassification(SafetyTier.Caution, "Review items inside this folder before removing.");
    }

    private static string CombineSafe(string root, params string[] parts)
    {
        if (string.IsNullOrWhiteSpace(root))
            return string.Empty;

        string path = root;
        foreach (string part in parts)
            path = Path.Combine(path, part);
        return path;
    }

    private static string Normalize(string path) =>
        string.IsNullOrWhiteSpace(path) ? string.Empty : path.Trim().Replace('/', '\\').TrimEnd('\\');
}
