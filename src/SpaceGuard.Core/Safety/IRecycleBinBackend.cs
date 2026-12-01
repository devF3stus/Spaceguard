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
    RecycleBinOperationResult EmptyRecycleBin(string? driveRoot = null);
}
