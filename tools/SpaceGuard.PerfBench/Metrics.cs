using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Threading;

namespace SpaceGuard.PerfBench;

public sealed record ScenarioMetrics
{
    public required string Scenario { get; init; }
    public required double ElapsedMs { get; init; }
    public required long PeakWorkingSetBytes { get; init; }
    public required double AvgCpuPercent { get; init; }
    public required double CoreBusyPercent { get; init; }
    public required int Gen0 { get; init; }
    public required int Gen1 { get; init; }
    public required int Gen2 { get; init; }
    public required long AllocatedBytes { get; init; }
    public required double GcPauseMs { get; init; }
    public required int PeakThreads { get; init; }
    public required long ItemsOrFiles { get; init; }
    public required long TotalBytes { get; init; }
    public string Notes { get; init; } = string.Empty;

    // UI responsiveness metrics (ui-streaming-stall)
    public double? UiTotalStallMs { get; init; }
    public double? UiMaxStallMs { get; init; }
    public double? UiP95LatencyMs { get; init; }
    public double? UiP99LatencyMs { get; init; }
    public int? UiHitchCountOver50Ms { get; init; }
    public int? CollectionChangedCount { get; init; }

    // Recycle Bin & progress metrics
    public int? RecycleCount { get; init; }
    public double? RecycleMsPerFile { get; init; }
    public int? ProgressReportCount { get; init; }
}

public sealed class RuntimeEventMonitor : EventListener
{
    private const long GcKeyword = 0x1;
    private readonly Dictionary<long, long> _gcStartTicks = new();
    private long _totalPauseTicks;
    private readonly object _lock = new();

    protected override void OnEventSourceCreated(EventSource eventSource)
    {
        if (eventSource.Name == "Microsoft-Windows-DotNETRuntime")
        {
            EnableEvents(eventSource, EventLevel.Informational, (EventKeywords)GcKeyword);
        }
    }

    protected override void OnEventWritten(EventWrittenEventArgs eventData)
    {
        // EventId 9 = GCSuspendEEBegin, EventId 3 = GCRestartEEEnd
        if (eventData.EventId == 9)
        {
            lock (_lock)
            {
                _gcStartTicks[eventData.OSThreadId] = Stopwatch.GetTimestamp();
            }
        }
        else if (eventData.EventId == 3)
        {
            lock (_lock)
            {
                if (_gcStartTicks.TryGetValue(eventData.OSThreadId, out long begin))
                {
                    _totalPauseTicks += Math.Max(0, Stopwatch.GetTimestamp() - begin);
                    _gcStartTicks.Remove(eventData.OSThreadId);
                }
            }
        }
    }

    public double TotalGcPauseMs
    {
        get
        {
            lock (_lock)
            {
                return _totalPauseTicks * 1000.0 / Stopwatch.Frequency;
            }
        }
    }
}

public static class ProcessMeasurement
{
    public static ScenarioMetrics Measure(
        string scenarioName,
        Func<(long ItemsOrFiles, long TotalBytes, string Notes)> work)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        using var runtimeMonitor = new RuntimeEventMonitor();
        Process proc = Process.GetCurrentProcess();

        int gen0Before = GC.CollectionCount(0);
        int gen1Before = GC.CollectionCount(1);
        int gen2Before = GC.CollectionCount(2);
        long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
        double pauseBefore = runtimeMonitor.TotalGcPauseMs;
        TimeSpan cpuBefore = proc.TotalProcessorTime;
        long peakWs = proc.WorkingSet64;
        int peakThreads = proc.Threads.Count;

        using var samplerCts = new CancellationTokenSource();
        var samplerTask = Task.Run(async () =>
        {
            while (!samplerCts.IsCancellationRequested)
            {
                try
                {
                    proc.Refresh();
                    long ws = proc.WorkingSet64;
                    if (ws > Volatile.Read(ref peakWs))
                        Volatile.Write(ref peakWs, ws);

                    int threads = proc.Threads.Count;
                    if (threads > Volatile.Read(ref peakThreads))
                        Volatile.Write(ref peakThreads, threads);

                    await Task.Delay(50, samplerCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    break;
                }
            }
        });

        var sw = Stopwatch.StartNew();
        (long items, long bytes, string notes) = work();
        sw.Stop();

        samplerCts.Cancel();
        try { samplerTask.Wait(500); } catch { }

        proc.Refresh();
        long endWs = Math.Max(Volatile.Read(ref peakWs), proc.WorkingSet64);
        int endThreads = Math.Max(Volatile.Read(ref peakThreads), proc.Threads.Count);
        TimeSpan cpuAfter = proc.TotalProcessorTime;
        long allocAfter = GC.GetTotalAllocatedBytes(precise: true);
        double pauseAfter = runtimeMonitor.TotalGcPauseMs;

        double elapsedMs = Math.Max(0.01, sw.Elapsed.TotalMilliseconds);
        double cpuMs = Math.Max(0, (cpuAfter - cpuBefore).TotalMilliseconds);
        double coreBusyPct = cpuMs / elapsedMs * 100.0;
        double avgCpuPct = cpuMs / (elapsedMs * Math.Max(1, Environment.ProcessorCount)) * 100.0;

        return new ScenarioMetrics
        {
            Scenario = scenarioName,
            ElapsedMs = Math.Round(elapsedMs, 2),
            PeakWorkingSetBytes = endWs,
            AvgCpuPercent = Math.Round(avgCpuPct, 2),
            CoreBusyPercent = Math.Round(coreBusyPct, 2),
            Gen0 = GC.CollectionCount(0) - gen0Before,
            Gen1 = GC.CollectionCount(1) - gen1Before,
            Gen2 = GC.CollectionCount(2) - gen2Before,
            AllocatedBytes = Math.Max(0, allocAfter - allocBefore),
            GcPauseMs = Math.Round(Math.Max(0, pauseAfter - pauseBefore), 2),
            PeakThreads = endThreads,
            ItemsOrFiles = items,
            TotalBytes = bytes,
            Notes = notes
        };
    }
}
