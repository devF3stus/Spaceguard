using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SpaceGuard.Core.Safety;
using SpaceGuard.Core.Scanning;
using SpaceGuard.Core.Services;

namespace SpaceGuard.Tests;

public sealed class ScanSchedulerTests : IDisposable
{
    private readonly string _tempRoot;

    public ScanSchedulerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"SpaceGuard_Sched_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    private sealed class StubDriveTypeDetector : IDriveTypeDetector
    {
        private readonly StorageMediaKind _kind;
        public StubDriveTypeDetector(StorageMediaKind kind) => _kind = kind;
        public StorageMediaKind Detect(string? pathOrDriveRoot) => _kind;
    }

    private sealed class MockThreadPriorityBackend : IThreadPriorityBackend
    {
        private readonly bool _beginSucceeds;
        private readonly bool _throwOnCalls;
        public int BeginCount { get; private set; }
        public int EndCount { get; private set; }

        public MockThreadPriorityBackend(bool beginSucceeds = true, bool throwOnCalls = false)
        {
            _beginSucceeds = beginSucceeds;
            _throwOnCalls = throwOnCalls;
        }

        public bool TryBeginBackgroundMode()
        {
            BeginCount++;
            if (_throwOnCalls)
                throw new InvalidOperationException("Simulated P/Invoke error");
            return _beginSucceeds;
        }

        public void EndBackgroundMode()
        {
            EndCount++;
            if (_throwOnCalls)
                throw new InvalidOperationException("Simulated P/Invoke error");
        }
    }

    [Theory]
    [InlineData(ScanResourceMode.Background, StorageMediaKind.Hdd, 12, 1)]
    [InlineData(ScanResourceMode.Balanced, StorageMediaKind.Hdd, 12, 2)]
    [InlineData(ScanResourceMode.Fast, StorageMediaKind.Hdd, 12, 3)]
    [InlineData(ScanResourceMode.Background, StorageMediaKind.Ssd, 12, 2)]
    [InlineData(ScanResourceMode.Balanced, StorageMediaKind.Ssd, 12, 4)]
    [InlineData(ScanResourceMode.Fast, StorageMediaKind.Ssd, 12, 6)]
    [InlineData(ScanResourceMode.Background, StorageMediaKind.Unknown, 12, 1)]
    [InlineData(ScanResourceMode.Balanced, StorageMediaKind.Unknown, 12, 3)]
    [InlineData(ScanResourceMode.Fast, StorageMediaKind.Unknown, 12, 4)]
    public void ComputeConcurrencyLimit_RespectsDriveTypeAndResourceMode(
        ScanResourceMode mode,
        StorageMediaKind media,
        int cores,
        int expected)
    {
        Assert.Equal(expected, ScanScheduler.ComputeConcurrencyLimit(mode, media, cores));
    }

    [Fact]
    public async Task SharedBudget_NeverExceedsConcurrencyLimitAcrossConcurrentCallers()
    {
        var scheduler = new ScanScheduler(
            ScanResourceMode.Balanced,
            new StubDriveTypeDetector(StorageMediaKind.Hdd), // limit = 2
            new MockThreadPriorityBackend(),
            processorCount: 12);

        int currentConcurrent = 0;
        int maxObservedConcurrent = 0;

        Task[] workItems = Enumerable.Range(0, 12).Select(_ => scheduler.RunWorkItemAsync(
            "C:\\",
            ScanPriority.User,
            () =>
            {
                int active = Interlocked.Increment(ref currentConcurrent);
                int snapshot;
                do
                {
                    snapshot = Volatile.Read(ref maxObservedConcurrent);
                    if (active <= snapshot) break;
                }
                while (Interlocked.CompareExchange(ref maxObservedConcurrent, active, snapshot) != snapshot);

                Thread.Sleep(25);
                Interlocked.Decrement(ref currentConcurrent);
            })).ToArray();

        await Task.WhenAll(workItems);

        Assert.Equal(0, scheduler.InFlightCount);
        Assert.InRange(maxObservedConcurrent, 1, 2);
    }

