using System.Windows;
using ColdTurkeyRemovalUtility.Core.Engine;
using ColdTurkeyRemovalUtility.Core.Services;
using ColdTurkeyRemovalUtility.UI.ViewModels;

namespace ColdTurkeyRemovalUtility.UI.Views;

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

        var viewModel = new MainViewModel(sysOps, verifier, detection, removal, verification, logger);
        DataContext = viewModel;
    }
}
