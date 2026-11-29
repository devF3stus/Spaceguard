namespace SpaceGuard.Core.Models;

public sealed class FileSystemEntryInfo
{
    public string Path { get; init; } = string.Empty;
    public long SizeBytes { get; init; }
    public System.DateTime LastWriteTimeUtc { get; init; }
}
