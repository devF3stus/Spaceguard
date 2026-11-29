using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SpaceGuard.Core.Abstractions;
using SpaceGuard.Core.Models;

namespace SpaceGuard.Core.Engine;

/// <summary>Scans a curated set of temporary/cache locations and deletes only the reviewed files.</summary>
public sealed class CleanupEngine : ICleanupEngine
{
    private sealed record TargetSpec(string Category, string Name, string Path, bool DefaultSelected, bool RequiresAdmin, string? Pattern = null);

    private readonly ISystemOperations _system;
    private readonly ILoggerService _logger;

    public CleanupEngine(ISystemOperations system, ILoggerService logger)
    {
        _system = system;
        _logger = logger;
    }

    public Task<CleanupScanResult> ScanAsync(IProgress<string>? progress = null, CancellationToken cancellationToken = default) =>
        Task.Run(() => Scan(progress, cancellationToken), cancellationToken);

    private CleanupScanResult Scan(IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var targets = new List<CleanupTarget>();
        foreach (var spec in GetTargetSpecs())
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report($"Checking {spec.Name}...");
            if (!_system.DirectoryExists(spec.Path)) continue;

            var files = _system.GetFilesRecursively(spec.Path, cancellationToken)
                .Where(file => IsContained(spec.Path, file.Path))
                .Where(file => spec.Pattern == null || FileMatches(file.Path, spec.Pattern))
                .ToArray();
            if (files.Length == 0) continue;

            targets.Add(new CleanupTarget
            {
                Id = MakeId(spec.Category, spec.Path),
                Category = spec.Category,
                DisplayName = spec.Name,
                Path = spec.Path,
                SizeBytes = files.Sum(file => Math.Max(0, file.SizeBytes)),
                FileCount = files.Length,
                IsSelectedByDefault = spec.DefaultSelected,
                RequiresAdministrator = spec.RequiresAdmin,
                Files = files.Select(file => file.Path).ToArray()
            });
        }

        long recycleBinSize = _system.GetRecycleBinSize();
        if (recycleBinSize > 0)
        {
            targets.Add(new CleanupTarget
            {
                Id = "recycle-bin",
                Category = "Recycle Bin",
                DisplayName = "Recycle Bin contents",
                Path = "All drives",
                SizeBytes = recycleBinSize,
                IsSelectedByDefault = false,
                IsIrreversible = true,
                Kind = CleanupKind.EmptyRecycleBin
            });
        }

