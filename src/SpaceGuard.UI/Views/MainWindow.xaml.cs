using System.Windows;
using SpaceGuard.Core.Engine;
using SpaceGuard.Core.Features;
using SpaceGuard.Core.Services;
using SpaceGuard.UI.ViewModels;

namespace SpaceGuard.UI.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();

        var logger = new LoggerService();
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

        var viewModel = new MainViewModel(sysOps, featureRegistry, cleanup, duplicateScanner, storageAnalyzer, logger);
        DataContext = viewModel;
    }
}
