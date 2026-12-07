using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using SpaceGuard.Core.Abstractions;
using SpaceGuard.Core.Dashboard;
using SpaceGuard.Core.Safety;
using SpaceGuard.Core.Scanning;

namespace SpaceGuard.UI.ViewModels;

public sealed class DashboardCategoryRowViewModel : ViewModelBase
{
    public DashboardCategoryRowViewModel(
        DashboardCategoryEntry model,
        Brush colorBrush)
    {
        Model = model;
        ColorBrush = colorBrush;
    }

    public DashboardCategoryEntry Model { get; }
    public Brush ColorBrush { get; }
    public string Category => Model.Category;
    public long SizeBytes => Model.SizeBytes;
    public string SizeDisplay => StorageMetrics.FormatBytes(Model.SizeBytes);
    public string FileCountText => $"{Model.FileCount:N0} files";
    public double PercentOfUsed => Model.PercentOfUsed;
    public string PercentDisplay => $"{Model.PercentOfUsed:0.0}%";
    public double StarWidth => Math.Max(0.8, Model.PercentOfUsed);
    public string TooltipText => $"{Category}: {SizeDisplay} ({PercentDisplay} of used space · {Model.FileCount:N0} files)";
}

public sealed class HomeDashboardViewModel : ViewModelBase
{
    private static readonly Dictionary<string, Brush> CategoryColors = new(StringComparer.OrdinalIgnoreCase)
    {
        [DashboardCategories.WindowsAndSystem] = CreateBrush(139, 148, 158),
        [DashboardCategories.AppsAndPrograms] = CreateBrush(88, 166, 255),
        [DashboardCategories.DeveloperFiles] = CreateBrush(163, 113, 247),
        [DashboardCategories.Photos] = CreateBrush(63, 185, 80),
        [DashboardCategories.Videos] = CreateBrush(247, 129, 102),
        [DashboardCategories.Audio] = CreateBrush(121, 192, 255),
        [DashboardCategories.Documents] = CreateBrush(210, 153, 34),
        [DashboardCategories.DownloadsAndInstallers] = CreateBrush(219, 109, 40),
        [DashboardCategories.TempAndCaches] = CreateBrush(57, 211, 83),
        [DashboardCategories.Other] = CreateBrush(110, 118, 129)
    };

    private readonly DriveBreakdownService _breakdownService;
    private readonly TierClassifier _classifier;
    private readonly ILoggerService _logger;
    private readonly Func<string, Task> _launchScannerById;
    private readonly Action<string, string, bool, IEnumerable<CleanupItem>, bool> _openDrillDownItems;
    private readonly DashboardRefreshCoordinator _refreshCoordinator;
    private readonly Func<TimeSpan> _getCacheTtl;

    private DriveInfoSummary? _selectedDrive;
    private bool _isRefreshing;
    private double _usedPercent;
    private double _freePercent;
    private long _usedBytes;
    private long _freeBytes;
    private long _totalBytes;
    private long _safeReclaimableBytes;
    private string _lastScannedText = "Ready · click Refresh to analyze drive";
    private Geometry _ringArcGeometry = Geometry.Empty;
    private Brush _ringStrokeBrush = CreateBrush(88, 166, 255);

    public HomeDashboardViewModel(
        DriveBreakdownService breakdownService,
        TierClassifier classifier,
        ILoggerService logger,
        Func<string, Task> launchScannerById,
        Action<string, string, bool, IEnumerable<CleanupItem>, bool> openDrillDownItems,
        DashboardRefreshCoordinator? refreshCoordinator = null,
        Func<TimeSpan>? getCacheTtl = null)
    {
        _breakdownService = breakdownService ?? throw new ArgumentNullException(nameof(breakdownService));
        _classifier = classifier ?? throw new ArgumentNullException(nameof(classifier));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _launchScannerById = launchScannerById ?? throw new ArgumentNullException(nameof(launchScannerById));
        _openDrillDownItems = openDrillDownItems ?? throw new ArgumentNullException(nameof(openDrillDownItems));
        _refreshCoordinator = refreshCoordinator ?? new DashboardRefreshCoordinator();
        _getCacheTtl = getCacheTtl ?? (() => DashboardRefreshCoordinator.DefaultCacheTtl);

        RefreshCommand = new RelayCommand(async () => await RefreshSelectedDriveAsync());
        OpenReclaimableCommand = new RelayCommand(async () => await _launchScannerById("temp-files"));
        ClickCategoryCommand = new RelayCommand(async param =>
        {
            if (param is DashboardCategoryRowViewModel row)
                await OpenCategoryDrillDownAsync(row);
        });
    }

