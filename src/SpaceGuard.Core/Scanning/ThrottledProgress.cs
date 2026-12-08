using System.Diagnostics;

namespace SpaceGuard.Core.Scanning;

/// <summary>
/// Wraps an <see cref="IProgress{T}"/> so bursty updates are coalesced to at most one report per interval.
/// Always delivers the first report immediately and supports explicit flushing or final guaranteed delivery.
/// </summary>
public sealed class ThrottledProgress<T> : IProgress<T>
{
    private readonly IProgress<T>? _inner;
    private readonly long _minIntervalTicks;
    private readonly Func<long> _timestampTicksProvider;
    private readonly object _gate = new();

    private bool _hasReportedOnce;
    private long _lastReportTicks;
    private bool _hasPending;
    private T? _pendingValue;

    public ThrottledProgress(
        IProgress<T>? inner,
        TimeSpan? minInterval = null,
        Func<long>? timestampTicksProvider = null,
        long? ticksPerSecond = null)
    {
        _inner = inner;
        TimeSpan interval = minInterval ?? TimeSpan.FromMilliseconds(100);
        if (interval < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(minInterval), "Minimum report interval cannot be negative.");
        }

        _timestampTicksProvider = timestampTicksProvider ?? Stopwatch.GetTimestamp;
        long frequency = ticksPerSecond ?? Stopwatch.Frequency;
        if (frequency <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(ticksPerSecond), "Tick frequency must be positive.");
        }

        _minIntervalTicks = (long)Math.Round(interval.TotalSeconds * frequency);
    }

    public void Report(T value)
    {
        if (_inner is null)
        {
            return;
        }

        T? toReport = default;
        bool shouldReport = false;

        lock (_gate)
        {
            long nowTicks = _timestampTicksProvider();
            if (!_hasReportedOnce || _minIntervalTicks <= 0 || (nowTicks - _lastReportTicks) >= _minIntervalTicks)
            {
                _hasReportedOnce = true;
                _lastReportTicks = nowTicks;
                _hasPending = false;
                _pendingValue = default;
                toReport = value;
                shouldReport = true;
            }
            else
            {
                _pendingValue = value;
                _hasPending = true;
            }
        }

        if (shouldReport)
        {
            _inner.Report(toReport!);
        }
    }

    /// <summary>
    /// Emits the most recent suppressed progress update, if any.
    /// </summary>
    public void Flush()
    {
        if (_inner is null)
        {
            return;
        }

        T? toReport = default;
        bool shouldReport = false;

        lock (_gate)
        {
            if (_hasPending)
            {
                toReport = _pendingValue;
                _hasPending = false;
                _pendingValue = default;
                _hasReportedOnce = true;
                _lastReportTicks = _timestampTicksProvider();
                shouldReport = true;
            }
        }

        if (shouldReport)
        {
            _inner.Report(toReport!);
        }
    }

    /// <summary>
    /// Discards any older suppressed update and immediately reports the final state.
    /// </summary>
    public void ReportFinal(T value)
    {
        if (_inner is null)
        {
            return;
        }

        lock (_gate)
        {
            _hasPending = false;
            _pendingValue = default;
            _hasReportedOnce = true;
            _lastReportTicks = _timestampTicksProvider();
        }

        _inner.Report(value);
    }
}
