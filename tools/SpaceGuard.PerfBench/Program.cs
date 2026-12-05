using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using SpaceGuard.Core.Scanning;

namespace SpaceGuard.PerfBench;

public static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static async Task<int> Main(string[] args)
    {
        string? scenario = GetArg(args, "--scenario");
        string? fixtureDir = GetArg(args, "--fixture");
        string? outPath = GetArg(args, "--out");
        string? goldenPath = GetArg(args, "--golden");
        string? verifyGoldenPath = GetArg(args, "--verify-golden");
        string? compareBaselinePath = GetArg(args, "--compare-json");
        string phase = GetArg(args, "--phase") ?? "baseline";
        bool runAll = args.Any(a => a.Equals("--run-all", StringComparison.OrdinalIgnoreCase));

        FixtureLayout fixture = FixtureBuilder.EnsureFixture(fixtureDir);

        if (!string.IsNullOrWhiteSpace(scenario))
        {
            ScenarioMetrics metrics = Scenarios.RunScenario(scenario, fixture);
            Console.WriteLine("METRICS_JSON:" + JsonSerializer.Serialize(metrics));
            return 0;
        }

        if (!string.IsNullOrWhiteSpace(verifyGoldenPath) && !runAll)
        {
            return await VerifyGoldenAsync(fixture, verifyGoldenPath);
        }

        if (!runAll)
        {
            Console.WriteLine("Usage:");
            Console.WriteLine("  SpaceGuard.PerfBench --run-all --phase <name> --out <report.md> [--golden <golden.json>] [--verify-golden <golden.json>] [--compare-json <baseline.json>]");
            Console.WriteLine("  SpaceGuard.PerfBench --scenario <name> [--fixture <path>]");
            Console.WriteLine("  SpaceGuard.PerfBench --verify-golden <golden.json>");
            return 1;
        }

        string exePath = Environment.ProcessPath
            ?? Process.GetCurrentProcess().MainModule?.FileName
            ?? throw new InvalidOperationException("Cannot locate current executable path.");

        var allMetrics = new List<ScenarioMetrics>();
        foreach (string name in Scenarios.AllScenarioNames)
        {
            Console.WriteLine($"[PerfBench] Running scenario '{name}' in isolated process...");
            ScenarioMetrics metrics = RunChildScenario(exePath, name, fixture.Root);
            allMetrics.Add(metrics);
            Console.WriteLine($"  -> {metrics.ElapsedMs:F1} ms | PeakRAM={StorageMetrics.FormatBytes(metrics.PeakWorkingSetBytes)} | AvgCPU={metrics.AvgCpuPercent:F1}% | Gen0/1/2={metrics.Gen0}/{metrics.Gen1}/{metrics.Gen2}");
        }

        Console.WriteLine("[PerfBench] Running direct hotspot micro-profiles...");
        string hotspotNotes = Scenarios.RunHotspotProfiles(fixture);

        GoldenSnapshot capturedGolden = await GoldenSnapshot.CaptureAsync(fixture);
        if (!string.IsNullOrWhiteSpace(goldenPath))
        {
            capturedGolden.Save(goldenPath);
            Console.WriteLine($"[PerfBench] Saved golden snapshot to {goldenPath}");
        }

        string? goldenVerifySummary = null;
        if (!string.IsNullOrWhiteSpace(verifyGoldenPath))
        {
            GoldenSnapshot expected = GoldenSnapshot.Load(verifyGoldenPath);
            IReadOnlyList<string> diffs = GoldenSnapshot.Compare(expected, capturedGolden);
            if (diffs.Count > 0)
            {
                Console.Error.WriteLine("[PerfBench] GOLDEN EQUALITY CHECK FAILED:");
                foreach (string d in diffs)
                    Console.Error.WriteLine("  - " + d);
                return 2;
            }
            goldenVerifySummary = $"PASSED (`0` diffs against `{verifyGoldenPath}`: {capturedGolden.DeveloperItems.Count} dev items, {capturedGolden.DuplicateGroups.Count} duplicate groups, {capturedGolden.DriveBreakdownCategories.Sum(c => c.FileCount)} categorized files, {capturedGolden.StorageItems.Count} storage entries).";
            Console.WriteLine("[PerfBench] Golden equality check PASSED.");
        }

        Dictionary<string, ScenarioMetrics>? baselineMap = null;
        if (!string.IsNullOrWhiteSpace(compareBaselinePath) && File.Exists(compareBaselinePath))
        {
            var prevList = JsonSerializer.Deserialize<List<ScenarioMetrics>>(File.ReadAllText(compareBaselinePath));
            if (prevList != null)
                baselineMap = prevList.ToDictionary(m => m.Scenario, StringComparer.OrdinalIgnoreCase);
        }

        string markdown = BuildMarkdownReport(phase, fixture, allMetrics, hotspotNotes, goldenVerifySummary, baselineMap);
        if (!string.IsNullOrWhiteSpace(outPath))
        {
            string fullOut = Path.GetFullPath(outPath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullOut)!);
            File.WriteAllText(fullOut, markdown, Encoding.UTF8);

            string jsonOut = Path.ChangeExtension(fullOut, ".json");
            File.WriteAllText(jsonOut, JsonSerializer.Serialize(allMetrics, JsonOptions), Encoding.UTF8);
            Console.WriteLine($"[PerfBench] Wrote report to {fullOut} and raw metrics to {jsonOut}");
        }
        else
        {
            Console.WriteLine(markdown);
        }

        return 0;
    }

    private static async Task<int> VerifyGoldenAsync(FixtureLayout fixture, string verifyGoldenPath)
    {
        GoldenSnapshot expected = GoldenSnapshot.Load(verifyGoldenPath);
        GoldenSnapshot actual = await GoldenSnapshot.CaptureAsync(fixture);
        IReadOnlyList<string> diffs = GoldenSnapshot.Compare(expected, actual);
        if (diffs.Count == 0)
        {
            Console.WriteLine($"[PerfBench] Golden equality check PASSED against {verifyGoldenPath}");
            return 0;
        }

        Console.Error.WriteLine("[PerfBench] Golden equality check FAILED:");
        foreach (string diff in diffs)
            Console.Error.WriteLine("  - " + diff);
        return 2;
    }

    private static ScenarioMetrics RunChildScenario(string exePath, string scenarioName, string fixtureRoot)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("--scenario");
        psi.ArgumentList.Add(scenarioName);
        psi.ArgumentList.Add("--fixture");
        psi.ArgumentList.Add(fixtureRoot);

        using Process proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start child process for {scenarioName}");
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();

        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"Scenario '{scenarioName}' failed with exit code {proc.ExitCode}.\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");

        string? jsonLine = stdout
            .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(l => l.StartsWith("METRICS_JSON:", StringComparison.Ordinal));

        if (jsonLine == null)
            throw new InvalidOperationException($"Scenario '{scenarioName}' did not emit METRICS_JSON.\nSTDOUT:\n{stdout}");

        return JsonSerializer.Deserialize<ScenarioMetrics>(jsonLine["METRICS_JSON:".Length..])
               ?? throw new InvalidOperationException($"Could not deserialize metrics for {scenarioName}.");
    }

    private static string BuildMarkdownReport(
        string phase,
        FixtureLayout fixture,
        IReadOnlyList<ScenarioMetrics> metrics,
        string hotspotNotes,
        string? goldenVerifySummary,
        Dictionary<string, ScenarioMetrics>? baselineMap)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# SpaceGuard Performance Report — `{phase}`");
        sb.AppendLine();
        sb.AppendLine($"- **Generated (UTC):** {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"- **Fixture root:** `{fixture.Root}`");
        sb.AppendLine($"- **How to repeat:** `tools\\SpaceGuard.PerfBench\\bin\\Release\\net8.0-windows\\SpaceGuard.PerfBench.exe --run-all --phase {phase} --out docs\\perf\\{phase}.md`");
        if (!string.IsNullOrWhiteSpace(goldenVerifySummary))
            sb.AppendLine($"- **Result equality vs golden:** {goldenVerifySummary}");
        sb.AppendLine();

        sb.AppendLine("## Scenario Measurements");
        sb.AppendLine();

        if (baselineMap == null)
        {
            sb.AppendLine("| Scenario | Wall Time | Peak RAM | Avg CPU % | Core Busy % | Gen0 / Gen1 / Gen2 | Allocated | GC Pause | Peak Threads | Notes |");
            sb.AppendLine("| :--- | ---: | ---: | ---: | ---: | :---: | ---: | ---: | ---: | :--- |");
            foreach (ScenarioMetrics m in metrics)
            {
                sb.AppendLine(
                    $"| `{m.Scenario}` | {FormatMs(m.ElapsedMs)} | {StorageMetrics.FormatBytes(m.PeakWorkingSetBytes)} | " +
                    $"{m.AvgCpuPercent:F1}% | {m.CoreBusyPercent:F1}% | {m.Gen0} / {m.Gen1} / {m.Gen2} | " +
                    $"{StorageMetrics.FormatBytes(m.AllocatedBytes)} | {m.GcPauseMs:F1} ms | {m.PeakThreads} | {m.Notes} |");
            }
        }
        else
        {
            sb.AppendLine("| Scenario | Baseline Time | Current Time | Delta Time | Baseline RAM | Current RAM | Baseline Alloc | Current Alloc | Notes |");
            sb.AppendLine("| :--- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | :--- |");
            foreach (ScenarioMetrics m in metrics)
            {
                if (baselineMap.TryGetValue(m.Scenario, out ScenarioMetrics? b))
                {
                    double pct = b.ElapsedMs > 0 ? (m.ElapsedMs - b.ElapsedMs) / b.ElapsedMs * 100.0 : 0;
                    sb.AppendLine(
                        $"| `{m.Scenario}` | {FormatMs(b.ElapsedMs)} | {FormatMs(m.ElapsedMs)} | {pct:+0.0;-0.0;0.0}% | " +
                        $"{StorageMetrics.FormatBytes(b.PeakWorkingSetBytes)} | {StorageMetrics.FormatBytes(m.PeakWorkingSetBytes)} | " +
                        $"{StorageMetrics.FormatBytes(b.AllocatedBytes)} | {StorageMetrics.FormatBytes(m.AllocatedBytes)} | {m.Notes} |");
                }
                else
                {
                    sb.AppendLine($"| `{m.Scenario}` | — | {FormatMs(m.ElapsedMs)} | — | — | {StorageMetrics.FormatBytes(m.PeakWorkingSetBytes)} | — | {StorageMetrics.FormatBytes(m.AllocatedBytes)} | {m.Notes} |");
                }
            }
        }

        sb.AppendLine();
        ScenarioMetrics? ui = metrics.FirstOrDefault(m => m.Scenario == "ui-streaming-stall");
        if (ui != null)
        {
            sb.AppendLine("## UI Streaming Stall Probe (`ui-streaming-stall`)");
            sb.AppendLine();
            sb.AppendLine($"- **Items streamed:** {ui.ItemsOrFiles:N0}");
            sb.AppendLine($"- **Max UI stall:** `{ui.UiMaxStallMs:F2} ms`");
            sb.AppendLine($"- **Total UI stall (>16.7ms budget):** `{ui.UiTotalStallMs:F2} ms`");
            sb.AppendLine($"- **P95 / P99 UI probe latency:** `{ui.UiP95LatencyMs:F2} ms` / `{ui.UiP99LatencyMs:F2} ms`");
            sb.AppendLine($"- **Hitches > 50 ms:** `{ui.UiHitchCountOver50Ms}`");
            sb.AppendLine($"- **`VisibleRows.CollectionChanged` events:** `{ui.CollectionChangedCount:N0}`");
            sb.AppendLine();
        }

        ScenarioMetrics? rb = metrics.FirstOrDefault(m => m.Scenario == "recycle-bin-batch");
        if (rb != null)
        {
            sb.AppendLine("## Recycle Bin Batch (`recycle-bin-batch`)");
            sb.AppendLine();
            sb.AppendLine($"- **Files recycled:** `{rb.RecycleCount}`");
            sb.AppendLine($"- **Total time:** `{FormatMs(rb.ElapsedMs)}` (`{rb.RecycleMsPerFile:F2} ms/file`)");
            sb.AppendLine($"- **Progress callbacks:** `{rb.ProgressReportCount:N0}`");
            sb.AppendLine($"- **Allocated / Gen0-1-2:** `{StorageMetrics.FormatBytes(rb.AllocatedBytes)}` / `{rb.Gen0}/{rb.Gen1}/{rb.Gen2}`");
            sb.AppendLine();
        }

        sb.AppendLine(hotspotNotes);
        return sb.ToString();
    }

    private static string FormatMs(double ms) =>
        ms >= 1000.0 ? $"{(ms / 1000.0).ToString("F2", CultureInfo.InvariantCulture)} s" : $"{ms.ToString("F1", CultureInfo.InvariantCulture)} ms";

    private static string? GetArg(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }
}