    public DashboardRefreshCoordinator RefreshCoordinator => _refreshCoordinator;

    public ObservableCollection<DriveInfoSummary> FixedDrives { get; } = new();
    public ObservableCollection<DashboardCategoryRowViewModel> Categories { get; } = new();
    public ObservableCollection<DashboardCategoryRowViewModel> NonZeroSegments { get; } = new();

    public DriveInfoSummary? SelectedDrive
    {
        get => _selectedDrive;
        set
        {
            if (SetProperty(ref _selectedDrive, value) && value != null)
            {
                ApplyDriveTotals(value);
                LoadCachedOrStartRefresh(value);
            }
        }
    }

    public bool HasMultipleDrives => FixedDrives.Count > 1;

    public bool IsRefreshing
    {
        get => _isRefreshing;
        private set => SetProperty(ref _isRefreshing, value);
    }

    public double UsedPercent
    {
        get => _usedPercent;
        private set
        {
            if (SetProperty(ref _usedPercent, value))
            {
                OnPropertyChanged(nameof(UsedPercentDisplay));
                OnPropertyChanged(nameof(HeroStorageHeadline));
                UpdateRingGeometry();
            }
        }
    }

    public double FreePercent
    {
        get => _freePercent;
        private set => SetProperty(ref _freePercent, value);
    }

    public string UsedPercentDisplay => $"{UsedPercent:0}%";

    public string HeroStorageHeadline =>
        $"{StorageMetrics.FormatBytes(_usedBytes)} used · {StorageMetrics.FormatBytes(_freeBytes)} free · {UsedPercent:0}%";

    public string DriveCapacitySubtitle =>
        _totalBytes > 0
            ? $"{SelectedDrive?.RootPath ?? "C:\\"} total capacity {StorageMetrics.FormatBytes(_totalBytes)} ({FreePercent:0}% free)"
            : "Inspecting local drive capacity…";

    public long SafeReclaimableBytes
    {
        get => _safeReclaimableBytes;
        private set
        {
            if (SetProperty(ref _safeReclaimableBytes, value))
                OnPropertyChanged(nameof(ReclaimableHeadline));
        }
    }

    public string ReclaimableHeadline => SafeReclaimableBytes > 0
        ? $"You can safely free about {StorageMetrics.FormatBytes(SafeReclaimableBytes)}"
        : "Run a quick scan to check safely reclaimable space";

    public string LastScannedText
    {
        get => _lastScannedText;
        private set => SetProperty(ref _lastScannedText, value);
    }

    public Geometry RingArcGeometry
    {
        get => _ringArcGeometry;
        private set => SetProperty(ref _ringArcGeometry, value);
    }

    public Brush RingStrokeBrush
    {
        get => _ringStrokeBrush;
        private set => SetProperty(ref _ringStrokeBrush, value);
    }

    public ICommand RefreshCommand { get; }
    public ICommand OpenReclaimableCommand { get; }
    public ICommand ClickCategoryCommand { get; }

    public Task InitializeAsync()
    {
        IReadOnlyList<DriveInfoSummary> drives = _breakdownService.GetFixedDrives();
        FixedDrives.Clear();
        foreach (DriveInfoSummary drive in drives)
            FixedDrives.Add(drive);
        OnPropertyChanged(nameof(HasMultipleDrives));

        string? sysRoot = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        DriveInfoSummary? initial = drives.FirstOrDefault(d => string.Equals(d.RootPath, sysRoot, StringComparison.OrdinalIgnoreCase))
            ?? drives.FirstOrDefault();

        if (initial != null)
        {
            SelectedDrive = initial;
        }

        return Task.CompletedTask;
    }

    private void LoadCachedOrStartRefresh(DriveInfoSummary drive)
    {
        DriveBreakdownSnapshot? cached = _breakdownService.LoadCached(drive.RootPath);
        if (cached != null)
        {
            ApplySnapshot(cached, isRefreshingInBackground: false);
        }

        if (_refreshCoordinator.IsCacheFresh(cached, _getCacheTtl()))
            return;

        _ = RefreshDriveInBackgroundAsync(drive.RootPath, cached, isManual: false);
    }

