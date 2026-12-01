using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using SpaceGuard.Core.Scanning;

namespace SpaceGuard.Core.Services;

public enum AuditDateRangeFilter
{
    AllTime,
    Today,
    Last7Days,
    Last30Days,
    ThisMonth
}

public sealed record AuditLogEntry(
    DateTime TimestampUtc,
    string Action,
    string Path,
    long SizeBytes,
    string Category,
    string Tier,
    string Outcome,
    string Details)
{
    public string SizeDisplay => SizeBytes > 0 ? StorageMetrics.FormatBytes(SizeBytes) : "—";
    public string TimestampLocalDisplay => TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
}

public sealed record AuditMonthlySummary(
    long SpaceFreedThisMonthBytes,
    long MovedToRecycleBinThisMonthBytes,
    int ActionsThisMonth,
    int RecycledCountThisMonth,
    int RefusedOrFailedCountThisMonth);

/// <summary>Loads, filters, and summarizes SpaceGuard audit logs.</summary>
public static partial class AuditLogReader
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public static IReadOnlyList<AuditLogEntry> LoadEntries(string jsonlPath, string? fallbackTextLogPath = null)
    {
        var entries = new List<AuditLogEntry>();

        if (!string.IsNullOrWhiteSpace(jsonlPath) && File.Exists(jsonlPath))
        {
            foreach (string line in ReadLinesSafe(jsonlPath))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    AuditLogEntry? entry = JsonSerializer.Deserialize<AuditLogEntry>(line, JsonOptions);
                    if (entry != null)
                        entries.Add(entry);
                }
                catch { }
            }
        }
        else if (!string.IsNullOrWhiteSpace(fallbackTextLogPath) && File.Exists(fallbackTextLogPath))
        {
            foreach (string line in ReadLinesSafe(fallbackTextLogPath))
            {
                if (TryParseLegacyLine(line, out AuditLogEntry? entry) && entry != null)
                    entries.Add(entry);
            }
        }

        return entries
            .OrderByDescending(e => e.TimestampUtc)
            .ToArray();
    }

    public static IReadOnlyList<AuditLogEntry> Filter(
        IEnumerable<AuditLogEntry> entries,
        AuditDateRangeFilter dateRange,
        string? outcomeFilter,
        string? searchText,
        DateTime? nowUtc = null)
    {
        ArgumentNullException.ThrowIfNull(entries);

        DateTime now = nowUtc ?? DateTime.UtcNow;
        string search = searchText?.Trim() ?? string.Empty;
        string outcome = outcomeFilter?.Trim() ?? string.Empty;

        return entries.Where(e =>
        {
            if (!MatchesDateRange(e.TimestampUtc, dateRange, now))
                return false;

            if (!MatchesOutcome(e.Outcome, outcome))
                return false;

            if (!string.IsNullOrEmpty(search))
            {
                bool hit = Contains(e.Path, search) ||
                           Contains(e.Action, search) ||
                           Contains(e.Category, search) ||
                           Contains(e.Outcome, search) ||
                           Contains(e.Details, search);
                if (!hit) return false;
            }

            return true;
        }).ToArray();
    }

    public static AuditMonthlySummary ComputeMonthlySummary(IEnumerable<AuditLogEntry> entries, DateTime? nowUtc = null)
    {
        ArgumentNullException.ThrowIfNull(entries);

        DateTime now = nowUtc ?? DateTime.UtcNow;
        long freed = 0;
        long movedToBin = 0;
        int actions = 0;
        int recycledCount = 0;
        int refusedOrFailed = 0;

        foreach (AuditLogEntry entry in entries)
        {
            if (entry.TimestampUtc.Year != now.Year || entry.TimestampUtc.Month != now.Month)
                continue;

            actions++;

            if (string.Equals(entry.Outcome, "BinEmptied", StringComparison.OrdinalIgnoreCase))
            {
                freed = StorageMetrics.AddSaturated(freed, Math.Max(0, entry.SizeBytes));
            }
            else if (string.Equals(entry.Outcome, "Recycled", StringComparison.OrdinalIgnoreCase))
            {
                recycledCount++;
                movedToBin = StorageMetrics.AddSaturated(movedToBin, Math.Max(0, entry.SizeBytes));
            }
            else if (entry.Outcome.StartsWith("Refused", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(entry.Outcome, "Failed", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(entry.Outcome, "AccessDenied", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(entry.Outcome, "SkippedInUse", StringComparison.OrdinalIgnoreCase))
            {
                refusedOrFailed++;
            }
        }

        return new AuditMonthlySummary(freed, movedToBin, actions, recycledCount, refusedOrFailed);
    }

    internal static (long SizeBytes, string Category, string Tier) ParseDetailsMetadata(string details)
    {
        long sizeBytes = 0;
        string category = "General";
        string tier = "Caution";

        if (string.IsNullOrWhiteSpace(details))
            return (sizeBytes, category, tier);

        foreach (string part in details.Split('|'))
        {
            string trimmed = part.Trim();
            if (trimmed.StartsWith("SizeBytes=", StringComparison.OrdinalIgnoreCase))
            {
                long.TryParse(trimmed["SizeBytes=".Length..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out sizeBytes);
            }
            else if (trimmed.StartsWith("Category=", StringComparison.OrdinalIgnoreCase))
            {
                string val = trimmed["Category=".Length..].Trim();
                if (!string.IsNullOrEmpty(val)) category = val;
            }
            else if (trimmed.StartsWith("Tier=", StringComparison.OrdinalIgnoreCase))
            {
                string val = trimmed["Tier=".Length..].Trim();
                if (!string.IsNullOrEmpty(val)) tier = val;
            }
        }

        return (Math.Max(0, sizeBytes), category, tier);
    }

    private static bool MatchesDateRange(DateTime timestampUtc, AuditDateRangeFilter filter, DateTime nowUtc) => filter switch
    {
        AuditDateRangeFilter.Today => timestampUtc.Date == nowUtc.Date,
        AuditDateRangeFilter.Last7Days => timestampUtc >= nowUtc.AddDays(-7),
        AuditDateRangeFilter.Last30Days => timestampUtc >= nowUtc.AddDays(-30),
        AuditDateRangeFilter.ThisMonth => timestampUtc.Year == nowUtc.Year && timestampUtc.Month == nowUtc.Month,
        _ => true
    };

    private static bool MatchesOutcome(string entryOutcome, string filter)
    {
        if (string.IsNullOrEmpty(filter) || string.Equals(filter, "All", StringComparison.OrdinalIgnoreCase))
            return true;

        if (string.Equals(filter, "Refused", StringComparison.OrdinalIgnoreCase))
            return entryOutcome.StartsWith("Refused", StringComparison.OrdinalIgnoreCase);

        return string.Equals(entryOutcome, filter, StringComparison.OrdinalIgnoreCase);
    }

    private static bool Contains(string? source, string search) =>
        !string.IsNullOrEmpty(source) && source.Contains(search, StringComparison.OrdinalIgnoreCase);

    private static List<string> ReadLinesSafe(string path)
    {
        var lines = new List<string>();
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
                lines.Add(line);
        }
        catch { }
        return lines;
    }

    private static bool TryParseLegacyLine(string line, out AuditLogEntry? entry)
    {
        entry = null;
        Match m = LegacyAuditLineRegex().Match(line);
        if (!m.Success) return false;

        DateTime.TryParse(m.Groups["ts"].Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out DateTime parsed);
        string details = m.Groups["details"].Value.Trim();
        (long sizeBytes, string category, string tier) = ParseDetailsMetadata(details);

        entry = new AuditLogEntry(
            parsed.ToUniversalTime(),
            m.Groups["action"].Value.Trim(),
            m.Groups["target"].Value.Trim(),
            sizeBytes,
            category,
            tier,
            m.Groups["result"].Value.Trim(),
            details);
        return true;
    }

    [GeneratedRegex(@"^\[(?<ts>[^\]]+)\]\s+\[AUDIT\]\s+\[AUDIT\]\s+Action:\s*(?<action>[^|]+)\|\s*Target:\s*(?<target>[^|]+)\|\s*Result:\s*(?<result>[^|]+)\|\s*Details:\s*(?<details>.*)$")]
    private static partial Regex LegacyAuditLineRegex();
}