    [Fact]
    public async Task BackgroundWork_YieldsWhileUserScanScopeActive_AndResumesAfterDispose()
    {
        var scheduler = new ScanScheduler(
            ScanResourceMode.Balanced,
            new StubDriveTypeDetector(StorageMediaKind.Ssd),
            new MockThreadPriorityBackend(),
            processorCount: 8);

        var backgroundExecuted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task bgTask;

        using (scheduler.BeginUserScanScope())
        {
            Assert.Equal(1, scheduler.ActiveUserScans);

            bgTask = scheduler.RunWorkItemAsync(
                "C:\\",
                ScanPriority.Background,
                () => backgroundExecuted.TrySetResult());

            // Background task must remain paused while user scan is active.
            await Task.Delay(60);
            Assert.False(backgroundExecuted.Task.IsCompleted);

            // User-priority work still runs immediately.
            int userValue = await scheduler.RunWorkItemAsync("C:\\", ScanPriority.User, () => 42);
            Assert.Equal(42, userValue);
            Assert.False(backgroundExecuted.Task.IsCompleted);
        }

        Assert.Equal(0, scheduler.ActiveUserScans);
        await Task.WhenAny(bgTask, Task.Delay(TimeSpan.FromSeconds(2)));
        Assert.True(backgroundExecuted.Task.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task QueuedBackgroundWaiter_HonorsCancellationCleanly()
    {
        var scheduler = new ScanScheduler(
            ScanResourceMode.Background,
            new StubDriveTypeDetector(StorageMediaKind.Hdd),
            new MockThreadPriorityBackend(),
            processorCount: 8);

        using var cts = new CancellationTokenSource();
        using (scheduler.BeginUserScanScope())
        {
            Task<IDisposable> waiter = scheduler.AcquireSlotAsync("C:\\", ScanPriority.Background, cts.Token);
            Assert.False(waiter.IsCompleted);

            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await waiter);
        }

        Assert.Equal(0, scheduler.InFlightCount);
    }

    [Theory]
    [InlineData(true, false, 1, 1)]
    [InlineData(false, false, 1, 0)]
    [InlineData(false, true, 1, 0)]
    public void ThreadPriorityScope_PairsBeginAndEndSafely_AndRestoresThreadPriority(
        bool beginSucceeds,
        bool throwsOnCall,
        int expectedBegins,
        int expectedEnds)
    {
        var backend = new MockThreadPriorityBackend(beginSucceeds, throwsOnCall);
        ThreadPriority original = Thread.CurrentThread.Priority;

        using (var scope = new ThreadPriorityScope(backend, enableBackgroundMode: true))
        {
            Assert.Equal(ThreadPriority.BelowNormal, Thread.CurrentThread.Priority);
        }

        Assert.Equal(original, Thread.CurrentThread.Priority);
        Assert.Equal(expectedBegins, backend.BeginCount);
        Assert.Equal(expectedEnds, backend.EndCount);
    }

    [Fact]
    public async Task DeveloperScanner_CompletesWithoutDeadlock_UnderBackgroundSingleConcurrencyLimit()
    {
        string projDir = Path.Combine(_tempRoot, "single-worker-proj");
        string nmDir = Path.Combine(projDir, "node_modules", "pkg");
        Directory.CreateDirectory(nmDir);
        File.WriteAllText(Path.Combine(projDir, "package.json"), "{\"name\":\"solo\"}");
        File.WriteAllText(Path.Combine(projDir, "package-lock.json"), "{}");
        File.WriteAllBytes(Path.Combine(nmDir, "index.js"), new byte[1024]);

        var scheduler = new ScanScheduler(
            ScanResourceMode.Background,
            new StubDriveTypeDetector(StorageMediaKind.Hdd), // concurrency = 1
            new MockThreadPriorityBackend(),
            processorCount: 8);

        var logger = new LoggerService(Path.Combine(_tempRoot, "dev.log"));
        var classifier = new TierClassifier(
            new PathGuard(new WindowsPathSystem()),
            new TierClassifierOptions
            {
                UserTempDirectory = Path.Combine(_tempRoot, "iso-temp"),
                LocalAppDataDirectory = Path.Combine(_tempRoot, "iso-local")
            });

        var scanner = new DeveloperScanner(
            classifier,
            logger,
            new DeveloperScannerOptions
            {
                SearchRoots = new[] { _tempRoot },
                IncludeDefaultGlobalCaches = false,
                CacheFilePath = Path.Combine(_tempRoot, "dev-cache.json")
            },
            scheduler);

        var items = new List<Core.Scanning.CleanupItem>();
        await foreach (Core.Scanning.CleanupItem item in scanner.ScanAsync(new ScanRequest
        {
            TargetRoots = new[] { _tempRoot },
            IncludeProtectedItems = false,
            ForceRefresh = true
        }))
        {
            items.Add(item);
        }

        Assert.Single(items);
        Assert.Equal(1024, items[0].SizeBytes);
        Assert.Equal(0, scheduler.InFlightCount);
        Assert.Equal(0, scheduler.ActiveUserScans);
    }

    [Fact]
    public void SettingsService_PersistsAndNormalizes_ScanResourceMode()
    {
        string path = Path.Combine(_tempRoot, "settings.json");
        var service = new SettingsService(path);

        Assert.Equal(ScanResourceMode.Balanced, service.Load().ScanResourceMode);

        service.Save(new SpaceGuardSettings { ScanResourceMode = ScanResourceMode.Background });
        Assert.Equal(ScanResourceMode.Background, service.Load().ScanResourceMode);

        service.Save(new SpaceGuardSettings { ScanResourceMode = ScanResourceMode.Fast });
        Assert.Equal(ScanResourceMode.Fast, service.Load().ScanResourceMode);

        service.Save(new SpaceGuardSettings { ScanResourceMode = (ScanResourceMode)999 });
        Assert.Equal(ScanResourceMode.Balanced, service.Load().ScanResourceMode);
    }
}
