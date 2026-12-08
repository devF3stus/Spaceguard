using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SpaceGuard.Core.Dashboard;
using SpaceGuard.Core.Services;

namespace SpaceGuard.Tests;

public sealed class DashboardRefreshCoordinatorTests : IDisposable
{
    private readonly string _tempRoot;

    public DashboardRefreshCoordinatorTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"SpaceGuard_DashCoord_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    private static DriveBreakdownSnapshot CreateSnapshot(DateTime scannedAtUtc) =>
        new(
            DriveRoot: "C:\\",
            DriveLabel: "OS",
            TotalBytes: 1000,
            UsedBytes: 500,
            FreeBytes: 500,
            UsedPercent: 50,
            FreePercent: 50,
            SafeReclaimableBytes: 100,
            ScannedAtUtc: scannedAtUtc,
            ScanMethod: "Parallel Enumeration",
            ScanDurationMs: 120,
            Categories: Array.Empty<DashboardCategoryEntry>());

    [Fact]
    public async Task AutomaticRefresh_SkipsScan_WhenCachedSnapshotWithinTtl()
    {
        DateTime now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var coordinator = new DashboardRefreshCoordinator(TimeSpan.FromMilliseconds(10), () => now);
        DriveBreakdownSnapshot fresh = CreateSnapshot(now.AddMinutes(-10));

        int scans = 0;
        bool skippedCallback = false;
        bool ran = await coordinator.RunBackgroundRefreshAsync(
            isManual: false,
            cachedSnapshot: fresh,
            cacheTtl: TimeSpan.FromMinutes(30),
            scanAction: _ =>
            {
                scans++;
                return Task.CompletedTask;
            },
            onSkippedFreshCache: () => skippedCallback = true);

        Assert.False(ran);
        Assert.True(skippedCallback);
        Assert.Equal(0, scans);
    }

    [Theory]
    [InlineData(31, 30)]  // older than TTL
    [InlineData(5, 0)]    // TTL disabled (0 = always refresh)
    public async Task AutomaticRefresh_RunsScan_WhenCacheStaleOrTtlDisabled(int ageMinutes, int ttlMinutes)
    {
        DateTime now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var coordinator = new DashboardRefreshCoordinator(TimeSpan.FromMilliseconds(5), () => now);
        DriveBreakdownSnapshot stale = CreateSnapshot(now.AddMinutes(-ageMinutes));

        int scans = 0;
        bool waitedIdle = false;
        bool ran = await coordinator.RunBackgroundRefreshAsync(
            isManual: false,
            cachedSnapshot: stale,
            cacheTtl: TimeSpan.FromMinutes(ttlMinutes),
            scanAction: _ =>
            {
                scans++;
                return Task.CompletedTask;
            },
            onWaitingIdle: () => waitedIdle = true);

        Assert.True(ran);
        Assert.True(waitedIdle);
        Assert.Equal(1, scans);
    }

    [Fact]
    public async Task AutomaticRefresh_RunsScan_WhenNoCacheExists()
    {
        var coordinator = new DashboardRefreshCoordinator(TimeSpan.FromMilliseconds(5));
        int scans = 0;

        bool ran = await coordinator.RunBackgroundRefreshAsync(
            isManual: false,
            cachedSnapshot: null,
            cacheTtl: TimeSpan.FromMinutes(30),
            scanAction: _ =>
            {
                scans++;
                return Task.CompletedTask;
            });

        Assert.True(ran);
        Assert.Equal(1, scans);
    }

