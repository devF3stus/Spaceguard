using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SpaceGuard.Core.Dashboard;
using SpaceGuard.Core.Safety;
using SpaceGuard.Core.Scanning;
using SpaceGuard.Core.Services;

namespace SpaceGuard.Tests;

public sealed class PerfResultEqualityTests : IDisposable
{
    private readonly string _root;
    private readonly string _devRoot;
    private readonly string _catRoot;
    private readonly string _dupRoot;
    private readonly string _treeRoot;
    private readonly LoggerService _logger;
    private readonly TierClassifier _classifier;

    public PerfResultEqualityTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"SpaceGuard_Equality_{Guid.NewGuid():N}");
        _devRoot = Path.Combine(_root, "dev");
        _catRoot = Path.Combine(_root, "categories");
        _dupRoot = Path.Combine(_root, "duplicates");
        _treeRoot = Path.Combine(_root, "tree");
        Directory.CreateDirectory(_root);

        _logger = new LoggerService(Path.Combine(_root, "test.log"));
        _classifier = new TierClassifier(
            new PathGuard(new WindowsPathSystem()),
            new TierClassifierOptions
            {
                UserTempDirectory = Path.Combine(_root, "isolated-temp"),
                LocalAppDataDirectory = Path.Combine(_root, "isolated-localappdata")
            });

        BuildDeterministicFixture();
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private void BuildDeterministicFixture()
    {
        var rng = new Random(1337);
        var fixedUtc = new DateTime(2025, 6, 15, 12, 0, 0, DateTimeKind.Utc);

        // 1. Developer projects (2 Node, 1 .NET, 1 Python -> 4 projects)
        string node1 = Path.Combine(_devRoot, "node-a");
        WriteFile(Path.Combine(node1, "package.json"), 120, rng, fixedUtc);
        WriteFile(Path.Combine(node1, "package-lock.json"), 80, rng, fixedUtc);
        for (int i = 0; i < 40; i++)
            WriteFile(Path.Combine(node1, "node_modules", $"pkg{i % 4}", $"f{i}.js"), 1000, rng, fixedUtc);

        string node2 = Path.Combine(_devRoot, "node-nolock");
        WriteFile(Path.Combine(node2, "package.json"), 120, rng, fixedUtc);
        for (int i = 0; i < 20; i++)
            WriteFile(Path.Combine(node2, "node_modules", $"pkg{i % 2}", $"chunk{i}.js"), 500, rng, fixedUtc);

        string dotnet1 = Path.Combine(_devRoot, "dotnet-app");
        WriteFile(Path.Combine(dotnet1, "App.csproj"), 200, rng, fixedUtc);
        for (int i = 0; i < 25; i++)
        {
            WriteFile(Path.Combine(dotnet1, "bin", $"out{i}.dll"), 2000, rng, fixedUtc);
            WriteFile(Path.Combine(dotnet1, "obj", $"tmp{i}.obj"), 1000, rng, fixedUtc);
        }

        string py1 = Path.Combine(_devRoot, "py-svc");
        WriteFile(Path.Combine(py1, "pyproject.toml"), 150, rng, fixedUtc);
        for (int i = 0; i < 30; i++)
            WriteFile(Path.Combine(py1, ".venv", "Lib", $"mod{i}.py"), 800, rng, fixedUtc);

        // 2. Categorized files (~140 files)
        for (int i = 0; i < 20; i++) WriteFile(Path.Combine(_catRoot, "Photos", $"p{i}.jpg"), 1500, rng, fixedUtc);
        for (int i = 0; i < 15; i++) WriteFile(Path.Combine(_catRoot, "Videos", $"v{i}.mp4"), 4000, rng, fixedUtc);
        for (int i = 0; i < 15; i++) WriteFile(Path.Combine(_catRoot, "Audio", $"a{i}.mp3"), 2000, rng, fixedUtc);
        for (int i = 0; i < 20; i++) WriteFile(Path.Combine(_catRoot, "Documents", $"d{i}.pdf"), 1200, rng, fixedUtc);
        for (int i = 0; i < 10; i++) WriteFile(Path.Combine(_catRoot, "Downloads", $"setup{i}.exe"), 5000, rng, fixedUtc);
        for (int i = 0; i < 20; i++) WriteFile(Path.Combine(_catRoot, "Temp", $"t{i}.tmp"), 600, rng, fixedUtc);
        for (int i = 0; i < 15; i++) WriteFile(Path.Combine(_catRoot, "App", "node_modules", $"dep{i}.js"), 900, rng, fixedUtc);
        for (int i = 0; i < 15; i++) WriteFile(Path.Combine(_catRoot, "Misc", $"x{i}.dat"), 700, rng, fixedUtc);

        // 3. Duplicates: 5 exact groups (12 files waste + 5 keepers = 17), plus 4 partial collisions
        for (int g = 0; g < 5; g++)
        {
            byte[] payload = new byte[10_000 + g * 5000];
            rng.NextBytes(payload);
            int copies = g < 2 ? 4 : 3;
            bool photo = g == 0;
            string ext = photo ? ".png" : ".bin";
            for (int c = 0; c < copies; c++)
            {
                string p = Path.Combine(_dupRoot, $"c{c}", $"dup{g}{ext}");
                Directory.CreateDirectory(Path.GetDirectoryName(p)!);
                File.WriteAllBytes(p, payload);
                File.SetLastWriteTimeUtc(p, fixedUtc.AddMinutes(c));
            }
        }

        // 4. Deep nested tree (4 branches x 4 levels x 5 files = 80 files)
        for (int b = 0; b < 4; b++)
        {
            string cur = Path.Combine(_treeRoot, $"b{b}");
            for (int l = 0; l < 4; l++)
            {
                cur = Path.Combine(cur, $"l{l}");
                for (int f = 0; f < 5; f++)
                    WriteFile(Path.Combine(cur, $"leaf{f}.dat"), 1024 + b * 100 + l * 10, rng, fixedUtc);
            }
        }
    }

    [Fact]
    public async Task DriveBreakdown_ProducesExactCategoriesFileCountsAndReclaimableBytes()
    {
        var classifier = new DashboardCategoryClassifier(new DashboardClassifierOptions
        {
            UserTempDirectory = Path.Combine(_catRoot, "Temp"),
            LocalAppDataDirectory = Path.Combine(_root, "isolated-localappdata"),
            DownloadsDirectory = Path.Combine(_catRoot, "Downloads")
        });
        var cache = new DashboardCacheStore(Path.Combine(_root, "dash-cache"));
        var service = new DriveBreakdownService(classifier, cache, _logger);

        DriveBreakdownSnapshot snap = await service.ScanDirectoryAsSyntheticDriveAsync(_catRoot, 1_000_000);

        Dictionary<string, DashboardCategoryEntry> byCat = snap.Categories.ToDictionary(c => c.Category, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(20, byCat[DashboardCategories.Photos].FileCount);
        Assert.Equal(20L * 1500, byCat[DashboardCategories.Photos].SizeBytes);

        Assert.Equal(15, byCat[DashboardCategories.Videos].FileCount);
        Assert.Equal(15L * 4000, byCat[DashboardCategories.Videos].SizeBytes);

        Assert.Equal(15, byCat[DashboardCategories.Audio].FileCount);
        Assert.Equal(15L * 2000, byCat[DashboardCategories.Audio].SizeBytes);

        Assert.Equal(20, byCat[DashboardCategories.Documents].FileCount);
        Assert.Equal(20L * 1200, byCat[DashboardCategories.Documents].SizeBytes);

        Assert.Equal(10, byCat[DashboardCategories.DownloadsAndInstallers].FileCount);
        Assert.Equal(10L * 5000, byCat[DashboardCategories.DownloadsAndInstallers].SizeBytes);

        Assert.Equal(20, byCat[DashboardCategories.TempAndCaches].FileCount);
        Assert.Equal(20L * 600, byCat[DashboardCategories.TempAndCaches].SizeBytes);

        Assert.Equal(15, byCat[DashboardCategories.DeveloperFiles].FileCount);
        Assert.Equal(15L * 900, byCat[DashboardCategories.DeveloperFiles].SizeBytes);

        Assert.Equal(15, byCat[DashboardCategories.Other].FileCount);
        Assert.Equal(15L * 700, byCat[DashboardCategories.Other].SizeBytes);

        long expectedSafeReclaimable = (20L * 600) + (15L * 900);
        Assert.Equal(expectedSafeReclaimable, snap.SafeReclaimableBytes);
    }

    [Fact]
    public async Task DeveloperScanner_ProducesExactProjectsArtifactsBytesAndLockfileSignals()
    {
        var scanner = new DeveloperScanner(_classifier, _logger, new DeveloperScannerOptions
        {
            SearchRoots = new[] { _devRoot },
            IncludeDefaultGlobalCaches = false,
            CacheFilePath = Path.Combine(_root, "dev-cache.json")
        });

        var items = new List<CleanupItem>();
        await foreach (CleanupItem item in scanner.ScanAsync(new ScanRequest
        {
            TargetRoots = new[] { _devRoot },
            IncludeProtectedItems = false,
            ForceRefresh = true
        }))
        {
            items.Add(item);
        }

        Assert.Equal(4, items.Count);
        long totalBytes = items.Sum(i => i.SizeBytes);
        long expectedBytes = (40L * 1000) + (20L * 500) + (25L * 2000) + (25L * 1000) + (30L * 800);
        Assert.Equal(expectedBytes, totalBytes);
        Assert.Equal(40 + 20 + 25 + 25 + 30, items.Sum(i => i.FileCount));

        CleanupItem noLock = items.Single(i => i.Owner == "node-nolock");
        Assert.Equal(SafetyTier.Safe, noLock.Tier);
        Assert.False(noLock.HasLockfile);
        Assert.Contains("No lockfile", noLock.RiskNotes ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DuplicateFileScanner_ProducesExactGroupsKeepersAndWasteBytes()
    {
        var scanner = new DuplicateFileScanner(_classifier, _logger);
        var groups = new List<CleanupItem>();

        await foreach (CleanupItem item in scanner.ScanAsync(new ScanRequest
        {
            TargetRoots = new[] { _dupRoot },
            IncludeProtectedItems = false
        }))
        {
            groups.Add(item);
        }

        Assert.Equal(5, groups.Count);
        Assert.Equal(1, groups.Count(g => g.Category == "Duplicate photos"));
        Assert.Equal(4, groups.Count(g => g.Category == "Duplicate files"));

        // Sizes: g0=10k(4x -> 30k waste), g1=15k(4x -> 45k), g2=20k(3x -> 40k), g3=25k(3x -> 50k), g4=30k(3x -> 60k)
        Assert.Equal(225_000L, groups.Sum(g => g.SizeBytes));
        Assert.All(groups, g => Assert.Single(g.Children, c => c.IsRecommendedKeep));
    }

    [Fact]
    public async Task StorageAnalyzerScanner_And_SafeFileEnumerator_ProduceExactTotals()
    {
        var scanner = new StorageAnalyzerScanner(_classifier, _logger);
        var items = new List<CleanupItem>();
        await foreach (CleanupItem item in scanner.ScanAsync(new ScanRequest
        {
            TargetRoots = new[] { _treeRoot },
            IncludeProtectedItems = false
        }))
        {
            items.Add(item);
        }

        CleanupItem[] folders = items.Where(i => i.IsDirectory).ToArray();
        CleanupItem[] files = items.Where(i => !i.IsDirectory).ToArray();

        // 1 root + 4 branches + 4 branches * 4 levels = 21 folders
        Assert.Equal(21, folders.Length);
        Assert.Equal(80, files.Length);

        DirectoryStats stats = SafeFileEnumerator.MeasureDirectory(_treeRoot);
        Assert.Equal(80, stats.FileCount);
        Assert.Equal(21, stats.FolderCount);

        CleanupItem rootAgg = folders.Single(f => string.Equals(f.Path.TrimEnd('\\'), _treeRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
        Assert.Equal(stats.SizeBytes, rootAgg.SizeBytes);
        Assert.Equal(stats.FileCount, rootAgg.FileCount);
    }

    [Fact]
    public async Task AllScanners_HonorPreCancelledToken()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() => SafeFileEnumerator.MeasureDirectory(_treeRoot, cts.Token));

        var devScanner = new DeveloperScanner(_classifier, _logger, new DeveloperScannerOptions
        {
            SearchRoots = new[] { _devRoot },
            IncludeDefaultGlobalCaches = false,
            CacheFilePath = Path.Combine(_root, "dev-cancel.json")
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (CleanupItem _ in devScanner.ScanAsync(new ScanRequest { TargetRoots = new[] { _devRoot } }, null, cts.Token)) { }
        });

        var dupScanner = new DuplicateFileScanner(_classifier, _logger);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (CleanupItem _ in dupScanner.ScanAsync(new ScanRequest { TargetRoots = new[] { _dupRoot } }, null, cts.Token)) { }
        });

        var storageScanner = new StorageAnalyzerScanner(_classifier, _logger);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (CleanupItem _ in storageScanner.ScanAsync(new ScanRequest { TargetRoots = new[] { _treeRoot } }, null, cts.Token)) { }
        });

        var svc = new DriveBreakdownService(new DashboardCategoryClassifier(), new DashboardCacheStore(Path.Combine(_root, "c")), _logger);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await svc.ScanDirectoryAsSyntheticDriveAsync(_catRoot, 100_000, cts.Token);
        });
    }

    private static void WriteFile(string path, int size, Random rng, DateTime utc)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        byte[] buf = new byte[size];
        rng.NextBytes(buf);
        File.WriteAllBytes(path, buf);
        File.SetLastWriteTimeUtc(path, utc);
    }
}
