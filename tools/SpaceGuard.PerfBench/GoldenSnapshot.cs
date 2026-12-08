using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SpaceGuard.Core.Abstractions;
using SpaceGuard.Core.Dashboard;
using SpaceGuard.Core.Safety;
using SpaceGuard.Core.Scanning;

namespace SpaceGuard.PerfBench;

public sealed record GoldenCategorySummary(string Category, long SizeBytes, long FileCount);

public sealed record GoldenDeveloperItem(string Name, string RelativePath, string Category, SafetyTier Tier, long SizeBytes, int FileCount, string[] ChildRelativePaths);

public sealed record GoldenDuplicateGroup(string Sha256, string Category, long WasteBytes, string KeeperRelativePath, string[] CopyRelativePaths);

public sealed record GoldenStorageItem(string Category, string RelativePath, long SizeBytes, int FileCount);

public sealed record GoldenSnapshot
{
    public required long DriveBreakdownSafeReclaimableBytes { get; init; }
    public required IReadOnlyList<GoldenCategorySummary> DriveBreakdownCategories { get; init; }
    public required IReadOnlyList<GoldenDeveloperItem> DeveloperItems { get; init; }
    public required IReadOnlyList<GoldenDuplicateGroup> DuplicateGroups { get; init; }
    public required IReadOnlyList<GoldenStorageItem> StorageItems { get; init; }
    public required long SafeEnumBytes { get; init; }
    public required int SafeEnumFiles { get; init; }
    public required int SafeEnumFolders { get; init; }

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static async Task<GoldenSnapshot> CaptureAsync(FixtureLayout fixture, CancellationToken ct = default)
    {
        var logger = new SilentLogger();
        var pathGuard = new PathGuard(new WindowsPathSystem());
        var classifier = new TierClassifier(
            pathGuard,
            new TierClassifierOptions
            {
                UserTempDirectory = Path.Combine(fixture.CategoriesRoot, "Temp"),
                LocalAppDataDirectory = Path.Combine(fixture.Root, "_isolated_localappdata")
            });

        // 1. DriveBreakdown on synthetic categories root
        string tempCacheDir = Path.Combine(Path.GetTempPath(), $"sg-golden-cache-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempCacheDir);
        try
        {
            var breakdownService = new DriveBreakdownService(
                new DashboardCategoryClassifier(new DashboardClassifierOptions
                {
                    UserTempDirectory = Path.Combine(fixture.CategoriesRoot, "Temp"),
                    LocalAppDataDirectory = Path.Combine(fixture.Root, "_isolated_localappdata"),
                    DownloadsDirectory = Path.Combine(fixture.CategoriesRoot, "Downloads")
                }),
                new DashboardCacheStore(tempCacheDir),
                logger);

            DriveBreakdownSnapshot breakdown = await breakdownService.ScanDirectoryAsSyntheticDriveAsync(fixture.CategoriesRoot, 100L * 1024 * 1024, ct);
            var catSummaries = breakdown.Categories
                .Select(c => new GoldenCategorySummary(c.Category, c.SizeBytes, c.FileCount))
                .OrderBy(c => c.Category, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            // 2. DeveloperScanner on dev-projects
            var devCache = Path.Combine(tempCacheDir, "dev-cache.json");
            var devScanner = new DeveloperScanner(classifier, logger, new DeveloperScannerOptions
            {
                SearchRoots = new[] { fixture.DevProjectsRoot },
                IncludeDefaultGlobalCaches = false,
                CacheFilePath = devCache
            });

            var devItems = new List<GoldenDeveloperItem>();
            await foreach (CleanupItem item in devScanner.ScanAsync(
                               new ScanRequest { TargetRoots = new[] { fixture.DevProjectsRoot }, IncludeProtectedItems = false, ForceRefresh = true },
                               null,
                               ct))
            {
                devItems.Add(new GoldenDeveloperItem(
                    item.Name,
                    Rel(fixture.Root, item.Path),
                    item.Category,
                    item.Tier,
                    item.SizeBytes,
                    item.FileCount,
                    item.Children.Select(c => Rel(fixture.Root, c.Path)).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray()));
            }
            devItems.Sort((a, b) => string.Compare(a.RelativePath, b.RelativePath, StringComparison.OrdinalIgnoreCase));

            // 3. DuplicateFileScanner on duplicates
            var dupScanner = new DuplicateFileScanner(classifier, logger);
            var dupGroups = new List<GoldenDuplicateGroup>();
            await foreach (CleanupItem item in dupScanner.ScanAsync(
                               new ScanRequest { TargetRoots = new[] { fixture.DuplicatesRoot }, IncludeProtectedItems = false },
                               null,
                               ct))
            {
                string sha = item.GroupKey ?? string.Empty;
                string keeper = item.Children.FirstOrDefault(c => c.IsRecommendedKeep)?.Path ?? item.Path;
                string[] copies = item.Children.Select(c => Rel(fixture.Root, c.Path)).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray();
                dupGroups.Add(new GoldenDuplicateGroup(sha, item.Category, item.SizeBytes, Rel(fixture.Root, keeper), copies));
            }
            dupGroups.Sort((a, b) => string.Compare(a.Sha256, b.Sha256, StringComparison.OrdinalIgnoreCase));

            // 4. StorageAnalyzerScanner on deep-tree
            var storageScanner = new StorageAnalyzerScanner(classifier, logger);
            var storageItems = new List<GoldenStorageItem>();
            await foreach (CleanupItem item in storageScanner.ScanAsync(
                               new ScanRequest { TargetRoots = new[] { fixture.DeepTreeRoot }, IncludeProtectedItems = false },
                               null,
                               ct))
            {
                storageItems.Add(new GoldenStorageItem(item.Category, Rel(fixture.Root, item.Path), item.SizeBytes, item.FileCount));
            }
            storageItems.Sort((a, b) =>
            {
                int cmp = string.Compare(a.Category, b.Category, StringComparison.OrdinalIgnoreCase);
                return cmp != 0 ? cmp : string.Compare(a.RelativePath, b.RelativePath, StringComparison.OrdinalIgnoreCase);
            });

            // 5. SafeFileEnumerator.MeasureDirectory on dev-projects
            DirectoryStats enumStats = SafeFileEnumerator.MeasureDirectory(fixture.DevProjectsRoot, ct);

            return new GoldenSnapshot
            {
                DriveBreakdownSafeReclaimableBytes = breakdown.SafeReclaimableBytes,
                DriveBreakdownCategories = catSummaries,
                DeveloperItems = devItems,
                DuplicateGroups = dupGroups,
                StorageItems = storageItems,
                SafeEnumBytes = enumStats.SizeBytes,
                SafeEnumFiles = enumStats.FileCount,
                SafeEnumFolders = enumStats.FolderCount
            };
        }
        finally
        {
            try { Directory.Delete(tempCacheDir, true); } catch { }
        }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
    }

    public static GoldenSnapshot Load(string path) =>
        JsonSerializer.Deserialize<GoldenSnapshot>(File.ReadAllText(path))
        ?? throw new InvalidOperationException($"Failed to deserialize golden snapshot from {path}.");

    public static IReadOnlyList<string> Compare(GoldenSnapshot expected, GoldenSnapshot actual)
    {
        var diffs = new List<string>();

        if (expected.DriveBreakdownSafeReclaimableBytes != actual.DriveBreakdownSafeReclaimableBytes)
            diffs.Add($"DriveBreakdownSafeReclaimableBytes: expected {expected.DriveBreakdownSafeReclaimableBytes}, actual {actual.DriveBreakdownSafeReclaimableBytes}");

        if (!expected.DriveBreakdownCategories.SequenceEqual(actual.DriveBreakdownCategories))
        {
            diffs.Add($"DriveBreakdownCategories mismatch (expected {expected.DriveBreakdownCategories.Count} cats, actual {actual.DriveBreakdownCategories.Count}):");
            foreach (var c in expected.DriveBreakdownCategories.Zip(actual.DriveBreakdownCategories))
            {
                if (!Equals(c.First, c.Second))
                    diffs.Add($"  expected={c.First} vs actual={c.Second}");
            }
        }

        if (expected.DeveloperItems.Count != actual.DeveloperItems.Count)
        {
            diffs.Add($"DeveloperItems.Count: expected {expected.DeveloperItems.Count}, actual {actual.DeveloperItems.Count}");
        }
        else
        {
            for (int i = 0; i < expected.DeveloperItems.Count; i++)
            {
                var e = expected.DeveloperItems[i];
                var a = actual.DeveloperItems[i];
                if (e.Name != a.Name || e.RelativePath != a.RelativePath || e.Category != a.Category ||
                    e.Tier != a.Tier || e.SizeBytes != a.SizeBytes || e.FileCount != a.FileCount ||
                    !e.ChildRelativePaths.SequenceEqual(a.ChildRelativePaths))
                {
                    diffs.Add($"DeveloperItems[{i}] mismatch: expected {e.RelativePath} ({e.SizeBytes}B, {e.FileCount}F) vs actual {a.RelativePath} ({a.SizeBytes}B, {a.FileCount}F)");
                    break;
                }
            }
        }

        if (expected.DuplicateGroups.Count != actual.DuplicateGroups.Count)
        {
            diffs.Add($"DuplicateGroups.Count: expected {expected.DuplicateGroups.Count}, actual {actual.DuplicateGroups.Count}");
        }
        else
        {
            for (int i = 0; i < expected.DuplicateGroups.Count; i++)
            {
                var e = expected.DuplicateGroups[i];
                var a = actual.DuplicateGroups[i];
                if (e.Sha256 != a.Sha256 || e.Category != a.Category || e.WasteBytes != a.WasteBytes ||
                    e.KeeperRelativePath != a.KeeperRelativePath || !e.CopyRelativePaths.SequenceEqual(a.CopyRelativePaths))
                {
                    diffs.Add($"DuplicateGroups[{i}] mismatch: expected {e.Sha256} vs actual {a.Sha256}");
                    break;
                }
            }
        }

        if (!expected.StorageItems.SequenceEqual(actual.StorageItems))
            diffs.Add($"StorageItems mismatch: expected {expected.StorageItems.Count} items, actual {actual.StorageItems.Count}");

        if (expected.SafeEnumBytes != actual.SafeEnumBytes ||
            expected.SafeEnumFiles != actual.SafeEnumFiles ||
            expected.SafeEnumFolders != actual.SafeEnumFolders)
        {
            diffs.Add($"SafeFileEnumerator mismatch: expected ({expected.SafeEnumBytes}B, {expected.SafeEnumFiles}F, {expected.SafeEnumFolders}D) vs actual ({actual.SafeEnumBytes}B, {actual.SafeEnumFiles}F, {actual.SafeEnumFolders}D)");
        }

        return diffs;
    }

    private static string Rel(string root, string fullPath) =>
        Path.GetRelativePath(root, fullPath).Replace('/', '\\');

    public sealed class SilentLogger : ILoggerService
    {
        public string LogFilePath => string.Empty;
        public event Action<string>? OnLogMessage { add { } remove { } }
        public void LogInfo(string message) { }
        public void LogWarning(string message) { }
        public void LogError(string message, Exception? ex = null) { }
        public void LogAudit(string action, string target, string result, string details) { }
    }
}
