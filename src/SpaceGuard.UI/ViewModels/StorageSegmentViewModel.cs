using System.Windows.Media;
using SpaceGuard.Core.Scanning;
using SpaceGuard.UI.ViewModels;

namespace SpaceGuard.UI.ViewModels;

public sealed class StorageSegmentViewModel : ViewModelBase
{
    private bool _isActiveFilter;
    private bool _isHovered;

    public StorageSegmentViewModel(
        string category,
        long sizeBytes,
        int itemCount,
        double percentOfScan,
        double? percentOfDrive,
        Brush colorBrush)
    {
        Category = category;
        SizeBytes = sizeBytes;
        ItemCount = itemCount;
        PercentOfScan = percentOfScan;
        PercentOfDrive = percentOfDrive;
        ColorBrush = colorBrush;
    }

    public string Category { get; }
    public long SizeBytes { get; }
    public int ItemCount { get; }
    public double PercentOfScan { get; }
    public double? PercentOfDrive { get; }
    public Brush ColorBrush { get; }

    public string SizeDisplay => StorageMetrics.FormatBytes(SizeBytes);
    public string PercentDisplay => $"{PercentOfScan:0.0}%";
    public string DrivePercentDisplay => PercentOfDrive.HasValue ? $"{PercentOfDrive.Value:0.0}% of drive" : string.Empty;
    public double StarWidth => Math.Max(1.0, PercentOfScan);

    public string TooltipText => PercentOfDrive.HasValue
        ? $"{Category}: {SizeDisplay} ({PercentDisplay} of scan · {DrivePercentDisplay}) · {ItemCount:N0} items"
        : $"{Category}: {SizeDisplay} ({PercentDisplay} of scan) · {ItemCount:N0} items";

    public bool IsActiveFilter
    {
        get => _isActiveFilter;
        set => SetProperty(ref _isActiveFilter, value);
    }

    public bool IsHovered
    {
        get => _isHovered;
        set => SetProperty(ref _isHovered, value);
    }
}
