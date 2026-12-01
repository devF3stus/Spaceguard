using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using SpaceGuard.Core.Safety;
using SpaceGuard.Core.Scanning;
using Xunit;

namespace SpaceGuard.Tests;

public class TierClassifierTests
{
    private static TierClassifier CreateClassifier(IEnumerable<string>? exclusions = null, FakePathSystem? fs = null)
    {
        var pathSystem = fs ?? new FakePathSystem();
        var guardOptions = new PathGuardOptions
        {
            WindowsDirectory = @"C:\Windows",
            ProgramFilesDirectory = @"C:\Program Files",
            ProgramFilesX86Directory = @"C:\Program Files (x86)",
            ProgramDataDirectory = @"C:\ProgramData",
            UserProfileDirectory = @"C:\Users\Alice",
            AppDataRoamingDirectory = @"C:\Users\Alice\AppData\Roaming",
            AppDataLocalDirectory = @"C:\Users\Alice\AppData\Local",
            SystemDriveRoot = @"C:\"
        };

        var guard = new PathGuard(pathSystem, guardOptions, exclusions);

        var classifierOptions = new TierClassifierOptions
        {
            WindowsDirectory = @"C:\Windows",
            UserProfileDirectory = @"C:\Users\Alice",
            LocalAppDataDirectory = @"C:\Users\Alice\AppData\Local",
            RoamingAppDataDirectory = @"C:\Users\Alice\AppData\Roaming",
            ProgramDataDirectory = @"C:\ProgramData",
            UserTempDirectory = @"C:\Users\Alice\AppData\Local\Temp",
            DownloadsDirectory = @"C:\Users\Alice\Downloads"
        };

        return new TierClassifier(guard, classifierOptions);
    }

    [Theory]
    [InlineData(@"C:\Windows\System32\cmd.exe")]
    [InlineData(@"C:\Program Files\App\app.exe")]
    [InlineData(@"C:\")]
    [InlineData(@"C:\Users\Alice")]
    [InlineData(@"C:\ProgramData\Microsoft\Windows\WER\ReportArchive\report")]
    public void ProtectedLocations_AlwaysClassifyAsProtected(string path)
    {
        TierClassifier classifier = CreateClassifier();

        TierClassification result = classifier.Classify(path);

        Assert.Equal(SafetyTier.Protected, result.Tier);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason));
    }

    [Fact]
    public void JunctionToWindows_AndUserExcludedPath_ClassifyAsProtected()
    {
        var fs = new FakePathSystem();
        fs.FinalPaths[@"C:\Projects\App\link"] = @"C:\Windows\System32";
        TierClassifier classifier = CreateClassifier(exclusions: new[] { @"C:\Users\Alice\AppData\Local\Temp\Keep" }, fs: fs);

        TierClassification junction = classifier.Classify(@"C:\Projects\App\link");
        TierClassification excluded = classifier.Classify(@"C:\Users\Alice\AppData\Local\Temp\Keep\file.tmp");

        Assert.Equal(SafetyTier.Protected, junction.Tier);
        Assert.Equal(SafetyTier.Protected, excluded.Tier);
    }

