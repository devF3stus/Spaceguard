using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;
using Microsoft.Win32;
using SpaceGuard.Core.Safety;
using SpaceGuard.Core.Services;

namespace SpaceGuard.UI.ViewModels;

public sealed record StrictnessOptionItem(string Label, ConfirmationStrictness Mode);
public sealed record ResourceModeOptionItem(string Label, ScanResourceMode Mode);

public sealed class SettingsViewModel : ViewModelBase
{
    private readonly SettingsService _settingsService;
    private readonly PathGuard _pathGuard;
    private readonly Action<SpaceGuardSettings> _onSettingsUpdated;
    private readonly Action _returnHome;

    private string _newExclusionPath = string.Empty;
    private string _staleProjectDaysText = "90";
    private string _oldInstallerDaysText = "90";
    private string _dashboardCacheTtlMinutesText = "30";
    private bool _defaultDryRun;
    private StrictnessOptionItem _selectedStrictness;
    private ResourceModeOptionItem _selectedResourceMode;
    private string _statusMessage = string.Empty;

    public SettingsViewModel(
        SettingsService settingsService,
        PathGuard pathGuard,
        Action<SpaceGuardSettings> onSettingsUpdated,
        Action returnHome)
    {
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _pathGuard = pathGuard ?? throw new ArgumentNullException(nameof(pathGuard));
        _onSettingsUpdated = onSettingsUpdated ?? throw new ArgumentNullException(nameof(onSettingsUpdated));
        _returnHome = returnHome ?? throw new ArgumentNullException(nameof(returnHome));

        StrictnessOptions = new[]
        {
            new StrictnessOptionItem("Standard (extra confirmation for Caution items)", ConfirmationStrictness.Standard),
            new StrictnessOptionItem("Strict (always require confirmation checkbox for any deletion)", ConfirmationStrictness.Strict)
        };
        _selectedStrictness = StrictnessOptions[0];

        ResourceModeOptions = new[]
        {
            new ResourceModeOptionItem("Fast (higher concurrency for quicker scans)", ScanResourceMode.Fast),
            new ResourceModeOptionItem("Balanced (Recommended · adaptive SSD/HDD throttling)", ScanResourceMode.Balanced),
            new ResourceModeOptionItem("Background (Lowest CPU & disk I/O impact)", ScanResourceMode.Background)
        };
        _selectedResourceMode = ResourceModeOptions[1];

        BrowseFolderCommand = new RelayCommand(BrowseFolder);
        AddExclusionCommand = new RelayCommand(AddExclusion, () => !string.IsNullOrWhiteSpace(NewExclusionPath));
        RemoveExclusionCommand = new RelayCommand(p => RemoveExclusion(p as string));
        SaveCommand = new RelayCommand(SaveSettings);
        ReturnHomeCommand = new RelayCommand(_returnHome);

        Reload();
    }

    public ObservableCollection<string> Exclusions { get; } = new();
    public IReadOnlyList<StrictnessOptionItem> StrictnessOptions { get; }
    public IReadOnlyList<ResourceModeOptionItem> ResourceModeOptions { get; }
    public string SettingsFilePath => _settingsService.SettingsPath;

