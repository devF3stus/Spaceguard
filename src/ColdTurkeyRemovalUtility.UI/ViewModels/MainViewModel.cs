using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using ColdTurkeyRemovalUtility.Core.Abstractions;
using ColdTurkeyRemovalUtility.Core.Engine;
using ColdTurkeyRemovalUtility.Core.Models;
using ColdTurkeyRemovalUtility.Core.Services;
using ColdTurkeyRemovalUtility.UI.Helpers;

namespace ColdTurkeyRemovalUtility.UI.ViewModels;

public enum AppViewState
{
    Welcome,
    Scanning,
    Results,
    Confirmation,
    Executing,
    Finished
}

public class MainViewModel : ViewModelBase
{
    private readonly ISystemOperations _systemOperations;
    private readonly ISafetyVerifier _safetyVerifier;
    private readonly IDetectionEngine _detectionEngine;
    private readonly IRemovalEngine _removalEngine;
    private readonly IVerificationEngine _verificationEngine;
    private readonly ILoggerService _logger;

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

    public ObservableCollection<ComponentViewModel> Components { get; } = new();
    public ObservableCollection<ComponentViewModel> EligibleComponents { get; } = new();
    public ObservableCollection<string> LiveLogs { get; } = new();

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
        set => SetProperty(ref _isDryRun, value);
    }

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
                OnPropertyChanged(nameof(HasColdTurkey));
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

    public bool HasColdTurkey => DetectionResult != null && DetectionResult.TotalEligibleItems > 0;
    public int EligibleCount => DetectionResult?.TotalEligibleItems ?? 0;
    public int UnverifiedCount => DetectionResult?.TotalUnverifiedItems ?? 0;

    public ICommand ScanCommand { get; }
    public ICommand ShowConfirmationCommand { get; }
    public ICommand CancelConfirmationCommand { get; }
    public ICommand ExecuteRemovalCommand { get; }
    public ICommand ToggleDetailsCommand { get; }
    public ICommand OpenLogCommand { get; }
    public ICommand RelaunchAsAdminCommand { get; }
    public ICommand ExitCommand { get; }

    public MainViewModel(
        ISystemOperations systemOperations,
        ISafetyVerifier safetyVerifier,
        IDetectionEngine detectionEngine,
        IRemovalEngine removalEngine,
        IVerificationEngine verificationEngine,
        ILoggerService logger)
    {
        _systemOperations = systemOperations;
        _safetyVerifier = safetyVerifier;
        _detectionEngine = detectionEngine;
        _removalEngine = removalEngine;
        _verificationEngine = verificationEngine;
        _logger = logger;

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
        ShowConfirmationCommand = new RelayCommand(() => CurrentView = AppViewState.Confirmation, () => HasColdTurkey);
        CancelConfirmationCommand = new RelayCommand(() => CurrentView = AppViewState.Results);
        ExecuteRemovalCommand = new RelayCommand(async () => await StartRemovalAsync());
        ToggleDetailsCommand = new RelayCommand(() => ShowDetails = !ShowDetails);
        OpenLogCommand = new RelayCommand(OpenLogFile);
        RelaunchAsAdminCommand = new RelayCommand(RelaunchAsAdmin);
        ExitCommand = new RelayCommand(() => Application.Current.Shutdown());
    }

    public async Task StartScanAsync()
    {
        CurrentView = AppViewState.Scanning;
        StatusText = "Scanning PC for Cold Turkey Blocker components...";
        Components.Clear();
        EligibleComponents.Clear();

        var progress = new Progress<string>(msg => StatusText = msg);

        try
        {
            var result = await _detectionEngine.ScanAsync(progress);
            DetectionResult = result;

            foreach (var comp in result.Components)
            {
                var vm = new ComponentViewModel(comp);
                Components.Add(vm);
                if (vm.IsEligibleForRemoval)
                {
                    EligibleComponents.Add(vm);
                }
            }

            _currentPlan = _removalEngine.CreatePlan(result);
            CurrentView = AppViewState.Results;
            StatusText = HasColdTurkey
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

    public async Task StartRemovalAsync()
    {
        if (_currentPlan == null) return;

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
            bool ok = await _removalEngine.ExecutePlanAsync(_currentPlan, IsDryRun, progress);
            CurrentPhaseDescription = "Running post-removal verification audit...";
            StatusText = "Verifying system cleanliness...";

            var verifyReport = await _verificationEngine.VerifyAsync();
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
