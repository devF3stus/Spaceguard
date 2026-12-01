using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using SpaceGuard.Core.Safety;
using SpaceGuard.Core.Scanning;

namespace SpaceGuard.UI.ViewModels;

public sealed class CleanupCompletionViewModel : ViewModelBase
{
    private readonly SafeDeleter _safeDeleter;
    private readonly Action _returnToResults;
    private readonly Action _returnHome;
    private readonly Action _openAuditLog;

    private long _movedToRecycleBinBytes;
    private long _spaceActuallyFreedBytes;
    private long _currentRecycleBinBytes;
    private int _recycledCount;
    private int _failedCount;
    private int _refusedCount;
    private int _skippedCount;
    private bool _isBusy;
    private string _statusMessage = string.Empty;

    public CleanupCompletionViewModel(
        SafeDeleter safeDeleter,
        SafeDeleteBatchResult batchResult,
        bool wasDryRun,
        Action returnToResults,
        Action returnHome,
        Action openAuditLog)
    {
        _safeDeleter = safeDeleter;
        WasDryRun = wasDryRun;
        _returnToResults = returnToResults;
        _returnHome = returnHome;
        _openAuditLog = openAuditLog;

        _movedToRecycleBinBytes = batchResult.MovedToRecycleBinBytes;
        _spaceActuallyFreedBytes = batchResult.SpaceActuallyFreedBytes;
        _recycledCount = batchResult.RecycledCount;
        _failedCount = batchResult.FailedCount;
        _refusedCount = batchResult.RefusedCount;
        _skippedCount = batchResult.SkippedCount;
        _currentRecycleBinBytes = _safeDeleter.GetRecycleBinSizeBytes();

        foreach (SafeDeleteItemResult item in batchResult.Items.Where(r => !r.Succeeded))
            ProblemItems.Add(item);

        _statusMessage = wasDryRun
            ? $"Dry run simulated moving {RecycledCount:N0} item(s) ({MovedToRecycleBinDisplay}) to the Recycle Bin. No files were changed."
            : $"Moved {RecycledCount:N0} item(s) ({MovedToRecycleBinDisplay}) to the Recycle Bin. Empty the Recycle Bin below to actually free disk space.";

        EmptyRecycleBinCommand = new RelayCommand(async () => await EmptyRecycleBinAsync(), () => !IsBusy && CanEmptyRecycleBin);
        RetryFailedCommand = new RelayCommand(async () => await RetryFailedAsync(), () => !IsBusy && CanRetryFailed);
        BackToResultsCommand = new RelayCommand(_returnToResults);
        ReturnHomeCommand = new RelayCommand(_returnHome);
        OpenAuditLogCommand = new RelayCommand(_openAuditLog);
    }

    public Func<long, bool, bool>? ConfirmEmptyRecycleBin { get; set; }

    public bool WasDryRun { get; }
    public ObservableCollection<SafeDeleteItemResult> ProblemItems { get; } = new();

    public string Headline => WasDryRun ? "Dry run simulation complete" : "Cleanup moved items to the Recycle Bin";

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public long MovedToRecycleBinBytes
    {
        get => _movedToRecycleBinBytes;
        private set
        {
            if (SetProperty(ref _movedToRecycleBinBytes, value))
                OnPropertyChanged(nameof(MovedToRecycleBinDisplay));
        }
    }

    public long SpaceActuallyFreedBytes
    {
        get => _spaceActuallyFreedBytes;
        private set
        {
            if (SetProperty(ref _spaceActuallyFreedBytes, value))
                OnPropertyChanged(nameof(SpaceActuallyFreedDisplay));
        }
    }

