using System;
using System.Collections.Generic;
using SpaceGuard.Core.Scanning;

namespace SpaceGuard.Core.Dashboard;

public static class DashboardCategories
{
    public const string WindowsAndSystem = "Windows & System";
    public const string AppsAndPrograms = "Apps & Programs";
    public const string DeveloperFiles = "Developer files";
    public const string Photos = "Photos";
    public const string Videos = "Videos";
    public const string Audio = "Audio";
    public const string Documents = "Documents";
    public const string DownloadsAndInstallers = "Downloads & Installers";
    public const string TempAndCaches = "Temp & Caches";
    public const string Other = "Other";

    public static readonly IReadOnlyList<string> Ordered = new[]
    {
        WindowsAndSystem,
        AppsAndPrograms,
        DeveloperFiles,
        Photos,
        Videos,
        Audio,
        Documents,
        DownloadsAndInstallers,
        TempAndCaches,
        Other
    };
}

public sealed record DashboardTopPath(string Path, long SizeBytes, bool IsDirectory);

public sealed record DashboardCategoryEntry(
    string Category,
    long SizeBytes,
    long FileCount,
    double PercentOfUsed,
    double PercentOfDrive,
    IReadOnlyList<DashboardTopPath> TopPaths);

public sealed record DriveInfoSummary(
    string RootPath,
    string VolumeLabel,
    long TotalBytes,
    long UsedBytes,
    long FreeBytes,
    double UsedPercent,
    double FreePercent)
{
    public string DisplayName
    {
        get
        {
            string driveLetter = RootPath.TrimEnd('\\');
            string label = string.IsNullOrWhiteSpace(VolumeLabel) ? "Local Disk" : VolumeLabel;
            return $"{label} ({driveLetter}) · {StorageMetrics.FormatBytes(TotalBytes)}";
        }
    }
}

public sealed record DriveBreakdownSnapshot(
    string DriveRoot,
    string DriveLabel,
    long TotalBytes,
    long UsedBytes,
    long FreeBytes,
    double UsedPercent,
    double FreePercent,
    long SafeReclaimableBytes,
    DateTime ScannedAtUtc,
    string ScanMethod,
    long ScanDurationMs,
    IReadOnlyList<DashboardCategoryEntry> Categories);
