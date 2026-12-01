using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SpaceGuard.Core.Safety;
using SpaceGuard.Core.Services;
using Xunit;

namespace SpaceGuard.Tests;

internal sealed class FakeRecycleBinBackend : IRecycleBinBackend
{
    public long? LimitBytes { get; set; } = 100L * 1024L * 1024L;
    public long CurrentSizeBytes { get; set; }
    public bool EmptyShouldSucceed { get; set; } = true;
    public List<(string Path, bool IsDirectory)> SentItems { get; } = new();
    public int EmptyCalls { get; private set; }

    public long? ReadRecycleBinLimitBytes(string driveRoot) => LimitBytes;
    public long GetRecycleBinSizeBytes(string? driveRoot = null) => CurrentSizeBytes;

    public RecycleBinOperationResult SendToRecycleBin(string path, bool isDirectory)
    {
        SentItems.Add((path, isDirectory));
        if (File.Exists(path))
            File.Delete(path);
        else if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);

        return new RecycleBinOperationResult(true, RecycleBinFailureKind.None, "Moved to fake Recycle Bin.");
    }

    public RecycleBinOperationResult EmptyRecycleBin(string? driveRoot = null)
    {
        EmptyCalls++;
        if (!EmptyShouldSucceed)
            return new RecycleBinOperationResult(false, RecycleBinFailureKind.Failed, "Simulated failure.");

        CurrentSizeBytes = 0;
        return new RecycleBinOperationResult(true, RecycleBinFailureKind.None, "Emptied fake Recycle Bin.");
    }
}

