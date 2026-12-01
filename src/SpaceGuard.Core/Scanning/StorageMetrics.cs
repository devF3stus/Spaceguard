using System;
using System.Collections.Generic;
using System.Linq;
using SpaceGuard.Core.Safety;

namespace SpaceGuard.Core.Scanning;

public sealed record CategoryBreakdown(
    string Category,
    long SizeBytes,
    int ItemCount,
    double PercentOfScan,
    double? PercentOfDrive);

public sealed record ScanMetricsSummary(
    long TotalBytes,
    long SafeReclaimableBytes,
    long CautionBytes,
    long ProtectedBytes,
    int TotalItems,
    int SafeItemCount,
    int CautionItemCount,
    int ProtectedItemCount,
    IReadOnlyList<CategoryBreakdown> Categories);

/// <summary>Shared size aggregation, percentage math, and byte formatting helpers.</summary>
public static class StorageMetrics
{
    private sealed class CategoryAccumulator
    {
        public string DisplayName { get; }
        public long Bytes { get; set; }
        public int Count { get; set; }

        public CategoryAccumulator(string displayName) => DisplayName = displayName;
    }

    public static ScanMetricsSummary Summarize(IEnumerable<CleanupItem> topLevelItems, long? driveTotalBytes = null)
    {
        ArgumentNullException.ThrowIfNull(topLevelItems);

        long totalBytes = 0;
        long safeBytes = 0;
        long cautionBytes = 0;
        long protectedBytes = 0;
        int totalItems = 0;
        int safeCount = 0;
        int cautionCount = 0;
        int protectedCount = 0;

        var byCategory = new Dictionary<string, CategoryAccumulator>(StringComparer.OrdinalIgnoreCase);

        foreach (CleanupItem item in topLevelItems)
        {
            if (item == null) continue;

            long size = SumEffectiveSize(item);
            string category = string.IsNullOrWhiteSpace(item.Category) ? "Other" : item.Category.Trim();

            totalItems++;
            totalBytes = AddSaturated(totalBytes, size);

            switch (item.Tier)
            {
                case SafetyTier.Safe:
                    safeCount++;
                    safeBytes = AddSaturated(safeBytes, size);
                    break;
                case SafetyTier.Protected:
                    protectedCount++;
                    protectedBytes = AddSaturated(protectedBytes, size);
                    break;
                default:
                    cautionCount++;
                    cautionBytes = AddSaturated(cautionBytes, size);
                    break;
            }

            if (!byCategory.TryGetValue(category, out CategoryAccumulator? acc))
            {
                acc = new CategoryAccumulator(category);
                byCategory.Add(category, acc);
            }

            acc.Bytes = AddSaturated(acc.Bytes, size);
            acc.Count++;
        }

        var categories = byCategory.Values
            .OrderByDescending(c => c.Bytes)
            .ThenBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(c => new CategoryBreakdown(
                c.DisplayName,
                c.Bytes,
                c.Count,
                ComputePercent(c.Bytes, totalBytes),
                driveTotalBytes is > 0 ? ComputePercent(c.Bytes, driveTotalBytes.Value) : null))
            .ToArray();

        return new ScanMetricsSummary(
            totalBytes,
            safeBytes,
            cautionBytes,
            protectedBytes,
            totalItems,
            safeCount,
            cautionCount,
            protectedCount,
            categories);
    }

    public static long SumEffectiveSize(CleanupItem item)
    {
        ArgumentNullException.ThrowIfNull(item);

        if (item.SizeBytes > 0 || item.Children.Count == 0)
            return Math.Max(0, item.SizeBytes);

        long total = 0;
        foreach (CleanupItem child in item.Children)
        {
            total = AddSaturated(total, SumEffectiveSize(child));
        }

        return total;
    }

    public static double ComputePercent(long part, long whole)
    {
        if (part <= 0 || whole <= 0)
            return 0.0;

        double pct = (part * 100.0) / whole;
        if (double.IsNaN(pct) || double.IsInfinity(pct))
            return 0.0;

        return Math.Clamp(pct, 0.0, 100.0);
    }

    public static long AddSaturated(long left, long right)
    {
        long safeLeft = Math.Max(0, left);
        long safeRight = Math.Max(0, right);
        return long.MaxValue - safeLeft < safeRight ? long.MaxValue : safeLeft + safeRight;
    }

    public static string FormatBytes(long bytes)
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
