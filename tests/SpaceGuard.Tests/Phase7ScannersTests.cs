using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SpaceGuard.Core.Engine;
using SpaceGuard.Core.Models;
using SpaceGuard.Core.Safety;
using SpaceGuard.Core.Scanning;
using SpaceGuard.Core.Services;
using Xunit;

namespace SpaceGuard.Tests;

public sealed class Phase7ScannersTests : IDisposable
{
    private readonly string _sandboxRoot;
    private readonly LoggerService _logger;
    private readonly PathGuard _guard;
    private readonly TierClassifier _classifier;

    public Phase7ScannersTests()
    {
        _sandboxRoot = Path.Combine(Path.GetTempPath(), $"SpaceGuard_Phase7_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_sandboxRoot);
        _logger = new LoggerService(Path.Combine(_sandboxRoot, "test.log"));

        var pathSystem = new WindowsPathSystem();
        _guard = new PathGuard(pathSystem, new PathGuardOptions
        {
            WindowsDirectory = Path.Combine(_sandboxRoot, "Windows"),
            ProgramFilesDirectory = Path.Combine(_sandboxRoot, "Program Files"),
            ProgramFilesX86Directory = Path.Combine(_sandboxRoot, "Program Files (x86)"),
            ProgramDataDirectory = Path.Combine(_sandboxRoot, "ProgramData"),
            UserProfileDirectory = Path.Combine(_sandboxRoot, "Users", "Alice"),
            AppDataRoamingDirectory = Path.Combine(_sandboxRoot, "Users", "Alice", "AppData", "Roaming"),
            AppDataLocalDirectory = Path.Combine(_sandboxRoot, "Users", "Alice", "AppData", "Local"),
            SystemDriveRoot = Path.GetPathRoot(_sandboxRoot)
        });
        _classifier = new TierClassifier(_guard, new TierClassifierOptions
        {
            WindowsDirectory = Path.Combine(_sandboxRoot, "Windows"),
            UserProfileDirectory = Path.Combine(_sandboxRoot, "Users", "Alice"),
            LocalAppDataDirectory = Path.Combine(_sandboxRoot, "Users", "Alice", "AppData", "Local"),
            RoamingAppDataDirectory = Path.Combine(_sandboxRoot, "Users", "Alice", "AppData", "Roaming"),
            ProgramDataDirectory = Path.Combine(_sandboxRoot, "ProgramData"),
            UserTempDirectory = Path.Combine(_sandboxRoot, "Users", "Alice", "AppData", "Local", "Temp"),
            DownloadsDirectory = Path.Combine(_sandboxRoot, "Users", "Alice", "Downloads")
        });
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

    [Fact]
    public async Task DuplicateFileScanner_UsesThreeStageVerification_MarksOneKeeper_AndNeverAutoSelectsAll()
    {
        string dupRoot = Path.Combine(_sandboxRoot, "Users", "Alice", "Documents");
        Directory.CreateDirectory(dupRoot);

        // Group 1: exact text duplicates
        byte[] payloadA = Enumerable.Range(0, 2000).Select(i => (byte)(i % 251)).ToArray();
        string text1 = Path.Combine(dupRoot, "notes.txt");
        string text2 = Path.Combine(dupRoot, "sub", "notes_copy.txt");
        WriteBytes(text1, payloadA, DateTime.UtcNow.AddDays(-10));
        WriteBytes(text2, payloadA, DateTime.UtcNow.AddDays(-1));

        // Group 2: exact photo duplicates
        byte[] photoPayload = Enumerable.Range(0, 4000).Select(i => (byte)((i * 7) % 256)).ToArray();
        string img1 = Path.Combine(dupRoot, "pic.jpg");
        string img2 = Path.Combine(dupRoot, "sub", "pic_dup.jpg");
        WriteBytes(img1, photoPayload, DateTime.UtcNow.AddDays(-20));
        WriteBytes(img2, photoPayload, DateTime.UtcNow.AddDays(-2));

        // Non-duplicate > 128 KB with identical first 64 KB & last 64 KB, differing in the middle byte (tests Stage 3 full hash)
        byte[] big1 = new byte[160_000];
        byte[] big2 = new byte[160_000];
        big1[80_000] = 0xAA;
        big2[80_000] = 0xBB;
        WriteBytes(Path.Combine(dupRoot, "big1.bin"), big1, DateTime.UtcNow);
        WriteBytes(Path.Combine(dupRoot, "big2.bin"), big2, DateTime.UtcNow);

        var scanner = new DuplicateFileScanner(_classifier, _logger);
        var groups = new List<CleanupItem>();
        await foreach (CleanupItem item in scanner.ScanAsync(new ScanRequest { TargetRoots = new[] { dupRoot } }))
            groups.Add(item);

        Assert.Equal(2, groups.Count);
        Assert.Contains(groups, g => g.Category == "Duplicate files" && g.Children.Count == 2);
        Assert.Contains(groups, g => g.Category == "Duplicate photos" && g.Children.Count == 2);

        foreach (CleanupItem group in groups)
        {
            Assert.True(group.IsContainerOnly);
            Assert.Single(group.Children, c => c.IsRecommendedKeep);
            Assert.All(group.Children, c =>
            {
                Assert.Equal(SafetyTier.Caution, c.Tier);
                Assert.False(c.IsSelectedByDefault);
            });
        }

        // Recycling only non-keeper copies leaves keepers intact.
        var backend = new FakeRecycleBinBackend();
        var deleter = new SafeDeleter(_guard, new WindowsPathSystem(), backend, _logger);
        var nonKeepers = groups.SelectMany(g => g.Children).Where(c => !c.IsRecommendedKeep).ToArray();
        PreDeletePlan plan = ScanResultQuery.BuildPreDeletePlan(nonKeepers);
        SafeDeleteBatchResult batch = await deleter.DeleteBatchAsync(
            plan.ItemsToRecycle.Select(i => new SafeDeleteRequest(i.Path, i.Category, i.Tier)).ToArray());

        Assert.Equal(2, batch.RecycledCount);
        Assert.True(File.Exists(text1));
        Assert.True(File.Exists(img1));
        Assert.False(File.Exists(text2));
        Assert.False(File.Exists(img2));
    }

    [Fact]
    public async Task StorageAnalyzerScanner_StreamsLargestFoldersAndFiles_WithProtectedGuard()
    {
        string dataRoot = Path.Combine(_sandboxRoot, "Users", "Alice", "Workspace");
        string bigFile = Path.Combine(dataRoot, "videos", "clip.mp4");
        string smallFile = Path.Combine(dataRoot, "docs", "readme.txt");
        WriteBytes(bigFile, new byte[12_000], DateTime.UtcNow);
        WriteBytes(smallFile, new byte[500], DateTime.UtcNow);

        var scanner = new StorageAnalyzerScanner(_classifier, _logger);
        var items = new List<CleanupItem>();
        await foreach (CleanupItem item in scanner.ScanAsync(new ScanRequest { TargetRoots = new[] { dataRoot } }))
            items.Add(item);

        var folders = items.Where(i => i.Category == "Largest folders").ToArray();
        var files = items.Where(i => i.Category == "Largest files").ToArray();

        Assert.NotEmpty(folders);
        Assert.Equal(2, files.Length);
        Assert.Equal("clip.mp4", files[0].Name);
        Assert.Equal(12_000, files[0].SizeBytes);
        Assert.All(files, f => Assert.Equal(SafetyTier.Caution, f.Tier));
    }

    [Fact]
    public async Task ColdTurkeyScanner_ProtectsSystemServices_AndExecutesHighConfidenceRemoval()
    {
        var mockOps = new MockSystemOperations();
        string installDir = @"C:\Program Files\Cold Turkey";
        mockOps.DirectoriesWithFiles[installDir] = new List<string>
        {
            $@"{installDir}\Cold Turkey Blocker.exe",
            $@"{installDir}\CTServiceInstaller.exe",
            $@"{installDir}\ServiceHub.Power.exe"
        };
        mockOps.Services.Add(new ServiceInfo
        {
            ServiceName = "Power_a17007",
            DisplayName = "Power_a17007",
            BinaryPath = $@"""{installDir}\ServiceHub.Power.exe""",
            CurrentState = "Running"
        });
        mockOps.Services.Add(new ServiceInfo
        {
            ServiceName = "Power",
            DisplayName = "Power",
            BinaryPath = @"C:\WINDOWS\system32\svchost.exe -k DcomLaunch -p",
            CurrentState = "Running"
        });

        var verifier = new SafetyVerifier(_logger);
        var detection = new DetectionEngine(mockOps, verifier, _logger);
        var removal = new RemovalEngine(mockOps, _logger);
        var verification = new VerificationEngine(mockOps, verifier, _logger);
        var scanner = new ColdTurkeyScanner(detection, removal, verification, _logger);

        var items = new List<CleanupItem>();
        await foreach (CleanupItem item in scanner.ScanAsync(new ScanRequest { IncludeProtectedItems = true }))
            items.Add(item);

        Assert.Contains(items, i => i.Name == "Power_a17007" && i.Tier == SafetyTier.Caution);
        Assert.DoesNotContain(items, i => i.Name == "Power" && i.Tier != SafetyTier.Protected);

        PreDeletePlan plan = ScanResultQuery.BuildPreDeletePlan(items);
        SafeDeleteBatchResult dryResult = await scanner.ExecuteRemovalForSelectedAsync(plan, isDryRun: true);
        Assert.Equal(plan.TotalCount, dryResult.RecycledCount);
        Assert.Empty(mockOps.DeletedServices);

        SafeDeleteBatchResult liveResult = await scanner.ExecuteRemovalForSelectedAsync(plan, isDryRun: false);
        Assert.Equal(plan.TotalCount, liveResult.RecycledCount);
        Assert.Contains("Power_a17007", mockOps.DeletedServices);
    }

    [Fact]
    public void ScannerRegistry_RegistersAllSixScannersWithUniqueIds()
    {
        var mockOps = new MockSystemOperations();
        var verifier = new SafetyVerifier(_logger);
        var detection = new DetectionEngine(mockOps, verifier, _logger);
        var removal = new RemovalEngine(mockOps, _logger);
        var verification = new VerificationEngine(mockOps, verifier, _logger);

        var registry = new ScannerRegistry(new IScanner[]
        {
            new TempFilesScanner(_classifier, _logger),
            new DeveloperScanner(_classifier, _logger),
            new InstallerScanner(_classifier, _logger),
            new DuplicateFileScanner(_classifier, _logger),
            new StorageAnalyzerScanner(_classifier, _logger),
            new ColdTurkeyScanner(detection, removal, verification, _logger)
        });

        Assert.Equal(6, registry.Scanners.Count);
        Assert.True(registry.TryGetById("temp-files", out _));
        Assert.True(registry.TryGetById("developer", out _));
        Assert.True(registry.TryGetById("installers", out _));
        Assert.True(registry.TryGetById("duplicates", out _));
        Assert.True(registry.TryGetById("storage", out _));
        Assert.True(registry.TryGetById("cold-turkey", out _));
    }

    private static void WriteBytes(string path, byte[] data, DateTime lastWriteUtc)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, data);
        File.SetLastWriteTimeUtc(path, lastWriteUtc);
    }
}
