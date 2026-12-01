using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SpaceGuard.Core.Dashboard;
using Xunit;

namespace SpaceGuard.Tests;

public sealed class DriveBreakdownTests : IDisposable
{
    private readonly string _sandboxRoot;
    private readonly string _windowsDir;
    private readonly string _programFilesDir;
    private readonly string _programFilesX86Dir;
    private readonly string _programDataDir;
    private readonly string _userProfileDir;
    private readonly string _localAppDataDir;
    private readonly string _roamingAppDataDir;
    private readonly string _userTempDir;
    private readonly string _downloadsDir;
    private readonly string _cachePath;

    public DriveBreakdownTests()
    {
        _sandboxRoot = Path.Combine(Path.GetTempPath(), $"SpaceGuard_Dash_{Guid.NewGuid():N}");
        _windowsDir = Path.Combine(_sandboxRoot, "Windows");
        _programFilesDir = Path.Combine(_sandboxRoot, "Program Files");
        _programFilesX86Dir = Path.Combine(_sandboxRoot, "Program Files (x86)");
        _programDataDir = Path.Combine(_sandboxRoot, "ProgramData");
        _userProfileDir = Path.Combine(_sandboxRoot, "Users", "Alice");
        _localAppDataDir = Path.Combine(_userProfileDir, "AppData", "Local");
        _roamingAppDataDir = Path.Combine(_userProfileDir, "AppData", "Roaming");
        _userTempDir = Path.Combine(_localAppDataDir, "Temp");
        _downloadsDir = Path.Combine(_userProfileDir, "Downloads");
        _cachePath = Path.Combine(_sandboxRoot, "dashboard-cache.json");
        Directory.CreateDirectory(_sandboxRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_sandboxRoot))
                Directory.Delete(_sandboxRoot, recursive: true);
        }
        catch { }
    }

    private DashboardCategoryClassifier CreateClassifier() => new(new DashboardClassifierOptions
    {
        WindowsDirectory = _windowsDir,
        ProgramFilesDirectory = _programFilesDir,
        ProgramFilesX86Directory = _programFilesX86Dir,
        ProgramDataDirectory = _programDataDir,
        UserProfileDirectory = _userProfileDir,
        LocalAppDataDirectory = _localAppDataDir,
        RoamingAppDataDirectory = _roamingAppDataDir,
        UserTempDirectory = _userTempDir,
        DownloadsDirectory = _downloadsDir
    });

    [Fact]
    public void Classifier_MapsAllTenCategoriesAndReclaimableFlagsCorrectly()
    {
        DashboardCategoryClassifier classifier = CreateClassifier();

        AssertCategory(classifier, Path.Combine(_windowsDir, "System32", "ntdll.dll"), "ntdll.dll", DashboardCategories.WindowsAndSystem, false);
        AssertCategory(classifier, Path.Combine(_programFilesDir, "App", "app.exe"), "app.exe", DashboardCategories.AppsAndPrograms, false);
        AssertCategory(classifier, Path.Combine(_sandboxRoot, "Projects", "App", "node_modules", "a.js"), "a.js", DashboardCategories.DeveloperFiles, true);
        AssertCategory(classifier, Path.Combine(_localAppDataDir, "npm-cache", "pkg.tgz"), "pkg.tgz", DashboardCategories.DeveloperFiles, false);
        AssertCategory(classifier, Path.Combine(_userProfileDir, "Pictures", "vacation.jpg"), "vacation.jpg", DashboardCategories.Photos, false);
        AssertCategory(classifier, Path.Combine(_userProfileDir, "Videos", "clip.mp4"), "clip.mp4", DashboardCategories.Videos, false);
        AssertCategory(classifier, Path.Combine(_userProfileDir, "Music", "track.flac"), "track.flac", DashboardCategories.Audio, false);
        AssertCategory(classifier, Path.Combine(_userProfileDir, "Documents", "report.pdf"), "report.pdf", DashboardCategories.Documents, false);
        AssertCategory(classifier, Path.Combine(_downloadsDir, "setup.exe"), "setup.exe", DashboardCategories.DownloadsAndInstallers, false);
        AssertCategory(classifier, Path.Combine(_userTempDir, "scratch.tmp"), "scratch.tmp", DashboardCategories.TempAndCaches, true);
        AssertCategory(classifier, Path.Combine(_sandboxRoot, "Data", "archive.bin"), "archive.bin", DashboardCategories.Other, false);
    }

    [Fact]
    public async Task ScanDirectoryAsSyntheticDriveAsync_AggregatesCategoriesReclaimableAndPersistsCache()
    {
        CreateFile(Path.Combine(_userTempDir, "a.tmp"), 1000);
        CreateFile(Path.Combine(_sandboxRoot, "Projects", "Web", "node_modules", "dep.js"), 3000);
        CreateFile(Path.Combine(_userProfileDir, "Pictures", "photo.png"), 2000);
        CreateFile(Path.Combine(_userProfileDir, "Documents", "notes.md"), 500);
        CreateFile(Path.Combine(_windowsDir, "System32", "sys.dll"), 1500);

        var cacheStore = new DashboardCacheStore(_cachePath);
        var service = new DriveBreakdownService(CreateClassifier(), cacheStore);

        DriveBreakdownSnapshot snap = await service.ScanDirectoryAsSyntheticDriveAsync(_sandboxRoot, syntheticTotalBytes: 16_000);

        Assert.Equal(16_000, snap.TotalBytes);
        Assert.Equal(8_000, snap.UsedBytes);
        Assert.Equal(8_000, snap.FreeBytes);
        Assert.Equal(50.0, snap.UsedPercent, precision: 2);
        Assert.Equal(50.0, snap.FreePercent, precision: 2);
        Assert.Equal(4_000, snap.SafeReclaimableBytes); // 1000 temp + 3000 node_modules
        Assert.Equal(DashboardCategories.Ordered.Count, snap.Categories.Count);

        DashboardCategoryEntry devEntry = snap.Categories.First(c => c.Category == DashboardCategories.DeveloperFiles);
        Assert.Equal(3000, devEntry.SizeBytes);
        Assert.NotEmpty(devEntry.TopPaths);

        // Verify cache store round-trip
        DriveBreakdownSnapshot? reloaded = service.LoadCached(_sandboxRoot);
        Assert.NotNull(reloaded);
        Assert.Equal(snap.UsedBytes, reloaded!.UsedBytes);
        Assert.Equal(snap.SafeReclaimableBytes, reloaded.SafeReclaimableBytes);
    }

    [Fact]
    public void NtfsMftDirectoryIndex_NonexistentDrive_ReturnsNullCleanly()
    {
        var dirs = NtfsMftDirectoryIndex.TryEnumerateDirectories(@"Z:\");
        Assert.Null(dirs);
    }

    private static void AssertCategory(
        DashboardCategoryClassifier classifier,
        string fullPath,
        string fileName,
        string expectedCategory,
        bool expectedSafe)
    {
        DashboardFileClassification res = classifier.ClassifyFile(fullPath, fileName);
        Assert.Equal(expectedCategory, res.Category);
        Assert.Equal(expectedSafe, res.IsSafeReclaimable);
    }

    private static void CreateFile(string path, int size)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[size]);
    }
}