    public long CurrentRecycleBinBytes
    {
        get => _currentRecycleBinBytes;
        private set
        {
            if (SetProperty(ref _currentRecycleBinBytes, value))
            {
                OnPropertyChanged(nameof(CurrentRecycleBinDisplay));
                OnPropertyChanged(nameof(EmptyBinButtonText));
                OnPropertyChanged(nameof(CanEmptyRecycleBin));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public int RecycledCount
    {
        get => _recycledCount;
        private set => SetProperty(ref _recycledCount, value);
    }

    public int FailedCount
    {
        get => _failedCount;
        private set => SetProperty(ref _failedCount, value);
    }

    public int RefusedCount
    {
        get => _refusedCount;
        private set => SetProperty(ref _refusedCount, value);
    }

    public int SkippedCount
    {
        get => _skippedCount;
        private set => SetProperty(ref _skippedCount, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    public string MovedToRecycleBinDisplay => StorageMetrics.FormatBytes(MovedToRecycleBinBytes);
    public string SpaceActuallyFreedDisplay => StorageMetrics.FormatBytes(SpaceActuallyFreedBytes);
    public string CurrentRecycleBinDisplay => StorageMetrics.FormatBytes(CurrentRecycleBinBytes);

    public string EmptyBinButtonText => WasDryRun
        ? $"Simulate Empty Recycle Bin ({CurrentRecycleBinDisplay})"
        : $"Empty Recycle Bin to free {CurrentRecycleBinDisplay}";

    public bool CanEmptyRecycleBin => CurrentRecycleBinBytes > 0 || (WasDryRun && MovedToRecycleBinBytes > 0);
    public bool HasProblemItems => ProblemItems.Count > 0;
    public bool CanRetryFailed => ProblemItems.Any(p => p.Outcome is SafeDeleteOutcome.SkippedInUse or SafeDeleteOutcome.AccessDenied or SafeDeleteOutcome.Failed);

    public ICommand EmptyRecycleBinCommand { get; }
    public ICommand RetryFailedCommand { get; }
    public ICommand BackToResultsCommand { get; }
    public ICommand ReturnHomeCommand { get; }
    public ICommand OpenAuditLogCommand { get; }

    public async Task EmptyRecycleBinAsync()
    {
        if (IsBusy) return;

        long estimatedBytes = WasDryRun ? Math.Max(CurrentRecycleBinBytes, MovedToRecycleBinBytes) : CurrentRecycleBinBytes;
        bool confirmed = ConfirmEmptyRecycleBin?.Invoke(estimatedBytes, WasDryRun) ?? false;
        if (!confirmed) return;

        IsBusy = true;
        try
        {
            EmptyRecycleBinResult result = await _safeDeleter.EmptyRecycleBinAsync(
                userConfirmed: true,
                dryRun: WasDryRun,
                cancellationToken: CancellationToken.None);

            if (result.Succeeded)
            {
                SpaceActuallyFreedBytes = StorageMetrics.AddSaturated(SpaceActuallyFreedBytes, result.SpaceActuallyFreedBytes);
                if (!WasDryRun)
                    CurrentRecycleBinBytes = _safeDeleter.GetRecycleBinSizeBytes();
            }

            StatusMessage = result.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task RetryFailedAsync()
    {
        if (IsBusy || !CanRetryFailed) return;

        var retryRequests = ProblemItems
            .Where(p => p.Outcome is SafeDeleteOutcome.SkippedInUse or SafeDeleteOutcome.AccessDenied or SafeDeleteOutcome.Failed)
            .Select(p => new SafeDeleteRequest(p.Path, p.Category, p.Tier))
            .ToArray();

        if (retryRequests.Length == 0) return;

        IsBusy = true;
        try
        {
            SafeDeleteBatchResult retryResult = await _safeDeleter.DeleteBatchAsync(
                retryRequests,
                new SafeDeleteOptions(DryRun: WasDryRun));

            var retriedByPath = retryResult.Items.ToDictionary(r => r.Path, StringComparer.OrdinalIgnoreCase);
            var remaining = new List<SafeDeleteItemResult>();

            foreach (SafeDeleteItemResult existing in ProblemItems)
            {
                if (retriedByPath.TryGetValue(existing.Path, out SafeDeleteItemResult? updated))
                {
                    if (!updated.Succeeded)
                        remaining.Add(updated);
                }
                else
                {
                    remaining.Add(existing);
                }
            }

            ProblemItems.Clear();
            foreach (SafeDeleteItemResult item in remaining)
                ProblemItems.Add(item);

            RecycledCount += retryResult.RecycledCount;
            MovedToRecycleBinBytes = StorageMetrics.AddSaturated(MovedToRecycleBinBytes, retryResult.MovedToRecycleBinBytes);
            FailedCount = remaining.Count(r => r.Outcome is SafeDeleteOutcome.AccessDenied or SafeDeleteOutcome.Failed);
            SkippedCount = remaining.Count(r => r.Outcome == SafeDeleteOutcome.SkippedInUse);
            RefusedCount = remaining.Count(r => r.Outcome is not (SafeDeleteOutcome.AccessDenied or SafeDeleteOutcome.Failed or SafeDeleteOutcome.SkippedInUse));

            if (!WasDryRun)
                CurrentRecycleBinBytes = _safeDeleter.GetRecycleBinSizeBytes();

            OnPropertyChanged(nameof(HasProblemItems));
            OnPropertyChanged(nameof(CanRetryFailed));

            StatusMessage = remaining.Count == 0
                ? $"Retry succeeded! All items moved to Recycle Bin ({MovedToRecycleBinDisplay})."
                : $"Retry completed: {retryResult.RecycledCount:N0} moved, {remaining.Count:N0} still need attention.";
        }
        finally
        {
            IsBusy = false;
        }
    }
}
