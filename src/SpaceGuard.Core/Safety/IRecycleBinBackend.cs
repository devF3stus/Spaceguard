using System;
using System.Collections.Generic;
using System.Threading;

namespace SpaceGuard.Core.Safety;

public enum RecycleBinFailureKind
{
    None,
    InUse,
    AccessDenied,
    TooLargeForRecycleBin,
    RecycleBinDisabled,
    Cancelled,
    Failed
}

public sealed record RecycleBinOperationResult(
    bool Succeeded,
    RecycleBinFailureKind FailureKind,
    string Message,
    int HResult = 0);

/// <summary>Shell Recycle Bin abstraction so deletion tests never mutate the real Recycle Bin.</summary>
public interface IRecycleBinBackend
{
    long? ReadRecycleBinLimitBytes(string driveRoot);
    long GetRecycleBinSizeBytes(string? driveRoot = null);
    RecycleBinOperationResult SendToRecycleBin(string path, bool isDirectory);

    IReadOnlyList<RecycleBinOperationResult> SendBatchToRecycleBin(
        IReadOnlyList<(string Path, bool IsDirectory)> items,
        Action<int, RecycleBinOperationResult>? onItemCompleted = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        var results = new RecycleBinOperationResult[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (string path, bool isDir) = items[i];
            RecycleBinOperationResult res = SendToRecycleBin(path, isDir);
            results[i] = res;
            onItemCompleted?.Invoke(i, res);
        }
        return results;
    }

    RecycleBinOperationResult EmptyRecycleBin(string? driveRoot = null);
}
