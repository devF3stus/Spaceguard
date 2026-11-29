using System.Collections.Generic;

namespace SpaceGuard.Core.Models;

public sealed class StorageEntry
{
    public string Path { get; init; } = string.Empty;
    public long SizeBytes { get; init; }
    public long ItemCount { get; init; }
}

public sealed class StorageScanResult
{
    public IReadOnlyList<StorageEntry> LargestFolders { get; init; } = new List<StorageEntry>();
    public IReadOnlyList<StorageEntry> LargestFiles { get; init; } = new List<StorageEntry>();
    public IReadOnlyList<string> Roots { get; init; } = new List<string>();
    public long TotalBytes { get; init; }
    public long FilesScanned { get; init; }
}
