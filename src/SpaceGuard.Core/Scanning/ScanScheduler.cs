using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SpaceGuard.Core.Services;

namespace SpaceGuard.Core.Scanning;

public enum ScanPriority
{
    Background = 0,
    User = 1
}

/// <summary>
/// Central resource governor controlling shared scanner concurrency, drive-aware limits (HDD vs SSD),
/// priority queueing (user scans preempt background refreshes), and Windows background CPU/I/O priority.
/// </summary>
public sealed class ScanScheduler
{
    public static ScanScheduler Default { get; } = new();

    private readonly IDriveTypeDetector _driveTypeDetector;
    private readonly IThreadPriorityBackend _priorityBackend;
    private readonly int _processorCount;
    private readonly object _lock = new();
    private readonly LinkedList<SlotWaiter> _userWaiters = new();
    private readonly LinkedList<SlotWaiter> _backgroundWaiters = new();

    private ScanResourceMode _mode;
    private int _inFlightCount;
    private int _activeUserScans;

    public ScanScheduler(
        ScanResourceMode initialMode = ScanResourceMode.Balanced,
        IDriveTypeDetector? driveTypeDetector = null,
        IThreadPriorityBackend? priorityBackend = null,
        int? processorCount = null)
    {
        _mode = Enum.IsDefined(initialMode) ? initialMode : ScanResourceMode.Balanced;
        _driveTypeDetector = driveTypeDetector ?? new WindowsDriveTypeDetector();
        _priorityBackend = priorityBackend ?? new WindowsThreadPriorityBackend();
        _processorCount = Math.Max(1, processorCount ?? Environment.ProcessorCount);
    }

    public ScanResourceMode Mode
    {
        get
        {
            lock (_lock)
                return _mode;
        }
        set
        {
            List<SlotWaiter>? granted;
            lock (_lock)
            {
                _mode = Enum.IsDefined(value) ? value : ScanResourceMode.Balanced;
                granted = CollectDispatchableWaitersLocked();
            }

            CompleteGrantedWaiters(granted);
        }
    }

    public int InFlightCount
    {
        get
        {
            lock (_lock)
                return _inFlightCount;
        }
    }

    public int ActiveUserScans
    {
        get
        {
            lock (_lock)
                return _activeUserScans;
        }
    }

    public StorageMediaKind DetectDriveType(string? pathOrDriveRoot) =>
        _driveTypeDetector.Detect(pathOrDriveRoot);

    public static int ComputeConcurrencyLimit(ScanResourceMode mode, StorageMediaKind media, int processorCount)
    {
        int cores = Math.Max(1, processorCount);
        return (mode, media) switch
        {
            (ScanResourceMode.Background, StorageMediaKind.Hdd) => 1,
            (ScanResourceMode.Balanced, StorageMediaKind.Hdd) => 2,
            (ScanResourceMode.Fast, StorageMediaKind.Hdd) => Math.Clamp(cores / 2, 2, 3),

            (ScanResourceMode.Background, StorageMediaKind.Ssd) => 2,
            (ScanResourceMode.Balanced, StorageMediaKind.Ssd) => Math.Clamp(cores / 2, 3, 4),
            (ScanResourceMode.Fast, StorageMediaKind.Ssd) => Math.Clamp(cores, 4, 6),

            (ScanResourceMode.Background, _) => 1,
            (ScanResourceMode.Balanced, _) => Math.Clamp(cores / 3, 2, 3),
            (ScanResourceMode.Fast, _) => Math.Clamp(cores / 2, 3, 4),
            _ => 2
        };
    }

    public int GetConcurrencyLimit(string? driveHint = null, ScanPriority priority = ScanPriority.User)
    {
        StorageMediaKind media = _driveTypeDetector.Detect(driveHint);
        ScanResourceMode mode = Mode;
        int limit = ComputeConcurrencyLimit(mode, media, _processorCount);

        if (priority == ScanPriority.Background)
        {
            int bgCap = mode == ScanResourceMode.Background ? 1 : 2;
            limit = Math.Min(limit, bgCap);
        }

        return Math.Max(1, limit);
    }

