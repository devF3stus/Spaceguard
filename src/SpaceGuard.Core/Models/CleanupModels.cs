using System.Collections.Generic;

namespace SpaceGuard.Core.Models;

public enum CleanupKind
{
    FilesToRecycleBin,
    DeleteSingleFile,
    EmptyRecycleBin
}

public enum CleanupLevel
{
    Medium,
    Deep
}

public sealed class CleanupTarget
{
    public string Id { get; init; } = string.Empty;
    public string Category { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string Path { get; init; } = string.Empty;
    public long SizeBytes { get; init; }
    public int FileCount { get; init; }
    public bool IsSelectedByDefault { get; init; }
    public bool RequiresAdministrator { get; init; }
    public bool IsIrreversible { get; init; }
    public bool IsRisky { get; init; }
    public bool RemoveEmptyDirectories { get; init; }
    public string ReviewNotice { get; init; } = string.Empty;
    public CleanupKind Kind { get; init; }
    public IReadOnlyList<string> Files { get; init; } = new List<string>();
}

public sealed class CleanupScanResult
{
    public IReadOnlyList<CleanupTarget> Targets { get; init; } = new List<CleanupTarget>();
    public long TotalBytes { get; init; }
    public int TotalFiles { get; init; }
}

public sealed class CleanupExecutionResult
{
    public int Succeeded { get; init; }
    public int Failed { get; init; }
    public long BytesScheduled { get; init; }
}
