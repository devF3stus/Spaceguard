using System;
using System.Threading;
using System.Threading.Tasks;

namespace SpaceGuard.Core.Dashboard;

/// <summary>
/// Coordinates automatic vs. manual dashboard background refreshes so the full-drive
/// dashboard scan respects cache freshness TTL, waits for an idle window on launch,
/// and yields immediately whenever the user starts an explicit scan.
/// </summary>
public sealed class DashboardRefreshCoordinator
{
    public static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan DefaultIdleDelay = TimeSpan.FromSeconds(3);

    private readonly TimeSpan _idleDelay;
    private readonly Func<DateTime> _utcNow;
    private readonly object _gate = new();
    private CancellationTokenSource? _activeRefreshCts;
    private int _activeExplicitScans;

    public DashboardRefreshCoordinator(TimeSpan? idleDelay = null, Func<DateTime>? utcNowProvider = null)
    {
        _idleDelay = idleDelay ?? DefaultIdleDelay;
        if (_idleDelay < TimeSpan.Zero)
            _idleDelay = TimeSpan.Zero;

        _utcNow = utcNowProvider ?? (() => DateTime.UtcNow);
    }

    public bool IsExplicitScanActive => Volatile.Read(ref _activeExplicitScans) > 0;

    public bool IsCacheFresh(DriveBreakdownSnapshot? snapshot, TimeSpan ttl)
    {
        if (snapshot == null || ttl <= TimeSpan.Zero)
            return false;

        TimeSpan age = _utcNow() - snapshot.ScannedAtUtc;
        return age < ttl;
    }

    /// <summary>
    /// Marks an explicit user-initiated scan as active and immediately cancels any pending
    /// or running automatic dashboard background refresh so the two scans do not compete.
    /// </summary>
    public IDisposable BeginExplicitScanScope()
    {
        Interlocked.Increment(ref _activeExplicitScans);
        CancelBackgroundRefresh();
        return new ExplicitScanScope(this);
    }

    /// <summary>
    /// Cancels any currently pending or in-flight dashboard refresh.
    /// </summary>
    public void CancelBackgroundRefresh()
    {
        CancellationTokenSource? toCancel;
        lock (_gate)
        {
            toCancel = _activeRefreshCts;
        }

        if (toCancel != null)
        {
            try
            {
                toCancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already completed and disposed.
            }
        }
    }

    public async Task<bool> RunBackgroundRefreshAsync(
        bool isManual,
        DriveBreakdownSnapshot? cachedSnapshot,
        TimeSpan cacheTtl,
        Func<CancellationToken, Task> scanAction,
        Action? onWaitingIdle = null,
        Action? onSkippedFreshCache = null)
    {
        ArgumentNullException.ThrowIfNull(scanAction);

        if (!isManual)
        {
            if (IsCacheFresh(cachedSnapshot, cacheTtl))
            {
                onSkippedFreshCache?.Invoke();
                return false;
            }

            if (IsExplicitScanActive)
                return false;
        }

        var cts = new CancellationTokenSource();
        CancellationTokenSource? previous;
        lock (_gate)
        {
            if (!isManual && IsExplicitScanActive)
            {
                cts.Dispose();
                return false;
            }

            previous = _activeRefreshCts;
            _activeRefreshCts = cts;
        }

        if (previous != null)
        {
            try
            {
                previous.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Ignore if already disposed by its owning call.
            }
        }

        try
        {
            if (!isManual && _idleDelay > TimeSpan.Zero)
            {
                onWaitingIdle?.Invoke();
                await Task.Delay(_idleDelay, cts.Token);

                if (IsExplicitScanActive || cts.IsCancellationRequested)
                    return false;
            }

            await scanAction(cts.Token);
            return !cts.IsCancellationRequested;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_activeRefreshCts, cts))
                    _activeRefreshCts = null;
            }

            cts.Dispose();
        }
    }

    private void EndExplicitScanScope()
    {
        Interlocked.Decrement(ref _activeExplicitScans);
    }

    private sealed class ExplicitScanScope : IDisposable
    {
        private readonly DashboardRefreshCoordinator _owner;
        private int _disposed;

        public ExplicitScanScope(DashboardRefreshCoordinator owner) => _owner = owner;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                _owner.EndExplicitScanScope();
        }
    }
}