    public bool ShouldUseBackgroundPriority(ScanPriority priority) =>
        Mode == ScanResourceMode.Background || priority == ScanPriority.Background;

    public IDisposable EnterPriorityScope(ScanPriority priority) =>
        new ThreadPriorityScope(_priorityBackend, ShouldUseBackgroundPriority(priority));

    /// <summary>
    /// Marks a user-initiated scan as active. Background work items yield/pause in
    /// <see cref="AcquireSlotAsync"/> until all user scan scopes have been disposed.
    /// </summary>
    public IDisposable BeginUserScanScope()
    {
        lock (_lock)
        {
            _activeUserScans++;
        }

        return new UserScanScope(this);
    }

    public Task<IDisposable> AcquireSlotAsync(
        string? driveHint,
        ScanPriority priority,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<IDisposable>(cancellationToken);

        int limit = GetConcurrencyLimit(driveHint, priority);

        lock (_lock)
        {
            if (CanGrantImmediatelyLocked(priority, limit))
            {
                _inFlightCount++;
                return Task.FromResult<IDisposable>(new SlotLease(this));
            }

            var waiter = new SlotWaiter(this, driveHint, priority);
            LinkedList<SlotWaiter> queue = priority == ScanPriority.User ? _userWaiters : _backgroundWaiters;
            waiter.Node = queue.AddLast(waiter);
            waiter.AttachCancellation(cancellationToken);
            return waiter.Task;
        }
    }

    public async Task<T> RunWorkItemAsync<T>(
        string? driveHint,
        ScanPriority priority,
        Func<T> work,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);

        using (await AcquireSlotAsync(driveHint, priority, cancellationToken).ConfigureAwait(false))
        {
            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                using (EnterPriorityScope(priority))
                {
                    return work();
                }
            }, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task RunWorkItemAsync(
        string? driveHint,
        ScanPriority priority,
        Action work,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);

