using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows.Input;
using SpaceGuard.Core.Scanning;
using SpaceGuard.Core.Services;

namespace SpaceGuard.UI.ViewModels;

public sealed record AuditDateOptionItem(string Label, AuditDateRangeFilter Range);

public sealed class AuditLogViewModel : ViewModelBase
{
    private readonly LoggerService _logger;
    private readonly Action _returnHome;
    private IReadOnlyList<AuditLogEntry> _allEntries = Array.Empty<AuditLogEntry>();

    private AuditDateOptionItem _selectedDateOption;
    private string _selectedOutcome = "All";
    private string _searchText = string.Empty;
    private string _freedThisMonthDisplay = "0 B";
    private string _movedThisMonthDisplay = "0 B";
    private string _monthlyActionsDisplay = "0 actions";

    public AuditLogViewModel(LoggerService logger, Action returnHome)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _returnHome = returnHome ?? throw new ArgumentNullException(nameof(returnHome));

        DateOptions = new[]
        {
            new AuditDateOptionItem("Date: All time", AuditDateRangeFilter.AllTime),
            new AuditDateOptionItem("Date: Today", AuditDateRangeFilter.Today),
            new AuditDateOptionItem("Date: Last 7 days", AuditDateRangeFilter.Last7Days),
            new AuditDateOptionItem("Date: Last 30 days", AuditDateRangeFilter.Last30Days),
            new AuditDateOptionItem("Date: This month", AuditDateRangeFilter.ThisMonth)
        };
        _selectedDateOption = DateOptions[0];

        OutcomeOptions = new[]
        {
            "All",
            "Recycled",
            "BinEmptied",
            "DryRunSimulated",
            "Refused",
            "SkippedInUse",
            "Failed",
            "Started"
        };

        RefreshCommand = new RelayCommand(Refresh);
        OpenRawLogCommand = new RelayCommand(OpenRawLogFile);
        ReturnHomeCommand = new RelayCommand(_returnHome);
    }

    public ObservableCollection<AuditLogEntry> FilteredEntries { get; } = new();
    public IReadOnlyList<AuditDateOptionItem> DateOptions { get; }
    public IReadOnlyList<string> OutcomeOptions { get; }

    public AuditDateOptionItem SelectedDateOption
    {
        get => _selectedDateOption;
        set
        {
            if (SetProperty(ref _selectedDateOption, value))
                ApplyFilters();
        }
    }

    public string SelectedOutcome
    {
        get => _selectedOutcome;
        set
        {
            if (SetProperty(ref _selectedOutcome, value))
                ApplyFilters();
        }
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
                ApplyFilters();
        }
    }

    public string FreedThisMonthDisplay { get => _freedThisMonthDisplay; private set => SetProperty(ref _freedThisMonthDisplay, value); }
    public string MovedThisMonthDisplay { get => _movedThisMonthDisplay; private set => SetProperty(ref _movedThisMonthDisplay, value); }
    public string MonthlyActionsDisplay { get => _monthlyActionsDisplay; private set => SetProperty(ref _monthlyActionsDisplay, value); }
    public bool IsEmptyState => FilteredEntries.Count == 0;

    public ICommand RefreshCommand { get; }
    public ICommand OpenRawLogCommand { get; }
    public ICommand ReturnHomeCommand { get; }

    public void Refresh()
    {
        _allEntries = AuditLogReader.LoadEntries(_logger.AuditJsonlPath, _logger.LogFilePath);

        AuditMonthlySummary summary = AuditLogReader.ComputeMonthlySummary(_allEntries);
        FreedThisMonthDisplay = StorageMetrics.FormatBytes(summary.SpaceFreedThisMonthBytes);
        MovedThisMonthDisplay = StorageMetrics.FormatBytes(summary.MovedToRecycleBinThisMonthBytes);
        MonthlyActionsDisplay = $"{summary.ActionsThisMonth:N0} action(s) · {summary.RecycledCountThisMonth:N0} recycled · {summary.RefusedOrFailedCountThisMonth:N0} skipped/refused";

        ApplyFilters();
    }

    private void ApplyFilters()
    {
        IReadOnlyList<AuditLogEntry> filtered = AuditLogReader.Filter(
            _allEntries,
            SelectedDateOption.Range,
            SelectedOutcome,
            SearchText);

        FilteredEntries.Clear();
        foreach (AuditLogEntry entry in filtered)
            FilteredEntries.Add(entry);

        OnPropertyChanged(nameof(IsEmptyState));
    }

    private void OpenRawLogFile()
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
        }
        catch { }
    }
}
