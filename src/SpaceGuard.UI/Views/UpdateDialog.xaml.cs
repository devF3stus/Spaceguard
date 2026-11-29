using System;
using System.Windows;
using SpaceGuard.UI.Services;

namespace SpaceGuard.UI.Views;

public partial class UpdateDialog : Window
{
    private readonly UpdateRelease _release;
    private readonly UpdateService _updateService;

    public UpdateDialog(UpdateRelease release, string currentVersion, UpdateService updateService)
    {
        InitializeComponent();
        _release = release;
        _updateService = updateService;
        VersionText.Text = $"SpaceGuard {release.Version} is available (you have {currentVersion})";
        NotesText.Text = string.IsNullOrWhiteSpace(release.ReleaseNotes) ? "No release notes were provided." : release.ReleaseNotes;
    }

    private void Later_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private async void UpdateNow_Click(object sender, RoutedEventArgs e)
    {
        UpdateButton.IsEnabled = false;
        LaterButton.IsEnabled = false;
        DownloadPanel.Visibility = Visibility.Visible;
        ErrorText.Text = string.Empty;
        var progress = new Progress<double>(value => DownloadProgress.Value = value);
        try
        {
            await _updateService.DownloadAndVerifyAsync(_release, progress);
            ProgressText.Text = "Verified. SpaceGuard will update when this window closes.";
            DialogResult = true;
        }
        catch (Exception ex)
        {
            ErrorText.Text = $"Update could not be installed: {ex.Message}";
            UpdateButton.IsEnabled = true;
            LaterButton.IsEnabled = true;
        }
    }
}
