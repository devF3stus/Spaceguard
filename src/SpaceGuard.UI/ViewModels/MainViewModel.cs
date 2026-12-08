using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using SpaceGuard.Core.Abstractions;
using SpaceGuard.Core.Dashboard;
using SpaceGuard.Core.Features;
using SpaceGuard.Core.Models;
using SpaceGuard.Core.Safety;
using SpaceGuard.Core.Scanning;
using SpaceGuard.Core.Services;
using SpaceGuard.UI.Helpers;
using SpaceGuard.UI.Services;
using SpaceGuard.UI.Views;

namespace SpaceGuard.UI.ViewModels;

public enum AppViewState
{
    Welcome,
    Scanning,
    Results,
    Confirmation,
    Executing,
    Finished,
    CleanupScanning,
    CleanupExecuting,
    CleanupResults,
    DuplicateSetup,
    DuplicateScanning,
    DuplicateResults,
    StorageSetup,
    StorageScanning,
    StorageResults,
    ScanResults,
    CleanupCompletion,
    Settings,
    AuditLog
}

public class MainViewModel : ViewModelBase
{
    private readonly ISystemOperations _systemOperations;
    private readonly FeatureRegistry _featureRegistry;
    private readonly ICleanupEngine _cleanupEngine;
    private readonly IDuplicateScanner _duplicateScanner;
    private readonly IStorageAnalyzer _storageAnalyzer;
    private readonly ILoggerService _logger;
    private readonly UpdateService _updateService;
    private readonly SafeDeleter _safeDeleter;
    private readonly ScannerRegistry _scannerRegistry;
    private readonly SettingsService _settingsService;
    private readonly ScanScheduler _scanScheduler;
    private readonly DashboardRefreshCoordinator _dashboardRefreshCoordinator;
    private SpaceGuardSettings _currentSettings;
    private CleanupCompletionViewModel? _cleanupCompletion;
    private UpdateRelease? _availableUpdate;
    private string _updateStatus = "Update check has not run yet.";

    private AppViewState _currentView = AppViewState.Welcome;
    private bool _isAdmin;
    private bool _isDryRun;
    private string _statusText = "Ready to scan system.";
    private int _progressPercentage;
    private string _currentPhaseDescription = string.Empty;
    private string _currentItemDescription = string.Empty;
    private bool _showDetails;
    private DetectionResult? _detectionResult;
    private RemovalPlan? _currentPlan;
    private VerificationReport? _verificationReport;
    private ISpaceGuardFeature _selectedFeature;
    private CancellationTokenSource? _cleanupCancellation;
    private CancellationTokenSource? _duplicateCancellation;
    private CancellationTokenSource? _storageCancellation;
    private CleanupLevel _activeCleanupLevel = CleanupLevel.Medium;

    public ObservableCollection<ComponentViewModel> Components { get; } = new();
    public ObservableCollection<ComponentViewModel> EligibleComponents { get; } = new();
    public ObservableCollection<ComponentGroupViewModel> EligibleComponentGroups { get; } = new();
    public ObservableCollection<string> LiveLogs { get; } = new();
    public ObservableCollection<CleanupCategoryViewModel> CleanupCategories { get; } = new();
    public ObservableCollection<DuplicateRootViewModel> DuplicateRoots { get; } = new();
    public ObservableCollection<DuplicateCategoryViewModel> DuplicateCategories { get; } = new();
    public ObservableCollection<StorageRootViewModel> StorageRoots { get; } = new();
    public ObservableCollection<StorageEntryViewModel> LargestFolders { get; } = new();
    public ObservableCollection<StorageEntryViewModel> LargestFiles { get; } = new();

    public AppViewState CurrentView
    {
        get => _currentView;
        set => SetProperty(ref _currentView, value);
    }

    public bool IsAdmin
    {
        get => _isAdmin;
        set => SetProperty(ref _isAdmin, value);
    }

    public bool IsDryRun
    {
        get => _isDryRun;
        set
        {
            if (SetProperty(ref _isDryRun, value))
                ScanResults?.RefreshDryRunLabel();
        }
    }

    public ScanResultsViewModel ScanResults { get; }
    public HomeDashboardViewModel HomeDashboard { get; }
    public SettingsViewModel Settings { get; }
    public AuditLogViewModel AuditLog { get; }
    public ScannerRegistry ScannerRegistry => _scannerRegistry;
    public bool IsStrictConfirmation => _currentSettings.ConfirmationStrictness == ConfirmationStrictness.Strict;

    public CleanupCompletionViewModel? CleanupCompletion
    {
        get => _cleanupCompletion;
        private set => SetProperty(ref _cleanupCompletion, value);
    }

