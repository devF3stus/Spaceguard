using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SpaceGuard.Core.Abstractions;
using SpaceGuard.Core.Safety;
using SpaceGuard.Core.Scanning;
using SpaceGuard.UI.Helpers;

namespace SpaceGuard.UI.ViewModels;

public sealed record SortOptionItem(string Label, ResultSortOrder Order);
public sealed record TierFilterOptionItem(string Label, TierFilterMode Mode);
public sealed record AgeFilterOptionItem(string Label, int? MinDays);

public sealed class ScanResultsViewModel : ViewModelBase
{
    private const int StreamingFlushIntervalMs = 300;
    private const int StreamingFlushBatchLimit = 1000;

    private static readonly Brush[] SegmentPalette =
    {
        CreateBrush(88, 166, 255),   // Blue
        CreateBrush(63, 185, 80),    // Green
        CreateBrush(210, 153, 34),   // Amber
        CreateBrush(163, 113, 247),  // Purple
        CreateBrush(247, 129, 102),  // Coral
        CreateBrush(57, 211, 83),    // Emerald
        CreateBrush(121, 192, 255),  // Sky
        CreateBrush(219, 109, 40),   // Orange
        CreateBrush(139, 148, 158)   // Slate
    };

    private readonly SafeDeleter _safeDeleter;
    private readonly ILoggerService _logger;
    private readonly Func<bool> _getIsDryRun;
    private readonly Action _returnHome;
    private readonly Action<CleanupCompletionViewModel> _onCleanupCompleted;

    private readonly List<CleanupItem> _allItems = new();
    private readonly Dictionary<string, CleanupItem> _selectableByPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _selectedPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _collapsedCategories = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _expandedItemPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Brush> _categoryColors = new(StringComparer.OrdinalIgnoreCase);

    private IScanner? _activeScanner;
    private ScanRequest _activeRequest = new();
    private CancellationTokenSource? _scanCts;
    private CancellationTokenSource? _deleteCts;

    private string _scannerName = "Scan Results";
    private string _scannerSubtitle = string.Empty;
    private bool _showWindowsSafetyBanner;
    private bool _isScanning;
    private bool _isDeleting;
    private string _progressText = "Ready.";
    private string _progressDetail = string.Empty;
    private double _progressPercent;
    private bool _isIndeterminateProgress = true;
    private long? _driveTotalBytes;
    private string _scanSummaryText = "No items scanned yet.";

    private string _searchText = string.Empty;
    private SortOptionItem _selectedSortOption;
    private TierFilterOptionItem _selectedTierOption;
    private AgeFilterOptionItem _selectedAgeOption;
    private string? _activeCategoryFilter;
    private string? _hoveredCategory;
    private bool _showProtectedItems;
    private int _protectedItemCount;
    private int _selectedCount;
    private long _selectedBytes;
    private int _streamingSelectedCount;
    private long _streamingSelectedBytes;
    private bool _suppressRebuild;

    public ScanResultsViewModel(
        SafeDeleter safeDeleter,
        ILoggerService logger,
        Func<bool> getIsDryRun,
        Action returnHome,
        Action<CleanupCompletionViewModel> onCleanupCompleted)
    {
        _safeDeleter = safeDeleter ?? throw new ArgumentNullException(nameof(safeDeleter));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _getIsDryRun = getIsDryRun ?? throw new ArgumentNullException(nameof(getIsDryRun));
        _returnHome = returnHome ?? throw new ArgumentNullException(nameof(returnHome));
        _onCleanupCompleted = onCleanupCompleted ?? throw new ArgumentNullException(nameof(onCleanupCompleted));

        SortOptions = new[]
        {
            new SortOptionItem("Sort: Largest first", ResultSortOrder.SizeDescending),
            new SortOptionItem("Sort: Oldest first", ResultSortOrder.LastModifiedOldestFirst),
            new SortOptionItem("Sort: Newest first", ResultSortOrder.LastModifiedNewestFirst),
            new SortOptionItem("Sort: Name (A-Z)", ResultSortOrder.NameAscending)
        };
        _selectedSortOption = SortOptions[0];

        TierOptions = new[]
        {
            new TierFilterOptionItem("Tier: All", TierFilterMode.All),
            new TierFilterOptionItem("Tier: Safe only", TierFilterMode.SafeOnly),
            new TierFilterOptionItem("Tier: Caution only", TierFilterMode.CautionOnly)
        };
        _selectedTierOption = TierOptions[0];

        AgeOptions = new[]
        {
            new AgeFilterOptionItem("Age: Any", null),
            new AgeFilterOptionItem("Age: 30+ days", 30),
            new AgeFilterOptionItem("Age: 90+ days", 90),
            new AgeFilterOptionItem("Age: 180+ days", 180)
        };
        _selectedAgeOption = AgeOptions[0];

        CancelCommand = new RelayCommand(CancelActiveOperation, () => IsScanning || IsDeleting);
        RescanCommand = new RelayCommand(async () => await RescanAsync(), () => !IsScanning && !IsDeleting && _activeScanner != null);
        ReturnHomeCommand = new RelayCommand(() => { CancelActiveOperation(); _returnHome(); });
        SelectAllSafeCommand = new RelayCommand(SelectAllSafe, () => !IsScanning && !IsDeleting && _allItems.Count > 0);
        SelectNoneCommand = new RelayCommand(SelectNone, () => !IsScanning && !IsDeleting && _selectedPaths.Count > 0);
        ToggleCategorySelectionCommand = new RelayCommand(p => ToggleCategorySelection(p as string));
        ToggleExpandCommand = new RelayCommand(p => ToggleExpand(p as ResultRowViewModel));
        ClickSegmentCommand = new RelayCommand(p => ToggleCategoryFilter(p as string));
        ClearCategoryFilterCommand = new RelayCommand(() => ActiveCategoryFilter = null);
        ToggleProtectedItemsCommand = new RelayCommand(() => ShowProtectedItems = !ShowProtectedItems);
        OpenInExplorerCommand = new RelayCommand(p => OpenInExplorer(p as ResultRowViewModel));
        CopyPathCommand = new RelayCommand(p => CopyPath(p as ResultRowViewModel));
        ExcludeItemCommand = new RelayCommand(p => ExcludeItem(p as ResultRowViewModel));
        BeginDeleteCommand = new RelayCommand(async () => await BeginDeleteAsync(), () => !IsScanning && !IsDeleting && CanDeleteSelected);
    }

