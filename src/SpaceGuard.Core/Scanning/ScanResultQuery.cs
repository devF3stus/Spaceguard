using System;
using System.Collections.Generic;
using System.Linq;
using SpaceGuard.Core.Safety;

namespace SpaceGuard.Core.Scanning;

public enum ResultSortOrder
{
    SizeDescending,
    LastModifiedOldestFirst,
    LastModifiedNewestFirst,
    NameAscending
}

public enum TierFilterMode
{
    All,
    SafeOnly,
    CautionOnly
}

public sealed record ScanFilterOptions(
    string SearchText = "",
    string? CategoryFilter = null,
    TierFilterMode TierFilter = TierFilterMode.All,
    int? MinAgeDays = null,
    bool IncludeProtected = false,
    ResultSortOrder SortOrder = ResultSortOrder.SizeDescending);

public sealed record PreDeletePlan(
    IReadOnlyList<CleanupItem> ItemsToRecycle,
    IReadOnlyList<CleanupItem> CautionItems,
    int TotalCount,
    int SafeCount,
    int CautionCount,
    int ProtectedCount,
    long TotalBytes);

/// <summary>Pure filtering, sorting, and pre-delete selection planning over <see cref="CleanupItem"/> trees.</summary>
public static class ScanResultQuery
{
    public static IReadOnlyList<CleanupItem> FilterAndSort(
        IEnumerable<CleanupItem> items,
        ScanFilterOptions options,
        DateTime? nowUtc = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(options);

        DateTime now = nowUtc ?? DateTime.UtcNow;
        string search = options.SearchText?.Trim() ?? string.Empty;
        var results = new List<CleanupItem>();

        foreach (CleanupItem item in items)
        {
            if (item == null) continue;

            if (!string.IsNullOrWhiteSpace(options.CategoryFilter) &&
                !string.Equals(item.Category, options.CategoryFilter.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            bool selfMatchesTierAndProtection = MatchesTierAndProtection(item, options);
            bool selfMatchesAge = MatchesAge(item, options.MinAgeDays, now);
            bool selfMatchesSearch = string.IsNullOrEmpty(search) || MatchesSearch(item, search);

            var filteredChildren = new List<CleanupItem>();
            if (item.Children.Count > 0)
            {
                foreach (CleanupItem child in item.Children)
                {
                    if (!MatchesTierAndProtection(child, options))
                        continue;

                    if (!MatchesAge(child, options.MinAgeDays, now))
                        continue;

                    if (!string.IsNullOrEmpty(search) && !selfMatchesSearch && !MatchesSearch(child, search))
                        continue;

                    filteredChildren.Add(child);
                }
            }

            bool selfMatchesAll = selfMatchesTierAndProtection && selfMatchesAge && selfMatchesSearch;
            if (!selfMatchesAll && filteredChildren.Count == 0)
                continue;

            if (!selfMatchesTierAndProtection && item.IsProtected && !options.IncludeProtected)
                continue;

            IReadOnlyList<CleanupItem> sortedChildren = filteredChildren.Count > 0
                ? SortItems(filteredChildren, options.SortOrder)
                : Array.Empty<CleanupItem>();

            results.Add(item with { Children = sortedChildren });
        }

        return SortItems(results, options.SortOrder);
    }

    public static PreDeletePlan BuildPreDeletePlan(IEnumerable<CleanupItem> selectedItems)
    {
        ArgumentNullException.ThrowIfNull(selectedItems);

        // Protected items and container-only group rows are structurally stripped and never eligible for deletion.
        var eligible = selectedItems
            .Where(item => item != null && item.Tier != SafetyTier.Protected && !item.IsContainerOnly && !string.IsNullOrWhiteSpace(item.Path))
            .OrderBy(item => NormalizePath(item.Path).Length)
            .ThenBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var accepted = new List<CleanupItem>();
        var acceptedDirs = new List<string>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (CleanupItem item in eligible)
        {
            string norm = NormalizePath(item.Path);
            if (string.IsNullOrEmpty(norm) || !seenPaths.Add(norm))
                continue;

            if (acceptedDirs.Any(dir => IsStrictDescendant(norm, dir)))
                continue;

            accepted.Add(item);
            if (item.IsDirectory)
                acceptedDirs.Add(norm);
        }

        var cautionItems = new List<CleanupItem>();
        int safeCount = 0;
        long totalBytes = 0;

        foreach (CleanupItem item in accepted)
        {
            totalBytes = StorageMetrics.AddSaturated(totalBytes, StorageMetrics.SumEffectiveSize(item));
            if (item.Tier == SafetyTier.Safe)
            {
                safeCount++;
            }
            else
            {
                cautionItems.Add(item);
            }
        }

        return new PreDeletePlan(
            ItemsToRecycle: accepted,
            CautionItems: cautionItems,
            TotalCount: accepted.Count,
            SafeCount: safeCount,
            CautionCount: cautionItems.Count,
            ProtectedCount: 0,
            TotalBytes: totalBytes);
    }

    private static bool MatchesTierAndProtection(CleanupItem item, ScanFilterOptions options)
    {
        if (item.Tier == SafetyTier.Protected)
            return options.IncludeProtected && options.TierFilter == TierFilterMode.All;

        return options.TierFilter switch
        {
            TierFilterMode.SafeOnly => item.Tier == SafetyTier.Safe,
            TierFilterMode.CautionOnly => item.Tier == SafetyTier.Caution,
            _ => true
        };
    }

    private static bool MatchesAge(CleanupItem item, int? minAgeDays, DateTime nowUtc)
    {
        if (minAgeDays is null or <= 0)
            return true;

        if (item.LastModifiedUtc == default)
            return false;

        return (nowUtc - item.LastModifiedUtc).TotalDays >= minAgeDays.Value;
    }

    private static bool MatchesSearch(CleanupItem item, string search)
    {
        return Contains(item.Name, search) ||
               Contains(item.Path, search) ||
               Contains(item.Owner, search) ||
               Contains(item.Category, search) ||
               Contains(item.Reason, search);
    }

    private static bool Contains(string? source, string search) =>
        !string.IsNullOrEmpty(source) && source.Contains(search, StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<CleanupItem> SortItems(IEnumerable<CleanupItem> items, ResultSortOrder sortOrder)
    {
        IOrderedEnumerable<CleanupItem> ordered = sortOrder switch
        {
            ResultSortOrder.LastModifiedOldestFirst => items
                .OrderBy(i => i.LastModifiedUtc == default ? DateTime.MaxValue : i.LastModifiedUtc)
                .ThenByDescending(StorageMetrics.SumEffectiveSize),
            ResultSortOrder.LastModifiedNewestFirst => items
                .OrderByDescending(i => i.LastModifiedUtc)
                .ThenByDescending(StorageMetrics.SumEffectiveSize),
            ResultSortOrder.NameAscending => items
                .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
                .ThenByDescending(StorageMetrics.SumEffectiveSize),
            _ => items
                .OrderByDescending(StorageMetrics.SumEffectiveSize)
                .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
        };

        return ordered.ToArray();
    }

    private static string NormalizePath(string path)
    {
        string cleaned = path.Trim().Replace('/', '\\');
        if (cleaned.Length == 3 && cleaned[1] == ':' && cleaned[2] == '\\')
            return cleaned;

        string trimmed = cleaned.TrimEnd('\\');
        return trimmed.Length == 2 && trimmed[1] == ':' ? trimmed + "\\" : trimmed;
    }

    private static bool IsStrictDescendant(string candidate, string root)
    {
        string prefix = root.EndsWith('\\') ? root : root + "\\";
        return candidate.Length > prefix.Length &&
               candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}
