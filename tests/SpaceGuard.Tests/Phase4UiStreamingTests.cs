using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SpaceGuard.Core.Engine;
using SpaceGuard.Core.Safety;
using SpaceGuard.Core.Scanning;
using SpaceGuard.Core.Services;

namespace SpaceGuard.Tests;

public sealed class Phase4UiStreamingTests : IDisposable
{
    private readonly string _sandboxRoot;
    private readonly LoggerService _logger;
    private readonly TierClassifier _classifier;

    public Phase4UiStreamingTests()
    {
        _sandboxRoot = Path.Combine(Path.GetTempPath(), $"SpaceGuard_Phase4_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_sandboxRoot);
        _logger = new LoggerService(Path.Combine(_sandboxRoot, "test.log"));

        var pathSystem = new WindowsPathSystem();
        var guard = new PathGuard(pathSystem, new PathGuardOptions
        {
            WindowsDirectory = Path.Combine(_sandboxRoot, "Windows"),
            ProgramFilesDirectory = Path.Combine(_sandboxRoot, "Program Files"),
            ProgramFilesX86Directory = Path.Combine(_sandboxRoot, "Program Files (x86)"),
            ProgramDataDirectory = Path.Combine(_sandboxRoot, "ProgramData"),
            UserProfileDirectory = Path.Combine(_sandboxRoot, "Users", "Alice"),
            AppDataRoamingDirectory = Path.Combine(_sandboxRoot, "Users", "Alice", "AppData", "Roaming"),
            AppDataLocalDirectory = Path.Combine(_sandboxRoot, "Users", "Alice", "AppData", "Local"),
            SystemDriveRoot = Path.GetPathRoot(_sandboxRoot)
        });
        _classifier = new TierClassifier(guard, new TierClassifierOptions
        {
            WindowsDirectory = Path.Combine(_sandboxRoot, "Windows"),
            UserProfileDirectory = Path.Combine(_sandboxRoot, "Users", "Alice"),
            LocalAppDataDirectory = Path.Combine(_sandboxRoot, "Users", "Alice", "AppData", "Local"),
            RoamingAppDataDirectory = Path.Combine(_sandboxRoot, "Users", "Alice", "AppData", "Roaming"),
            ProgramDataDirectory = Path.Combine(_sandboxRoot, "ProgramData"),
            UserTempDirectory = Path.Combine(_sandboxRoot, "Users", "Alice", "AppData", "Local", "Temp"),
            DownloadsDirectory = Path.Combine(_sandboxRoot, "Users", "Alice", "Downloads")
        });
    }

    public void Dispose()
    {
        try { Directory.Delete(_sandboxRoot, recursive: true); } catch { }
    }

    [Fact]
    public void ThrottledProgress_CoalescesBurstsWithinInterval_AndEmitsAfterInterval()
    {
        long nowMs = 1000;
        var delivered = new List<int>();
        var inner = new RecordingProgress<int>(delivered.Add);
        var throttled = new ThrottledProgress<int>(
            inner,
            TimeSpan.FromMilliseconds(100),
            () => nowMs,
            ticksPerSecond: 1000);

        throttled.Report(1); // t=1000 -> emitted immediately
        nowMs = 1020;
        throttled.Report(2); // suppressed
        nowMs = 1050;
        throttled.Report(3); // suppressed
        nowMs = 1099;
        throttled.Report(4); // suppressed (99ms < 100ms)
        nowMs = 1100;
        throttled.Report(5); // emitted (100ms elapsed)
        nowMs = 1190;
        throttled.Report(6); // suppressed

        Assert.Equal(new[] { 1, 5 }, delivered);

        throttled.Flush();
        Assert.Equal(new[] { 1, 5, 6 }, delivered);

        // Second Flush with nothing pending is a no-op.
        throttled.Flush();
        Assert.Equal(new[] { 1, 5, 6 }, delivered);
    }

    [Fact]
    public void ThrottledProgress_ReportFinal_DiscardsStalePendingAndEmitsImmediately()
    {
        long nowMs = 500;
        var delivered = new List<string>();
        var inner = new RecordingProgress<string>(delivered.Add);
        var throttled = new ThrottledProgress<string>(
            inner,
            TimeSpan.FromMilliseconds(100),
            () => nowMs,
            ticksPerSecond: 1000);

        throttled.Report("start");
        nowMs = 510;
        throttled.Report("stale-intermediate");
        nowMs = 515;
        throttled.ReportFinal("complete");

        // Flush afterward should not re-emit the suppressed intermediate update.
        throttled.Flush();

        Assert.Equal(new[] { "start", "complete" }, delivered);
    }

    [Fact]
    public void ThrottledProgress_InvalidArguments_Throw()
    {
        var inner = new RecordingProgress<int>(_ => { });
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ThrottledProgress<int>(inner, TimeSpan.FromMilliseconds(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ThrottledProgress<int>(inner, TimeSpan.FromMilliseconds(10), ticksPerSecond: 0));
    }

    [Fact]
    public async Task DuplicateFileScanner_ThrottlesStage3ProgressReports_WhilePreservingAllGroups()
    {
        string targetRoot = Path.Combine(_sandboxRoot, "dups");
        Directory.CreateDirectory(targetRoot);

        // Create 60 distinct duplicate pairs (120 Stage 3 files total) with unique sizes/contents.
        const int pairCount = 60;
        for (int i = 0; i < pairCount; i++)
        {
            byte[] payload = new byte[128 + i];
            Array.Fill(payload, (byte)(i + 1));
            await File.WriteAllBytesAsync(Path.Combine(targetRoot, $"group_{i:D3}_a.bin"), payload);
            await File.WriteAllBytesAsync(Path.Combine(targetRoot, $"group_{i:D3}_b.bin"), payload);
        }

        var reports = new List<ScanProgress>();
        var progress = new RecordingProgress<ScanProgress>(reports.Add);
        var scanner = new DuplicateFileScanner(_classifier, _logger);

        var items = new List<CleanupItem>();
        await foreach (CleanupItem item in scanner.ScanAsync(new ScanRequest { TargetRoots = new[] { targetRoot } }, progress))
        {
            items.Add(item);
        }

        Assert.Equal(pairCount, items.Count);
        Assert.All(items, group => Assert.Equal(2, group.Children.Count));

        int stage3Reports = reports.Count(r => r.StatusText.StartsWith("Stage 3/3:", StringComparison.Ordinal));
        Assert.InRange(stage3Reports, 1, (pairCount * 2) - 1);
        Assert.True(stage3Reports <= 25, $"Expected Stage 3 reports to be throttled far below 120, saw {stage3Reports}.");

        Assert.NotEmpty(reports);
        Assert.Equal(100, reports[^1].PercentComplete);
        Assert.Contains("Duplicate scan complete", reports[^1].StatusText, StringComparison.Ordinal);
    }

    private sealed class RecordingProgress<T> : IProgress<T>
    {
        private readonly Action<T> _onReport;
        private readonly object _gate = new();

        public RecordingProgress(Action<T> onReport) => _onReport = onReport;

        public void Report(T value)
        {
            lock (_gate)
            {
                _onReport(value);
            }
        }
    }
}
