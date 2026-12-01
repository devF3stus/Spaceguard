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
using Xunit.Abstractions;

namespace SpaceGuard.Tests;

public sealed class DeveloperScannerTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _sandboxRoot;
    private readonly string _windowsDir;
    private readonly string _programFilesDir;
    private readonly string _programFilesX86Dir;
    private readonly string _programDataDir;
    private readonly string _userProfileDir;
    private readonly string _localAppDataDir;
    private readonly string _roamingAppDataDir;
    private readonly string _projectsDir;
    private readonly string _cachePath;
    private readonly LoggerService _logger;

    public DeveloperScannerTests(ITestOutputHelper output)
    {
        _output = output;
        _sandboxRoot = Path.Combine(Path.GetTempPath(), $"SpaceGuard_DevScan_{Guid.NewGuid():N}");
        _windowsDir = Path.Combine(_sandboxRoot, "Windows");
        _programFilesDir = Path.Combine(_sandboxRoot, "Program Files");
        _programFilesX86Dir = Path.Combine(_sandboxRoot, "Program Files (x86)");
        _programDataDir = Path.Combine(_sandboxRoot, "ProgramData");
        _userProfileDir = Path.Combine(_sandboxRoot, "Users", "Dev");
        _localAppDataDir = Path.Combine(_userProfileDir, "AppData", "Local");
        _roamingAppDataDir = Path.Combine(_userProfileDir, "AppData", "Roaming");
        _projectsDir = Path.Combine(_sandboxRoot, "Projects");
        _cachePath = Path.Combine(_sandboxRoot, "dev-scan-cache.json");

        Directory.CreateDirectory(_projectsDir);
        Directory.CreateDirectory(Path.Combine(_windowsDir, "System32"));
        Directory.CreateDirectory(_programFilesDir);
        Directory.CreateDirectory(Path.Combine(_programDataDir, "Microsoft"));

        _logger = new LoggerService(Path.Combine(_sandboxRoot, "test.log"));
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

    private DeveloperScanner CreateScanner(
        IReadOnlyList<string>? searchRoots = null,
        bool includeGlobalCaches = true)
    {
        var pathSystem = new WindowsPathSystem();
        var guard = new PathGuard(pathSystem, new PathGuardOptions
        {
            WindowsDirectory = _windowsDir,
            ProgramFilesDirectory = _programFilesDir,
            ProgramFilesX86Directory = _programFilesX86Dir,
            ProgramDataDirectory = _programDataDir,
            UserProfileDirectory = _userProfileDir,
            AppDataRoamingDirectory = _roamingAppDataDir,
            AppDataLocalDirectory = _localAppDataDir,
            SystemDriveRoot = Path.GetPathRoot(_sandboxRoot)
        });

        var classifier = new TierClassifier(guard, new TierClassifierOptions
        {
            WindowsDirectory = _windowsDir,
            UserProfileDirectory = _userProfileDir,
            LocalAppDataDirectory = _localAppDataDir,
            RoamingAppDataDirectory = _roamingAppDataDir,
            ProgramDataDirectory = _programDataDir,
            UserTempDirectory = Path.Combine(_localAppDataDir, "Temp"),
            DownloadsDirectory = Path.Combine(_userProfileDir, "Downloads")
        });

        return new DeveloperScanner(classifier, _logger, new DeveloperScannerOptions
        {
            SearchRoots = searchRoots ?? new[] { _projectsDir },
            WindowsDirectory = _windowsDir,
            UserProfileDirectory = _userProfileDir,
            LocalAppDataDirectory = _localAppDataDir,
            RoamingAppDataDirectory = _roamingAppDataDir,
            ProgramDataDirectory = _programDataDir,
            CacheFilePath = _cachePath,
            IncludeDefaultGlobalCaches = includeGlobalCaches
        });
    }

    [Theory]
    [InlineData("package.json", "node_modules", "Node.js")]
    [InlineData("Cargo.toml", "target", "Rust")]
    [InlineData("pom.xml", "target", "Java / Gradle")]
    [InlineData("build.gradle", ".gradle", "Java / Gradle")]
    [InlineData("requirements.txt", ".venv", "Python")]
    [InlineData("pyproject.toml", "__pycache__", "Python")]
    [InlineData("App.csproj", "obj", ".NET")]
    [InlineData("go.mod", "dist", "Go")]
    [InlineData("composer.json", "build", "PHP")]
    public void ProjectDetector_IdentifiesAllSupportedEcosystems(string markerFile, string artifactDir, string expectedKind)
    {
        string projDir = Path.Combine(_projectsDir, $"Proj_{expectedKind.Replace(" ", "_").Replace("/", "_")}");
        CreateFile(Path.Combine(projDir, markerFile), 64);
        CreateFile(Path.Combine(projDir, artifactDir, "artifact.bin"), 256);

        ProjectInspectionResult? inspection = ProjectDetector.InspectDirectory(projDir);

        Assert.NotNull(inspection);
        Assert.Equal(expectedKind, inspection!.ProjectKind);
        Assert.Single(inspection.ArtifactDirectories);
        Assert.DoesNotContain(inspection.SubdirectoriesToTraverse, d => Path.GetFileName(d) == artifactDir);
    }

    [Fact]
    public async Task ScanAsync_GroupsArtifactsByProject_DoesNotDescendIntoNodeModules_AndEmitsLockfileSignals()
    {
        // Project 1: Malkia (with package-lock.json + node_modules + .next + nested package.json inside node_modules!)
        string malkia = Path.Combine(_projectsDir, "Malkia");
        CreateFile(Path.Combine(malkia, "package.json"), 120);
        CreateFile(Path.Combine(malkia, "package-lock.json"), 500);
        CreateFile(Path.Combine(malkia, "node_modules", "dep-a", "package.json"), 100);
        CreateFile(Path.Combine(malkia, "node_modules", "dep-a", "node_modules", "nested.js"), 8000);
        CreateFile(Path.Combine(malkia, ".next", "cache.bin"), 2000);

        // Project 2: LegacyWeb (NO lockfile)
        string legacy = Path.Combine(_projectsDir, "LegacyWeb");
        CreateFile(Path.Combine(legacy, "package.json"), 80);
        CreateFile(Path.Combine(legacy, "node_modules", "pkg.js"), 3000);

        // Global caches (Caution)
        CreateFile(Path.Combine(_localAppDataDir, "npm-cache", "tarball.tgz"), 4000);
        CreateFile(Path.Combine(_userProfileDir, ".nuget", "packages", "pkg.nupkg"), 5000);

        // Protected decoy inside Windows (must NEVER appear as a project)
        CreateFile(Path.Combine(_windowsDir, "FakeProj", "package.json"), 50);
        CreateFile(Path.Combine(_windowsDir, "FakeProj", "node_modules", "x.js"), 5000);

        DeveloperScanner scanner = CreateScanner(searchRoots: new[] { _projectsDir, _windowsDir });

        var items = new List<CleanupItem>();
        await foreach (CleanupItem item in scanner.ScanAsync(new ScanRequest { IncludeProtectedItems = true }))
            items.Add(item);

        var projects = items.Where(i => i.Category == "Developer projects").ToArray();
        Assert.Equal(2, projects.Length); // dep-a inside node_modules and FakeProj under Windows are NOT emitted!

        CleanupItem malkiaItem = Assert.Single(projects, p => p.Owner == "Malkia");
        Assert.True(malkiaItem.IsContainerOnly);
        Assert.True(malkiaItem.HasLockfile);
        Assert.Null(malkiaItem.RiskNotes);
        Assert.Equal(2, malkiaItem.Children.Count);
        Assert.Equal("node_modules", malkiaItem.Children[0].Name);
        Assert.Equal(8100, malkiaItem.Children[0].SizeBytes);
        Assert.Equal(".next", malkiaItem.Children[1].Name);
        Assert.Equal(2000, malkiaItem.Children[1].SizeBytes);
        Assert.Equal(10100, malkiaItem.SizeBytes);

        CleanupItem legacyItem = Assert.Single(projects, p => p.Owner == "LegacyWeb");
        Assert.False(legacyItem.HasLockfile);
        Assert.NotNull(legacyItem.RiskNotes);
        Assert.Contains("lockfile", legacyItem.RiskNotes, StringComparison.OrdinalIgnoreCase);

        var globalCaches = items.Where(i => i.Category == "Global developer caches").ToArray();
        Assert.Equal(2, globalCaches.Length);
        Assert.All(globalCaches, c =>
        {
            Assert.Equal(SafetyTier.Caution, c.Tier);
            Assert.False(c.IsSelectedByDefault);
        });

        Assert.Contains(items, i => i.Tier == SafetyTier.Protected);
    }

    [Fact]
    public async Task ScanAsync_UsesIncrementalCache_AndForceRefreshRecomputes()
    {
        string proj = Path.Combine(_projectsDir, "CachedApp");
        string nm = Path.Combine(proj, "node_modules");
        CreateFile(Path.Combine(proj, "package.json"), 50);
        CreateFile(Path.Combine(nm, "a.js"), 1000);

        DeveloperScanner scanner = CreateScanner(includeGlobalCaches: false);

        var first = new List<CleanupItem>();
        await foreach (CleanupItem item in scanner.ScanAsync(new ScanRequest { IncludeProtectedItems = false }))
            first.Add(item);
        Assert.Equal(1000, Assert.Single(first).SizeBytes);

        // Add nested file deep inside node_modules without altering node_modules top-level mtime.
        DateTime originalNmMtime = Directory.GetLastWriteTimeUtc(nm);
        string nestedDir = Path.Combine(nm, "sub");
        Directory.CreateDirectory(nestedDir);
        await File.WriteAllBytesAsync(Path.Combine(nestedDir, "b.js"), new byte[2500]);
        Directory.SetLastWriteTimeUtc(nm, originalNmMtime);

        var cached = new List<CleanupItem>();
        await foreach (CleanupItem item in scanner.ScanAsync(new ScanRequest { IncludeProtectedItems = false, ForceRefresh = false }))
            cached.Add(item);
        Assert.Equal(1000, Assert.Single(cached).SizeBytes);

        var refreshed = new List<CleanupItem>();
        await foreach (CleanupItem item in scanner.ScanAsync(new ScanRequest { IncludeProtectedItems = false, ForceRefresh = true }))
            refreshed.Add(item);
        Assert.Equal(3500, Assert.Single(refreshed).SizeBytes);
    }

    [Fact]
    public async Task ScanAsync_CancelsQuickly()
    {
        for (int i = 0; i < 30; i++)
        {
            string proj = Path.Combine(_projectsDir, $"Proj_{i}");
            CreateFile(Path.Combine(proj, "package.json"), 50);
            CreateFile(Path.Combine(proj, "node_modules", "file.js"), 512);
        }

        DeveloperScanner scanner = CreateScanner(includeGlobalCaches: false);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (CleanupItem _ in scanner.ScanAsync(new ScanRequest(), cancellationToken: cts.Token))
            {
            }
        });
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 1000, $"Cancellation took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task Benchmark_DeveloperScanner_Vs_LegacyFindDirectoriesNamed_MeasuresBeforeAfterTiming()
    {
        // Build 25 multi-level projects, each with nested node_modules packages (120 files/project = 3,000+ files).
        const int projectCount = 25;
        for (int p = 0; p < projectCount; p++)
        {
            string proj = Path.Combine(_projectsDir, $"Repo_{p:D2}");
            CreateFile(Path.Combine(proj, "package.json"), 128);
            CreateFile(Path.Combine(proj, "package-lock.json"), 512);
            CreateFile(Path.Combine(proj, "src", "index.ts"), 256);

            for (int pkg = 0; pkg < 10; pkg++)
            {
                string pkgDir = Path.Combine(proj, "node_modules", $"pkg_{pkg}");
                CreateFile(Path.Combine(pkgDir, "package.json"), 64);
                for (int f = 0; f < 10; f++)
                    CreateFile(Path.Combine(pkgDir, "dist", $"chunk_{f}.js"), 256);
            }
        }

        // BEFORE: Legacy single-threaded SystemOperations.FindDirectoriesNamed + GetFilesRecursively
        var sysOps = new SystemOperations(_logger);
        var swBefore = Stopwatch.StartNew();
        var legacyDirs = sysOps.FindDirectoriesNamed(_projectsDir, "node_modules");
        long legacyTotal = 0;
        foreach (string dir in legacyDirs)
        {
            var files = sysOps.GetFilesRecursively(dir);
            legacyTotal += files.Sum(f => f.SizeBytes);
        }
        swBefore.Stop();

        // AFTER (Cold): DeveloperScanner bounded-parallel + pruned + lazy sizing
        DeveloperScanner scanner = CreateScanner(includeGlobalCaches: false);
        var swCold = Stopwatch.StartNew();
        var coldItems = new List<CleanupItem>();
        await foreach (CleanupItem item in scanner.ScanAsync(new ScanRequest { IncludeProtectedItems = false, ForceRefresh = true }))
            coldItems.Add(item);
        swCold.Stop();

        // AFTER (Warm cache): DeveloperScanner repeat scan
        var swWarm = Stopwatch.StartNew();
        var warmItems = new List<CleanupItem>();
        await foreach (CleanupItem item in scanner.ScanAsync(new ScanRequest { IncludeProtectedItems = false, ForceRefresh = false }))
            warmItems.Add(item);
        swWarm.Stop();

        Assert.Equal(projectCount, legacyDirs.Count);
        Assert.Equal(projectCount, coldItems.Count);
        Assert.Equal(projectCount, warmItems.Count);
        Assert.Equal(legacyTotal, coldItems.Sum(i => i.SizeBytes));
        Assert.Equal(legacyTotal, warmItems.Sum(i => i.SizeBytes));

        _output.WriteLine($"BENCHMARK_RESULT|projects={projectCount}|legacy_ms={swBefore.ElapsedMilliseconds}|dev_cold_ms={swCold.ElapsedMilliseconds}|dev_cached_ms={swWarm.ElapsedMilliseconds}|total_bytes={legacyTotal}");
    }

    private static void CreateFile(string path, int byteCount)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[byteCount]);
    }
}
