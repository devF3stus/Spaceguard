using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SpaceGuard.Core.Abstractions;

namespace SpaceGuard.Core.Safety;

public enum SafeDeleteOutcome
{
    Recycled,
    DryRunSimulated,
    AlreadyMissing,
    RefusedProtected,
    RefusedNonFixedDrive,
    RefusedUserExcluded,
    RefusedUnresolvable,
    RefusedReparsePoint,
    RefusedExceedsRecycleBinLimit,
    RefusedRecycleBinDisabled,
    SkippedInUse,
    AccessDenied,
    Failed
}

public sealed record SafeDeleteRequest(
    string Path,
    string Category = "General",
    SafetyTier Tier = SafetyTier.Caution,
    long? KnownSizeBytes = null);

public sealed record SafeDeleteOptions(bool DryRun = false);

public sealed record SafeDeleteItemResult(
    string Path,
    string Category,
    SafetyTier Tier,
    SafeDeleteOutcome Outcome,
    long MovedToRecycleBinBytes,
    long SpaceActuallyFreedBytes,
    string Message)
{
    public bool Succeeded => Outcome is SafeDeleteOutcome.Recycled
        or SafeDeleteOutcome.DryRunSimulated
        or SafeDeleteOutcome.AlreadyMissing;
}

public sealed record SafeDeleteBatchResult(
    IReadOnlyList<SafeDeleteItemResult> Items,
    long MovedToRecycleBinBytes,
    long SpaceActuallyFreedBytes,
    int RecycledCount,
    int FailedCount,
    int RefusedCount,
    int SkippedCount);

public sealed record EmptyRecycleBinResult(
    bool Succeeded,
    bool WasDryRun,
    long SpaceActuallyFreedBytes,
    string Message);

public sealed record SafeDeleteProgress(
    int Completed,
    int Total,
    string CurrentPath,
    long MovedToRecycleBinBytes);

/// <summary>
/// Single authoritative deletion service for SpaceGuard.
/// Every file/folder removal flows through <see cref="SafeDeleter"/> -> <see cref="PathGuard"/> -> Recycle Bin.
/// Never performs permanent deletion except via <see cref="EmptyRecycleBinAsync"/> with explicit confirmation.
/// </summary>
public sealed class SafeDeleter
{
    private readonly PathGuard _pathGuard;
    private readonly IPathSystem _pathSystem;
    private readonly IRecycleBinBackend _recycleBin;
    private readonly ILoggerService _logger;