    public Func<PreDeletePlan, bool, bool>? ConfirmPreDeleteRequested { get; set; }
    public Func<long, bool, bool>? ConfirmEmptyRecycleBinRequested { get; set; }

    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }

    public int ProgressPercentage
    {
        get => _progressPercentage;
        set => SetProperty(ref _progressPercentage, value);
    }

    public string CurrentPhaseDescription
    {
        get => _currentPhaseDescription;
        set => SetProperty(ref _currentPhaseDescription, value);
    }

    public string CurrentItemDescription
    {
        get => _currentItemDescription;
        set => SetProperty(ref _currentItemDescription, value);
    }

    public bool ShowDetails
    {
        get => _showDetails;
        set => SetProperty(ref _showDetails, value);
    }

    public DetectionResult? DetectionResult
    {
        get => _detectionResult;
        set
        {
            if (SetProperty(ref _detectionResult, value))
            {
                OnPropertyChanged(nameof(HasEligibleItems));
                OnPropertyChanged(nameof(EligibleCount));
                OnPropertyChanged(nameof(UnverifiedCount));
            }
        }
    }

    public VerificationReport? VerificationReport
    {
        get => _verificationReport;
        set => SetProperty(ref _verificationReport, value);
    }

    public ISpaceGuardFeature SelectedFeature
    {
        get => _selectedFeature;
        private set => SetProperty(ref _selectedFeature, value);
    }

    public System.Collections.Generic.IReadOnlyList<ISpaceGuardFeature> AvailableFeatures => _featureRegistry.Features;

    public bool HasEligibleItems => DetectionResult != null && DetectionResult.TotalEligibleItems > 0;
    public bool HasSelectedEligibleItems => EligibleComponents.Any(component => component.IsSelected);
    public int EligibleCount => DetectionResult?.TotalEligibleItems ?? 0;
    public int UnverifiedCount => DetectionResult?.TotalUnverifiedItems ?? 0;
    public string CleanupSummary { get; private set; } = "No cleanup scan yet.";
    public string SelectedCleanupSummary { get; private set; } = "0 selected";
    public string CleanupActionTitle { get; private set; } = "Checking supported cleanup locations...";
    public string CleanupReviewTitle { get; private set; } = "Review temporary files and caches";
    public string EligibleSelectionSummary { get; private set; } = "0 verified items selected";
    public string DuplicateResultSummary { get; private set; } = "Choose one or more folders to scan.";
    public string StorageResultSummary { get; private set; } = "Choose one or more folders to analyze.";
    public string CurrentAppVersion => _updateService.CurrentVersion;
    public string UpdateBadgeText => _availableUpdate is null ? "Update available" : $"Update available · {_availableUpdate.Version}";
    public bool IsUpdateAvailable => _availableUpdate is not null;
    public string UpdateStatus
    {
        get => _updateStatus;
        private set => SetProperty(ref _updateStatus, value);
    }
    public event Action<UpdateRelease>? UpdatePromptRequested;

    public ICommand ScanCommand { get; }
    public ICommand ShowConfirmationCommand { get; }
    public ICommand CancelConfirmationCommand { get; }
    public ICommand ExecuteRemovalCommand { get; }
    public ICommand ToggleDetailsCommand { get; }
    public ICommand OpenLogCommand { get; }
    public ICommand RelaunchAsAdminCommand { get; }
    public ICommand ExitCommand { get; }
    public ICommand StartCleanupScanCommand { get; }
    public ICommand StartDeepCleanupScanCommand { get; }
    public ICommand ExecuteCleanupCommand { get; }
    public ICommand ReturnHomeCommand { get; }
    public ICommand CancelCleanupCommand { get; }
    public ICommand OpenDuplicateSetupCommand { get; }
    public ICommand AddDuplicateRootCommand { get; }
    public ICommand RemoveDuplicateRootCommand { get; }
    public ICommand StartDuplicateScanCommand { get; }
    public ICommand CancelDuplicateScanCommand { get; }
    public ICommand ReturnDuplicateSetupCommand { get; }
    public ICommand OpenStorageSetupCommand { get; }
    public ICommand AddStorageRootCommand { get; }
    public ICommand RemoveStorageRootCommand { get; }
    public ICommand StartStorageScanCommand { get; }
    public ICommand CancelStorageScanCommand { get; }
    public ICommand ReturnStorageSetupCommand { get; }
    public ICommand CheckForUpdatesCommand { get; }
    public ICommand ShowUpdatePromptCommand { get; }
    public ICommand RunScannerCommand { get; }
    public ICommand StartInstallerScanCommand { get; }
    public ICommand OpenSettingsCommand { get; }

    public MainViewModel(
        ISystemOperations systemOperations,
        FeatureRegistry featureRegistry,
        ICleanupEngine cleanupEngine,
        IDuplicateScanner duplicateScanner,
        IStorageAnalyzer storageAnalyzer,
        ILoggerService logger,
        UpdateService updateService,
        SafeDeleter? safeDeleter = null,
        ScannerRegistry? scannerRegistry = null,
        DriveBreakdownService? driveBreakdownService = null,
        TierClassifier? tierClassifier = null,
        SettingsService? settingsService = null,
        ScanScheduler? scanScheduler = null)
    {
        _systemOperations = systemOperations;
        _featureRegistry = featureRegistry;
        _selectedFeature = featureRegistry.Features[0];
        _cleanupEngine = cleanupEngine;
        _duplicateScanner = duplicateScanner;
        _storageAnalyzer = storageAnalyzer;
        _logger = logger;
        _updateService = updateService;
        _safeDeleter = safeDeleter ?? new SafeDeleter(logger);
        _scannerRegistry = scannerRegistry ?? new ScannerRegistry(Array.Empty<IScanner>());
        _settingsService = settingsService ?? new SettingsService();
        _currentSettings = _settingsService.Load();
        _scanScheduler = scanScheduler ?? new ScanScheduler(_currentSettings.ScanResourceMode);
        _scanScheduler.Mode = _currentSettings.ScanResourceMode;
        _settingsService.SyncExclusionsToGuard(_currentSettings, _safeDeleter.Guard);
        _isDryRun = _currentSettings.DefaultDryRun;

        var classifier = tierClassifier ?? new TierClassifier(_safeDeleter.Guard);
        var breakdown = driveBreakdownService ?? new DriveBreakdownService(logger: logger, scheduler: _scanScheduler);

        ScanResults = new ScanResultsViewModel(
            _safeDeleter,
            _logger,
            getIsDryRun: () => IsDryRun,
            returnHome: () => CurrentView = AppViewState.Welcome,
            onCleanupCompleted: completion =>
            {
                completion.ConfirmEmptyRecycleBin = (bytes, dryRun) => ConfirmEmptyRecycleBinRequested?.Invoke(bytes, dryRun) ?? false;
                CleanupCompletion = completion;
                CurrentView = AppViewState.CleanupCompletion;
            });
        ScanResults.ConfirmPreDelete = (plan, dryRun) => ConfirmPreDeleteRequested?.Invoke(plan, dryRun) ?? false;
        ScanResults.UserExclusionAdded = path =>
        {
            _currentSettings = _settingsService.AddExclusionAndSave(path, _safeDeleter.Guard);
        };
        ScanResults.CustomExecutionHandler = (scannerId, plan, dryRun, progress, ct) =>
        {
            if (string.Equals(scannerId, "cold-turkey", StringComparison.OrdinalIgnoreCase) &&
                _scannerRegistry.TryGetById("cold-turkey", out IScanner? s) &&
                s is ColdTurkeyScanner ctScanner)
            {
                return ctScanner.ExecuteRemovalForSelectedAsync(plan, dryRun, progress, ct);
            }
            return null;
        };
        ScanResults.ConfigureNavigationCallbacks(
            returnToResults: () => CurrentView = AppViewState.ScanResults,
            openAuditLog: OpenAuditLogViewer);

        Settings = new SettingsViewModel(
            _settingsService,
            _safeDeleter.Guard,
            updated =>
            {
                _currentSettings = updated;
                _scanScheduler.Mode = updated.ScanResourceMode;
                OnPropertyChanged(nameof(IsStrictConfirmation));
            },
            returnHome: () => CurrentView = AppViewState.Welcome);

        var concreteLogger = logger as LoggerService ?? new LoggerService(logger.LogFilePath);
        AuditLog = new AuditLogViewModel(concreteLogger, returnHome: () => CurrentView = AppViewState.Welcome);

        OpenSettingsCommand = new RelayCommand(() =>
        {
            Settings.Reload();
            CurrentView = AppViewState.Settings;
        });

        _dashboardRefreshCoordinator = new DashboardRefreshCoordinator();
        HomeDashboard = new HomeDashboardViewModel(
            breakdown,
            classifier,
            _logger,
            launchScannerById: async scannerId => await RunScannerByIdAsync(scannerId),
            openDrillDownItems: (title, subtitle, showBanner, items, showProtected) =>
            {
                CurrentView = AppViewState.ScanResults;
                ScanResults.LoadItemsForReview(title, subtitle, showBanner, items, HomeDashboard?.SelectedDrive?.RootPath);
                if (showProtected)
                    ScanResults.ShowProtectedItems = true;
            },
            refreshCoordinator: _dashboardRefreshCoordinator,
            getCacheTtl: () => TimeSpan.FromMinutes(_currentSettings.DashboardCacheTtlMinutes));

        RunScannerCommand = new RelayCommand(async param =>
        {
            if (param is string scannerId)
                await RunScannerByIdAsync(scannerId);
        });

        IsAdmin = _systemOperations.IsRunningAsAdministrator();

        _logger.OnLogMessage += msg =>
        {
            Application.Current?.Dispatcher.InvokeAsync(() =>
            {
                LiveLogs.Add(msg);
                if (LiveLogs.Count > 300) LiveLogs.RemoveAt(0);
            });
        };

        _logger.LogInfo($"App Started. Administrator: {IsAdmin}, OS: {_systemOperations.GetOSVersionInfo()}");

        ScanCommand = new RelayCommand(async () => await StartScanAsync());
        ShowConfirmationCommand = new RelayCommand(() => CurrentView = AppViewState.Confirmation, () => HasEligibleItems);
        CancelConfirmationCommand = new RelayCommand(() => CurrentView = AppViewState.Results);
        ExecuteRemovalCommand = new RelayCommand(async () => await StartRemovalAsync(), () => HasSelectedEligibleItems);
        ToggleDetailsCommand = new RelayCommand(() => ShowDetails = !ShowDetails);
        OpenLogCommand = new RelayCommand(OpenAuditLogViewer);
        RelaunchAsAdminCommand = new RelayCommand(RelaunchAsAdmin);
        ExitCommand = new RelayCommand(() => Application.Current.Shutdown());
        StartCleanupScanCommand = new RelayCommand(async () => await StartCleanupScanAsync());
        StartDeepCleanupScanCommand = new RelayCommand(async () => await StartDeepCleanupScanAsync());
        StartInstallerScanCommand = new RelayCommand(async () => await RunScannerByIdAsync("installers"));
        ExecuteCleanupCommand = new RelayCommand(async () => await ExecuteCleanupAsync());
        ReturnHomeCommand = new RelayCommand(() => CurrentView = AppViewState.Welcome);
        CancelCleanupCommand = new RelayCommand(() => _cleanupCancellation?.Cancel());
        OpenDuplicateSetupCommand = new RelayCommand(() => CurrentView = AppViewState.DuplicateSetup);
        AddDuplicateRootCommand = new RelayCommand(AddDuplicateRoot);
        RemoveDuplicateRootCommand = new RelayCommand(parameter =>
        {
            if (parameter is DuplicateRootViewModel root) DuplicateRoots.Remove(root);
        });
        StartDuplicateScanCommand = new RelayCommand(async () => await StartDuplicateScanAsync());
        CancelDuplicateScanCommand = new RelayCommand(() => _duplicateCancellation?.Cancel());
        ReturnDuplicateSetupCommand = new RelayCommand(() => CurrentView = AppViewState.DuplicateSetup);
        OpenStorageSetupCommand = new RelayCommand(() => CurrentView = AppViewState.StorageSetup);
        AddStorageRootCommand = new RelayCommand(AddStorageRoot);
        RemoveStorageRootCommand = new RelayCommand(parameter =>
        {
            if (parameter is StorageRootViewModel root) StorageRoots.Remove(root);
        });
        StartStorageScanCommand = new RelayCommand(async () => await StartStorageScanAsync());
        CancelStorageScanCommand = new RelayCommand(() => _storageCancellation?.Cancel());
        ReturnStorageSetupCommand = new RelayCommand(() => CurrentView = AppViewState.StorageSetup);
        CheckForUpdatesCommand = new RelayCommand(async () => await CheckForUpdatesAsync(force: true));
        ShowUpdatePromptCommand = new RelayCommand(() =>
        {
            if (_availableUpdate is not null) UpdatePromptRequested?.Invoke(_availableUpdate);
        }, () => _availableUpdate is not null);
    }

    public async Task CheckForUpdatesAsync(bool force = false)
    {
        try
        {
            if (force) UpdateStatus = "Checking for updates…";
            var release = await Task.Run(() => _updateService.CheckAsync(force));
            _availableUpdate = release;
            OnPropertyChanged(nameof(IsUpdateAvailable));
            OnPropertyChanged(nameof(UpdateBadgeText));
            CommandManager.InvalidateRequerySuggested();
            if (release is null)
            {
                UpdateStatus = _updateService.LastCheckHadError
                    ? "Could not check for updates. You can try again later."
                    : force ? "You’re up to date." : "No update is available.";
                if (force && !_updateService.LastCheckHadError)
                    MessageBox.Show("You’re using the latest version of SpaceGuard.", "SpaceGuard updates", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            UpdateStatus = $"Version {release.Version} is ready to install.";
            UpdatePromptRequested?.Invoke(release);
        }
        catch (Exception ex)
        {
            _logger.LogError("Update check failed.", ex);
            UpdateStatus = "Could not check for updates. You can try again later.";
        }
    }

    public async Task StartCleanupScanAsync()
    {
        if (await RunScannerByIdAsync("temp-files"))
            return;

        await StartCleanupScanAsync(CleanupLevel.Medium);
    }

    public async Task StartDeepCleanupScanAsync()
    {
        if (await RunScannerByIdAsync("developer"))
            return;

        await StartCleanupScanAsync(CleanupLevel.Deep);
    }

    private async Task<bool> RunScannerByIdAsync(string scannerId)
    {
        if (_scannerRegistry.TryGetById(scannerId, out IScanner? scanner) && scanner != null)
        {
            using (_dashboardRefreshCoordinator.BeginExplicitScanScope())
            {
                CurrentView = AppViewState.ScanResults;
                var req = new ScanRequest
                {
                    StaleProjectDays = _currentSettings.StaleProjectDays,
                    OldInstallerDays = _currentSettings.OldInstallerDays
                };
                await ScanResults.RunScanAsync(scanner, req);
                return true;
            }
        }
        return false;
    }

    private void OpenAuditLogViewer()
    {
        AuditLog.Refresh();
        CurrentView = AppViewState.AuditLog;
    }

    private async Task StartCleanupScanAsync(CleanupLevel level)
    {
        using (_dashboardRefreshCoordinator.BeginExplicitScanScope())
        {
            _activeCleanupLevel = level;
            CleanupReviewTitle = level == CleanupLevel.Deep ? "Review deep cleanup candidates" : "Review temporary files and caches";
            OnPropertyChanged(nameof(CleanupReviewTitle));
            CleanupActionTitle = level == CleanupLevel.Deep ? "Scanning deep cleanup locations..." : "Checking supported cleanup locations...";
            OnPropertyChanged(nameof(CleanupActionTitle));
            CurrentView = AppViewState.CleanupScanning;
            StatusText = level == CleanupLevel.Deep ? "Scanning medium and deep cleanup locations..." : "Scanning known temporary and cache folders...";
            CleanupCategories.Clear();
            _cleanupCancellation?.Dispose();
            _cleanupCancellation = new CancellationTokenSource();
            try
            {
                var progress = new Progress<string>(message => StatusText = message);
                var result = level == CleanupLevel.Deep
                    ? await _cleanupEngine.ScanDeepAsync(progress, _cleanupCancellation.Token)
                    : await _cleanupEngine.ScanAsync(progress, _cleanupCancellation.Token);
                foreach (var group in result.Targets.GroupBy(target => target.Category))
                {
                    var category = new CleanupCategoryViewModel(group.Key);
                    foreach (var target in group)
                    {
                        var item = new CleanupItemViewModel(target);
                        item.PropertyChanged += (_, _) => UpdateCleanupSelectionSummary();
                        category.Items.Add(item);
                    }
                    CleanupCategories.Add(category);
                }
                CleanupSummary = $"Found {result.Targets.Count:N0} cleanup locations with about {FormatBytes(result.TotalBytes)} across {result.TotalFiles:N0} files.";
                OnPropertyChanged(nameof(CleanupSummary));
                UpdateCleanupSelectionSummary();
                CurrentView = AppViewState.CleanupResults;
                StatusText = result.Targets.Count == 0 ? "No files were found in the supported cleanup locations." : CleanupSummary;
            }
            catch (OperationCanceledException)
            {
                CurrentView = AppViewState.Welcome;
                StatusText = "Cleanup scan canceled.";
            }
            catch (Exception ex)
            {
                _logger.LogError("Cleanup scan failed", ex);
                CurrentView = AppViewState.Welcome;
                StatusText = $"Cleanup scan failed: {ex.Message}";
            }
            finally
            {
                _cleanupCancellation?.Dispose();
                _cleanupCancellation = null;
            }
        }
    }

    private async Task ExecuteCleanupAsync()
    {
        var selected = CleanupCategories.SelectMany(category => category.Items)
            .Where(item => item.IsSelected).Select(item => item.Model).ToArray();
        if (selected.Length == 0)
        {
            StatusText = "Select at least one cleanup location.";
            return;
        }

        long bytes = selected.Sum(target => target.SizeBytes);
        bool clearsRecycleBin = selected.Any(target => target.Kind == CleanupKind.EmptyRecycleBin);
        if (!IsDryRun)
        {
            string warning = $"Move about {FormatBytes(bytes)} across {selected.Length:N0} selected locations to the Recycle Bin?\n\n" +
                "Files in use or unavailable will be skipped. Close browsers before cleaning their caches." +
                (clearsRecycleBin ? "\n\nEmptying the Recycle Bin is permanent and cannot be undone." : string.Empty);
            string[] reviewNotices = selected.Where(target => target.IsRisky)
                .Select(target => target.ReviewNotice).Where(notice => !string.IsNullOrWhiteSpace(notice))
                .Distinct(StringComparer.Ordinal).Take(4).ToArray();
            if (reviewNotices.Length > 0)
                warning += "\n\nReview notices:\n• " + string.Join("\n• ", reviewNotices);
            if (MessageBox.Show(warning, "Confirm cleanup", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;
        }

        CleanupActionTitle = IsDryRun ? "Simulating selected cleanup..." : "Cleaning selected locations...";
        OnPropertyChanged(nameof(CleanupActionTitle));
        CurrentView = AppViewState.CleanupExecuting;
        StatusText = IsDryRun ? "Simulating selected cleanup..." : "Cleaning selected locations...";
        _cleanupCancellation?.Dispose();
        _cleanupCancellation = new CancellationTokenSource();
        try
        {
            var progress = new Progress<string>(message => StatusText = message);
            var result = await _cleanupEngine.CleanAsync(selected, IsDryRun, progress, _cleanupCancellation.Token);
            _cleanupCancellation.Dispose();
            _cleanupCancellation = null;
            await StartCleanupScanAsync(_activeCleanupLevel);
            StatusText = IsDryRun
                ? $"Dry run: {result.Succeeded:N0} items totaling about {FormatBytes(result.BytesScheduled)} would be cleaned; no changes were made."
                : $"Cleanup finished: {result.Succeeded:N0} items processed, {result.Failed:N0} skipped or failed, about {FormatBytes(result.BytesScheduled)} processed.";
        }
        catch (OperationCanceledException)
        {
            _cleanupCancellation?.Dispose();
            _cleanupCancellation = null;
            await StartCleanupScanAsync(_activeCleanupLevel);
            StatusText = "Cleanup stopped. Files already deleted remain deleted; the refreshed list shows what is left.";
        }
        catch (Exception ex)
        {
            _cleanupCancellation?.Dispose();
            _cleanupCancellation = null;
            _logger.LogError("Cleanup execution failed", ex);
            CurrentView = AppViewState.CleanupResults;
            StatusText = $"Cleanup failed: {ex.Message}";
        }
    }

    private void UpdateCleanupSelectionSummary()
    {
        var selected = CleanupCategories.SelectMany(category => category.Items).Where(item => item.IsSelected).ToArray();
        SelectedCleanupSummary = $"{selected.Length:N0} locations selected · about {FormatBytes(selected.Sum(item => item.SizeBytes))}";
        OnPropertyChanged(nameof(SelectedCleanupSummary));
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double size = Math.Max(0, bytes);
        int unit = 0;
        while (size >= 1024 && unit < units.Length - 1) { size /= 1024; unit++; }
        return $"{size:0.##} {units[unit]}";
    }

    private void AddDuplicateRoot()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose a folder for exact duplicate scanning",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };
        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FolderName)) return;

        string path = Path.GetFullPath(dialog.FolderName);
        if (!Directory.Exists(path)) return;
        if (DuplicateRoots.Any(root => string.Equals(root.Path, path, StringComparison.OrdinalIgnoreCase)))
        {
            StatusText = "That folder is already in the scan list.";
            return;
        }
        DuplicateRoots.Add(new DuplicateRootViewModel(path));
        StatusText = $"Added folder: {path}";
    }

    private async Task StartDuplicateScanAsync()
    {
        string[] roots = DuplicateRoots.Where(root => root.IsIncluded).Select(root => root.Path).ToArray();
        if (roots.Length == 0)
        {
            StatusText = "Add and select at least one folder to scan.";
            return;
        }

        using (_dashboardRefreshCoordinator.BeginExplicitScanScope())
        {
            if (_scannerRegistry.TryGetById("duplicates", out IScanner? dupScanner) && dupScanner != null)
            {
                CurrentView = AppViewState.ScanResults;
                await ScanResults.RunScanAsync(dupScanner, new ScanRequest { TargetRoots = roots });
                return;
            }

            DuplicateCategories.Clear();
            DuplicateResultSummary = "Scanning selected folders for exact duplicate files...";
            OnPropertyChanged(nameof(DuplicateResultSummary));
            CurrentView = AppViewState.DuplicateScanning;
            StatusText = "Indexing files...";
            _duplicateCancellation?.Dispose();
            _duplicateCancellation = new CancellationTokenSource();
            try
            {
                var progress = new Progress<string>(message => StatusText = message);
                var result = await _duplicateScanner.ScanAsync(roots, progress, _duplicateCancellation.Token);
                foreach (var categoryGroup in result.Groups.GroupBy(group => group.Category))
                {
                    var category = new DuplicateCategoryViewModel(categoryGroup.Key);
                    foreach (var group in categoryGroup) category.Groups.Add(new DuplicateGroupViewModel(group));
                    DuplicateCategories.Add(category);
                }

                DuplicateResultSummary = result.DuplicateGroups == 0
                    ? $"Scanned {result.FilesScanned:N0} files. No exact duplicate groups were found."
                    : $"Found {result.DuplicateGroups:N0} exact duplicate groups among {result.FilesScanned:N0} files. Potential duplicate data: {FormatBytes(result.PotentialDuplicateBytes)}.";
                if (result.UnreadableFilesSkipped > 0)
                    DuplicateResultSummary += $" {result.UnreadableFilesSkipped:N0} unreadable files were skipped.";
                OnPropertyChanged(nameof(DuplicateResultSummary));
                CurrentView = AppViewState.DuplicateResults;
                StatusText = "Exact duplicate analysis finished. No files were changed.";
            }
            catch (OperationCanceledException)
            {
                CurrentView = AppViewState.DuplicateSetup;
                StatusText = "Duplicate scan canceled. No files were changed.";
            }
            catch (Exception ex)
            {
                _logger.LogError("Duplicate scan failed", ex);
                CurrentView = AppViewState.DuplicateSetup;
                StatusText = $"Duplicate scan failed: {ex.Message}";
            }
            finally
            {
                _duplicateCancellation?.Dispose();
                _duplicateCancellation = null;
            }
        }
    }

    private void AddStorageRoot()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose a folder for storage analysis",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };
        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FolderName)) return;

        string path = Path.GetFullPath(dialog.FolderName);
        if (!Directory.Exists(path)) return;
        if (StorageRoots.Any(root => string.Equals(root.Path, path, StringComparison.OrdinalIgnoreCase)))
        {
            StatusText = "That folder is already in the analysis list.";
            return;
        }
        StorageRoots.Add(new StorageRootViewModel(path));
        StatusText = $"Added folder: {path}";
    }

    private async Task StartStorageScanAsync()
    {
        string[] roots = StorageRoots.Where(root => root.IsIncluded).Select(root => root.Path).ToArray();
        if (roots.Length == 0)
        {
            StatusText = "Add and select at least one folder to analyze.";
            return;
        }

        using (_dashboardRefreshCoordinator.BeginExplicitScanScope())
        {
            if (_scannerRegistry.TryGetById("storage", out IScanner? storageScanner) && storageScanner != null)
            {
                CurrentView = AppViewState.ScanResults;
                await ScanResults.RunScanAsync(storageScanner, new ScanRequest { TargetRoots = roots });
                return;
            }

            LargestFolders.Clear();
            LargestFiles.Clear();
            StorageResultSummary = "Analyzing selected folders...";
            OnPropertyChanged(nameof(StorageResultSummary));
            CurrentView = AppViewState.StorageScanning;
            StatusText = "Indexing selected folders...";
            _storageCancellation?.Dispose();
            _storageCancellation = new CancellationTokenSource();
            try
            {
                var progress = new Progress<string>(message => StatusText = message);
                var result = await _storageAnalyzer.AnalyzeAsync(roots, progress, _storageCancellation.Token);
                foreach (var folder in result.LargestFolders) LargestFolders.Add(new StorageEntryViewModel(folder, isFile: false));
                foreach (var file in result.LargestFiles) LargestFiles.Add(new StorageEntryViewModel(file, isFile: true));
                StorageResultSummary = $"Analyzed {result.FilesScanned:N0} files in {result.Roots.Count:N0} folders. Total size: {FormatBytes(result.TotalBytes)}. Showing the 100 largest entries in each list.";
                OnPropertyChanged(nameof(StorageResultSummary));
                CurrentView = AppViewState.StorageResults;
                StatusText = "Storage analysis finished. No files were changed.";
            }
            catch (OperationCanceledException)
            {
                CurrentView = AppViewState.StorageSetup;
                StatusText = "Storage analysis canceled. No files were changed.";
            }
            catch (Exception ex)
            {
                _logger.LogError("Storage analysis failed", ex);
                CurrentView = AppViewState.StorageSetup;
                StatusText = $"Storage analysis failed: {ex.Message}";
            }
            finally
            {
                _storageCancellation?.Dispose();
                _storageCancellation = null;
            }
        }
    }

    public async Task StartScanAsync()
    {
        using (_dashboardRefreshCoordinator.BeginExplicitScanScope())
        {
            if (_scannerRegistry.TryGetById("cold-turkey", out IScanner? ctScanner) && ctScanner != null)
            {
                CurrentView = AppViewState.ScanResults;
                await ScanResults.RunScanAsync(ctScanner, new ScanRequest { IncludeProtectedItems = true });
                return;
            }

            CurrentView = AppViewState.Scanning;
            StatusText = "Scanning PC for Cold Turkey Blocker components...";
            Components.Clear();
            EligibleComponents.Clear();
            EligibleComponentGroups.Clear();

            var progress = new Progress<string>(msg => StatusText = msg);

            try
            {
                var result = await SelectedFeature.ScanAsync(progress);
                DetectionResult = result;

                foreach (var comp in result.Components)
                {
                    var vm = new ComponentViewModel(comp);
                    Components.Add(vm);
                    if (vm.IsEligibleForRemoval)
                    {
                        EligibleComponents.Add(vm);
                        vm.PropertyChanged += (_, args) =>
                        {
                            if (args.PropertyName == nameof(ComponentViewModel.IsSelected))
                                UpdateEligibleSelectionSummary();
                        };

                        var group = EligibleComponentGroups.FirstOrDefault(candidate => candidate.Name == vm.TypeDisplayName);
                        if (group == null)
                        {
                            group = new ComponentGroupViewModel(vm.TypeDisplayName);
                            EligibleComponentGroups.Add(group);
                        }
                        group.Items.Add(vm);
                    }
                }

                UpdateEligibleSelectionSummary();
                _currentPlan = SelectedFeature.CreatePlan(result);
                CurrentView = AppViewState.Results;
                StatusText = HasEligibleItems
                    ? $"Found {EligibleCount} verified Cold Turkey components ready for removal."
                    : "No Cold Turkey Blocker installation or components detected.";
            }
            catch (Exception ex)
            {
                _logger.LogError("Scan failed", ex);
                StatusText = $"Scan failed: {ex.Message}";
                CurrentView = AppViewState.Welcome;
            }
        }
    }

    public async Task StartRemovalAsync()
    {
        if (DetectionResult == null) return;
        var selectedComponents = EligibleComponents.Where(component => component.IsSelected).Select(component => component.Model).ToList();
        if (selectedComponents.Count == 0) return;
        var selectedResult = new DetectionResult
        {
            PrimaryInstallationDirectory = DetectionResult.PrimaryInstallationDirectory,
            InstallationDirectories = DetectionResult.InstallationDirectories,
            Components = selectedComponents
        };
        _currentPlan = SelectedFeature.CreatePlan(selectedResult);
        if (_currentPlan.TotalSteps == 0) return;

        CurrentView = AppViewState.Executing;
        CurrentPhaseDescription = IsDryRun ? "Simulating Removal (Dry Run)..." : "Performing Removal...";
        ProgressPercentage = 0;

        var progress = new Progress<RemovalProgressEventArgs>(e =>
        {
            CurrentPhaseDescription = e.PhaseDescription;
            CurrentItemDescription = e.CurrentItemDescription;
            ProgressPercentage = e.ProgressPercentage;
            StatusText = $"{e.PhaseDescription}: {e.CurrentItemDescription}";
        });

        try
        {
            bool ok = await SelectedFeature.ExecutePlanAsync(_currentPlan, IsDryRun, progress);
            CurrentPhaseDescription = "Running post-removal verification audit...";
            StatusText = "Verifying system cleanliness...";

            var verifyReport = await SelectedFeature.VerifyAsync();
            VerificationReport = verifyReport;

            CurrentView = AppViewState.Finished;
            StatusText = verifyReport.IsCompletelyClean
                ? "Cold Turkey Blocker has been completely removed from your PC!"
                : "Removal completed. Some items could not be safely removed (see details).";
        }
        catch (Exception ex)
        {
            _logger.LogError("Removal execution failed", ex);
            StatusText = $"Removal error: {ex.Message}";
            CurrentView = AppViewState.Finished;
        }
    }

    private void UpdateEligibleSelectionSummary()
    {
        int selected = EligibleComponents.Count(component => component.IsSelected);
        EligibleSelectionSummary = $"{selected:N0} of {EligibleComponents.Count:N0} verified items selected";
        OnPropertyChanged(nameof(EligibleSelectionSummary));
        OnPropertyChanged(nameof(HasSelectedEligibleItems));
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    private void OpenLogFile()
    {
        try
        {
            if (File.Exists(_logger.LogFilePath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = _logger.LogFilePath,
                    UseShellExecute = true
                });
            }
            else
            {
                MessageBox.Show("Log file has not been created yet.", "Log File", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Could not open log file: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void RelaunchAsAdmin()
    {
        if (ElevationHelper.RestartAsAdministrator())
        {
            Application.Current.Shutdown();
        }
        else
        {
            MessageBox.Show("Administrator privileges were not granted. Operations that require elevation may fail.", "Elevation Cancelled", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