    [Theory]
    [InlineData(@"C:\Users\Alice\AppData\Local\Temp\installer.tmp")]
    [InlineData(@"C:\Windows\Temp\setup.log")]
    [InlineData(@"C:\Users\Alice\AppData\Local\Google\Chrome\User Data\Default\Cache\f_0001")]
    [InlineData(@"C:\Users\Alice\AppData\Local\Microsoft\Edge\User Data\Profile 1\Code Cache\js")]
    [InlineData(@"C:\Users\Alice\AppData\Local\BraveSoftware\Brave-Browser\User Data\Default\GPUCache\data_0")]
    [InlineData(@"C:\Users\Alice\AppData\Roaming\Mozilla\Firefox\Profiles\abc.default\cache2\entries\1234")]
    [InlineData(@"C:\Users\Alice\AppData\Local\Microsoft\Windows\Explorer\thumbcache_256.db")]
    [InlineData(@"C:\Users\Alice\AppData\Local\CrashDumps\app.exe.1234.dmp")]
    [InlineData(@"C:\Users\Alice\AppData\Local\Microsoft\Windows\WER\ReportArchive\AppCrash_1")]
    [InlineData(@"C:\Users\Alice\AppData\Local\Microsoft\Windows\WER\ReportQueue\AppCrash_2")]
    public void AllowlistedSafeLocations_ClassifyAsSafeWithReason(string path)
    {
        TierClassifier classifier = CreateClassifier();

        TierClassification result = classifier.Classify(path);

        Assert.Equal(SafetyTier.Safe, result.Tier);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason));
    }

    [Theory]
    [InlineData(@"C:\Projects\Malkia\node_modules")]
    [InlineData(@"C:\Projects\Malkia\.next")]
    [InlineData(@"C:\Projects\Malkia\dist")]
    [InlineData(@"C:\Projects\Malkia\build")]
    [InlineData(@"C:\Projects\Api\.venv")]
    [InlineData(@"C:\Projects\Api\__pycache__")]
    [InlineData(@"C:\Projects\RustApp\target")]
    [InlineData(@"C:\Projects\DotNetApp\bin")]
    [InlineData(@"C:\Projects\DotNetApp\obj")]
    [InlineData(@"C:\Projects\AndroidApp\.gradle")]
    [InlineData(@"C:\Projects\Mono\.turbo")]
    [InlineData(@"C:\Projects\Web\.parcel-cache")]
    public void ProjectArtifacts_ClassifyAsSafeWithReinstallHint(string path)
    {
        TierClassifier classifier = CreateClassifier();

        TierClassification result = classifier.Classify(path, new ClassificationContext(IsDirectory: true, IsProjectArtifact: true, HasLockfile: true));

        Assert.Equal(SafetyTier.Safe, result.Tier);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason));
        Assert.False(string.IsNullOrWhiteSpace(result.ReinstallHint));
        Assert.Null(result.RiskNotes);
    }

    [Fact]
    public void NodeModulesWithoutLockfile_IncludesRiskNoteAndReinstallHint()
    {
        TierClassifier classifier = CreateClassifier();

        TierClassification result = classifier.Classify(
            @"C:\Projects\Legacy\node_modules",
            new ClassificationContext(IsDirectory: true, IsProjectArtifact: true, HasLockfile: false));

        Assert.Equal(SafetyTier.Safe, result.Tier);
        Assert.NotNull(result.RiskNotes);
        Assert.Contains("lockfile", result.RiskNotes, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("npm install", result.ReinstallHint, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(@"C:\Windows\SoftwareDistribution\Download\update.cab")]
    [InlineData(@"C:\Windows.old\Windows\explorer.exe")]
    [InlineData(@"C:\Users\Alice\Downloads\setup.exe")]
    [InlineData(@"C:\Users\Alice\Downloads\sdk.msi")]
    [InlineData(@"C:\Users\Alice\Downloads\ubuntu.iso")]
    [InlineData(@"C:\Users\Alice\Downloads\archive.zip")]
    [InlineData(@"C:\Users\Alice\Downloads\backup.7z")]
    [InlineData(@"C:\Users\Alice\.nuget\packages")]
    [InlineData(@"C:\Users\Alice\AppData\Local\npm-cache")]
    [InlineData(@"C:\Users\Alice\AppData\Local\pnpm\store")]
    [InlineData(@"C:\Users\Alice\AppData\Local\Yarn\Cache")]
    [InlineData(@"C:\Users\Alice\AppData\Local\pip\Cache")]
    [InlineData(@"C:\Users\Alice\.gradle\caches")]
    [InlineData(@"C:\Users\Alice\.cargo\registry")]
    [InlineData(@"C:\Users\Alice\AppData\Local\Docker\wsl\data")]
    public void ExplicitCautionLocations_ClassifyAsCautionNeverSafe(string path)
    {
        TierClassifier classifier = CreateClassifier();

        TierClassification result = classifier.Classify(path, new ClassificationContext(IsDirectory: true));

        Assert.Equal(SafetyTier.Caution, result.Tier);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason));
    }

    [Theory]
    [InlineData(@"C:\Users\Alice\Documents\report.pdf")]
    [InlineData(@"C:\CustomData\file.dat")]
    [InlineData(@"C:\Users\Alice\Desktop\todo.txt")]
    public void UnrecognizedLocations_DefaultToCautionNeverSafe(string path)
    {
        TierClassifier classifier = CreateClassifier();

        TierClassification result = classifier.Classify(path);

        Assert.Equal(SafetyTier.Caution, result.Tier);
        Assert.Contains("Unrecognized", result.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CleanupItem_DefaultsToCaution_AndRespectsSelectionRules()
    {
        var defaultItem = new CleanupItem { Path = @"C:\Custom\a.bin" };
        var safeItem = new CleanupItem { Path = @"C:\Temp\a.tmp", Tier = SafetyTier.Safe };
        var safeKeeper = new CleanupItem { Path = @"C:\Photos\img.jpg", Tier = SafetyTier.Safe, IsRecommendedKeep = true };
        var protectedItem = new CleanupItem { Path = @"C:\Windows\win.ini", Tier = SafetyTier.Protected };

        Assert.Equal(SafetyTier.Caution, defaultItem.Tier);
        Assert.False(defaultItem.IsSelectedByDefault);
        Assert.True(safeItem.IsSelectedByDefault);
        Assert.False(safeKeeper.IsSelectedByDefault);
        Assert.False(protectedItem.IsSelectedByDefault);
        Assert.True(protectedItem.IsProtected);
    }

    [Fact]
    public void ScannerRegistry_LooksUpById_AndRejectsDuplicates()
    {
        var s1 = new DummyScanner("temp", "Temporary files");
        var s2 = new DummyScanner("dev", "Developer cleanup");

        var registry = new ScannerRegistry(new[] { s1, s2 });

        Assert.Equal(2, registry.Scanners.Count);
        Assert.Same(s1, registry.GetById("TEMP"));
        Assert.False(registry.TryGetById("missing", out _));
        Assert.Throws<ArgumentException>(() => new ScannerRegistry(new[] { s1, new DummyScanner("TEMP", "Dup") }));
    }

    private sealed class DummyScanner : IScanner
    {
        public DummyScanner(string id, string name) { Id = id; Name = name; }
        public string Id { get; }
        public string Name { get; }
        public string Subtitle => string.Empty;
        public string Description => string.Empty;
        public string EstimatedDuration => "~1s";
        public ScanRiskBadge RiskBadge => ScanRiskBadge.Low;
        public bool ShowWindowsSafetyBanner => false;
        public bool RequiresRootSelection => false;

        public async IAsyncEnumerable<CleanupItem> ScanAsync(
            ScanRequest request,
            IProgress<ScanProgress>? progress = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }
}
