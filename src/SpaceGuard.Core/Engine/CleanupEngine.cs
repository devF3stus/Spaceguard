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
    private sealed record TargetSpec(
        string Category,
        string Name,
        string Path,
        bool DefaultSelected,
        bool RequiresAdmin,
        string? Pattern = null,
        bool IsRisky = false,
        string ReviewNotice = "",
        bool RemoveEmptyDirectories = false,
        string[]? FileExtensions = null,
        DateTime? OlderThanUtc = null,
        bool IndividualFiles = false);

    private readonly ISystemOperations _system;
    private readonly ILoggerService _logger;
    private readonly object _scanLock = new();
    private Dictionary<string, CleanupTarget> _lastScannedTargets = new(StringComparer.Ordinal);

    public CleanupEngine(ISystemOperations system, ILoggerService logger)
    {
        _system = system;
        _logger = logger;
    }

    public Task<CleanupScanResult> ScanAsync(IProgress<string>? progress = null, CancellationToken cancellationToken = default) =>
        Task.Run(() => Scan(progress, false, cancellationToken), cancellationToken);

    public Task<CleanupScanResult> ScanDeepAsync(IProgress<string>? progress = null, CancellationToken cancellationToken = default) =>
        Task.Run(() => Scan(progress, true, cancellationToken), cancellationToken);

    private CleanupScanResult Scan(IProgress<string>? progress, bool deep, CancellationToken cancellationToken)
    {
        var targets = new List<CleanupTarget>();
        foreach (var spec in GetTargetSpecs(deep, progress, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report($"Checking {spec.Name}...");
            if (!_system.DirectoryExists(spec.Path)) continue;

            var files = _system.GetFilesRecursively(spec.Path, cancellationToken, progress)
                .Where(file => IsContained(spec.Path, file.Path))
                .Where(file => spec.Pattern == null || FileMatches(file.Path, spec.Pattern))
                .Where(file => spec.FileExtensions == null || spec.FileExtensions.Contains(Path.GetExtension(file.Path), StringComparer.OrdinalIgnoreCase))
                .Where(file => spec.OlderThanUtc == null || file.LastWriteTimeUtc < spec.OlderThanUtc.Value)
                .ToArray();
            if (files.Length == 0) continue;

            if (spec.IndividualFiles)
            {
                foreach (var file in files)
                {
                    targets.Add(new CleanupTarget
                    {
                        Id = MakeId(spec.Category, file.Path),
                        Category = spec.Category,
                        DisplayName = Path.GetFileName(file.Path),
                        Path = file.Path,
                        SizeBytes = Math.Max(0, file.SizeBytes),
                        FileCount = 1,
                        IsSelectedByDefault = spec.DefaultSelected,
                        RequiresAdministrator = spec.RequiresAdmin,
                        IsIrreversible = false,
                        IsRisky = spec.IsRisky,
                        ReviewNotice = $"{spec.ReviewNotice} Downloaded {file.LastWriteTimeUtc.ToLocalTime():d}; older than the configured 30-day threshold.",
                        Kind = CleanupKind.DeleteSingleFile,
                        Files = new[] { file.Path }
                    });
                }
                continue;
            }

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
                IsIrreversible = false,
                IsRisky = spec.IsRisky,
                RemoveEmptyDirectories = spec.RemoveEmptyDirectories,
                ReviewNotice = spec.ReviewNotice,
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

        var result = new CleanupScanResult
        {
            Targets = targets,
            TotalBytes = targets.Sum(target => target.SizeBytes),
            TotalFiles = targets.Sum(target => target.FileCount)
        };
        lock (_scanLock)
            _lastScannedTargets = result.Targets.ToDictionary(target => target.Id, StringComparer.Ordinal);
        return result;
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
        Dictionary<string, CleanupTarget> reviewedTargets;
        lock (_scanLock) reviewedTargets = new Dictionary<string, CleanupTarget>(_lastScannedTargets, StringComparer.Ordinal);

        foreach (var target in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!reviewedTargets.TryGetValue(target.Id, out var reviewed) ||
                !string.Equals(reviewed.Path, target.Path, StringComparison.OrdinalIgnoreCase) || reviewed.Kind != target.Kind)
            {
                _logger.LogWarning($"Skipped cleanup target that was not part of the latest scan: {target.Path}");
                failed++;
                continue;
            }
            if (reviewed.Kind == CleanupKind.EmptyRecycleBin)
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

            if (reviewed.Kind == CleanupKind.DeleteSingleFile)
            {
                progress?.Report($"Cleaning reviewed installer: {reviewed.Path}");
                bool ok = dryRun || (_system.FileExists(reviewed.Path) && _system.DeleteFileForCleanup(reviewed.Path));
                if (dryRun)
                    _logger.LogAudit("CleanupDryRun", reviewed.Path, "Simulated", $"Would delete {reviewed.SizeBytes} bytes");
                if (ok) { succeeded++; bytesScheduled += reviewed.SizeBytes; }
                else failed++;
                completed++;
                continue;
            }

            if (reviewed.RequiresAdministrator && !_system.IsRunningAsAdministrator())
            {
                failed += reviewed.FileCount;
                _logger.LogWarning($"Skipped {reviewed.DisplayName}; administrator rights are required.");
                continue;
            }

            var targetFiles = reviewed.Files.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in _system.GetFilesRecursively(reviewed.Path, cancellationToken, progress))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!targetFiles.Contains(entry.Path) || !IsContained(reviewed.Path, entry.Path)) continue;
                progress?.Report($"Cleaning {reviewed.DisplayName}: {entry.Path}");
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

            if (reviewed.RemoveEmptyDirectories && !dryRun)
                _system.RemoveEmptyDirectories(reviewed.Path, cancellationToken, progress);
        }

        return new CleanupExecutionResult { Succeeded = succeeded, Failed = failed, BytesScheduled = bytesScheduled };
    }

    private IEnumerable<TargetSpec> GetTargetSpecs(bool deep, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

        var specs = new List<TargetSpec>();
        void Add(string category, string name, string? path, bool selected, bool admin, string? pattern = null, bool risky = false, string notice = "", bool removeEmptyDirectories = false, string[]? extensions = null, DateTime? olderThanUtc = null, bool individualFiles = false)
        {
            if (!string.IsNullOrWhiteSpace(path)) specs.Add(new TargetSpec(category, name, Path.GetFullPath(path), selected, admin, pattern, risky, notice, removeEmptyDirectories, extensions, olderThanUtc, individualFiles));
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

        if (deep)
        {
            Add("Package manager caches", "npm package cache", Path.Combine(local, "npm-cache"), true, false, risky: true, notice: "Can be downloaded again; the next install may take longer.");
            Add("Package manager caches", "npm package cache", Path.Combine(roaming, "npm-cache"), true, false, risky: true, notice: "Can be downloaded again; the next install may take longer.");
            Add("Package manager caches", "pnpm package store", Path.Combine(local, "pnpm", "store"), true, false, risky: true, notice: "Can be rebuilt or downloaded again; package installs may take longer.");
            Add("Package manager caches", "pnpm package store", Path.Combine(local, "pnpm-store"), true, false, risky: true, notice: "Can be rebuilt or downloaded again; package installs may take longer.");
            Add("Package manager caches", "pnpm package store", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".pnpm-store"), true, false, risky: true, notice: "Can be rebuilt or downloaded again; package installs may take longer.");
            Add("Package manager caches", "Yarn package cache", Path.Combine(local, "Yarn", "Cache"), true, false, risky: true, notice: "Packages can be downloaded again; installs may take longer.");
            Add("Package manager caches", "Yarn package cache", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "yarn"), true, false, risky: true, notice: "Packages can be downloaded again; installs may take longer.");
            Add("Package manager caches", "NuGet package cache", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages"), true, false, risky: true, notice: "Packages will be restored again by a later build.");
            Add("Package manager caches", "NuGet HTTP cache", Path.Combine(local, "NuGet", "v3-cache"), true, false, risky: true, notice: "Packages can be downloaded again; restores may take longer.");
            Add("Package manager caches", "NuGet plugin cache", Path.Combine(local, "NuGet", "plugins-cache"), true, false, risky: true, notice: "Packages can be downloaded again; restores may take longer.");
            Add("Package manager caches", "Python pip cache", Path.Combine(local, "pip", "Cache"), true, false, risky: true, notice: "Packages can be downloaded again; installs may take longer.");
            Add("Package manager caches", "Python pip cache", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "pip"), true, false, risky: true, notice: "Packages can be downloaded again; installs may take longer.");

            string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            Add("Old installers", "Installers in Downloads older than 30 days", downloads, false, false, risky: true,
                notice: "Downloaded installers may be personal files. Review before deleting.", extensions: new[] { ".exe", ".msi" }, olderThanUtc: DateTime.UtcNow.AddDays(-30), individualFiles: true);

            string systemDriveRoot = Path.GetPathRoot(windows) ?? string.Empty;
            Add("Previous Windows installation", "Windows.old", Path.Combine(systemDriveRoot, "Windows.old"), false, true, risky: true,
                notice: "Deletes the previous Windows installation and removes the option to roll back.", removeEmptyDirectories: true);

            foreach (string root in GetDeepSearchRoots())
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report($"Searching {root} for project dependency folders...");
                foreach (string nodeModules in _system.FindDirectoriesNamed(root, "node_modules", progress, cancellationToken))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    specs.Add(new TargetSpec("Project dependencies", "node_modules", Path.GetFullPath(nodeModules), false, false,
                        IsRisky: true,
                        ReviewNotice: "Project dependencies. Reopening this project may require reinstalling packages.",
                        RemoveEmptyDirectories: true));
                }
            }
        }
        return specs;
    }

    private static IEnumerable<string> GetDeepSearchRoots()
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Path.Combine(profile, "Downloads"),
            Path.Combine(profile, "source"), Path.Combine(profile, "src"), Path.Combine(profile, "repos"),
            Path.Combine(profile, "projects"), Path.Combine(profile, "code"), Path.Combine(profile, "dev"),
            Path.Combine(profile, "workspace"), Path.Combine(profile, "workspaces")
        };
        return roots.Where(Directory.Exists)
            .Select(Path.GetFullPath)
            .Where(root => !IsCloudSyncLocation(root, profile))
            .Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsCloudSyncLocation(string path, string profile)
    {
        var syncRoots = new List<string>();
        foreach (string variable in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial", "Dropbox", "GoogleDrive" })
        {
            string? value = Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(value)) syncRoots.Add(value);
        }
        try
        {
            syncRoots.AddRange(Directory.EnumerateDirectories(profile)
                .Where(directory => new[] { "OneDrive", "Dropbox", "Google Drive" }
                    .Any(name => Path.GetFileName(directory).StartsWith(name, StringComparison.OrdinalIgnoreCase))));
        }
        catch { }
        string fullPath = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return syncRoots.Where(Directory.Exists).Any(root =>
        {
            string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(fullPath, fullRoot, StringComparison.OrdinalIgnoreCase) || IsContained(fullRoot, fullPath);
        });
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
