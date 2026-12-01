using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SpaceGuard.Core.Safety;
using SpaceGuard.Core.Scanning;
using SpaceGuard.Core.Services;
using Xunit;

namespace SpaceGuard.Tests;

public sealed class InstallerScannerTests : IDisposable
{
    private sealed class FakeInstalledAppsProvider : IInstalledAppsProvider
    {
        private readonly IReadOnlyCollection<string> _names;
        public FakeInstalledAppsProvider(params string[] names) => _names = names;
        public IReadOnlyCollection<string> GetInstalledApplicationNames() => _names;
    }

    private readonly string _sandboxRoot;
    private readonly string _downloadsDir;
    private readonly string _packageCacheDir;
    private readonly LoggerService _logger;

    public InstallerScannerTests()
    {
        _sandboxRoot = Path.Combine(Path.GetTempPath(), $"SpaceGuard_InstScan_{Guid.NewGuid():N}");
        _downloadsDir = Path.Combine(_sandboxRoot, "Users", "Alice", "Downloads");
        _packageCacheDir = Path.Combine(_sandboxRoot, "Users", "Alice", "AppData", "Local", "Package Cache");
        Directory.CreateDirectory(_downloadsDir);
        Directory.CreateDirectory(_packageCacheDir);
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

    [Fact]
    public async Task ScanAsync_FindsInstallersAndArchives_DefaultsToCaution_AndMatchesInstalledApps()
    {
        string userProfile = Path.Combine(_sandboxRoot, "Users", "Alice");
        string localAppData = Path.Combine(userProfile, "AppData", "Local");
        string oldInstaller = Path.Combine(_downloadsDir, "VSCodeUserSetup-x64-1.92.exe");
        string recentZip = Path.Combine(_downloadsDir, "notes-archive.zip");
        string isoFile = Path.Combine(_downloadsDir, "ubuntu-24.04.iso");
        string msiCache = Path.Combine(_packageCacheDir, "dotnet-sdk-8.0.msi");
        string ignoredDoc = Path.Combine(_downloadsDir, "tax-return.pdf");

        File.WriteAllBytes(oldInstaller, new byte[4096]);
        File.SetLastWriteTimeUtc(oldInstaller, DateTime.UtcNow.AddDays(-120));
        File.WriteAllBytes(recentZip, new byte[1024]);
        File.SetLastWriteTimeUtc(recentZip, DateTime.UtcNow.AddDays(-5));
        File.WriteAllBytes(isoFile, new byte[8192]);
        File.SetLastWriteTimeUtc(isoFile, DateTime.UtcNow.AddDays(-150));
        File.WriteAllBytes(msiCache, new byte[2048]);
        File.WriteAllBytes(ignoredDoc, new byte[5000]);

        var pathSystem = new WindowsPathSystem();
        var guard = new PathGuard(pathSystem, new PathGuardOptions
        {
            WindowsDirectory = Path.Combine(_sandboxRoot, "Windows"),
            ProgramFilesDirectory = Path.Combine(_sandboxRoot, "Program Files"),
            ProgramFilesX86Directory = Path.Combine(_sandboxRoot, "Program Files (x86)"),
            ProgramDataDirectory = Path.Combine(_sandboxRoot, "ProgramData"),
            UserProfileDirectory = userProfile,
            AppDataRoamingDirectory = Path.Combine(userProfile, "AppData", "Roaming"),
            AppDataLocalDirectory = localAppData,
            SystemDriveRoot = Path.GetPathRoot(_sandboxRoot)
        });
        var classifier = new TierClassifier(guard, new TierClassifierOptions
        {
            WindowsDirectory = Path.Combine(_sandboxRoot, "Windows"),
            UserProfileDirectory = userProfile,
            LocalAppDataDirectory = localAppData,
            RoamingAppDataDirectory = Path.Combine(userProfile, "AppData", "Roaming"),
            ProgramDataDirectory = Path.Combine(_sandboxRoot, "ProgramData"),
            UserTempDirectory = Path.Combine(localAppData, "Temp"),
            DownloadsDirectory = _downloadsDir
        });

        var installedApps = new FakeInstalledAppsProvider("Microsoft Visual Studio Code", "Microsoft .NET SDK 8.0");
        var scanner = new InstallerScanner(classifier, _logger, installedApps, new InstallerScannerOptions
        {
            DownloadsDirectory = _downloadsDir,
            LocalAppDataDirectory = localAppData,
            ProgramDataDirectory = Path.Combine(_sandboxRoot, "ProgramData")
        });

        var items = new List<CleanupItem>();
        await foreach (CleanupItem item in scanner.ScanAsync(new ScanRequest { OldInstallerDays = 90 }))
            items.Add(item);

        Assert.Equal(4, items.Count);
        Assert.DoesNotContain(items, i => i.Name == "tax-return.pdf");
        Assert.All(items, i =>
        {
            Assert.Equal(SafetyTier.Caution, i.Tier);
            Assert.False(i.IsSelectedByDefault);
        });

        CleanupItem vscode = Assert.Single(items, i => i.Name.Contains("VSCode", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("installed", vscode.Reason, StringComparison.OrdinalIgnoreCase);

        var olderThan90 = ScanResultQuery.FilterAndSort(items, new ScanFilterOptions(MinAgeDays: 90));
        Assert.Equal(2, olderThan90.Count);
    }
}