    public string NewExclusionPath
    {
        get => _newExclusionPath;
        set
        {
            if (SetProperty(ref _newExclusionPath, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    public string StaleProjectDaysText
    {
        get => _staleProjectDaysText;
        set => SetProperty(ref _staleProjectDaysText, value);
    }

    public string OldInstallerDaysText
    {
        get => _oldInstallerDaysText;
        set => SetProperty(ref _oldInstallerDaysText, value);
    }

    public string DashboardCacheTtlMinutesText
    {
        get => _dashboardCacheTtlMinutesText;
        set => SetProperty(ref _dashboardCacheTtlMinutesText, value);
    }

    public bool DefaultDryRun
    {
        get => _defaultDryRun;
        set => SetProperty(ref _defaultDryRun, value);
    }

    public StrictnessOptionItem SelectedStrictness
    {
        get => _selectedStrictness;
        set => SetProperty(ref _selectedStrictness, value);
    }

    public ResourceModeOptionItem SelectedResourceMode
    {
        get => _selectedResourceMode;
        set => SetProperty(ref _selectedResourceMode, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public ICommand BrowseFolderCommand { get; }
    public ICommand AddExclusionCommand { get; }
    public ICommand RemoveExclusionCommand { get; }
    public ICommand SaveCommand { get; }
    public ICommand ReturnHomeCommand { get; }

    public void Reload()
    {
        SpaceGuardSettings settings = _settingsService.Load();
        _settingsService.SyncExclusionsToGuard(settings, _pathGuard);

        Exclusions.Clear();
        foreach (string path in _pathGuard.GetUserExclusions())
            Exclusions.Add(path);

        StaleProjectDaysText = settings.StaleProjectDays.ToString();
        OldInstallerDaysText = settings.OldInstallerDays.ToString();
        DashboardCacheTtlMinutesText = settings.DashboardCacheTtlMinutes.ToString();
        DefaultDryRun = settings.DefaultDryRun;
        SelectedStrictness = StrictnessOptions.FirstOrDefault(o => o.Mode == settings.ConfirmationStrictness)
            ?? StrictnessOptions[0];
        SelectedResourceMode = ResourceModeOptions.FirstOrDefault(o => o.Mode == settings.ScanResourceMode)
            ?? ResourceModeOptions[1];
        StatusMessage = string.Empty;
    }

    private void BrowseFolder()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose a folder to exclude from SpaceGuard deletions",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };
        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
            NewExclusionPath = dialog.FolderName;
    }

    private void AddExclusion()
    {
        string raw = NewExclusionPath.Trim();
        if (string.IsNullOrWhiteSpace(raw)) return;

        SpaceGuardSettings updated = _settingsService.AddExclusionAndSave(raw, _pathGuard);
        RefreshExclusionCollection();
        NewExclusionPath = string.Empty;
        StatusMessage = $"Added exclusion and enforced in PathGuard: {raw}";
        _onSettingsUpdated(updated);
    }

    private void RemoveExclusion(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;

        SpaceGuardSettings updated = _settingsService.RemoveExclusionAndSave(path, _pathGuard);
        RefreshExclusionCollection();
        StatusMessage = $"Removed exclusion: {path}";
        _onSettingsUpdated(updated);
    }

    private void RefreshExclusionCollection()
    {
        Exclusions.Clear();
        foreach (string p in _pathGuard.GetUserExclusions())
            Exclusions.Add(p);
    }

    private void SaveSettings()
    {
        if (!int.TryParse(StaleProjectDaysText, out int staleDays) || staleDays < 1)
            staleDays = 90;

        if (!int.TryParse(OldInstallerDaysText, out int installerDays) || installerDays < 1)
            installerDays = 90;

        if (!int.TryParse(DashboardCacheTtlMinutesText, out int cacheTtlMinutes) || cacheTtlMinutes < 0)
            cacheTtlMinutes = 30;

        var settings = new SpaceGuardSettings
        {
            UserExclusions = _pathGuard.GetUserExclusions().ToList(),
            StaleProjectDays = Math.Clamp(staleDays, 1, 3650),
            OldInstallerDays = Math.Clamp(installerDays, 1, 3650),
            DashboardCacheTtlMinutes = Math.Clamp(cacheTtlMinutes, 0, 1440),
            DefaultDryRun = DefaultDryRun,
            ConfirmationStrictness = SelectedStrictness.Mode,
            ScanResourceMode = SelectedResourceMode.Mode
        };

        _settingsService.Save(settings);
        StaleProjectDaysText = settings.StaleProjectDays.ToString();
        OldInstallerDaysText = settings.OldInstallerDays.ToString();
        DashboardCacheTtlMinutesText = settings.DashboardCacheTtlMinutes.ToString();
        StatusMessage = "Settings saved.";
        _onSettingsUpdated(settings);
    }
}