        return new CleanupScanResult
        {
            Targets = targets,
            TotalBytes = targets.Sum(target => target.SizeBytes),
            TotalFiles = targets.Sum(target => target.FileCount)
        };
    }

    public Task<CleanupExecutionResult> CleanAsync(IEnumerable<CleanupTarget> requestedTargets, bool dryRun, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        var targets = requestedTargets?.ToArray() ?? throw new ArgumentNullException(nameof(requestedTargets));
        return Task.Run(() => Clean(targets, dryRun, progress, cancellationToken), cancellationToken);
    }

    private CleanupExecutionResult Clean(CleanupTarget[] targets, bool dryRun, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        int succeeded = 0;
        int failed = 0;
        long bytesScheduled = 0;
        int total = Math.Max(1, targets.Sum(target => target.Kind == CleanupKind.EmptyRecycleBin ? 1 : target.Files.Count));
        int completed = 0;

        foreach (var target in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (target.Kind == CleanupKind.EmptyRecycleBin)
            {
                if (!string.Equals(target.Id, "recycle-bin", StringComparison.Ordinal) || !string.Equals(target.Path, "All drives", StringComparison.Ordinal))
                {
                    _logger.LogWarning("Skipped an unrecognized Recycle Bin cleanup request.");
                    failed++;
                    continue;
                }
                progress?.Report("Emptying the Recycle Bin...");
                bool ok = dryRun || _system.EmptyRecycleBin();
                if (dryRun)
                    _logger.LogAudit("CleanupDryRun", "Recycle Bin", "Simulated", $"Would free about {target.SizeBytes} bytes");
                else if (!ok)
                    _logger.LogWarning("Windows could not empty the Recycle Bin.");
                if (ok) { succeeded++; bytesScheduled += target.SizeBytes; }
                else failed++;
                continue;
            }

            var spec = GetTargetSpecs().FirstOrDefault(candidate =>
                string.Equals(MakeId(candidate.Category, candidate.Path), target.Id, StringComparison.Ordinal) &&
                string.Equals(Path.GetFullPath(candidate.Path), Path.GetFullPath(target.Path), StringComparison.OrdinalIgnoreCase));
            if (spec == null)
            {
                _logger.LogWarning($"Skipped cleanup target with an unrecognized location: {target.Path}");
                failed += target.Files.Count;
                continue;
            }

            if (spec.RequiresAdmin && !_system.IsRunningAsAdministrator())
            {
                failed += target.Files.Count;
                _logger.LogWarning($"Skipped {spec.Name}; administrator rights are required.");
                continue;
            }

            var targetFiles = target.Files.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in _system.GetFilesRecursively(spec.Path, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!targetFiles.Contains(entry.Path) || !IsContained(spec.Path, entry.Path)) continue;
                progress?.Report($"Cleaning {spec.Name}: {entry.Path}");
                bool ok;
                if (dryRun)
                {
                    ok = true;
                    _logger.LogAudit("CleanupDryRun", entry.Path, "Simulated", $"Would delete {entry.SizeBytes} bytes");
                }
                else
                {
                    ok = _system.DeleteFileForCleanup(entry.Path);
                }

                if (ok) { succeeded++; bytesScheduled += entry.SizeBytes; }
                else failed++;
                completed++;
                progress?.Report($"Processed {completed} of {total} files...");
            }

            // Paths that disappeared since the review are simply absent from the fresh enumeration.
        }

        return new CleanupExecutionResult { Succeeded = succeeded, Failed = failed, BytesScheduled = bytesScheduled };
    }

    private IEnumerable<TargetSpec> GetTargetSpecs()
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

        var specs = new List<TargetSpec>();
        void Add(string category, string name, string? path, bool selected, bool admin, string? pattern = null)
        {
            if (!string.IsNullOrWhiteSpace(path)) specs.Add(new TargetSpec(category, name, Path.GetFullPath(path), selected, admin, pattern));
        }

        Add("Temporary files", "Your temporary files", Path.GetTempPath(), true, false);
        Add("Temporary files", "Windows temporary files", Path.Combine(windows, "Temp"), false, true);
        Add("Windows maintenance", "Windows Update download cache", Path.Combine(windows, "SoftwareDistribution", "Download"), false, true);
        Add("Windows maintenance", "Windows error reports (system archive)", Path.Combine(programData, "Microsoft", "Windows", "WER", "ReportArchive"), false, true);
        Add("Windows maintenance", "Windows error reports (system queue)", Path.Combine(programData, "Microsoft", "Windows", "WER", "ReportQueue"), false, true);
        Add("Windows maintenance", "Delivery Optimization cache", Path.Combine(programData, "Microsoft", "Windows", "DeliveryOptimization", "Cache"), false, true);
        Add("Windows maintenance", "Your error reports (archive)", Path.Combine(local, "Microsoft", "Windows", "WER", "ReportArchive"), true, false);
        Add("Windows maintenance", "Your error reports (queue)", Path.Combine(local, "Microsoft", "Windows", "WER", "ReportQueue"), true, false);
        Add("Windows maintenance", "Thumbnail cache", Path.Combine(local, "Microsoft", "Windows", "Explorer"), true, false, "thumbcache_*.db");

        AddChromiumCaches(specs, "Google Chrome", Path.Combine(local, "Google", "Chrome", "User Data"));
        AddChromiumCaches(specs, "Microsoft Edge", Path.Combine(local, "Microsoft", "Edge", "User Data"));
        string firefoxProfiles = Path.Combine(roaming, "Mozilla", "Firefox", "Profiles");
        if (Directory.Exists(firefoxProfiles))
        {
            foreach (string profile in SafeSubdirectories(firefoxProfiles))
                Add("Browser caches", $"Firefox cache ({Path.GetFileName(profile)})", Path.Combine(profile, "cache2"), true, false);
        }
        return specs;
    }

    private static void AddChromiumCaches(List<TargetSpec> specs, string browser, string userData)
    {
        if (!Directory.Exists(userData)) return;
        foreach (string profile in SafeSubdirectories(userData))
        {
            foreach (string cache in new[] { "Cache", "Code Cache", "GPUCache" })
            {
                string path = Path.Combine(profile, cache);
                if (Directory.Exists(path))
                    specs.Add(new TargetSpec("Browser caches", $"{browser} cache ({Path.GetFileName(profile)} / {cache})", Path.GetFullPath(path), true, false));
            }
        }
    }

    private static IEnumerable<string> SafeSubdirectories(string path)
    {
        try
        {
            return Directory.EnumerateDirectories(path)
                .Where(dir => (File.GetAttributes(dir) & FileAttributes.ReparsePoint) == 0)
                .ToArray();
        }
        catch { return Array.Empty<string>(); }
    }

    private static bool FileMatches(string path, string pattern)
    {
        string fileName = Path.GetFileName(path);
        int wildcard = pattern.IndexOf('*');
        return wildcard < 0
            ? string.Equals(fileName, pattern, StringComparison.OrdinalIgnoreCase)
            : fileName.StartsWith(pattern[..wildcard], StringComparison.OrdinalIgnoreCase) &&
              fileName.EndsWith(pattern[(wildcard + 1)..], StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsContained(string root, string candidate)
    {
        try
        {
            string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string fullCandidate = Path.GetFullPath(candidate);
            string relative = Path.GetRelativePath(fullRoot, fullCandidate);
            return !Path.IsPathRooted(relative) && relative != "." &&
                   relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
                   !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
        }
        catch { return false; }
    }

    private static string MakeId(string category, string path)
    {
        byte[] bytes = SHA256.HashData(Encoding.UTF8.GetBytes(category + "\n" + Path.GetFullPath(path).ToUpperInvariant()));
        return Convert.ToHexString(bytes.AsSpan(0, 8));
    }
}
