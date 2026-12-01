using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using SpaceGuard.Core.Safety;

namespace SpaceGuard.Core.Scanning;

/// <summary>
/// Single unified item contract shared by every scanner and the reusable results UI.
/// Defaults conservatively to <see cref="SafetyTier.Caution"/>.
/// </summary>
public sealed record CleanupItem
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Path { get; init; } = string.Empty;
    public long SizeBytes { get; init; }
    public bool IsDirectory { get; init; }
    public string Category { get; init; } = "Other";
    public SafetyTier Tier { get; init; } = SafetyTier.Caution;
    public string Reason { get; init; } = string.Empty;
    public string? Owner { get; init; }
    public DateTime LastModifiedUtc { get; init; }

    // Extended drill-down and smart-signal properties
    public string? OwnerPath { get; init; }
    public int FileCount { get; init; }
    public IReadOnlyList<CleanupItem> Children { get; init; } = Array.Empty<CleanupItem>();
    public string? RiskNotes { get; init; }
    public bool? HasLockfile { get; init; }
    public string? ReinstallHint { get; init; }
    public string? GroupKey { get; init; }
    public bool IsRecommendedKeep { get; init; }
    public bool IsContainerOnly { get; init; }
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }

    public bool IsProtected => Tier == SafetyTier.Protected;
    public bool IsSelectedByDefault => Tier == SafetyTier.Safe && !IsRecommendedKeep;

    public static string BuildId(string category, string path)
    {
        string normalized = string.IsNullOrWhiteSpace(path)
            ? string.Empty
            : path.Trim().Replace('/', '\\').ToUpperInvariant();
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{category}\n{normalized}"));
        return Convert.ToHexString(hash.AsSpan(0, 8));
    }
}