    public SafeDeleter(
        PathGuard pathGuard,
        IPathSystem pathSystem,
        IRecycleBinBackend recycleBin,
        ILoggerService logger)
    {
        _pathGuard = pathGuard ?? throw new ArgumentNullException(nameof(pathGuard));
        _pathSystem = pathSystem ?? throw new ArgumentNullException(nameof(pathSystem));
        _recycleBin = recycleBin ?? throw new ArgumentNullException(nameof(recycleBin));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public SafeDeleter(ILoggerService logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _pathSystem = new WindowsPathSystem();
        _pathGuard = new PathGuard(_pathSystem);
        _recycleBin = new WindowsRecycleBinBackend();
    }

    public PathGuard Guard => _pathGuard;

    public long GetRecycleBinSizeBytes(string? driveRoot = null) =>
        _recycleBin.GetRecycleBinSizeBytes(driveRoot);

    public long? ReadRecycleBinLimitBytes(string driveRoot) =>
        _recycleBin.ReadRecycleBinLimitBytes(driveRoot);

    public SafeDeleteItemResult Delete(
        string path,
        string category = "General",
        SafetyTier tier = SafetyTier.Caution,
        SafeDeleteOptions? options = null,
        CancellationToken cancellationToken = default) =>
        DeleteCore(new SafeDeleteRequest(path, category, tier), options ?? new SafeDeleteOptions(), cancellationToken);

    public Task<SafeDeleteItemResult> DeleteAsync(
        SafeDeleteRequest request,
        SafeDeleteOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var opts = options ?? new SafeDeleteOptions();
        return Task.Run(() => DeleteCore(request, opts, cancellationToken), cancellationToken);
    }

    public Task<SafeDeleteBatchResult> DeleteBatchAsync(
        IReadOnlyList<SafeDeleteRequest> requests,
        SafeDeleteOptions? options = null,
        IProgress<SafeDeleteProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requests);
        var opts = options ?? new SafeDeleteOptions();

        return Task.Run(() =>
        {
            var results = new List<SafeDeleteItemResult>(requests.Count);
            long movedTotal = 0;
            int recycledCount = 0;
            int failedCount = 0;
            int refusedCount = 0;
            int skippedCount = 0;

            for (int i = 0; i < requests.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                SafeDeleteRequest req = requests[i];
                SafeDeleteItemResult itemResult = DeleteCore(req, opts, cancellationToken);
                results.Add(itemResult);

                if (itemResult.Outcome is SafeDeleteOutcome.Recycled or SafeDeleteOutcome.DryRunSimulated)
                {
                    recycledCount++;
                    movedTotal = AddSaturated(movedTotal, itemResult.MovedToRecycleBinBytes);
                }
                else if (itemResult.Outcome is SafeDeleteOutcome.RefusedProtected
                    or SafeDeleteOutcome.RefusedNonFixedDrive
                    or SafeDeleteOutcome.RefusedUserExcluded
                    or SafeDeleteOutcome.RefusedUnresolvable
                    or SafeDeleteOutcome.RefusedReparsePoint
                    or SafeDeleteOutcome.RefusedExceedsRecycleBinLimit
                    or SafeDeleteOutcome.RefusedRecycleBinDisabled)
                {
                    refusedCount++;
                }
                else if (itemResult.Outcome == SafeDeleteOutcome.SkippedInUse)
                {
                    skippedCount++;
                }
                else if (itemResult.Outcome != SafeDeleteOutcome.AlreadyMissing)
                {
                    failedCount++;
                }

                progress?.Report(new SafeDeleteProgress(i + 1, requests.Count, req.Path, movedTotal));
            }

            return new SafeDeleteBatchResult(
                results,
                MovedToRecycleBinBytes: movedTotal,
                SpaceActuallyFreedBytes: 0, // Recycling never permanently frees space until the bin is emptied.
                RecycledCount: recycledCount,
                FailedCount: failedCount,
                RefusedCount: refusedCount,
                SkippedCount: skippedCount);
        }, cancellationToken);
    }

    public EmptyRecycleBinResult EmptyRecycleBin(bool userConfirmed, bool dryRun = false, string? driveRoot = null) =>
        EmptyRecycleBinCore(userConfirmed, dryRun, driveRoot);