public sealed class SafeDeleterTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _logPath;
    private readonly LoggerService _logger;
    private readonly List<string> _auditMessages = new();

    public SafeDeleterTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"SpaceGuard_SafeDeleter_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        _logPath = Path.Combine(_tempRoot, "audit.log");
        _logger = new LoggerService(_logPath);
        _logger.OnLogMessage += msg => _auditMessages.Add(msg);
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

    private SafeDeleter CreateDeleter(FakeRecycleBinBackend backend, IPathSystem? pathSystem = null, PathGuardOptions? options = null)
    {
        IPathSystem ps = pathSystem ?? new WindowsPathSystem();
        var guard = new PathGuard(ps, options);
        return new SafeDeleter(guard, ps, backend, _logger);
    }

    [Fact]
    public async Task DeleteAsync_RefusesProtectedPath_WithoutCallingBackend()
    {
        var backend = new FakeRecycleBinBackend();
        SafeDeleter deleter = CreateDeleter(backend);
        string protectedPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "notepad.exe");

        SafeDeleteItemResult result = await deleter.DeleteAsync(new SafeDeleteRequest(protectedPath, "System", SafetyTier.Protected));

        Assert.False(result.Succeeded);
        Assert.Equal(SafeDeleteOutcome.RefusedProtected, result.Outcome);
        Assert.Empty(backend.SentItems);
        Assert.Contains(_auditMessages, m => m.Contains("RefusedProtected", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DeleteAsync_DryRun_SimulatesRecycleWithoutTouchingDiskOrBackend()
    {
        string file = Path.Combine(_tempRoot, "dryrun.tmp");
        await File.WriteAllBytesAsync(file, new byte[2048]);
        var backend = new FakeRecycleBinBackend();
        SafeDeleter deleter = CreateDeleter(backend);

        SafeDeleteItemResult result = await deleter.DeleteAsync(
            new SafeDeleteRequest(file, "Temporary files", SafetyTier.Safe),
            new SafeDeleteOptions(DryRun: true));

        Assert.True(result.Succeeded);
        Assert.Equal(SafeDeleteOutcome.DryRunSimulated, result.Outcome);
        Assert.Equal(2048, result.MovedToRecycleBinBytes);
        Assert.Equal(0, result.SpaceActuallyFreedBytes);
        Assert.Empty(backend.SentItems);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task DeleteAsync_RefusesNonFixedDrive()
    {
        var fs = new FakePathSystem();
        const string usbFile = @"E:\Scratch\old.tmp";
        fs.DriveTypes[@"E:\"] = DriveType.Removable;
        fs.ExistingFiles.Add(usbFile);
        fs.Sizes[usbFile] = 1024;
        var backend = new FakeRecycleBinBackend();
        SafeDeleter deleter = CreateDeleter(backend, fs);

        SafeDeleteItemResult result = await deleter.DeleteAsync(new SafeDeleteRequest(usbFile, "Temp", SafetyTier.Safe));

        Assert.False(result.Succeeded);
        Assert.Equal(SafeDeleteOutcome.RefusedNonFixedDrive, result.Outcome);
        Assert.Empty(backend.SentItems);
    }

    [Fact]
    public async Task DeleteAsync_RefusesItemExceedingRecycleBinLimit_WithoutPermanentFallback()
    {
        string bigFile = Path.Combine(_tempRoot, "oversize.bin");
        await File.WriteAllBytesAsync(bigFile, new byte[4096]);
        var backend = new FakeRecycleBinBackend { LimitBytes = 1024 };
        SafeDeleter deleter = CreateDeleter(backend);

        SafeDeleteItemResult result = await deleter.DeleteAsync(new SafeDeleteRequest(bigFile, "Large", SafetyTier.Caution));

        Assert.False(result.Succeeded);
        Assert.Equal(SafeDeleteOutcome.RefusedExceedsRecycleBinLimit, result.Outcome);
        Assert.Empty(backend.SentItems);
        Assert.True(File.Exists(bigFile));
    }

    [Fact]
    public async Task DeleteAsync_RefusesWhenRecycleBinIsDisabled()
    {
        string file = Path.Combine(_tempRoot, "cache.tmp");
        await File.WriteAllBytesAsync(file, new byte[512]);
        var backend = new FakeRecycleBinBackend { LimitBytes = 0 };
        SafeDeleter deleter = CreateDeleter(backend);

        SafeDeleteItemResult result = await deleter.DeleteAsync(new SafeDeleteRequest(file, "Temp", SafetyTier.Safe));

        Assert.False(result.Succeeded);
        Assert.Equal(SafeDeleteOutcome.RefusedRecycleBinDisabled, result.Outcome);
        Assert.Empty(backend.SentItems);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task DeleteAsync_RefusesReparsePointWithoutFollowing()
    {
        var fs = new FakePathSystem();
        const string link = @"C:\Projects\Demo\link_folder";
        fs.ExistingDirectories.Add(link);
        fs.ReparsePoints.Add(link);
        var backend = new FakeRecycleBinBackend();
        SafeDeleter deleter = CreateDeleter(backend, fs);

        SafeDeleteItemResult result = await deleter.DeleteAsync(new SafeDeleteRequest(link, "Developer", SafetyTier.Caution));

        Assert.False(result.Succeeded);
        Assert.Equal(SafeDeleteOutcome.RefusedReparsePoint, result.Outcome);
        Assert.Empty(backend.SentItems);
    }

    [Fact]
    public async Task DeleteAsync_RecyclesFolderAsSingleOperation_AndReportsZeroFreedUntilBinEmptied()
    {
        string folder = Path.Combine(_tempRoot, "node_modules");
        string sub = Path.Combine(folder, "pkg");
        Directory.CreateDirectory(sub);
        await File.WriteAllBytesAsync(Path.Combine(sub, "index.js"), new byte[1500]);
        await File.WriteAllBytesAsync(Path.Combine(folder, "meta.json"), new byte[500]);

        var backend = new FakeRecycleBinBackend();
        SafeDeleter deleter = CreateDeleter(backend);

        SafeDeleteItemResult result = await deleter.DeleteAsync(new SafeDeleteRequest(folder, "Developer", SafetyTier.Safe));

        Assert.True(result.Succeeded);
        Assert.Equal(SafeDeleteOutcome.Recycled, result.Outcome);
        Assert.Equal(2000, result.MovedToRecycleBinBytes);
        Assert.Equal(0, result.SpaceActuallyFreedBytes);
        Assert.Single(backend.SentItems);
        Assert.True(backend.SentItems[0].IsDirectory);
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public async Task DeleteBatchAsync_SkipsLockedFile_AndContinuesBatch()
    {
        string lockedFile = Path.Combine(_tempRoot, "locked.log");
        string freeFile = Path.Combine(_tempRoot, "free.log");
        await File.WriteAllBytesAsync(lockedFile, new byte[256]);
        await File.WriteAllBytesAsync(freeFile, new byte[1024]);

        var backend = new FakeRecycleBinBackend();
        SafeDeleter deleter = CreateDeleter(backend);

        SafeDeleteBatchResult batch;
        await using (var lockStream = new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            batch = await deleter.DeleteBatchAsync(new[]
            {
                new SafeDeleteRequest(lockedFile, "Logs", SafetyTier.Safe),
                new SafeDeleteRequest(freeFile, "Logs", SafetyTier.Safe)
            });
        }

        Assert.Equal(2, batch.Items.Count);
        Assert.Equal(SafeDeleteOutcome.SkippedInUse, batch.Items[0].Outcome);
        Assert.Equal(SafeDeleteOutcome.Recycled, batch.Items[1].Outcome);
        Assert.Equal(1, batch.SkippedCount);
        Assert.Equal(1, batch.RecycledCount);
        Assert.Equal(1024, batch.MovedToRecycleBinBytes);
        Assert.Equal(0, batch.SpaceActuallyFreedBytes);
        Assert.True(File.Exists(lockedFile));
        Assert.False(File.Exists(freeFile));
    }

    [Fact]
    public async Task EmptyRecycleBinAsync_RequiresConfirmation_AndTracksFreedBytes()
    {
        var backend = new FakeRecycleBinBackend { CurrentSizeBytes = 5_000_000 };
        SafeDeleter deleter = CreateDeleter(backend);

        EmptyRecycleBinResult unconfirmed = await deleter.EmptyRecycleBinAsync(userConfirmed: false);
        Assert.False(unconfirmed.Succeeded);
        Assert.Equal(0, unconfirmed.SpaceActuallyFreedBytes);
        Assert.Equal(0, backend.EmptyCalls);

        EmptyRecycleBinResult dryRun = await deleter.EmptyRecycleBinAsync(userConfirmed: true, dryRun: true);
        Assert.True(dryRun.Succeeded);
        Assert.True(dryRun.WasDryRun);
        Assert.Equal(5_000_000, dryRun.SpaceActuallyFreedBytes);
        Assert.Equal(0, backend.EmptyCalls);

        EmptyRecycleBinResult live = await deleter.EmptyRecycleBinAsync(userConfirmed: true, dryRun: false);
        Assert.True(live.Succeeded);
        Assert.False(live.WasDryRun);
        Assert.Equal(5_000_000, live.SpaceActuallyFreedBytes);
        Assert.Equal(1, backend.EmptyCalls);
    }

    [Fact]
    public void WindowsRecycleBinBackend_ReadRecycleBinLimitBytes_DoesNotThrowOnSystemDrive()
    {
        var backend = new WindowsRecycleBinBackend();
        string systemRoot = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ?? @"C:\";

        long? limit = backend.ReadRecycleBinLimitBytes(systemRoot);

        Assert.True(limit is null or >= 0);
    }
}