    public Task RefreshSelectedDriveAsync()
    {
        return SelectedDrive == null
            ? Task.CompletedTask
            : RefreshDriveInBackgroundAsync(SelectedDrive.RootPath, _breakdownService.LoadCached(SelectedDrive.RootPath), isManual: true);
    }

    private async Task RefreshDriveInBackgroundAsync(string driveRoot, DriveBreakdownSnapshot? cached, bool isManual)
    {
        try
        {
            bool completed = await _refreshCoordinator.RunBackgroundRefreshAsync(
                isManual: isManual,
                cachedSnapshot: cached,
                cacheTtl: _getCacheTtl(),
                scanAction: async ct =>
                {
                    IsRefreshing = true;
                    LastScannedText = $"Refreshing {driveRoot} breakdown…";
                    var progress = new Progress<string>(msg => LastScannedText = msg);

                    try
                    {
                        DriveBreakdownSnapshot snapshot = await _breakdownService.ScanDriveAsync(
                            driveRoot,
                            progress,
                            ct,
                            priority: isManual ? ScanPriority.User : ScanPriority.Background);
                        if (!ct.IsCancellationRequested &&
                            SelectedDrive != null &&
                            string.Equals(SelectedDrive.RootPath, driveRoot, StringComparison.OrdinalIgnoreCase))
                        {
                            ApplySnapshot(snapshot, isRefreshingInBackground: false);
                        }
                    }
                    finally
                    {
                        IsRefreshing = false;
                    }
                },
                onWaitingIdle: () =>
                {
                    if (SelectedDrive != null && string.Equals(SelectedDrive.RootPath, driveRoot, StringComparison.OrdinalIgnoreCase))
                    {
                        LastScannedText = cached != null
                            ? $"Cached {FormatAge(cached.ScannedAtUtc)} · refresh queued…"
                            : $"Drive breakdown queued for {driveRoot}…";
                    }
                });

            if (!completed &&
                SelectedDrive != null &&
                string.Equals(SelectedDrive.RootPath, driveRoot, StringComparison.OrdinalIgnoreCase))
            {
                if (cached != null)
                {
                    ApplySnapshot(cached, isRefreshingInBackground: false);
                }
                else
                {
                    LastScannedText = _refreshCoordinator.IsExplicitScanActive
                        ? "Dashboard refresh paused for active scan · click Refresh anytime"
                        : "Breakdown not cached · click Refresh to analyze drive";
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"Background drive breakdown failed for '{driveRoot}': {ex.Message}");
            LastScannedText = "Breakdown unavailable for this drive.";
            IsRefreshing = false;
        }
    }

    private void ApplyDriveTotals(DriveInfoSummary drive)
    {
        _totalBytes = drive.TotalBytes;
        _usedBytes = drive.UsedBytes;
        _freeBytes = drive.FreeBytes;
        UsedPercent = drive.UsedPercent;
        FreePercent = drive.FreePercent;
        OnPropertyChanged(nameof(HeroStorageHeadline));
        OnPropertyChanged(nameof(DriveCapacitySubtitle));
    }

    private void ApplySnapshot(DriveBreakdownSnapshot snapshot, bool isRefreshingInBackground)
    {
        _totalBytes = snapshot.TotalBytes;
        _usedBytes = snapshot.UsedBytes;
        _freeBytes = snapshot.FreeBytes;
        UsedPercent = snapshot.UsedPercent;
        FreePercent = snapshot.FreePercent;
        SafeReclaimableBytes = snapshot.SafeReclaimableBytes;

        OnPropertyChanged(nameof(HeroStorageHeadline));
        OnPropertyChanged(nameof(DriveCapacitySubtitle));

        Categories.Clear();
        NonZeroSegments.Clear();

        foreach (DashboardCategoryEntry entry in snapshot.Categories)
        {
            Brush brush = CategoryColors.TryGetValue(entry.Category, out Brush? mapped) ? mapped : CreateBrush(139, 148, 158);
            var row = new DashboardCategoryRowViewModel(entry, brush);
            Categories.Add(row);
            if (entry.SizeBytes > 0)
                NonZeroSegments.Add(row);
        }

        string age = FormatAge(snapshot.ScannedAtUtc);
        LastScannedText = isRefreshingInBackground
            ? $"Cached {age} · refreshing in background…"
            : $"Last scanned {age} · {snapshot.ScanMethod} ({snapshot.ScanDurationMs / 1000.0:0.1}s)";
    }

    private async Task OpenCategoryDrillDownAsync(DashboardCategoryRowViewModel row)
    {
        switch (row.Category)
        {
            case DashboardCategories.TempAndCaches:
                await _launchScannerById("temp-files");
                return;
            case DashboardCategories.DeveloperFiles:
                await _launchScannerById("developer");
                return;
            case DashboardCategories.DownloadsAndInstallers:
                await _launchScannerById("installers");
                return;
        }

        // Build drill-down CleanupItems from the category's largest folders on a background thread.
        var items = await Task.Run(() =>
        {
            var list = new List<CleanupItem>();
            foreach (DashboardTopPath top in row.Model.TopPaths)
            {
                if (!Directory.Exists(top.Path))
                    continue;

                TierClassification folderClass = _classifier.Classify(top.Path, new ClassificationContext(IsDirectory: true));
                var children = new List<CleanupItem>();

                foreach (FileSystemInfo entry in SafeFileEnumerator.EnumerateTopLevelSafe(top.Path).Take(50))
                {
                    if (entry is not FileInfo file)
                        continue;

                    TierClassification childClass = _classifier.Classify(file.FullName, new ClassificationContext(IsDirectory: false));
                    children.Add(new CleanupItem
                    {
                        Id = CleanupItem.BuildId(row.Category, file.FullName),
                        Name = file.Name,
                        Path = file.FullName,
                        SizeBytes = Math.Max(0, file.Length),
                        IsDirectory = false,
                        Category = row.Category,
                        Tier = childClass.Tier,
                        Reason = childClass.Reason,
                        LastModifiedUtc = file.LastWriteTimeUtc,
                        FileCount = 1
                    });
                }

                var sortedChildren = children.OrderByDescending(c => c.SizeBytes).ToArray();
                list.Add(new CleanupItem
                {
                    Id = CleanupItem.BuildId(row.Category, top.Path),
                    Name = Path.GetFileName(top.Path.TrimEnd('\\')) is { Length: > 0 } name ? name : top.Path,
                    Path = top.Path,
                    SizeBytes = top.SizeBytes,
                    IsDirectory = true,
                    IsContainerOnly = true,
                    Category = row.Category,
                    Tier = folderClass.Tier,
                    Reason = folderClass.Reason,
                    LastModifiedUtc = Directory.GetLastWriteTimeUtc(top.Path),
                    FileCount = sortedChildren.Length,
                    Children = sortedChildren
                });
            }
            return list;
        });

        bool showProtectedByDefault = row.Category is DashboardCategories.WindowsAndSystem or DashboardCategories.AppsAndPrograms;
        _openDrillDownItems(
            row.Category,
            $"Largest folders in {row.Category} ({row.SizeDisplay})",
            showProtectedByDefault,
            items,
            showProtectedByDefault);
    }

    private void UpdateRingGeometry()
    {
        double pct = Math.Clamp(UsedPercent, 0, 100);
        RingStrokeBrush = pct >= 88
            ? CreateBrush(248, 81, 73)
            : pct >= 70
                ? CreateBrush(210, 153, 34)
                : CreateBrush(88, 166, 255);

        if (pct <= 0.1)
        {
            RingArcGeometry = Geometry.Empty;
            return;
        }

        double angle = pct >= 99.9 ? 359.99 : pct * 3.6;
        double rad = (angle - 90.0) * Math.PI / 180.0;
        const double center = 60.0;
        const double radius = 50.0;
        var start = new Point(center, center - radius);
        var end = new Point(center + radius * Math.Cos(rad), center + radius * Math.Sin(rad));

        var figure = new PathFigure(start, new PathSegment[]
        {
            new ArcSegment(end, new Size(radius, radius), 0, angle > 180.0, SweepDirection.Clockwise, true)
        }, false);
        var geometry = new PathGeometry(new[] { figure });
        geometry.Freeze();
        RingArcGeometry = geometry;
    }

    private static string FormatAge(DateTime utc)
    {
        TimeSpan age = DateTime.UtcNow - utc;
        if (age.TotalSeconds < 60) return "just now";
        if (age.TotalMinutes < 60) return $"{(int)age.TotalMinutes}m ago";
        if (age.TotalHours < 24) return $"{(int)age.TotalHours}h ago";
        return $"{(int)age.TotalDays}d ago";
    }

    private static SolidColorBrush CreateBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
