using System;
using System.Collections.Generic;
using System.Threading;

namespace SpaceGuard.Core.Scanning;

public enum ScanRiskBadge
{
    Low,
    Medium,
    High,
    ReadOnly
}

public sealed record ScanRequest
{
    public IReadOnlyList<string>? TargetRoots { get; init; }
    public string? DriveRoot { get; init; }
    public int StaleProjectDays { get; init; } = 90;
    public int OldInstallerDays { get; init; } = 90;
    public bool IncludeProtectedItems { get; init; } = true;
    public bool ForceRefresh { get; init; }
}

public sealed record ScanProgress
{
    public string StatusText { get; init; } = string.Empty;
    public int FoldersChecked { get; init; }
    public int ItemsFound { get; init; }
    public int ProjectsFound { get; init; }
    public long BytesFound { get; init; }
    public double? PercentComplete { get; init; }
}

/// <summary>
/// Common contract implemented by every SpaceGuard scanner so results stream into one reusable UI.
/// </summary>
public interface IScanner
{
    string Id { get; }
    string Name { get; }
    string Subtitle { get; }
    string Description { get; }
    string EstimatedDuration { get; }
    ScanRiskBadge RiskBadge { get; }
    bool ShowWindowsSafetyBanner { get; }
    bool RequiresRootSelection { get; }

    IAsyncEnumerable<CleanupItem> ScanAsync(
        ScanRequest request,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default);
}
