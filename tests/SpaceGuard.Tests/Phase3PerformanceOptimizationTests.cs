using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SpaceGuard.Core.Dashboard;
using SpaceGuard.Core.Safety;
using SpaceGuard.Core.Scanning;
using SpaceGuard.Core.Services;

namespace SpaceGuard.Tests;

public sealed class Phase3PerformanceOptimizationTests : IDisposable
{
    private readonly string _root;
    private readonly LoggerService _logger;

    public Phase3PerformanceOptimizationTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"SpaceGuard_Phase3_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        _logger = new LoggerService(Path.Combine(_root, "test.log"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static DashboardCategoryClassifier CreateRealisticClassifier() => new(new DashboardClassifierOptions
    {
        WindowsDirectory = @"C:\Windows",
        ProgramFilesDirectory = @"C:\Program Files",
        ProgramFilesX86Directory = @"C:\Program Files (x86)",
        ProgramDataDirectory = @"C:\ProgramData",
        UserProfileDirectory = @"C:\Users\Alice",
        LocalAppDataDirectory = @"C:\Users\Alice\AppData\Local",
        RoamingAppDataDirectory = @"C:\Users\Alice\AppData\Roaming",
        UserTempDirectory = @"C:\Users\Alice\AppData\Local\Temp",
        DownloadsDirectory = @"C:\Users\Alice\Downloads"
    });

    [Theory]
    [InlineData(@"C:\Users\Alice\AppData\Local\Temp\scratch.tmp", DashboardCategories.TempAndCaches, true)]
    [InlineData(@"C:\Windows\Temp\installer.log", DashboardCategories.TempAndCaches, true)]
    [InlineData(@"C:\Users\Alice\AppData\Local\CrashDumps\app.dmp", DashboardCategories.TempAndCaches, true)]
    [InlineData(@"C:\Users\Alice\AppData\Local\Microsoft\Windows\WER\ReportArchive\r.wer", DashboardCategories.TempAndCaches, true)]
    [InlineData(@"C:\Users\Alice\AppData\Local\Google\Chrome\User Data\Default\Cache\Cache_Data\f_001", DashboardCategories.TempAndCaches, true)]
    [InlineData(@"C:\Users\Alice\AppData\Local\Google\Chrome\User Data\Default\Bookmarks", DashboardCategories.Other, false)]
    [InlineData(@"C:\Users\Alice\AppData\Roaming\Mozilla\Firefox\Profiles\abc.default\cache2\entries\x", DashboardCategories.TempAndCaches, true)]
    [InlineData(@"C:\Users\Alice\AppData\Local\Microsoft\Windows\Explorer\thumbcache_256.db", DashboardCategories.TempAndCaches, true)]
    [InlineData(@"C:\Users\Alice\AppData\Local\Microsoft\Windows\Explorer\readme.txt", DashboardCategories.Documents, false)]
    [InlineData(@"C:\Users\Alice\AppData\Local\npm-cache\pkg.tgz", DashboardCategories.DeveloperFiles, false)]
    [InlineData(@"D:\Projects\WebApp\node_modules\react\index.js", DashboardCategories.DeveloperFiles, true)]
    [InlineData(@"D:\Projects\WebApp\target\debug\app.exe", DashboardCategories.DeveloperFiles, true)]
    [InlineData(@"C:\Windows\System32\node_modules\weird\file.js", DashboardCategories.WindowsAndSystem, false)]
    [InlineData(@"C:\Windows\System32\ntdll.dll", DashboardCategories.WindowsAndSystem, false)]
    [InlineData(@"C:\ProgramData\Microsoft\Windows Defender\def.bin", DashboardCategories.WindowsAndSystem, false)]
    [InlineData(@"C:\pagefile.sys", DashboardCategories.WindowsAndSystem, false)]
    [InlineData(@"D:\System Volume Information\tracking.log", DashboardCategories.WindowsAndSystem, false)]
    [InlineData(@"C:\Program Files\App\app.exe", DashboardCategories.AppsAndPrograms, false)]
    [InlineData(@"C:\Program Files (x86)\Legacy\app.dll", DashboardCategories.AppsAndPrograms, false)]
    [InlineData(@"C:\Users\Alice\AppData\Local\Programs\SpaceGuard\SpaceGuard.exe", DashboardCategories.AppsAndPrograms, false)]
    [InlineData(@"C:\Users\Alice\Downloads\setup.exe", DashboardCategories.DownloadsAndInstallers, false)]
    [InlineData(@"C:\Users\Alice\AppData\Local\Package Cache\{123}\bundle.msi", DashboardCategories.DownloadsAndInstallers, false)]
    [InlineData(@"C:\Users\Alice\AppData\Local\Package Cache\{123}\readme.txt", DashboardCategories.Documents, false)]
    [InlineData(@"D:\Pictures\2025\photo.png", DashboardCategories.Photos, false)]
    [InlineData(@"D:\Movies\clip.mp4", DashboardCategories.Videos, false)]
    [InlineData(@"D:\Music\song.flac", DashboardCategories.Audio, false)]
    [InlineData(@"D:\Docs\spec.pdf", DashboardCategories.Documents, false)]
    [InlineData(@"D:\Random\blob.bin", DashboardCategories.Other, false)]
    public void Classifier_DirectoryAndFilePathApis_MatchExpectedCategoryAndSafety(
        string fullPath,
        string expectedCategory,
        bool expectedSafe)
    {
        DashboardCategoryClassifier classifier = CreateRealisticClassifier();
        string fileName = Path.GetFileName(fullPath);
        string dirPath = Path.GetDirectoryName(fullPath)!;

        DashboardFileClassification viaFullPath = classifier.ClassifyFile(fullPath, fileName);
        DirectoryClassificationContext dirCtx = classifier.ClassifyDirectory(dirPath.AsSpan());
        DashboardFileClassification viaDirCtx = classifier.ClassifyFileInDirectory(in dirCtx, fileName.AsSpan());

        Assert.Equal(expectedCategory, viaFullPath.Category);
        Assert.Equal(expectedSafe, viaFullPath.IsSafeReclaimable);
        Assert.Equal(viaFullPath, viaDirCtx);
    }

    [Fact]
    public void Classifier_ClassifyFile_HasNearZeroHeapAllocations()
    {
        DashboardCategoryClassifier classifier = CreateRealisticClassifier();
        string[] paths =
        {
            @"C:\Windows\System32\drivers\etc\hosts",
            @"C:\Users\Alice\AppData\Local\Google\Chrome\User Data\Default\Cache\Cache_Data\f_001",
            @"D:\Projects\App\node_modules\pkg\index.js",
            @"D:\Pictures\photo.jpg",
            @"C:\pagefile.sys",
            @"D:\Archive\blob.bin"
        };
        string[] names = paths.Select(Path.GetFileName).ToArray()!;

        // Warm JIT
        for (int i = 0; i < 200; i++)
            _ = classifier.ClassifyFile(paths[i % paths.Length], names[i % names.Length]);

        const int iterations = 10_000;
        long before = GC.GetAllocatedBytesForCurrentThread();
        int safeCount = 0;
        for (int i = 0; i < iterations; i++)
        {
            int idx = i % paths.Length;
            if (classifier.ClassifyFile(paths[idx], names[idx]).IsSafeReclaimable)
                safeCount++;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(safeCount > 0);
        // Baseline was 5,856 B/call; zero-alloc Span implementation should be essentially 0 B/call.
        Assert.True(allocated < iterations * 64L, $"Expected < 64 B/call, actual {allocated / (double)iterations:F1} B/call ({allocated} B total).");
    }

    [Fact]
    public async Task DriveBreakdown_BoundedTop25Tracker_ReturnsExactLargest25Folders()
    {
        string driveDir = Path.Combine(_root, "top25-drive");
        Directory.CreateDirectory(driveDir);

        for (int i = 1; i <= 40; i++)
        {
            string folder = Path.Combine(driveDir, $"folder-{i:00}");
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, "data.bin"), new byte[i * 100]);
        }

        var classifier = new DashboardCategoryClassifier(new DashboardClassifierOptions
        {
            UserTempDirectory = Path.Combine(_root, "iso-temp"),
            LocalAppDataDirectory = Path.Combine(_root, "iso-local")
        });
        var cache = new DashboardCacheStore(Path.Combine(_root, "dash-cache"));
        var service = new DriveBreakdownService(classifier, cache, _logger);

        DriveBreakdownSnapshot snap = await service.ScanDirectoryAsSyntheticDriveAsync(driveDir, 1_000_000);
        DashboardCategoryEntry other = snap.Categories.Single(c => c.Category == DashboardCategories.Other);

        Assert.Equal(40, other.FileCount);
        Assert.Equal(25, other.TopPaths.Count);
        // Largest 25 folders are folder-40 (4000B) down to folder-16 (1600B)
        Assert.Equal(4000, other.TopPaths[0].SizeBytes);
        Assert.EndsWith("folder-40", other.TopPaths[0].Path, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1600, other.TopPaths[24].SizeBytes);
        Assert.EndsWith("folder-16", other.TopPaths[24].Path, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SafeFileEnumerator_MeasureDirectory_CountsEmptySubdirsAndSkipsJunctions()
    {
        string scanRoot = Path.Combine(_root, "safe-enum-root");
        string realSub = Path.Combine(scanRoot, "sub");
        string emptySub = Path.Combine(scanRoot, "empty");
        string junctionTarget = Path.Combine(_root, "junction-target");
        Directory.CreateDirectory(realSub);
        Directory.CreateDirectory(emptySub);
        Directory.CreateDirectory(junctionTarget);

        File.WriteAllBytes(Path.Combine(scanRoot, "root.bin"), new byte[300]);
        File.WriteAllBytes(Path.Combine(realSub, "sub.bin"), new byte[700]);
        File.WriteAllBytes(Path.Combine(junctionTarget, "secret.bin"), new byte[9999]);

        string junctionPath = Path.Combine(scanRoot, "link-out");
        using (var proc = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionPath}\" \"{junctionTarget}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false
        }))
        {
            proc?.WaitForExit(3000);
        }

        DirectoryStats stats = SafeFileEnumerator.MeasureDirectory(scanRoot);

        Assert.Equal(1000, stats.SizeBytes);
        Assert.Equal(2, stats.FileCount);
        Assert.Equal(3, stats.FolderCount); // root + sub + empty (junction excluded)
    }

    [Fact]
    public async Task StorageAnalyzerScanner_OverlappingInputRoots_DeduplicatesAndAggregatesPerFolder()
    {
        string tree = Path.Combine(_root, "overlap-tree");
        string sub = Path.Combine(tree, "sub");
        Directory.CreateDirectory(sub);
        File.WriteAllBytes(Path.Combine(tree, "top.dat"), new byte[500]);
        File.WriteAllBytes(Path.Combine(sub, "a.dat"), new byte[300]);
        File.WriteAllBytes(Path.Combine(sub, "b.dat"), new byte[200]);

        var tierClassifier = new TierClassifier(
            new PathGuard(new WindowsPathSystem()),
            new TierClassifierOptions
            {
                UserTempDirectory = Path.Combine(_root, "iso-temp"),
                LocalAppDataDirectory = Path.Combine(_root, "iso-local")
            });

        var scanner = new StorageAnalyzerScanner(tierClassifier, _logger);
        var results = new List<CleanupItem>();

        await foreach (CleanupItem item in scanner.ScanAsync(new ScanRequest
        {
            TargetRoots = new[] { sub, tree }, // intentionally overlapping + nested listed first
            IncludeProtectedItems = false
        }))
        {
            results.Add(item);
        }

        CleanupItem[] folders = results.Where(i => i.IsDirectory).ToArray();
        CleanupItem[] files = results.Where(i => !i.IsDirectory).ToArray();

        Assert.Equal(2, folders.Length);
        Assert.Equal(3, files.Length);

        CleanupItem rootEntry = folders.Single(f => string.Equals(f.Path.TrimEnd('\\'), tree.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1000, rootEntry.SizeBytes);
        Assert.Equal(3, rootEntry.FileCount);

        CleanupItem subEntry = folders.Single(f => string.Equals(f.Path.TrimEnd('\\'), sub.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
        Assert.Equal(500, subEntry.SizeBytes);
        Assert.Equal(2, subEntry.FileCount);
    }
}
