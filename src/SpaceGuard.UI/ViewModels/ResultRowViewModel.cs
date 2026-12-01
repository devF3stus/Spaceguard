using System;
using System.Windows;
using System.Windows.Media;
using SpaceGuard.Core.Safety;
using SpaceGuard.Core.Scanning;

namespace SpaceGuard.UI.ViewModels;

public enum ResultRowKind
{
    CategoryHeader,
    Item,
    ChildItem
}

public sealed class ResultRowViewModel : ViewModelBase
{
    private bool _isSelected;
    private bool _isExpanded;
    private bool _isHighlighted;
    private readonly Action<ResultRowViewModel, bool>? _onSelectionChanged;

    public ResultRowViewModel(
        ResultRowKind kind,
        string category,
        Brush accentBrush,
        CleanupItem? item = null,
        ResultRowViewModel? parentRow = null,
        long categoryTotalBytes = 0,
        int categoryItemCount = 0,
        double categoryPercent = 0,
        double scanPercent = 0,
        bool isSelected = false,
        bool isExpanded = true,
        Action<ResultRowViewModel, bool>? onSelectionChanged = null)
    {
        Kind = kind;
        Category = category;
        AccentBrush = accentBrush;
        Item = item;
        ParentRow = parentRow;
        _isSelected = isSelected;
        _isExpanded = isExpanded;
        _onSelectionChanged = onSelectionChanged;

        if (kind == ResultRowKind.CategoryHeader)
        {
            SizeBytes = categoryTotalBytes;
            Name = category;
            PercentDisplay = $"{categoryPercent:0.0}%";
            FileCountText = $"{categoryItemCount:N0} item(s)";
        }
        else if (item != null)
        {
            SizeBytes = StorageMetrics.SumEffectiveSize(item);
            Name = string.IsNullOrWhiteSpace(item.Name) ? System.IO.Path.GetFileName(item.Path) : item.Name;
            if (string.IsNullOrWhiteSpace(Name)) Name = item.Path;
            PercentDisplay = $"{scanPercent:0.0}%";
            FileCountText = item.FileCount > 0 ? $"{item.FileCount:N0} files" : (item.IsDirectory ? "Folder" : "File");
        }
    }

    public ResultRowKind Kind { get; }
    public string Category { get; }
    public Brush AccentBrush { get; }
    public CleanupItem? Item { get; }
    public ResultRowViewModel? ParentRow { get; }

    public int Depth => Kind switch
    {
        ResultRowKind.CategoryHeader => 0,
        ResultRowKind.Item => 1,
        _ => 2
    };

    public Thickness IndentMargin => Kind switch
    {
        ResultRowKind.CategoryHeader => new Thickness(0),
        ResultRowKind.Item => new Thickness(16, 0, 0, 0),
        _ => new Thickness(40, 0, 0, 0)
    };

    public bool IsCategoryHeader => Kind == ResultRowKind.CategoryHeader;
    public bool IsItemRow => Kind != ResultRowKind.CategoryHeader;
    public bool IsProtected => Item?.IsProtected == true;
    public bool IsSelectableItem => Kind != ResultRowKind.CategoryHeader && !IsProtected;
    public bool IsProtectedItemRow => Kind != ResultRowKind.CategoryHeader && IsProtected;

    public string Name { get; } = string.Empty;
    public string Path => Item?.Path ?? string.Empty;
    public string Owner => Item?.Owner ?? string.Empty;
    public long SizeBytes { get; }
    public string SizeDisplay => StorageMetrics.FormatBytes(SizeBytes);
    public string PercentDisplay { get; } = "0.0%";
    public string FileCountText { get; } = string.Empty;

    public SafetyTier Tier => Item?.Tier ?? SafetyTier.Caution;
    public string TierLabel => Tier switch
    {
        SafetyTier.Safe => "Safe",
        SafetyTier.Protected => "Protected",
        _ => "Caution"
    };

    public string Reason => Item?.Reason ?? string.Empty;
    public string RiskNotes => Item?.RiskNotes ?? string.Empty;
    public string ReinstallHint => Item?.ReinstallHint ?? string.Empty;
    public bool ShowNoLockfileWarning => Item?.HasLockfile == false;
    public bool ShowLockfileBadge => Item?.HasLockfile == true;
    public bool HasChildren => Kind == ResultRowKind.CategoryHeader || (Item?.Children.Count ?? 0) > 0;
    public string ChildCountText => Item?.Children.Count > 0 ? $"{Item.Children.Count:N0} items" : string.Empty;

    public string LastModifiedDisplay
    {
        get
        {
            if (Item == null || Item.LastModifiedUtc == default)
                return string.Empty;

            TimeSpan age = DateTime.UtcNow - Item.LastModifiedUtc;
            if (age.TotalDays < 1) return "today";
            if (age.TotalDays < 30) return $"{(int)age.TotalDays}d ago";
            if (age.TotalDays < 365) return $"{(int)(age.TotalDays / 30)} mo ago";
            return $"{age.TotalDays / 365:0.#} yr ago";
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (IsProtected) return;
            if (SetProperty(ref _isSelected, value))
            {
                _onSelectionChanged?.Invoke(this, value);
            }
        }
    }

    public void SetSelectedSilent(bool value)
    {
        if (IsProtected) value = false;
        SetProperty(ref _isSelected, value, nameof(IsSelected));
    }

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (SetProperty(ref _isExpanded, value))
                OnPropertyChanged(nameof(ExpanderGlyph));
        }
    }

    public string ExpanderGlyph => IsExpanded ? "▾" : "▸";

    public bool IsHighlighted
    {
        get => _isHighlighted;
        set => SetProperty(ref _isHighlighted, value);
    }
}
