using System;
using System.Windows;
using SpaceGuard.Core.Dashboard;
using SpaceGuard.Core.Engine;
using SpaceGuard.Core.Features;
using SpaceGuard.Core.Safety;
using SpaceGuard.Core.Scanning;
using SpaceGuard.Core.Services;
using SpaceGuard.UI.ViewModels;
using SpaceGuard.UI.Services;

namespace SpaceGuard.UI.Views;

public partial class MainWindow : Window
{
    private readonly UpdateService _updateService;

    public MainWindow()
    {
        InitializeComponent();

        var logger = new LoggerService();
        var settingsService = new SettingsService();
        SpaceGuardSettings initialSettings = settingsService.Load();
        var scanScheduler = new ScanScheduler(initialSettings.ScanResourceMode);
        var pathSystem = new WindowsPathSystem();
        var pathGuard = new PathGuard(pathSystem);
        var recycleBin = new WindowsRecycleBinBackend();
        var safeDeleter = new SafeDeleter(pathGuard, pathSystem, recycleBin, logger);
        var tierClassifier = new TierClassifier(pathGuard);
        var driveBreakdownService = new DriveBreakdownService(logger: logger, scheduler: scanScheduler);

        _updateService = new UpdateService(logger, safeDeleter: safeDeleter);
        var sysOps = new SystemOperations(logger, safeDeleter);
        var verifier = new SafetyVerifier(logger);
        var detection = new DetectionEngine(sysOps, verifier, logger);
        var removal = new RemovalEngine(sysOps, logger);
        var verification = new VerificationEngine(sysOps, verifier, logger);
        var cleanup = new CleanupEngine(sysOps, logger);
        var duplicateScanner = new DuplicateScanner(sysOps);
        var storageAnalyzer = new StorageAnalyzer(sysOps);
        var featureRegistry = new FeatureRegistry(new ISpaceGuardFeature[]
        {
            new ColdTurkeyFeature(detection, removal, verification)
        });

        var scannerRegistry = new ScannerRegistry(new IScanner[]
        {
            new TempFilesScanner(tierClassifier, logger, scheduler: scanScheduler),
            new DeveloperScanner(tierClassifier, logger, scheduler: scanScheduler),
            new InstallerScanner(tierClassifier, logger, scheduler: scanScheduler),
            new DuplicateFileScanner(tierClassifier, logger, scheduler: scanScheduler),
            new StorageAnalyzerScanner(tierClassifier, logger, scheduler: scanScheduler),
            new ColdTurkeyScanner(detection, removal, verification, logger)
        });

        var viewModel = new MainViewModel(
            sysOps,
            featureRegistry,
            cleanup,
            duplicateScanner,
            storageAnalyzer,
            logger,
            _updateService,
            safeDeleter,
            scannerRegistry,
            driveBreakdownService,
            tierClassifier,
            settingsService,
            scanScheduler);

        viewModel.ConfirmPreDeleteRequested = (plan, isDryRun) =>
        {
            var dialog = new PreDeleteSummaryDialog(plan, isDryRun, viewModel.IsStrictConfirmation) { Owner = this };
            return dialog.ShowDialog() == true;
        };

        viewModel.ConfirmEmptyRecycleBinRequested = (bytes, isDryRun) =>
        {
            string size = StorageMetrics.FormatBytes(bytes);
            string msg = isDryRun
                ? $"[Dry run] Simulate permanently emptying the Recycle Bin ({size})?"
                : $"Permanently empty the Recycle Bin to free {size}?\n\nThis permanently deletes every item currently in the Recycle Bin and cannot be undone.";
            return MessageBox.Show(this, msg, "Confirm Empty Recycle Bin", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
        };

        DataContext = viewModel;

        viewModel.UpdatePromptRequested += release =>
        {
            var dialog = new UpdateDialog(release, viewModel.CurrentAppVersion, _updateService) { Owner = this };
            if (dialog.ShowDialog() == true) Close();
        };

        Loaded += async (_, _) =>
        {
            await viewModel.HomeDashboard.InitializeAsync();
            await viewModel.CheckForUpdatesAsync();
        };
        Closing += (_, _) => _updateService.ApplyPendingUpdate();
        Closed += (_, _) => _updateService.Dispose();
    }
}
