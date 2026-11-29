using System.Collections.Generic;

namespace SpaceGuard.Core.Models;

public sealed class DuplicateFile
{
    public string Path { get; init; } = string.Empty;
    public long SizeBytes { get; init; }
    public string ContentHash { get; init; } = string.Empty;
    public System.DateTime LastWriteTimeUtc { get; init; }
}

public sealed class DuplicateGroup
{
    public string Id { get; init; } = string.Empty;
    public string Category { get; init; } = string.Empty;
    public long SizeBytesPerFile { get; init; }
    public IReadOnlyList<DuplicateFile> Files { get; init; } = new List<DuplicateFile>();
}

public sealed class DuplicateScanResult
{
    public IReadOnlyList<DuplicateGroup> Groups { get; init; } = new List<DuplicateGroup>();
    public int FilesScanned { get; init; }
    public int UnreadableFilesSkipped { get; init; }
    public int DuplicateGroups { get; init; }
    public long PotentialDuplicateBytes { get; init; }
}
