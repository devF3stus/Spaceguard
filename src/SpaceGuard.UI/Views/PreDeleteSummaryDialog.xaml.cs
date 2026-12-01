using System.Linq;
using System.Windows;
using SpaceGuard.Core.Scanning;

namespace SpaceGuard.UI.Views;

public partial class PreDeleteSummaryDialog : Window
{
    private readonly bool _requiresConfirmationCheckbox;

    public PreDeleteSummaryDialog(PreDeletePlan plan, bool isDryRun, bool strictConfirmation = false)
    {
        InitializeComponent();

        string totalSize = StorageMetrics.FormatBytes(plan.TotalBytes);
        HeadlineText.Text = isDryRun
            ? $"Dry run: preview moving {plan.TotalCount:N0} item(s) ({totalSize}) to the Recycle Bin."
            : $"You're about to move {plan.TotalCount:N0} item(s) ({totalSize}) to the Recycle Bin.";

        SubheadlineText.Text = isDryRun
            ? "Dry run simulation only: no files will be moved or changed. Protected items: 0."
            : $"Protected items: {plan.ProtectedCount}. Caution items: {plan.CautionCount:N0}. Moving items to the Recycle Bin lets you restore them, and does not free disk space until you empty the Recycle Bin.";

        SafePillText.Text = $"Safe items: {plan.SafeCount:N0}";
        CautionPillText.Text = $"Caution items: {plan.CautionCount:N0}";
        ProtectedPillText.Text = $"Protected items: {plan.ProtectedCount:N0}";

        bool hasCaution = plan.CautionCount > 0;
        _requiresConfirmationCheckbox = hasCaution || strictConfirmation;
        CautionSection.Visibility = hasCaution ? Visibility.Visible : Visibility.Collapsed;
        CautionAckCheckBox.Visibility = _requiresConfirmationCheckbox ? Visibility.Visible : Visibility.Collapsed;

        if (hasCaution)
        {
            CautionItemsList.ItemsSource = plan.CautionItems.Select(item => new
            {
                Name = string.IsNullOrWhiteSpace(item.Name) ? System.IO.Path.GetFileName(item.Path) : item.Name,
                item.Path,
                item.Reason,
                SizeDisplay = StorageMetrics.FormatBytes(StorageMetrics.SumEffectiveSize(item))
            }).ToArray();

            CautionAckText.Text = $"I have reviewed the {plan.CautionCount:N0} Caution item(s) listed above and confirm moving them to the Recycle Bin.";
            ConfirmButton.IsEnabled = false;
        }
        else if (strictConfirmation)
        {
            CautionAckText.Text = $"Strict mode: I confirm moving these {plan.TotalCount:N0} item(s) ({totalSize}) to the Recycle Bin.";
            ConfirmButton.IsEnabled = false;
        }

        ConfirmButton.Content = isDryRun ? "Run Dry Run Simulation" : "Move to Recycle Bin";
    }

    private void CautionAckCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_requiresConfirmationCheckbox)
            ConfirmButton.IsEnabled = CautionAckCheckBox.IsChecked == true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
    private void Confirm_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