    public Func<PreDeletePlan, bool, bool>? ConfirmPreDelete { get; set; }
    public Func<string, PreDeletePlan, bool, IProgress<SafeDeleteProgress>, CancellationToken, Task<SafeDeleteBatchResult>?>? CustomExecutionHandler { get; set; }
    public Action<string>? UserExclusionAdded { get; set; }

    public RangeObservableCollection<StorageSegmentViewModel> StorageSegments { get; } = new();
    public RangeObservableCollection<ResultRowViewModel> VisibleRows { get; } = new();
    public IReadOnlyList<SortOptionItem> SortOptions { get; }
    public IReadOnlyList<TierFilterOptionItem> TierOptions { get; }
    public IReadOnlyList<AgeFilterOptionItem> AgeOptions { get; }

    public string ScannerName { get => _scannerName; private set => SetProperty(ref _scannerName, value); }
    public string ScannerSubtitle { get => _scannerSubtitle; private set => SetProperty(ref _scannerSubtitle, value); }
    public bool ShowWindowsSafetyBanner { get => _showWindowsSafetyBanner; private set => SetProperty(ref _showWindowsSafetyBanner, value); }

    public bool IsScanning
    {
        get => _isScanning;
        private set
        {
            if (SetProperty(ref _isScanning, value))
            {
                OnPropertyChanged(nameof(IsBusy));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool IsDeleting
    {
        get => _isDeleting;
        private set
        {
            if (SetProperty(ref _isDeleting, value))
            {
                OnPropertyChanged(nameof(IsBusy));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool IsBusy => IsScanning || IsDeleting;
    public string ProgressText { get => _progressText; private set => SetProperty(ref _progressText, value); }
    public string ProgressDetail { get => _progressDetail; private set => SetProperty(ref _progressDetail, value); }
    public double ProgressPercent { get => _progressPercent; private set => SetProperty(ref _progressPercent, value); }
    public bool IsIndeterminateProgress { get => _isIndeterminateProgress; private set => SetProperty(ref _isIndeterminateProgress, value); }
    public string ScanSummaryText { get => _scanSummaryText; private set => SetProperty(ref _scanSummaryText, value); }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value) && !_suppressRebuild)
                RebuildVisibleRows();
        }
    }

    public SortOptionItem SelectedSortOption
    {
        get => _selectedSortOption;
        set
        {
            if (SetProperty(ref _selectedSortOption, value) && !_suppressRebuild)
                RebuildVisibleRows();
        }
    }

    public TierFilterOptionItem SelectedTierOption
    {
        get => _selectedTierOption;
        set
        {
            if (SetProperty(ref _selectedTierOption, value) && !_suppressRebuild)
                RebuildVisibleRows();
        }
    }

    public AgeFilterOptionItem SelectedAgeOption
    {
        get => _selectedAgeOption;
        set
        {
            if (SetProperty(ref _selectedAgeOption, value) && !_suppressRebuild)
                RebuildVisibleRows();
        }
    }

    public string? ActiveCategoryFilter
    {
        get => _activeCategoryFilter;
        set
        {
            if (SetProperty(ref _activeCategoryFilter, value))
            {
                OnPropertyChanged(nameof(HasActiveCategoryFilter));
                UpdateSegmentVisualStates();
                if (!_suppressRebuild) RebuildVisibleRows();
            }
        }
    }

    public bool HasActiveCategoryFilter => !string.IsNullOrWhiteSpace(ActiveCategoryFilter);

    public string? HoveredCategory
    {
        get => _hoveredCategory;
        set
        {
            if (SetProperty(ref _hoveredCategory, value))
            {
                UpdateSegmentVisualStates();
                foreach (ResultRowViewModel row in VisibleRows)
                    row.IsHighlighted = !string.IsNullOrWhiteSpace(value) && string.Equals(row.Category, value, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    public bool ShowProtectedItems
    {
        get => _showProtectedItems;
        set
        {
            if (SetProperty(ref _showProtectedItems, value))
            {
                OnPropertyChanged(nameof(ProtectedToggleText));
                if (!_suppressRebuild) RebuildVisibleRows();
            }
        }
    }

    public int ProtectedItemCount
    {
        get => _protectedItemCount;
        private set
        {
            if (SetProperty(ref _protectedItemCount, value))
                OnPropertyChanged(nameof(ProtectedToggleText));
        }
    }

    public string ProtectedToggleText => ShowProtectedItems
        ? $"Hide Protected ({ProtectedItemCount:N0})"
        : $"Show Protected ({ProtectedItemCount:N0})";

    public int SelectedCount
    {
        get => _selectedCount;
        private set
        {
            if (SetProperty(ref _selectedCount, value))
            {
                OnPropertyChanged(nameof(CanDeleteSelected));
                OnPropertyChanged(nameof(SelectedSummaryText));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public long SelectedBytes
    {
        get => _selectedBytes;
        private set
        {
            if (SetProperty(ref _selectedBytes, value))
                OnPropertyChanged(nameof(SelectedSummaryText));
        }
    }

    public bool CanDeleteSelected => SelectedCount > 0;
    public string SelectedSummaryText => $"Selected: {SelectedCount:N0} items · {StorageMetrics.FormatBytes(SelectedBytes)}";
    public string DeleteButtonText => _getIsDryRun() ? "Preview Dry Run…" : "Move to Recycle Bin…";
    public bool IsEmptyState => !IsScanning && VisibleRows.Count == 0;

    public ICommand CancelCommand { get; }
    public ICommand RescanCommand { get; }
    public ICommand ReturnHomeCommand { get; }
    public ICommand SelectAllSafeCommand { get; }
    public ICommand SelectNoneCommand { get; }
    public ICommand ToggleCategorySelectionCommand { get; }
    public ICommand ToggleExpandCommand { get; }
    public ICommand ClickSegmentCommand { get; }
    public ICommand ClearCategoryFilterCommand { get; }
    public ICommand ToggleProtectedItemsCommand { get; }
    public ICommand OpenInExplorerCommand { get; }
    public ICommand CopyPathCommand { get; }
    public ICommand ExcludeItemCommand { get; }
    public ICommand BeginDeleteCommand { get; }

    public void RefreshDryRunLabel() => OnPropertyChanged(nameof(DeleteButtonText));

    public Task RescanAsync() =>
        _activeScanner == null ? Task.CompletedTask : RunScanAsync(_activeScanner, _activeRequest with { ForceRefresh = true });

    public async Task RunScanAsync(IScanner scanner, ScanRequest request)
    {
        ArgumentNullException.ThrowIfNull(scanner);
        ArgumentNullException.ThrowIfNull(request);

        CancelActiveOperation();

        _activeScanner = scanner;
        _activeRequest = request;
        ScannerName = scanner.Name;
        ScannerSubtitle = scanner.Subtitle;
        ShowWindowsSafetyBanner = scanner.ShowWindowsSafetyBanner;

        _suppressRebuild = true;
        SearchText = string.Empty;
        ActiveCategoryFilter = null;
        ShowProtectedItems = false;
        _suppressRebuild = false;

        _allItems.Clear();
        _selectableByPath.Clear();
        _selectedPaths.Clear();
        _collapsedCategories.Clear();
        _expandedItemPaths.Clear();
        _categoryColors.Clear();
        StorageSegments.Clear();
        VisibleRows.Clear();
        ProtectedItemCount = 0;
        _streamingSelectedCount = 0;
        _streamingSelectedBytes = 0;
        SelectedCount = 0;
        SelectedBytes = 0;

        _driveTotalBytes = ResolveDriveTotalBytes(request);
        IsScanning = true;
        IsIndeterminateProgress = true;
        ProgressPercent = 0;
        ProgressText = $"Scanning {scanner.Name}…";
        ProgressDetail = string.Empty;
        ScanSummaryText = "Scanning…";
        OnPropertyChanged(nameof(DeleteButtonText));
        OnPropertyChanged(nameof(IsEmptyState));

        _scanCts = new CancellationTokenSource();
        CancellationToken ct = _scanCts.Token;

        _logger.LogAudit("ScanStarted", scanner.Id, "Started", $"Scanner={scanner.Name}");

        var pendingBatch = new List<CleanupItem>();
        DateTime lastFlushUtc = DateTime.UtcNow;

        var rawProgress = new Progress<ScanProgress>(p =>
        {
            ProgressText = p.StatusText;
            ProgressDetail = p.ProjectsFound > 0
                ? $"{p.FoldersChecked:N0} folders · {p.ProjectsFound:N0} projects · {p.ItemsFound:N0} items · {StorageMetrics.FormatBytes(p.BytesFound)}"
                : $"{p.FoldersChecked:N0} folders · {p.ItemsFound:N0} items · {StorageMetrics.FormatBytes(p.BytesFound)}";

            if (p.PercentComplete.HasValue)
            {
                IsIndeterminateProgress = false;
                ProgressPercent = Math.Clamp(p.PercentComplete.Value, 0, 100);
            }
            else
            {
                IsIndeterminateProgress = true;
            }
        });
        var throttledProgress = new ThrottledProgress<ScanProgress>(rawProgress, TimeSpan.FromMilliseconds(100));

        try
        {
            await foreach (CleanupItem item in scanner.ScanAsync(request, throttledProgress, ct).ConfigureAwait(false))
            {
                pendingBatch.Add(item);
                DateTime now = DateTime.UtcNow;
                if (pendingBatch.Count >= StreamingFlushBatchLimit || (now - lastFlushUtc).TotalMilliseconds >= StreamingFlushIntervalMs)
                {
                    var flush = pendingBatch.ToArray();
                    pendingBatch.Clear();
                    lastFlushUtc = now;
                    await FlushStreamingBatchAsync(flush, computePreDeletePlan: false, onBeforeUiApply: null, ct).ConfigureAwait(false);
                }
            }

            throttledProgress.Flush();
            CleanupItem[] remainingBatch = pendingBatch.Count > 0 ? pendingBatch.ToArray() : Array.Empty<CleanupItem>();
            pendingBatch.Clear();

            await FlushStreamingBatchAsync(
                remainingBatch,
                computePreDeletePlan: true,
                onBeforeUiApply: () =>
                {
                    IsScanning = false;
                    IsIndeterminateProgress = false;
                    ProgressPercent = 100;
                    ProgressText = $"Scan complete · {_allItems.Count:N0} item(s) found";
                },
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            pendingBatch.Clear();
            await FlushStreamingBatchAsync(
                Array.Empty<CleanupItem>(),
                computePreDeletePlan: true,
                onBeforeUiApply: () =>
                {
                    IsScanning = false;
                    IsIndeterminateProgress = false;
                    ProgressText = $"Scan canceled · showing {_allItems.Count:N0} item(s) found so far";
                },
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError($"Scanner '{scanner.Id}' failed", ex);
            pendingBatch.Clear();
            await FlushStreamingBatchAsync(
                Array.Empty<CleanupItem>(),
                computePreDeletePlan: true,
                onBeforeUiApply: () =>
                {
                    IsScanning = false;
                    IsIndeterminateProgress = false;
                    ProgressText = $"Scan failed: {ex.Message}";
                },
                CancellationToken.None).ConfigureAwait(false);
        }
    }

    public void LoadItemsForReview(string title, string subtitle, bool showBanner, IEnumerable<CleanupItem> items, string? driveRoot = null)
    {
        CancelActiveOperation();
        _activeScanner = null;
        ScannerName = title;
        ScannerSubtitle = subtitle;
        ShowWindowsSafetyBanner = showBanner;
        _driveTotalBytes = ResolveDriveTotalBytes(new ScanRequest { DriveRoot = driveRoot });

        _allItems.Clear();
        _selectableByPath.Clear();
        _selectedPaths.Clear();
        _collapsedCategories.Clear();
        _expandedItemPaths.Clear();
        _categoryColors.Clear();
        _streamingSelectedCount = 0;
        _streamingSelectedBytes = 0;

        AppendItemsWithoutRebuild(items.ToArray());
        IsScanning = false;
        IsIndeterminateProgress = false;
        ProgressText = $"Loaded {_allItems.Count:N0} item(s)";
        RebuildAllPresentations();
    }

    private void AppendItemsWithoutRebuild(CleanupItem[] batch)
    {
        foreach (CleanupItem item in batch)
        {
            _allItems.Add(item);
            RegisterSelectableTree(item, parentSelectedByDefault: item.IsSelectedByDefault && !item.IsContainerOnly);
        }
    }

    private async Task FlushStreamingBatchAsync(
        CleanupItem[] batch,
        bool computePreDeletePlan,
        Action? onBeforeUiApply,
        CancellationToken ct)
    {
        PresentationBuildInput? snapshot = null;

        await DispatchToUiAsync(() =>
        {
            if (batch.Length > 0)
            {
                AppendItemsWithoutRebuild(batch);
            }

            if (ct.IsCancellationRequested)
            {
                return;
            }

            snapshot = CapturePresentationSnapshot(includePreDeletePlanData: computePreDeletePlan);
        }).ConfigureAwait(false);

        if (snapshot is null)
        {
            return;
        }

        PresentationBuildResult built = await Task.Run(
            () => BuildPresentationCore(snapshot, rebuildSegments: true, rebuildRows: true),
            ct).ConfigureAwait(false);

        await DispatchToUiAsync(() =>
        {
            if (ct.IsCancellationRequested)
            {
                return;
            }

            onBeforeUiApply?.Invoke();
            ApplyPresentationResult(built, rebuildSegments: true, useStreamingSelectionCounts: !computePreDeletePlan);
        }).ConfigureAwait(false);
    }

    private PresentationBuildInput CapturePresentationSnapshot(bool includePreDeletePlanData)
    {
        var filterOptions = new ScanFilterOptions(
            SearchText: SearchText,
            CategoryFilter: ActiveCategoryFilter,
            TierFilter: SelectedTierOption.Mode,
            MinAgeDays: SelectedAgeOption.MinDays,
            IncludeProtected: ShowProtectedItems,
            SortOrder: SelectedSortOption.Order);

        return new PresentationBuildInput(
            Items: _allItems.ToArray(),
            FilterOptions: filterOptions,
            SelectedPaths: new HashSet<string>(_selectedPaths, StringComparer.OrdinalIgnoreCase),
            CollapsedCategories: new HashSet<string>(_collapsedCategories, StringComparer.OrdinalIgnoreCase),
            ExpandedItemPaths: new HashSet<string>(_expandedItemPaths, StringComparer.OrdinalIgnoreCase),
            CategoryColors: new Dictionary<string, Brush>(_categoryColors, StringComparer.OrdinalIgnoreCase),
            HoveredCategory: HoveredCategory,
            ActiveCategoryFilter: ActiveCategoryFilter,
            DriveTotalBytes: _driveTotalBytes,
            SelectableByPathForPlan: includePreDeletePlanData
                ? new Dictionary<string, CleanupItem>(_selectableByPath, StringComparer.OrdinalIgnoreCase)
                : null);
    }

    private void ApplyPresentationResult(PresentationBuildResult built, bool rebuildSegments, bool useStreamingSelectionCounts)
    {
        foreach (KeyValuePair<string, Brush> kvp in built.CategoryColors)
        {
            _categoryColors.TryAdd(kvp.Key, kvp.Value);
        }

        if (rebuildSegments)
        {
            ProtectedItemCount = built.ProtectedCount;
            ScanSummaryText = built.ScanSummaryText;
            StorageSegments.ReplaceAll(built.Segments);
        }

        VisibleRows.ReplaceAll(built.Rows);

        if (built.Plan is not null)
        {
            SelectedCount = built.Plan.TotalCount;
            SelectedBytes = built.Plan.TotalBytes;
        }
        else if (useStreamingSelectionCounts)
        {
            SelectedCount = _streamingSelectedCount;
            SelectedBytes = _streamingSelectedBytes;
        }

        OnPropertyChanged(nameof(IsEmptyState));
    }

    private void RegisterSelectableTree(CleanupItem item, bool parentSelectedByDefault)
    {
        if (!item.IsProtected && !item.IsContainerOnly && !string.IsNullOrWhiteSpace(item.Path))
        {
            _selectableByPath[item.Path] = item;
            if (parentSelectedByDefault && _selectedPaths.Add(item.Path))
            {
                _streamingSelectedCount++;
                _streamingSelectedBytes = StorageMetrics.AddSaturated(_streamingSelectedBytes, StorageMetrics.SumEffectiveSize(item));
            }
        }

        foreach (CleanupItem child in item.Children)
        {
            if (child.IsProtected || child.IsContainerOnly || string.IsNullOrWhiteSpace(child.Path))
                continue;

            _selectableByPath[child.Path] = child;
            if (!parentSelectedByDefault && child.IsSelectedByDefault && _selectedPaths.Add(child.Path))
            {
                _streamingSelectedCount++;
                _streamingSelectedBytes = StorageMetrics.AddSaturated(_streamingSelectedBytes, StorageMetrics.SumEffectiveSize(child));
            }
        }
    }

    private void RebuildAllPresentations()
    {
        PresentationBuildInput input = CapturePresentationSnapshot(includePreDeletePlanData: true);
        PresentationBuildResult result = BuildPresentationCore(input, rebuildSegments: true, rebuildRows: true);
        ApplyPresentationResult(result, rebuildSegments: true, useStreamingSelectionCounts: false);
    }

    private void RebuildVisibleRows()
    {
        PresentationBuildInput input = CapturePresentationSnapshot(includePreDeletePlanData: false);
        PresentationBuildResult result = BuildPresentationCore(input, rebuildSegments: false, rebuildRows: true);
        ApplyPresentationResult(result, rebuildSegments: false, useStreamingSelectionCounts: false);
    }

    private PresentationBuildResult BuildPresentationCore(PresentationBuildInput input, bool rebuildSegments, bool rebuildRows)
    {
        int protectedCount = 0;
        string summaryText = string.Empty;
        var segments = new List<StorageSegmentViewModel>();

        if (rebuildSegments)
        {
            var nonProtected = input.Items.Where(i => !i.IsProtected).ToArray();
            protectedCount = input.Items.Count(i => i.IsProtected) +
                             input.Items.Sum(i => i.Children.Count(c => c.IsProtected));

            ScanMetricsSummary summary = StorageMetrics.Summarize(nonProtected, input.DriveTotalBytes);
            summaryText = $"Total: {StorageMetrics.FormatBytes(summary.TotalBytes)} · Safely reclaimable: {StorageMetrics.FormatBytes(summary.SafeReclaimableBytes)} · Caution: {StorageMetrics.FormatBytes(summary.CautionBytes)} · Protected: {protectedCount:N0}";

            foreach (CategoryBreakdown cat in summary.Categories)
            {
                Brush brush = GetOrAssignCategoryBrushFromMap(input.CategoryColors, cat.Category);
                var seg = new StorageSegmentViewModel(
                    cat.Category,
                    cat.SizeBytes,
                    cat.ItemCount,
                    cat.PercentOfScan,
                    cat.PercentOfDrive,
                    brush)
                {
                    IsActiveFilter = string.Equals(input.ActiveCategoryFilter, cat.Category, StringComparison.OrdinalIgnoreCase),
                    IsHovered = string.Equals(input.HoveredCategory, cat.Category, StringComparison.OrdinalIgnoreCase)
                };
                segments.Add(seg);
            }
        }

        var rows = new List<ResultRowViewModel>();
        if (rebuildRows)
        {
            IReadOnlyList<CleanupItem> filtered = ScanResultQuery.FilterAndSort(input.Items, input.FilterOptions);
            long scanTotal = Math.Max(1, filtered.Where(i => !i.IsProtected).Sum(StorageMetrics.SumEffectiveSize));

            foreach (IGrouping<string, CleanupItem> group in filtered.GroupBy(
                         i => string.IsNullOrWhiteSpace(i.Category) ? "Other" : i.Category,
                         StringComparer.OrdinalIgnoreCase))
            {
                long groupTotal = group.Sum(StorageMetrics.SumEffectiveSize);
                Brush brush = GetOrAssignCategoryBrushFromMap(input.CategoryColors, group.Key);
                bool catExpanded = !input.CollapsedCategories.Contains(group.Key);

                var headerRow = new ResultRowViewModel(
                    ResultRowKind.CategoryHeader,
                    group.Key,
                    brush,
                    categoryTotalBytes: groupTotal,
                    categoryItemCount: group.Count(),
                    categoryPercent: StorageMetrics.ComputePercent(groupTotal, scanTotal),
                    isExpanded: catExpanded)
                {
                    IsHighlighted = !string.IsNullOrWhiteSpace(input.HoveredCategory) &&
                                    string.Equals(input.HoveredCategory, group.Key, StringComparison.OrdinalIgnoreCase)
                };
                rows.Add(headerRow);

                if (!catExpanded)
                    continue;

                foreach (CleanupItem item in group)
                {
                    bool itemSelected = IsItemOrAllChildrenSelected(item, input.SelectedPaths);
                    bool itemExpanded = input.ExpandedItemPaths.Contains(item.Path);
                    double itemPct = StorageMetrics.ComputePercent(StorageMetrics.SumEffectiveSize(item), scanTotal);

                    var itemRow = new ResultRowViewModel(
                        ResultRowKind.Item,
                        group.Key,
                        brush,
                        item: item,
                        parentRow: headerRow,
                        scanPercent: itemPct,
                        isSelected: itemSelected,
                        isExpanded: itemExpanded,
                        onSelectionChanged: HandleRowSelectionChanged)
                    {
                        IsHighlighted = headerRow.IsHighlighted
                    };
                    rows.Add(itemRow);

                    if (itemExpanded && item.Children.Count > 0)
                    {
                        foreach (CleanupItem child in item.Children)
                        {
                            bool childSelected = !child.IsProtected && (itemSelected && !item.IsContainerOnly || input.SelectedPaths.Contains(child.Path));
                            double childPct = StorageMetrics.ComputePercent(StorageMetrics.SumEffectiveSize(child), scanTotal);
                            var childRow = new ResultRowViewModel(
                                ResultRowKind.ChildItem,
                                group.Key,
                                brush,
                                item: child,
                                parentRow: itemRow,
                                scanPercent: childPct,
                                isSelected: childSelected,
                                isExpanded: false,
                                onSelectionChanged: HandleRowSelectionChanged)
                            {
                                IsHighlighted = headerRow.IsHighlighted
                            };
                            rows.Add(childRow);
                        }
                    }
                }
            }
        }

        PreDeletePlan? plan = input.SelectableByPathForPlan is not null
            ? BuildPreDeletePlan(input.SelectedPaths, input.SelectableByPathForPlan)
            : null;

        return new PresentationBuildResult(protectedCount, summaryText, segments, rows, input.CategoryColors, plan);
    }

    private bool IsItemOrAllChildrenSelected(CleanupItem item) =>
        IsItemOrAllChildrenSelected(item, _selectedPaths);

    private static bool IsItemOrAllChildrenSelected(CleanupItem item, HashSet<string> selectedPaths)
    {
        if (item.IsProtected)
            return false;

        if (!item.IsContainerOnly && selectedPaths.Contains(item.Path))
            return true;

        int selectableCount = 0;
        foreach (CleanupItem child in item.Children)
        {
            if (child.IsProtected || child.IsContainerOnly || child.IsRecommendedKeep)
                continue;

            selectableCount++;
            if (!selectedPaths.Contains(child.Path))
                return false;
        }

        return selectableCount > 0;
    }

    private void HandleRowSelectionChanged(ResultRowViewModel row, bool isSelected)
    {
        if (row.Item == null || row.IsProtected) return;

        if (row.Kind == ResultRowKind.Item)
        {
            if (row.Item.IsContainerOnly)
            {
                foreach (CleanupItem child in row.Item.Children.Where(c => !c.IsProtected && !c.IsContainerOnly && !c.IsRecommendedKeep))
                {
                    if (isSelected) _selectedPaths.Add(child.Path);
                    else _selectedPaths.Remove(child.Path);
                }
            }
            else
            {
                if (isSelected)
                {
                    _selectedPaths.Add(row.Item.Path);
                    foreach (CleanupItem child in row.Item.Children)
                        _selectedPaths.Remove(child.Path);
                }
                else
                {
                    _selectedPaths.Remove(row.Item.Path);
                    foreach (CleanupItem child in row.Item.Children)
                        _selectedPaths.Remove(child.Path);
                }
            }

            // Sync visible child rows silently (never auto-selecting Keep copies).
            foreach (ResultRowViewModel visible in VisibleRows.Where(v => v.ParentRow == row && !v.IsProtected && (!row.Item.IsContainerOnly || v.Item?.IsRecommendedKeep != true)))
                visible.SetSelectedSilent(isSelected);
        }
        else if (row.Kind == ResultRowKind.ChildItem && row.ParentRow?.Item != null)
        {
            CleanupItem parent = row.ParentRow.Item;
            if (!parent.IsContainerOnly && _selectedPaths.Contains(parent.Path) && !isSelected)
            {
                // Switching from whole-folder selection to per-child selection.
                _selectedPaths.Remove(parent.Path);
                foreach (CleanupItem sibling in parent.Children.Where(c => !c.IsProtected && !c.IsContainerOnly && !string.Equals(c.Path, row.Path, StringComparison.OrdinalIgnoreCase)))
                    _selectedPaths.Add(sibling.Path);
                row.ParentRow.SetSelectedSilent(false);
            }
            else
            {
                if (isSelected) _selectedPaths.Add(row.Item.Path);
                else _selectedPaths.Remove(row.Item.Path);

                bool allChildrenNowSelected = IsItemOrAllChildrenSelected(parent);
                if (!parent.IsContainerOnly && allChildrenNowSelected)
                {
                    _selectedPaths.Add(parent.Path);
                    foreach (CleanupItem child in parent.Children)
                        _selectedPaths.Remove(child.Path);
                }
                row.ParentRow.SetSelectedSilent(allChildrenNowSelected);
            }
        }

        UpdateSelectionSummary();
    }

    private void SelectAllSafe()
    {
        _selectedPaths.Clear();
        foreach (CleanupItem item in _allItems)
            RegisterSelectableTree(item, parentSelectedByDefault: item.IsSelectedByDefault && !item.IsContainerOnly);

        RebuildVisibleRows();
        UpdateSelectionSummary();
    }

    private void SelectNone()
    {
        _selectedPaths.Clear();
        RebuildVisibleRows();
        UpdateSelectionSummary();
    }

    private void ToggleCategorySelection(string? category)
    {
        if (string.IsNullOrWhiteSpace(category)) return;

        var categoryItems = _allItems
            .Where(i => !i.IsProtected && string.Equals(i.Category, category, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (categoryItems.Length == 0) return;

        bool anySelected = categoryItems.Any(IsItemOrAllChildrenSelected);
        foreach (CleanupItem item in categoryItems)
        {
            if (anySelected)
            {
                _selectedPaths.Remove(item.Path);
                foreach (CleanupItem child in item.Children)
                    _selectedPaths.Remove(child.Path);
            }
            else
            {
                if (item.IsContainerOnly)
                {
                    foreach (CleanupItem child in item.Children.Where(c => !c.IsProtected && !c.IsContainerOnly && !c.IsRecommendedKeep))
                        _selectedPaths.Add(child.Path);
                }
                else
                {
                    _selectedPaths.Add(item.Path);
                    foreach (CleanupItem child in item.Children)
                        _selectedPaths.Remove(child.Path);
                }
            }
        }

        RebuildVisibleRows();
        UpdateSelectionSummary();
    }

    private void ToggleExpand(ResultRowViewModel? row)
    {
        if (row == null) return;

        if (row.Kind == ResultRowKind.CategoryHeader)
        {
            if (!_collapsedCategories.Add(row.Category))
                _collapsedCategories.Remove(row.Category);
            RebuildVisibleRows();
        }
        else if (row.Kind == ResultRowKind.Item && row.HasChildren)
        {
            if (!_expandedItemPaths.Add(row.Path))
                _expandedItemPaths.Remove(row.Path);
            RebuildVisibleRows();
        }
    }

    private void ToggleCategoryFilter(string? category)
    {
        if (string.IsNullOrWhiteSpace(category)) return;
        ActiveCategoryFilter = string.Equals(ActiveCategoryFilter, category, StringComparison.OrdinalIgnoreCase)
            ? null
            : category;
    }

    private void UpdateSegmentVisualStates()
    {
        foreach (StorageSegmentViewModel seg in StorageSegments)
        {
            seg.IsActiveFilter = string.Equals(ActiveCategoryFilter, seg.Category, StringComparison.OrdinalIgnoreCase);
            seg.IsHovered = string.Equals(HoveredCategory, seg.Category, StringComparison.OrdinalIgnoreCase);
        }
    }

    private void UpdateSelectionSummary()
    {
        PreDeletePlan plan = BuildCurrentPlan();
        SelectedCount = plan.TotalCount;
        SelectedBytes = plan.TotalBytes;
    }

    private PreDeletePlan BuildCurrentPlan() =>
        BuildPreDeletePlan(_selectedPaths, _selectableByPath);

    private static PreDeletePlan BuildPreDeletePlan(
        HashSet<string> selectedPaths,
        Dictionary<string, CleanupItem> selectableByPath)
    {
        var items = new List<CleanupItem>();
        foreach (string path in selectedPaths)
        {
            if (selectableByPath.TryGetValue(path, out CleanupItem? item))
            {
                items.Add(item);
            }
        }
        return ScanResultQuery.BuildPreDeletePlan(items);
    }

    private async Task BeginDeleteAsync()
    {
        PreDeletePlan plan = BuildCurrentPlan();
        if (plan.TotalCount == 0) return;

        bool isDryRun = _getIsDryRun();
        bool confirmed = ConfirmPreDelete?.Invoke(plan, isDryRun) ?? false;
        if (!confirmed) return;

        IsDeleting = true;
        IsIndeterminateProgress = false;
        ProgressPercent = 0;
        ProgressText = isDryRun ? "Simulating dry run…" : "Moving selected items to Recycle Bin…";

        _deleteCts?.Dispose();
        _deleteCts = new CancellationTokenSource();

        var requests = plan.ItemsToRecycle
            .Select(i => new SafeDeleteRequest(i.Path, i.Category, i.Tier, StorageMetrics.SumEffectiveSize(i)))
            .ToArray();

        var rawProgress = new Progress<SafeDeleteProgress>(p =>
        {
            ProgressPercent = StorageMetrics.ComputePercent(p.Completed, Math.Max(1, p.Total));
            ProgressText = isDryRun
                ? $"[Dry run] {p.Completed:N0} / {p.Total:N0}: {p.CurrentPath}"
                : $"Moving to Recycle Bin ({p.Completed:N0} / {p.Total:N0}): {p.CurrentPath}";
        });
        var throttledProgress = new ThrottledProgress<SafeDeleteProgress>(rawProgress, TimeSpan.FromMilliseconds(100));

        try
        {
            SafeDeleteBatchResult? customResult = null;
            if (_activeScanner != null && CustomExecutionHandler != null)
            {
                Task<SafeDeleteBatchResult>? customTask = CustomExecutionHandler(_activeScanner.Id, plan, isDryRun, throttledProgress, _deleteCts.Token);
                if (customTask != null)
                    customResult = await customTask;
            }

            SafeDeleteBatchResult result = customResult ?? await _safeDeleter.DeleteBatchAsync(
                requests,
                new SafeDeleteOptions(DryRun: isDryRun),
                throttledProgress,
                _deleteCts.Token);

            throttledProgress.Flush();

            if (!isDryRun)
            {
                var removedPaths = result.Items
                    .Where(r => r.Succeeded)
                    .Select(r => r.Path)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                RemoveSucceededItemsFromScan(removedPaths);
            }

            var completionVm = new CleanupCompletionViewModel(
                _safeDeleter,
                result,
                isDryRun,
                returnToResults: () => _returnToResultsCallback?.Invoke(),
                returnHome: _returnHome,
                openAuditLog: () => _openAuditLogCallback?.Invoke());

            _onCleanupCompleted(completionVm);
        }
        catch (OperationCanceledException)
        {
            ProgressText = "Cleanup canceled.";
        }
        finally
        {
            IsDeleting = false;
            _deleteCts?.Dispose();
            _deleteCts = null;
        }
    }

    private Action? _returnToResultsCallback;
    private Action? _openAuditLogCallback;

    public void ConfigureNavigationCallbacks(Action returnToResults, Action openAuditLog)
    {
        _returnToResultsCallback = returnToResults;
        _openAuditLogCallback = openAuditLog;
    }

    private void RemoveSucceededItemsFromScan(HashSet<string> removedPaths)
    {
        if (removedPaths.Count == 0) return;

        for (int i = _allItems.Count - 1; i >= 0; i--)
        {
            CleanupItem item = _allItems[i];
            if (removedPaths.Contains(item.Path))
            {
                _allItems.RemoveAt(i);
                continue;
            }

            if (item.Children.Count > 0)
            {
                var remainingChildren = item.Children.Where(c => !removedPaths.Contains(c.Path)).ToArray();
                if (remainingChildren.Length != item.Children.Count)
                {
                    if (remainingChildren.Length == 0 && item.IsContainerOnly)
                    {
                        _allItems.RemoveAt(i);
                    }
                    else
                    {
                        long updatedSize = remainingChildren.Sum(StorageMetrics.SumEffectiveSize);
                        _allItems[i] = item with { Children = remainingChildren, SizeBytes = item.IsContainerOnly ? updatedSize : item.SizeBytes };
                    }
                }
            }
        }

        foreach (string path in removedPaths)
        {
            _selectedPaths.Remove(path);
            _selectableByPath.Remove(path);
        }

        RebuildAllPresentations();
    }

    private void OpenInExplorer(ResultRowViewModel? row)
    {
        if (row == null || string.IsNullOrWhiteSpace(row.Path)) return;
        try
        {
            if (File.Exists(row.Path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{row.Path}\"") { UseShellExecute = true });
            else if (Directory.Exists(row.Path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{row.Path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"Could not open Explorer for '{row.Path}': {ex.Message}");
        }
    }

    private void CopyPath(ResultRowViewModel? row)
    {
        if (row == null || string.IsNullOrWhiteSpace(row.Path)) return;
        try
        {
            Clipboard.SetText(row.Path);
            ProgressText = $"Copied path: {row.Path}";
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"Could not copy path: {ex.Message}");
        }
    }

    private void ExcludeItem(ResultRowViewModel? row)
    {
        if (row?.Item == null || string.IsNullOrWhiteSpace(row.Path)) return;

        if (_safeDeleter.Guard.AddUserExclusion(row.Path))
        {
            _logger.LogAudit("UserExclusionAdded", row.Path, "Excluded", $"Category={row.Category}");
        }
        UserExclusionAdded?.Invoke(row.Path);

        _selectedPaths.Remove(row.Path);
        _selectableByPath.Remove(row.Path);

        for (int i = 0; i < _allItems.Count; i++)
        {
            CleanupItem item = _allItems[i];
            if (string.Equals(item.Path, row.Path, StringComparison.OrdinalIgnoreCase))
            {
                _allItems[i] = item with
                {
                    Tier = SafetyTier.Protected,
                    Reason = "Excluded by user ('never touch')."
                };
            }
            else if (item.Children.Count > 0)
            {
                var updatedChildren = item.Children.Select(c =>
                    string.Equals(c.Path, row.Path, StringComparison.OrdinalIgnoreCase)
                        ? c with { Tier = SafetyTier.Protected, Reason = "Excluded by user ('never touch')." }
                        : c).ToArray();
                _allItems[i] = item with { Children = updatedChildren };
            }
        }

        ProgressText = $"Excluded from future deletions: {row.Path}";
        RebuildAllPresentations();
    }

    private void CancelActiveOperation()
    {
        _scanCts?.Cancel();
        _deleteCts?.Cancel();
    }

    private Brush GetOrAssignCategoryBrush(string category) =>
        GetOrAssignCategoryBrushFromMap(_categoryColors, category);

    private static Brush GetOrAssignCategoryBrushFromMap(Dictionary<string, Brush> colors, string category)
    {
        if (!colors.TryGetValue(category, out Brush? brush))
        {
            brush = SegmentPalette[colors.Count % SegmentPalette.Length];
            colors[category] = brush;
        }
        return brush;
    }

    private sealed record PresentationBuildInput(
        CleanupItem[] Items,
        ScanFilterOptions FilterOptions,
        HashSet<string> SelectedPaths,
        HashSet<string> CollapsedCategories,
        HashSet<string> ExpandedItemPaths,
        Dictionary<string, Brush> CategoryColors,
        string? HoveredCategory,
        string? ActiveCategoryFilter,
        long? DriveTotalBytes,
        Dictionary<string, CleanupItem>? SelectableByPathForPlan);

    private sealed record PresentationBuildResult(
        int ProtectedCount,
        string ScanSummaryText,
        List<StorageSegmentViewModel> Segments,
        List<ResultRowViewModel> Rows,
        Dictionary<string, Brush> CategoryColors,
        PreDeletePlan? Plan);

    private static long? ResolveDriveTotalBytes(ScanRequest request)
    {
        try
        {
            string? probe = !string.IsNullOrWhiteSpace(request.DriveRoot)
                ? request.DriveRoot
                : request.TargetRoots?.FirstOrDefault();

            if (string.IsNullOrWhiteSpace(probe))
                probe = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows));

            if (string.IsNullOrWhiteSpace(probe))
                return null;

            string? root = Path.GetPathRoot(probe);
            if (string.IsNullOrWhiteSpace(root))
                return null;

            var info = new DriveInfo(root);
            return info.IsReady ? info.TotalSize : null;
        }
        catch
        {
            return null;
        }
    }

    private static Task DispatchToUiAsync(Action action)
    {
        Dispatcher? dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return dispatcher.InvokeAsync(action).Task;
    }

    private static SolidColorBrush CreateBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
