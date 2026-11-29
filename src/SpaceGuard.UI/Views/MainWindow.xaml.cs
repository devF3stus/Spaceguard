using System.Windows;
using SpaceGuard.Core.Engine;
using SpaceGuard.Core.Features;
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
        _updateService = new UpdateService(logger);
        var sysOps = new SystemOperations(logger);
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

        var viewModel = new MainViewModel(sysOps, featureRegistry, cleanup, duplicateScanner, storageAnalyzer, logger, _updateService);
        DataContext = viewModel;

        viewModel.UpdatePromptRequested += release =>
        {
            var dialog = new UpdateDialog(release, viewModel.CurrentAppVersion, _updateService) { Owner = this };
            if (dialog.ShowDialog() == true) Close();
        };

        Loaded += async (_, _) => await viewModel.CheckForUpdatesAsync();
        Closing += (_, _) => _updateService.ApplyPendingUpdate();
        Closed += (_, _) => _updateService.Dispose();
    }
}
