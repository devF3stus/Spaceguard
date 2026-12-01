using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SpaceGuard.Core.Safety;
using SpaceGuard.Core.Scanning;
using SpaceGuard.Core.Services;
using Xunit;

namespace SpaceGuard.Tests;

public sealed class TempFilesScannerTests : IDisposable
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
    private readonly LoggerService _logger;
    private readonly string? _junctionPath;

    public TempFilesScannerTests()
    {
        _sandboxRoot = Path.Combine(Path.GetTempPath(), $"SpaceGuard_TempScan_{Guid.NewGuid():N}");
        _windowsDir = Path.Combine(_sandboxRoot, "Windows");
        _programFilesDir = Path.Combine(_sandboxRoot, "Program Files");
        _programFilesX86Dir = Path.Combine(_sandboxRoot, "Program Files (x86)");
        _programDataDir = Path.Combine(_sandboxRoot, "ProgramData");
        _userProfileDir = Path.Combine(_sandboxRoot, "Users", "Alice");
        _localAppDataDir = Path.Combine(_userProfileDir, "AppData", "Local");
        _roamingAppDataDir = Path.Combine(_userProfileDir, "AppData", "Roaming");
        _userTempDir = Path.Combine(_localAppDataDir, "Temp");

        // Build isolated directory tree.
        CreateFile(Path.Combine(_userTempDir, "big.tmp"), 4000);
        CreateFile(Path.Combine(_userTempDir, "small.log"), 500);
        CreateFile(Path.Combine(_userTempDir, "nested", "inner.tmp"), 1500);

        CreateFile(Path.Combine(_windowsDir, "Temp", "win_temp.tmp"), 1200);
        CreateFile(Path.Combine(_windowsDir, "SoftwareDistribution", "Download", "kb123.cab"), 3000);
        Directory.CreateDirectory(Path.Combine(_windowsDir, "System32"));

        CreateFile(Path.Combine(_localAppDataDir, "Google", "Chrome", "User Data", "Default", "Cache", "Cache_Data", "f_001"), 2500);
        CreateFile(Path.Combine(_localAppDataDir, "Microsoft", "Edge", "User Data", "Default", "GPUCache", "data_0"), 900);
        CreateFile(Path.Combine(_localAppDataDir, "BraveSoftware", "Brave-Browser", "User Data", "Default", "Code Cache", "js"), 700);
        CreateFile(Path.Combine(_roamingAppDataDir, "Mozilla", "Firefox", "Profiles", "abc.default", "cache2", "entry1"), 800);

        CreateFile(Path.Combine(_localAppDataDir, "Microsoft", "Windows", "Explorer", "thumbcache_256.db"), 2200);
        CreateFile(Path.Combine(_localAppDataDir, "Microsoft", "Windows", "Explorer", "unrelated.dat"), 9999);

        CreateFile(Path.Combine(_localAppDataDir, "CrashDumps", "app.exe.dmp"), 1800);
        CreateFile(Path.Combine(_localAppDataDir, "Microsoft", "Windows", "WER", "ReportArchive", "AppCrash_1", "Report.wer"), 600);

        // Create a junction inside User Temp pointing to an external directory with a large file to verify junctions are skipped.
        string externalTarget = Path.Combine(_sandboxRoot, "ExternalSecret");
        CreateFile(Path.Combine(externalTarget, "secret.bin"), 50_000);
        string junction = Path.Combine(_userTempDir, "junction_link");
        if (TryCreateJunction(junction, externalTarget))
            _junctionPath = junction;

        _logger = new LoggerService(Path.Combine(_sandboxRoot, "test.log"));
    }

    public void Dispose()
    {
        try
        {
            if (!string.IsNullOrEmpty(_junctionPath) && Directory.Exists(_junctionPath))
                Directory.Delete(_junctionPath, recursive: false);
        }
        catch { }

        try
        {
            if (Directory.Exists(_sandboxRoot))
                Directory.Delete(_sandboxRoot, recursive: true);
        }
        catch { }
    }

    private TempFilesScanner CreateScanner(out SafeDeleter deleter, out FakeRecycleBinBackend recycleBin)
    {
        var pathSystem = new WindowsPathSystem();
        var guardOptions = new PathGuardOptions
        {
            WindowsDirectory = _windowsDir,
            ProgramFilesDirectory = _programFilesDir,
            ProgramFilesX86Directory = _programFilesX86Dir,
            ProgramDataDirectory = _programDataDir,
            UserProfileDirectory = _userProfileDir,
            AppDataRoamingDirectory = _roamingAppDataDir,
            AppDataLocalDirectory = _localAppDataDir,
            SystemDriveRoot = Path.GetPathRoot(_sandboxRoot)
        };
        var guard = new PathGuard(pathSystem, guardOptions);
        var classifierOptions = new TierClassifierOptions
        {
            WindowsDirectory = _windowsDir,
            UserProfileDirectory = _userProfileDir,
            LocalAppDataDirectory = _localAppDataDir,
            RoamingAppDataDirectory = _roamingAppDataDir,
            ProgramDataDirectory = _programDataDir,
            UserTempDirectory = _userTempDir,
            DownloadsDirectory = Path.Combine(_userProfileDir, "Downloads")
        };
        var classifier = new TierClassifier(guard, classifierOptions);
        recycleBin = new FakeRecycleBinBackend();
        deleter = new SafeDeleter(guard, pathSystem, recycleBin, _logger);

        var scannerOptions = new TempFilesScannerOptions
        {
            UserTempDirectory = _userTempDir,
            WindowsDirectory = _windowsDir,
            LocalAppDataDirectory = _localAppDataDir,
            RoamingAppDataDirectory = _roamingAppDataDir,
            ProgramDataDirectory = _programDataDir
        };
        return new TempFilesScanner(classifier, _logger, scannerOptions);
    }

    [Fact]
    public async Task ScanAsync_StreamsGranularDrillableItems_WithCorrectTiersAndExcludesReparseAndUnrelated()
    {
        TempFilesScanner scanner = CreateScanner(out _, out _);

        var results = new List<CleanupItem>();
        await foreach (CleanupItem item in scanner.ScanAsync(new ScanRequest { IncludeProtectedItems = true }))
            results.Add(item);

        // User Temp container with 3 real children sorted descending (junction skipped!)
        CleanupItem userTemp = Assert.Single(results, r => r.Name == "Your temporary files");
        Assert.True(userTemp.IsContainerOnly);
        Assert.Equal(SafetyTier.Safe, userTemp.Tier);
        Assert.Equal(6000, userTemp.SizeBytes);
        Assert.Equal(3, userTemp.Children.Count);
        Assert.Equal("big.tmp", userTemp.Children[0].Name);
        Assert.Equal(4000, userTemp.Children[0].SizeBytes);
        Assert.DoesNotContain(userTemp.Children, c => c.Name == "junction_link");

        // Windows Temp
        CleanupItem winTemp = Assert.Single(results, r => r.Name == "Windows temporary files");
        Assert.True(winTemp.IsContainerOnly);
        Assert.Equal(SafetyTier.Safe, winTemp.Tier);
        Assert.Equal(1200, winTemp.SizeBytes);

        // Browser caches (Chrome, Edge, Brave, Firefox)
        var browserCaches = results.Where(r => r.Category == "Browser caches").ToArray();
        Assert.Equal(4, browserCaches.Length);
        Assert.All(browserCaches, b =>
        {
            Assert.Equal(SafetyTier.Safe, b.Tier);
            Assert.False(b.IsContainerOnly);
            Assert.False(string.IsNullOrWhiteSpace(b.Reason));
        });

        // Thumbnails only picks up thumbcache_*.db, not unrelated.dat
        CleanupItem thumbs = Assert.Single(results, r => r.Category == "Thumbnails");
        Assert.Single(thumbs.Children);
        Assert.Equal("thumbcache_256.db", thumbs.Children[0].Name);
        Assert.Equal(2200, thumbs.SizeBytes);

        // Crash dumps & WER
        Assert.Contains(results, r => r.Category == "Crash dumps & logs" && r.Name == "Application crash dumps" && r.SizeBytes == 1800);
        Assert.Contains(results, r => r.Category == "Crash dumps & logs" && r.Name == "Windows error reports (archive)" && r.SizeBytes == 600);

        // Windows Update Download is Caution (never preselected)
        CleanupItem wu = Assert.Single(results, r => r.Category == "Windows cleanup");
        Assert.Equal(SafetyTier.Caution, wu.Tier);
        Assert.False(wu.IsSelectedByDefault);
        Assert.Single(wu.Children);
        Assert.Equal(SafetyTier.Caution, wu.Children[0].Tier);
        Assert.False(wu.Children[0].IsSelectedByDefault);

        // Protected item emitted when IncludeProtectedItems = true
        Assert.Contains(results, r => r.Tier == SafetyTier.Protected && r.Path.EndsWith("System32", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ScanAsync_OmitsProtectedItems_WhenIncludeProtectedItemsIsFalse()
    {
        TempFilesScanner scanner = CreateScanner(out _, out _);

        var results = new List<CleanupItem>();
        await foreach (CleanupItem item in scanner.ScanAsync(new ScanRequest { IncludeProtectedItems = false }))
            results.Add(item);

        Assert.DoesNotContain(results, r => r.Tier == SafetyTier.Protected);
    }

    [Fact]
    public async Task ScanAsync_SupportsCancellation()
    {
        TempFilesScanner scanner = CreateScanner(out _, out _);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (CleanupItem _ in scanner.ScanAsync(new ScanRequest(), cancellationToken: cts.Token))
            {
            }
        });
    }

    [Fact]
    public async Task EndToEnd_MediumFlow_RecyclesSelectedChildAndBrowserCache_ThenEmptyBinFreesSpace()
    {
        TempFilesScanner scanner = CreateScanner(out SafeDeleter deleter, out FakeRecycleBinBackend recycleBin);

        var items = new List<CleanupItem>();
        await foreach (CleanupItem item in scanner.ScanAsync(new ScanRequest { IncludeProtectedItems = true }))
            items.Add(item);

        CleanupItem userTemp = items.First(i => i.Name == "Your temporary files");
        CleanupItem singleTempFile = userTemp.Children.First(c => c.Name == "big.tmp");
        CleanupItem firefoxCache = items.First(i => i.Name.StartsWith("Firefox", StringComparison.OrdinalIgnoreCase));
        CleanupItem protectedItem = items.First(i => i.Tier == SafetyTier.Protected);

        PreDeletePlan plan = ScanResultQuery.BuildPreDeletePlan(new[] { singleTempFile, firefoxCache, protectedItem });
        Assert.Equal(2, plan.TotalCount);
        Assert.Equal(0, plan.ProtectedCount);
        Assert.Equal(4800, plan.TotalBytes);

        var requests = plan.ItemsToRecycle
            .Select(i => new SafeDeleteRequest(i.Path, i.Category, i.Tier, StorageMetrics.SumEffectiveSize(i)))
            .ToArray();

        SafeDeleteBatchResult batch = await deleter.DeleteBatchAsync(requests);
        Assert.Equal(2, batch.RecycledCount);
        Assert.Equal(4800, batch.MovedToRecycleBinBytes);
        Assert.Equal(0, batch.SpaceActuallyFreedBytes);
        Assert.False(File.Exists(singleTempFile.Path));
        Assert.False(Directory.Exists(firefoxCache.Path));
        // Unselected temp file remains untouched.
        Assert.True(File.Exists(Path.Combine(_userTempDir, "small.log")));

        recycleBin.CurrentSizeBytes = batch.MovedToRecycleBinBytes;
        EmptyRecycleBinResult empty = await deleter.EmptyRecycleBinAsync(userConfirmed: true);
        Assert.True(empty.Succeeded);
        Assert.Equal(4800, empty.SpaceActuallyFreedBytes);
    }

    private static void CreateFile(string path, int byteCount)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[byteCount]);
    }

    private static bool TryCreateJunction(string junctionPath, string targetPath)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{junctionPath}\" \"{targetPath}\"",
                CreateNoWindow = true,
                UseShellExecute = false
            };
            using Process? proc = Process.Start(psi);
            proc?.WaitForExit(5000);
            return proc?.ExitCode == 0 && Directory.Exists(junctionPath);
        }
        catch
        {
            return false;
        }
    }
}