    [Fact]
    public async Task BeginExplicitScanScope_DuringIdleDelay_PreventsBackgroundScanFromStarting()
    {
        var coordinator = new DashboardRefreshCoordinator(TimeSpan.FromSeconds(5));
        var waitingEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int scans = 0;

        Task<bool> bgTask = coordinator.RunBackgroundRefreshAsync(
            isManual: false,
            cachedSnapshot: null,
            cacheTtl: TimeSpan.FromMinutes(30),
            scanAction: _ =>
            {
                scans++;
                return Task.CompletedTask;
            },
            onWaitingIdle: () => waitingEntered.TrySetResult());

        await waitingEntered.Task;
        using (coordinator.BeginExplicitScanScope())
        {
            Assert.True(coordinator.IsExplicitScanActive);
            bool ran = await bgTask;
            Assert.False(ran);
        }

        Assert.False(coordinator.IsExplicitScanActive);
        Assert.Equal(0, scans);
    }

    [Fact]
    public async Task BeginExplicitScanScope_WhileBackgroundScanRunning_CancelsItsTokenPromptly()
    {
        var coordinator = new DashboardRefreshCoordinator(TimeSpan.Zero);
        var scanStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scanCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<bool> bgTask = coordinator.RunBackgroundRefreshAsync(
            isManual: false,
            cachedSnapshot: null,
            cacheTtl: TimeSpan.FromMinutes(30),
            scanAction: async ct =>
            {
                scanStarted.TrySetResult();
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), ct);
                }
                catch (OperationCanceledException)
                {
                    scanCanceled.TrySetResult();
                    throw;
                }
            });

        await scanStarted.Task;
        using (coordinator.BeginExplicitScanScope())
        {
            await Task.WhenAny(scanCanceled.Task, Task.Delay(TimeSpan.FromSeconds(2)));
            Assert.True(scanCanceled.Task.IsCompletedSuccessfully);
        }

        bool ran = await bgTask;
        Assert.False(ran);
    }

    [Fact]
    public async Task AutomaticRefresh_SkippedWhileExplicitScanActive_ManualRefreshRunsRegardless()
    {
        DateTime now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var coordinator = new DashboardRefreshCoordinator(TimeSpan.FromMilliseconds(20), () => now);
        DriveBreakdownSnapshot fresh = CreateSnapshot(now.AddMinutes(-1));

        int autoScans = 0;
        using (coordinator.BeginExplicitScanScope())
        {
            bool autoRan = await coordinator.RunBackgroundRefreshAsync(
                isManual: false,
                cachedSnapshot: null,
                cacheTtl: TimeSpan.FromMinutes(30),
                scanAction: _ =>
                {
                    autoScans++;
                    return Task.CompletedTask;
                });
            Assert.False(autoRan);
        }
        Assert.Equal(0, autoScans);

        int manualScans = 0;
        bool manualRan = await coordinator.RunBackgroundRefreshAsync(
            isManual: true,
            cachedSnapshot: fresh,
            cacheTtl: TimeSpan.FromMinutes(30),
            scanAction: _ =>
            {
                manualScans++;
                return Task.CompletedTask;
            });

        Assert.True(manualRan);
        Assert.Equal(1, manualScans);
    }

    [Fact]
    public void SettingsService_PersistsAndClamps_DashboardCacheTtlMinutes()
    {
        var path = Path.Combine(_tempRoot, "settings.json");
        var service = new SettingsService(path);

        SpaceGuardSettings defaults = service.Load();
        Assert.Equal(30, defaults.DashboardCacheTtlMinutes);

        service.Save(new SpaceGuardSettings { DashboardCacheTtlMinutes = 45 });
        Assert.Equal(45, service.Load().DashboardCacheTtlMinutes);

        service.Save(new SpaceGuardSettings { DashboardCacheTtlMinutes = 0 });
        Assert.Equal(0, service.Load().DashboardCacheTtlMinutes);

        service.Save(new SpaceGuardSettings { DashboardCacheTtlMinutes = -10 });
        Assert.Equal(30, service.Load().DashboardCacheTtlMinutes);

        service.Save(new SpaceGuardSettings { DashboardCacheTtlMinutes = 5000 });
        Assert.Equal(1440, service.Load().DashboardCacheTtlMinutes);
    }
}