    public Task<EmptyRecycleBinResult> EmptyRecycleBinAsync(
        bool userConfirmed,
        bool dryRun = false,
        string? driveRoot = null,
        CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return EmptyRecycleBinCore(userConfirmed, dryRun, driveRoot);
        }, cancellationToken);

    private SafeDeleteItemResult DeleteCore(
        SafeDeleteRequest request,
        SafeDeleteOptions options,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // 1. Structural protection check lives inside SafeDeleter.
        PathGuardResult guard = _pathGuard.Check(request.Path);
        if (!guard.IsAllowed)
        {
            SafeDeleteOutcome refusedOutcome = guard.BlockReason switch
            {
                PathGuardBlockReason.NonFixedDrive => SafeDeleteOutcome.RefusedNonFixedDrive,
                PathGuardBlockReason.UserExcluded => SafeDeleteOutcome.RefusedUserExcluded,
                PathGuardBlockReason.InvalidOrUnresolvable => SafeDeleteOutcome.RefusedUnresolvable,
                _ => SafeDeleteOutcome.RefusedProtected
            };

            LogAudit(request.Path, 0, request.Category, request.Tier, refusedOutcome, guard.Reason);
            return new SafeDeleteItemResult(request.Path, request.Category, request.Tier, refusedOutcome, 0, 0, guard.Reason);
        }

        string targetPath = guard.NormalizedPath;

        // 2. Missing items succeed idempotently without modifying anything.
        bool isFile = _pathSystem.FileExists(targetPath);
        bool isDir = !isFile && _pathSystem.DirectoryExists(targetPath);
        if (!isFile && !isDir)
        {
            const string missingMsg = "Item does not exist.";
            LogAudit(targetPath, 0, request.Category, request.Tier, SafeDeleteOutcome.AlreadyMissing, missingMsg);
            return new SafeDeleteItemResult(targetPath, request.Category, request.Tier, SafeDeleteOutcome.AlreadyMissing, 0, 0, missingMsg);
        }

        // 3. Never delete or traverse reparse points.
        if (_pathSystem.IsReparsePoint(targetPath))
        {
            const string reparseMsg = "Refused: item is a symlink or junction reparse point.";
            LogAudit(targetPath, 0, request.Category, request.Tier, SafeDeleteOutcome.RefusedReparsePoint, reparseMsg);
            return new SafeDeleteItemResult(targetPath, request.Category, request.Tier, SafeDeleteOutcome.RefusedReparsePoint, 0, 0, reparseMsg);
        }

        // 4. Skip files currently in use.
        if (isFile && _pathSystem.IsFileInUse(targetPath))
        {
            long inUseSize = request.KnownSizeBytes ?? _pathSystem.GetFileSize(targetPath);
            const string inUseMsg = "Skipped: file is currently open or locked by another process.";
            LogAudit(targetPath, inUseSize, request.Category, request.Tier, SafeDeleteOutcome.SkippedInUse, inUseMsg);
            return new SafeDeleteItemResult(targetPath, request.Category, request.Tier, SafeDeleteOutcome.SkippedInUse, 0, 0, inUseMsg);
        }

        // 5. Measure size safely (without hydrating OneDrive placeholders or following junctions).
        long sizeBytes = request.KnownSizeBytes ?? (isFile
            ? _pathSystem.GetFileSize(targetPath)
            : _pathSystem.ComputeDirectorySizeSafe(targetPath, cancellationToken));

        // 6. Enforce per-drive Recycle Bin capacity limit; never fall back to permanent deletion.
        string driveRoot = Path.GetPathRoot(targetPath) ?? targetPath;
        long? binLimit = _recycleBin.ReadRecycleBinLimitBytes(driveRoot);
        if (binLimit == 0)
        {
            string disabledMsg = $"Refused: Recycle Bin is disabled for drive '{driveRoot}', and permanent deletion is never used.";
            LogAudit(targetPath, sizeBytes, request.Category, request.Tier, SafeDeleteOutcome.RefusedRecycleBinDisabled, disabledMsg);
            return new SafeDeleteItemResult(targetPath, request.Category, request.Tier, SafeDeleteOutcome.RefusedRecycleBinDisabled, 0, 0, disabledMsg);
        }

        if (binLimit is > 0 && sizeBytes > binLimit.Value)
        {
            string tooLargeMsg = $"Refused: item ({FormatBytes(sizeBytes)}) exceeds Recycle Bin limit ({FormatBytes(binLimit.Value)}) on '{driveRoot}'.";
            LogAudit(targetPath, sizeBytes, request.Category, request.Tier, SafeDeleteOutcome.RefusedExceedsRecycleBinLimit, tooLargeMsg);
            return new SafeDeleteItemResult(targetPath, request.Category, request.Tier, SafeDeleteOutcome.RefusedExceedsRecycleBinLimit, 0, 0, tooLargeMsg);
        }

        // 7. Dry run simulation.
        if (options.DryRun)
        {
            string dryMsg = $"Dry run: would move {FormatBytes(sizeBytes)} to Recycle Bin.";
            LogAudit(targetPath, sizeBytes, request.Category, request.Tier, SafeDeleteOutcome.DryRunSimulated, dryMsg);
            return new SafeDeleteItemResult(targetPath, request.Category, request.Tier, SafeDeleteOutcome.DryRunSimulated, sizeBytes, 0, dryMsg);
        }

        // 8. Move to Recycle Bin (single operation for files or whole folders like node_modules).
        RecycleBinOperationResult recycleResult = _recycleBin.SendToRecycleBin(targetPath, isDir);
        if (recycleResult.Succeeded)
        {
            LogAudit(targetPath, sizeBytes, request.Category, request.Tier, SafeDeleteOutcome.Recycled, recycleResult.Message);
            return new SafeDeleteItemResult(targetPath, request.Category, request.Tier, SafeDeleteOutcome.Recycled, sizeBytes, 0, recycleResult.Message);
        }

        SafeDeleteOutcome failureOutcome = recycleResult.FailureKind switch
        {
            RecycleBinFailureKind.InUse => SafeDeleteOutcome.SkippedInUse,
            RecycleBinFailureKind.AccessDenied => SafeDeleteOutcome.AccessDenied,
            RecycleBinFailureKind.TooLargeForRecycleBin => SafeDeleteOutcome.RefusedExceedsRecycleBinLimit,
            RecycleBinFailureKind.RecycleBinDisabled => SafeDeleteOutcome.RefusedRecycleBinDisabled,
            _ => SafeDeleteOutcome.Failed
        };

        LogAudit(targetPath, sizeBytes, request.Category, request.Tier, failureOutcome, recycleResult.Message);
        return new SafeDeleteItemResult(targetPath, request.Category, request.Tier, failureOutcome, 0, 0, recycleResult.Message);
    }

    private EmptyRecycleBinResult EmptyRecycleBinCore(bool userConfirmed, bool dryRun, string? driveRoot)
    {
        string target = string.IsNullOrWhiteSpace(driveRoot) ? "Recycle Bin (All drives)" : $"Recycle Bin ({driveRoot})";

        if (!userConfirmed)
        {
            const string msg = "Refused: emptying the Recycle Bin requires explicit user confirmation.";
            _logger.LogAudit("EmptyRecycleBin", target, "Refused", $"SizeBytes=0 | Category=Recycle Bin | Tier=Caution | {msg}");
            return new EmptyRecycleBinResult(false, dryRun, 0, msg);
        }

        long beforeBytes = _recycleBin.GetRecycleBinSizeBytes(driveRoot);

        if (dryRun)
        {
            string dryMsg = $"Dry run: emptying the Recycle Bin would permanently free {FormatBytes(beforeBytes)}.";
            _logger.LogAudit("EmptyRecycleBin", target, "DryRunSimulated", $"SizeBytes={beforeBytes} | Category=Recycle Bin | Tier=Caution | {dryMsg}");
            return new EmptyRecycleBinResult(true, true, beforeBytes, dryMsg);
        }

        RecycleBinOperationResult op = _recycleBin.EmptyRecycleBin(driveRoot);
        if (!op.Succeeded)
        {
            _logger.LogAudit("EmptyRecycleBin", target, "Failed", $"SizeBytes={beforeBytes} | Category=Recycle Bin | Tier=Caution | {op.Message}");
            return new EmptyRecycleBinResult(false, false, 0, op.Message);
        }

        long afterBytes = _recycleBin.GetRecycleBinSizeBytes(driveRoot);
        long freedBytes = Math.Max(0, beforeBytes - afterBytes);
        string okMsg = $"Recycle Bin emptied. Space actually freed: {FormatBytes(freedBytes)}.";
        _logger.LogAudit("EmptyRecycleBin", target, "BinEmptied", $"SizeBytes={freedBytes} | Category=Recycle Bin | Tier=Caution | {okMsg}");
        return new EmptyRecycleBinResult(true, false, freedBytes, okMsg);
    }

    private void LogAudit(string path, long sizeBytes, string category, SafetyTier tier, SafeDeleteOutcome outcome, string details)
    {
        _logger.LogAudit(
            action: outcome == SafeDeleteOutcome.DryRunSimulated ? "DryRunRecycle" : "SafeDelete",
            target: path,
            result: outcome.ToString(),
            details: $"SizeBytes={sizeBytes} | Category={category} | Tier={tier} | {details}");
    }

    private static long AddSaturated(long left, long right) =>
        long.MaxValue - left < right ? long.MaxValue : left + right;

    private static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double size = Math.Max(0, bytes);
        int unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }
        return $"{size:0.##} {units[unit]}";
    }
}