        using (await AcquireSlotAsync(driveHint, priority, cancellationToken).ConfigureAwait(false))
        {
            await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                using (EnterPriorityScope(priority))
                {
                    work();
                }
            }, cancellationToken).ConfigureAwait(false);
        }
    }

    private bool CanGrantImmediatelyLocked(ScanPriority priority, int limit)
    {
        if (priority == ScanPriority.User)
            return _userWaiters.Count == 0 && _inFlightCount < limit;

        return _activeUserScans == 0 && _userWaiters.Count == 0 && _backgroundWaiters.Count == 0 && _inFlightCount < limit;
    }

    private void ReleaseSlot()
    {
        List<SlotWaiter>? granted;
        lock (_lock)
        {
            if (_inFlightCount > 0)
                _inFlightCount--;

            granted = CollectDispatchableWaitersLocked();
        }

        CompleteGrantedWaiters(granted);
    }

    private void EndUserScanScope()
    {
        List<SlotWaiter>? granted;
        lock (_lock)
        {
            if (_activeUserScans > 0)
                _activeUserScans--;

            granted = CollectDispatchableWaitersLocked();
        }

        CompleteGrantedWaiters(granted);
    }

    private void CancelWaiter(SlotWaiter waiter, CancellationToken token)
    {
        List<SlotWaiter>? granted = null;
        bool canceledHere = false;

        lock (_lock)
        {
            if (waiter.TryClaimTerminal())
            {
                LinkedList<SlotWaiter> queue = waiter.Priority == ScanPriority.User ? _userWaiters : _backgroundWaiters;
                if (waiter.Node != null && waiter.Node.List == queue)
                    queue.Remove(waiter.Node);

                canceledHere = true;
                granted = CollectDispatchableWaitersLocked();
            }
        }

        if (canceledHere)
            waiter.CompleteCanceled(token);

        CompleteGrantedWaiters(granted);
    }

    private List<SlotWaiter>? CollectDispatchableWaitersLocked()
    {
        List<SlotWaiter>? granted = null;

        while (_userWaiters.First is { } userNode)
        {
            SlotWaiter w = userNode.Value;
            int limit = ComputeLimitLocked(w.DriveHint, w.Priority);
            if (_inFlightCount >= limit)
                break;

            _userWaiters.RemoveFirst();
            if (w.TryClaimTerminal())
            {
                _inFlightCount++;
                granted ??= new List<SlotWaiter>();
                granted.Add(w);
            }
        }

        if (_activeUserScans == 0 && _userWaiters.Count == 0)
        {
            while (_backgroundWaiters.First is { } bgNode)
            {
                SlotWaiter w = bgNode.Value;
                int limit = ComputeLimitLocked(w.DriveHint, w.Priority);
                if (_inFlightCount >= limit)
                    break;

                _backgroundWaiters.RemoveFirst();
                if (w.TryClaimTerminal())
                {
                    _inFlightCount++;
                    granted ??= new List<SlotWaiter>();
                    granted.Add(w);
                }
            }
        }

        return granted;
    }

    private int ComputeLimitLocked(string? driveHint, ScanPriority priority)
    {
        StorageMediaKind media = _driveTypeDetector.Detect(driveHint);
        int limit = ComputeConcurrencyLimit(_mode, media, _processorCount);
        if (priority == ScanPriority.Background)
        {
            int bgCap = _mode == ScanResourceMode.Background ? 1 : 2;
            limit = Math.Min(limit, bgCap);
        }

        return Math.Max(1, limit);
    }

    private void CompleteGrantedWaiters(List<SlotWaiter>? granted)
    {
        if (granted == null)
            return;

        foreach (SlotWaiter waiter in granted)
            waiter.CompleteGranted(new SlotLease(this));
    }

    private sealed class UserScanScope : IDisposable
    {
        private readonly ScanScheduler _scheduler;
        private int _disposed;

        public UserScanScope(ScanScheduler scheduler) => _scheduler = scheduler;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                _scheduler.EndUserScanScope();
        }
    }

    private sealed class SlotLease : IDisposable
    {
        private readonly ScanScheduler _scheduler;
        private int _disposed;

        public SlotLease(ScanScheduler scheduler) => _scheduler = scheduler;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                _scheduler.ReleaseSlot();
        }
    }

    private sealed class SlotWaiter
    {
        private readonly ScanScheduler _scheduler;
        private readonly TaskCompletionSource<IDisposable> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationToken _ct;
        private CancellationTokenRegistration _ctr;
        private int _claimed;

        public SlotWaiter(ScanScheduler scheduler, string? driveHint, ScanPriority priority)
        {
            _scheduler = scheduler;
            DriveHint = driveHint;
            Priority = priority;
        }

        public string? DriveHint { get; }
        public ScanPriority Priority { get; }
        public LinkedListNode<SlotWaiter>? Node { get; set; }
        public Task<IDisposable> Task => _tcs.Task;

        public bool TryClaimTerminal() => Interlocked.Exchange(ref _claimed, 1) == 0;

        public void AttachCancellation(CancellationToken ct)
        {
            if (ct.CanBeCanceled)
            {
                _ct = ct;
                _ctr = ct.Register(static state => ((SlotWaiter)state!).OnCanceled(), this);
            }
        }

        private void OnCanceled() => _scheduler.CancelWaiter(this, _ct);

        public void CompleteGranted(IDisposable lease)
        {
            _ctr.Dispose();
            _tcs.TrySetResult(lease);
        }

        public void CompleteCanceled(CancellationToken token)
        {
            _ctr.Dispose();
            _tcs.TrySetCanceled(token);
        }
    }
}
