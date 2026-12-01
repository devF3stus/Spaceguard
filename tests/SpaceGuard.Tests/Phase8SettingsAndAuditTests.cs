using System;
using System.IO;
using System.Text.Json;
using SpaceGuard.Core.Safety;
using SpaceGuard.Core.Services;
using Xunit;

namespace SpaceGuard.Tests;

public sealed class Phase8SettingsAndAuditTests : IDisposable
{
    private readonly string _tempRoot;

    public Phase8SettingsAndAuditTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"SpaceGuard_Phase8_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void SettingsService_SaveAndLoad_RoundTripsAndClampsValues()
    {
        string path = Path.Combine(_tempRoot, "settings.json");
        var svc = new SettingsService(path);

        svc.Save(new SpaceGuardSettings
        {
            UserExclusions = new() { @"C:\Projects\KeepMe\", @"c:\projects\keepme" },
            StaleProjectDays = -5,
            OldInstallerDays = 99999,
            DefaultDryRun = true,
            ConfirmationStrictness = ConfirmationStrictness.Strict
        });

        SpaceGuardSettings loaded = svc.Load();

        Assert.Single(loaded.UserExclusions);
        Assert.Equal(@"C:\Projects\KeepMe", loaded.UserExclusions[0]);
        Assert.Equal(90, loaded.StaleProjectDays);
        Assert.Equal(3650, loaded.OldInstallerDays);
        Assert.True(loaded.DefaultDryRun);
        Assert.Equal(ConfirmationStrictness.Strict, loaded.ConfirmationStrictness);
    }

    [Fact]
    public void SettingsService_CorruptJson_FallsBackToSafeDefaults()
    {
        string path = Path.Combine(_tempRoot, "bad-settings.json");
        File.WriteAllText(path, "{ invalid json !!!");
        var svc = new SettingsService(path);

        SpaceGuardSettings loaded = svc.Load();

        Assert.Empty(loaded.UserExclusions);
        Assert.Equal(90, loaded.StaleProjectDays);
        Assert.Equal(90, loaded.OldInstallerDays);
        Assert.False(loaded.DefaultDryRun);
        Assert.Equal(ConfirmationStrictness.Standard, loaded.ConfirmationStrictness);
    }

    [Fact]
    public void SettingsService_AddAndRemoveExclusion_SyncsAndPersistsWithPathGuard()
    {
        string path = Path.Combine(_tempRoot, "settings.json");
        var svc = new SettingsService(path);
        var guard = new PathGuard(new FakePathSystem());

        string protectedFolder = @"C:\Projects\NeverTouch";
        svc.AddExclusionAndSave(protectedFolder, guard);

        Assert.False(guard.Check(@"C:\Projects\NeverTouch\node_modules").IsAllowed);

        // Reload into a fresh PathGuard to confirm persistence across restarts.
        var freshGuard = new PathGuard(new FakePathSystem());
        svc.SyncExclusionsToGuard(svc.Load(), freshGuard);
        Assert.False(freshGuard.Check(@"C:\Projects\NeverTouch\node_modules").IsAllowed);

        svc.RemoveExclusionAndSave(protectedFolder, freshGuard);
        Assert.True(freshGuard.Check(@"C:\Projects\NeverTouch\node_modules").IsAllowed);
    }

    [Fact]
    public void LoggerService_And_AuditLogReader_WriteFilterAndSummarizeMonthlyFreedSpace()
    {
        string logPath = Path.Combine(_tempRoot, "audit.log");
        var logger = new LoggerService(logPath);

        logger.LogAudit("SafeDelete", @"C:\Temp\a.tmp", "Recycled", "SizeBytes=1000 | Category=Temporary files | Tier=Safe | Moved");
        logger.LogAudit("EmptyRecycleBin", "Recycle Bin", "BinEmptied", "SizeBytes=2500 | Category=Recycle Bin | Tier=Caution | Emptied");
        logger.LogAudit("DryRunRecycle", @"C:\Temp\b.tmp", "DryRunSimulated", "SizeBytes=9999 | Category=Temporary files | Tier=Safe | Dry run");
        logger.LogAudit("SafeDelete", @"C:\Windows\System32\cmd.exe", "RefusedProtected", "SizeBytes=0 | Category=System | Tier=Protected | Blocked");

        var entries = AuditLogReader.LoadEntries(logger.AuditJsonlPath, logger.LogFilePath);
        Assert.Equal(4, entries.Count);

        var recycledOnly = AuditLogReader.Filter(entries, AuditDateRangeFilter.AllTime, "Recycled", string.Empty);
        Assert.Single(recycledOnly);
        Assert.Equal(@"C:\Temp\a.tmp", recycledOnly[0].Path);

        var refusedOnly = AuditLogReader.Filter(entries, AuditDateRangeFilter.AllTime, "Refused", "System32");
        Assert.Single(refusedOnly);

        AuditMonthlySummary summary = AuditLogReader.ComputeMonthlySummary(entries, DateTime.UtcNow);
        Assert.Equal(2500, summary.SpaceFreedThisMonthBytes);
        Assert.Equal(1000, summary.MovedToRecycleBinThisMonthBytes);
        Assert.Equal(4, summary.ActionsThisMonth);
        Assert.Equal(1, summary.RecycledCountThisMonth);
        Assert.Equal(1, summary.RefusedOrFailedCountThisMonth);
    }

    [Fact]
    public void AuditLogReader_ComputeMonthlySummary_ExcludesPriorMonths()
    {
        var now = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        string jsonlPath = Path.Combine(_tempRoot, "multi-month.jsonl");

        var entries = new[]
        {
            new AuditLogEntry(now.AddMonths(-1), "EmptyRecycleBin", "Recycle Bin", 50_000, "Recycle Bin", "Caution", "BinEmptied", "Old month"),
            new AuditLogEntry(now.AddHours(-2), "EmptyRecycleBin", "Recycle Bin", 4_000, "Recycle Bin", "Caution", "BinEmptied", "This month"),
            new AuditLogEntry(now.AddHours(-1), "SafeDelete", @"C:\Temp\x.tmp", 1_500, "Temp", "Safe", "Recycled", "This month")
        };

        File.WriteAllLines(jsonlPath, Array.ConvertAll(entries, e => JsonSerializer.Serialize(e)));

        var loaded = AuditLogReader.LoadEntries(jsonlPath);
        AuditMonthlySummary summary = AuditLogReader.ComputeMonthlySummary(loaded, now);

        Assert.Equal(4_000, summary.SpaceFreedThisMonthBytes);
        Assert.Equal(1_500, summary.MovedToRecycleBinThisMonthBytes);
        Assert.Equal(2, summary.ActionsThisMonth);
    }
}
