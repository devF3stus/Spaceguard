using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SpaceGuard.Core.Safety;
using SpaceGuard.Core.Services;

namespace SpaceGuard.Tests;

public sealed class Phase5RecycleBinTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly LoggerService _logger;

    public Phase5RecycleBinTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"SpaceGuard_Phase5_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        _logger = new LoggerService(Path.Combine(_tempRoot, "audit.log"));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
        }
    }

    private SafeDeleter CreateDeleter(IRecycleBinBackend backend, IPathSystem? pathSystem = null)
    {
        IPathSystem ps = pathSystem ?? new WindowsPathSystem();
        var guard = new PathGuard(ps);
        return new SafeDeleter(guard, ps, backend, _logger);
    }

    [Fact]
    public async Task DeleteBatchAsync_BatchesValidItemsIntoSingleBackendCall_AndCachesBinLimitPerDrive()
    {
        const int fileCount = 50;
        var requests = new List<SafeDeleteRequest>(fileCount);
        for (int i = 0; i < fileCount; i++)
        {
            string file = Path.Combine(_tempRoot, $"item_{i:D3}.tmp");
            await File.WriteAllBytesAsync(file, new byte[1024]);
            requests.Add(new SafeDeleteRequest(file, "Temp", SafetyTier.Safe, KnownSizeBytes: 1024));
        }

        var backend = new BatchTrackingRecycleBinBackend();
        SafeDeleter deleter = CreateDeleter(backend);

        SafeDeleteBatchResult result = await deleter.DeleteBatchAsync(requests);

        Assert.Equal(fileCount, result.RecycledCount);
        Assert.Equal(0, result.FailedCount);
        Assert.Equal(0, result.RefusedCount);
        Assert.Equal(0, result.SkippedCount);
        Assert.Equal(fileCount * 1024L, result.MovedToRecycleBinBytes);
        Assert.Equal(0, result.SpaceActuallyFreedBytes);
        Assert.Equal(0, backend.SingleCallCount);
        Assert.Equal(1, backend.BatchCallCount);
        Assert.Equal(fileCount, backend.BatchedItemCounts[0]);
        Assert.Equal(1, backend.LimitReadCallCount);
        Assert.All(requests, r => Assert.False(File.Exists(r.Path)));
    }

    [Fact]
    public async Task DeleteBatchAsync_MixedBatch_PreservesOriginalOrder_AndOnlyBatchesEligibleItems()
    {
        string protectedPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "notepad.exe");
        string missingPath = Path.Combine(_tempRoot, "missing_item.tmp");
        string lockedPath = Path.Combine(_tempRoot, "locked.log");
        string validOne = Path.Combine(_tempRoot, "valid1.tmp");
        string validTwo = Path.Combine(_tempRoot, "valid2.tmp");

        await File.WriteAllBytesAsync(lockedPath, new byte[256]);
        await File.WriteAllBytesAsync(validOne, new byte[1500]);
        await File.WriteAllBytesAsync(validTwo, new byte[2500]);

        var requests = new[]
        {
            new SafeDeleteRequest(protectedPath, "System", SafetyTier.Protected),
            new SafeDeleteRequest(validOne, "Temp", SafetyTier.Safe),
            new SafeDeleteRequest(missingPath, "Temp", SafetyTier.Safe),
            new SafeDeleteRequest(lockedPath, "Logs", SafetyTier.Safe),
            new SafeDeleteRequest(validTwo, "Temp", SafetyTier.Safe)
        };

        var backend = new BatchTrackingRecycleBinBackend();
        SafeDeleter deleter = CreateDeleter(backend);

        SafeDeleteBatchResult result;
        await using (var _ = new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            result = await deleter.DeleteBatchAsync(requests);
        }

        Assert.Equal(5, result.Items.Count);
        Assert.Equal(SafeDeleteOutcome.RefusedProtected, result.Items[0].Outcome);
        Assert.Equal(SafeDeleteOutcome.Recycled, result.Items[1].Outcome);
        Assert.Equal(SafeDeleteOutcome.AlreadyMissing, result.Items[2].Outcome);
        Assert.Equal(SafeDeleteOutcome.SkippedInUse, result.Items[3].Outcome);
        Assert.Equal(SafeDeleteOutcome.Recycled, result.Items[4].Outcome);

        Assert.Equal(1, backend.BatchCallCount);
        Assert.Equal(2, backend.BatchedItemCounts[0]);
        Assert.Equal(2, result.RecycledCount);
        Assert.Equal(1, result.RefusedCount);
        Assert.Equal(1, result.SkippedCount);
        Assert.Equal(0, result.FailedCount);
        Assert.Equal(4000, result.MovedToRecycleBinBytes);
    }

    [Fact]
    public async Task DeleteBatchAsync_MapsPartialBatchFailures_WithoutAbortingHealthyItems()
    {
        var fileInUse = Path.Combine(_tempRoot, "inuse.bin");
        var fileDenied = Path.Combine(_tempRoot, "denied.bin");
        var fileTooBig = Path.Combine(_tempRoot, "toobig.bin");
        var fileHealthy = Path.Combine(_tempRoot, "healthy.bin");

        await File.WriteAllBytesAsync(fileInUse, new byte[100]);
        await File.WriteAllBytesAsync(fileDenied, new byte[200]);
        await File.WriteAllBytesAsync(fileTooBig, new byte[300]);
        await File.WriteAllBytesAsync(fileHealthy, new byte[400]);

        var backend = new BatchTrackingRecycleBinBackend
        {
            PerPathOverride = path =>
            {
                if (string.Equals(path, fileInUse, StringComparison.OrdinalIgnoreCase))
                    return new RecycleBinOperationResult(false, RecycleBinFailureKind.InUse, "In use");
                if (string.Equals(path, fileDenied, StringComparison.OrdinalIgnoreCase))
                    return new RecycleBinOperationResult(false, RecycleBinFailureKind.AccessDenied, "Access denied");
                if (string.Equals(path, fileTooBig, StringComparison.OrdinalIgnoreCase))
                    return new RecycleBinOperationResult(false, RecycleBinFailureKind.TooLargeForRecycleBin, "Too large");
                return null;
            }
        };
        SafeDeleter deleter = CreateDeleter(backend);

        SafeDeleteBatchResult result = await deleter.DeleteBatchAsync(new[]
        {
            new SafeDeleteRequest(fileInUse, "Temp", SafetyTier.Safe),
            new SafeDeleteRequest(fileDenied, "Temp", SafetyTier.Safe),
            new SafeDeleteRequest(fileTooBig, "Temp", SafetyTier.Safe),
            new SafeDeleteRequest(fileHealthy, "Temp", SafetyTier.Safe)
        });

        Assert.Equal(SafeDeleteOutcome.SkippedInUse, result.Items[0].Outcome);
        Assert.Equal(SafeDeleteOutcome.AccessDenied, result.Items[1].Outcome);
        Assert.Equal(SafeDeleteOutcome.RefusedExceedsRecycleBinLimit, result.Items[2].Outcome);
        Assert.Equal(SafeDeleteOutcome.Recycled, result.Items[3].Outcome);

        Assert.Equal(1, result.RecycledCount);
        Assert.Equal(1, result.SkippedCount);
        Assert.Equal(1, result.FailedCount);
        Assert.Equal(1, result.RefusedCount);
        Assert.Equal(400, result.MovedToRecycleBinBytes);
    }

    [Fact]
    public async Task DeleteBatchAsync_ThrottlesProgressReports_AndAlwaysReportsFinalCount()
    {
        const int fileCount = 100;
        var requests = new List<SafeDeleteRequest>(fileCount);
        for (int i = 0; i < fileCount; i++)
        {
            string file = Path.Combine(_tempRoot, $"burst_{i:D3}.tmp");
            await File.WriteAllBytesAsync(file, new byte[512]);
            requests.Add(new SafeDeleteRequest(file, "Temp", SafetyTier.Safe, KnownSizeBytes: 512));
        }

        var reports = new List<SafeDeleteProgress>();
        var progress = new SyncProgressRecorder<SafeDeleteProgress>(reports.Add);
        var backend = new BatchTrackingRecycleBinBackend();
        SafeDeleter deleter = CreateDeleter(backend);

        SafeDeleteBatchResult result = await deleter.DeleteBatchAsync(requests, new SafeDeleteOptions(), progress);

        Assert.Equal(fileCount, result.RecycledCount);
        Assert.NotEmpty(reports);
        Assert.True(reports.Count < 30, $"Expected throttled progress reports << 100, got {reports.Count}.");
        Assert.Equal(fileCount, reports[^1].Completed);
        Assert.Equal(fileCount, reports[^1].Total);
        Assert.Equal(fileCount * 512L, reports[^1].MovedToRecycleBinBytes);
    }

    [Fact]
    public async Task DeleteBatchAsync_HonorsCancellationToken_PreCancelledAndMidBatch()
    {
        var requests = new List<SafeDeleteRequest>();
        for (int i = 0; i < 10; i++)
        {
            string file = Path.Combine(_tempRoot, $"cancel_{i:D2}.tmp");
            await File.WriteAllBytesAsync(file, new byte[256]);
            requests.Add(new SafeDeleteRequest(file, "Temp", SafetyTier.Safe, KnownSizeBytes: 256));
        }

        var backend = new BatchTrackingRecycleBinBackend();
        SafeDeleter deleter = CreateDeleter(backend);

        using (var preCancelled = new CancellationTokenSource())
        {
            preCancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                deleter.DeleteBatchAsync(requests, new SafeDeleteOptions(), cancellationToken: preCancelled.Token));
        }
        Assert.Equal(0, backend.BatchCallCount);

        using var midCts = new CancellationTokenSource();
        int recycledBeforeCancel = 0;
        backend.AfterItemHook = index =>
        {
            recycledBeforeCancel++;
            if (index == 2)
                midCts.Cancel();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            deleter.DeleteBatchAsync(requests, new SafeDeleteOptions(), cancellationToken: midCts.Token));

        Assert.Equal(3, recycledBeforeCancel);
        Assert.True(File.Exists(requests[^1].Path));
    }

    [Fact]
    public async Task DeleteBatchAsync_DryRun_DoesNotInvokeBatchBackend()
    {
        var requests = new List<SafeDeleteRequest>();
        for (int i = 0; i < 5; i++)
        {
            string file = Path.Combine(_tempRoot, $"dry_{i}.tmp");
            await File.WriteAllBytesAsync(file, new byte[1024]);
            requests.Add(new SafeDeleteRequest(file, "Temp", SafetyTier.Safe, KnownSizeBytes: 1024));
        }

        var backend = new BatchTrackingRecycleBinBackend();
        SafeDeleter deleter = CreateDeleter(backend);

        SafeDeleteBatchResult result = await deleter.DeleteBatchAsync(requests, new SafeDeleteOptions(DryRun: true));

        Assert.Equal(5, result.RecycledCount);
        Assert.Equal(5 * 1024L, result.MovedToRecycleBinBytes);
        Assert.All(result.Items, item => Assert.Equal(SafeDeleteOutcome.DryRunSimulated, item.Outcome));
        Assert.Equal(0, backend.BatchCallCount);
        Assert.Equal(0, backend.SingleCallCount);
        Assert.All(requests, r => Assert.True(File.Exists(r.Path)));
    }

    [Fact]
    public void WindowsRecycleBinBackend_EmptyOrNullBatch_BehavesSafely()
    {
        var backend = new WindowsRecycleBinBackend();
        IReadOnlyList<RecycleBinOperationResult> empty = backend.SendBatchToRecycleBin(Array.Empty<(string, bool)>());
        Assert.Empty(empty);

        Assert.Throws<ArgumentNullException>(() => backend.SendBatchToRecycleBin(null!));
    }

    private sealed class BatchTrackingRecycleBinBackend : IRecycleBinBackend
    {
        public int LimitReadCallCount { get; private set; }
        public int SingleCallCount { get; private set; }
        public int BatchCallCount { get; private set; }
        public List<int> BatchedItemCounts { get; } = new();
        public Func<string, RecycleBinOperationResult?>? PerPathOverride { get; set; }
        public Action<int>? AfterItemHook { get; set; }

        public long? ReadRecycleBinLimitBytes(string driveRoot)
        {
            LimitReadCallCount++;
            return 100L * 1024L * 1024L;
        }

        public long GetRecycleBinSizeBytes(string? driveRoot = null) => 0;

        public RecycleBinOperationResult SendToRecycleBin(string path, bool isDirectory)
        {
            SingleCallCount++;
            return RecycleOne(path);
        }

        public IReadOnlyList<RecycleBinOperationResult> SendBatchToRecycleBin(
            IReadOnlyList<(string Path, bool IsDirectory)> items,
            Action<int, RecycleBinOperationResult>? onItemCompleted = null,
            CancellationToken cancellationToken = default)
        {
            BatchCallCount++;
            BatchedItemCounts.Add(items.Count);

            var results = new RecycleBinOperationResult[items.Count];
            for (int i = 0; i < items.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                RecycleBinOperationResult res = RecycleOne(items[i].Path);
                results[i] = res;
                onItemCompleted?.Invoke(i, res);
                AfterItemHook?.Invoke(i);
            }
            return results;
        }

        public RecycleBinOperationResult EmptyRecycleBin(string? driveRoot = null) =>
            new(true, RecycleBinFailureKind.None, "Emptied fake Recycle Bin.");

        private RecycleBinOperationResult RecycleOne(string path)
        {
            RecycleBinOperationResult? custom = PerPathOverride?.Invoke(path);
            if (custom != null)
                return custom;

            if (File.Exists(path))
                File.Delete(path);
            else if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);

            return new RecycleBinOperationResult(true, RecycleBinFailureKind.None, "Moved to fake Recycle Bin.");
        }
    }

    private sealed class SyncProgressRecorder<T> : IProgress<T>
    {
        private readonly Action<T> _callback;
        private readonly object _gate = new();

        public SyncProgressRecorder(Action<T> callback) => _callback = callback;

        public void Report(T value)
        {
            lock (_gate)
            {
                _callback(value);
            }
        }
    }
}
