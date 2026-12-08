using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using SpaceGuard.Core.Abstractions;
using SpaceGuard.Core.Safety;

namespace SpaceGuard.Core.Scanning;

public sealed class DeveloperScannerOptions
{
    public IReadOnlyList<string>? SearchRoots { get; init; }
    public string WindowsDirectory { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    public string UserProfileDirectory { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public string LocalAppDataDirectory { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    public string RoamingAppDataDirectory { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    public string ProgramDataDirectory { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
    public string? CacheFilePath { get; init; }
    public bool IncludeDefaultGlobalCaches { get; init; } = true;
    public int MaxParallelism { get; init; } = Math.Clamp(Environment.ProcessorCount, 2, 6);
}

/// <summary>
/// Flagship Developer cleanup scanner:
/// - Discovers software projects via marker files, grouping regenerable artifacts per project
/// - Emits lockfile signals and last-touched age
/// - Never descends into artifact folders (node_modules, .next, target, etc.)
/// - Prunes Windows / Program Files / AppData\Local\Microsoft / cloud sync trees
/// - Runs bounded-parallel discovery and lazy background sizing with incremental mtime caching
/// </summary>
public sealed class DeveloperScanner : IScanner
{
    private sealed record DiscoveredProject(
        string Name,
        string Path,
        string ProjectKind,
        bool? HasLockfile,
        string? LockfileName,
        string ReinstallHint,
        DateTime LastTouchedUtc,
        IReadOnlyList<string> ArtifactDirectories);

    private sealed record GlobalCacheSpec(string Name, string Path);

    private readonly TierClassifier _classifier;
    private readonly ILoggerService _logger;
    private readonly DeveloperScannerOptions _options;
    private readonly DeveloperScanCache _cache;
    private readonly ScanScheduler _scheduler;

    public DeveloperScanner(
        TierClassifier classifier,
        ILoggerService logger,
        DeveloperScannerOptions? options = null,
        ScanScheduler? scheduler = null)
    {
        _classifier = classifier ?? throw new ArgumentNullException(nameof(classifier));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _options = options ?? new DeveloperScannerOptions();
        _cache = new DeveloperScanCache(_options.CacheFilePath);
        _scheduler = scheduler ?? ScanScheduler.Default;
    }

    public string Id => "developer";
    public string Name => "Developer cleanup";
    public string Subtitle => "Deep scan · Projects grouped with node_modules & build outputs, global package caches & Windows.old";
    public string Description => "Discover developer projects and their regenerable dependency/build folders, plus global package manager caches and Windows.old.";
    public string EstimatedDuration => "~15–45 sec";
    public ScanRiskBadge RiskBadge => ScanRiskBadge.Medium;
    public bool ShowWindowsSafetyBanner => true;
    public bool RequiresRootSelection => false;

    public async IAsyncEnumerable<CleanupItem> ScanAsync(
        ScanRequest request,
        IProgress<ScanProgress>? progress = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!request.ForceRefresh)
            _cache.Load();

        var outputChannel = Channel.CreateUnbounded<CleanupItem>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        int foldersChecked = 0;
        int projectsFound = 0;
        int itemsFound = 0;
        long bytesFound = 0;

        void ReportProgress(string status)
        {
            progress?.Report(new ScanProgress
            {
                StatusText = status,
                FoldersChecked = Volatile.Read(ref foldersChecked),
                ProjectsFound = Volatile.Read(ref projectsFound),
                ItemsFound = Volatile.Read(ref itemsFound),
                BytesFound = Volatile.Read(ref bytesFound)
            });
        }

        using IDisposable userScope = _scheduler.BeginUserScanScope();

        Task producerTask = Task.Run(async () =>
        {
            try
            {
                var projectChannel = Channel.CreateUnbounded<DiscoveredProject>(new UnboundedChannelOptions
                {
                    SingleReader = false,
                    SingleWriter = false
                });

                string[] searchRoots = ResolveSearchRoots(request);
                string[] prunedRoots = BuildPrunedRoots();
                string? driveHint = searchRoots.FirstOrDefault() ?? _options.UserProfileDirectory;
                int workers = Math.Max(1, _scheduler.GetConcurrencyLimit(driveHint, ScanPriority.User));

                // Stage A: Scheduler-governed project discovery across roots.
                Task discoveryTask = Task.Run(async () =>
                {
                    try
                    {
                        var parallelOptions = new ParallelOptions
                        {
                            MaxDegreeOfParallelism = workers,
                            CancellationToken = cancellationToken
                        };

                        await Parallel.ForEachAsync(searchRoots, parallelOptions, async (root, ct) =>
                        {
                            await _scheduler.RunWorkItemAsync(
                                root,
                                ScanPriority.User,
                                () => DiscoverProjectsUnderRoot(root, prunedRoots, projectChannel.Writer, ref foldersChecked, ReportProgress, ct),
                                ct).ConfigureAwait(false);
                        }).ConfigureAwait(false);
                    }
                    finally
                    {
                        projectChannel.Writer.TryComplete();
                    }
                }, cancellationToken);

                // Stage B: Scheduler-governed lazy sizing & live streaming of project cards (shares same budget).
                var sizingTasks = Enumerable.Range(0, workers).Select(_ => Task.Run(async () =>
                {
                    await foreach (DiscoveredProject project in projectChannel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                    {
                        CleanupItem? projectItem = await _scheduler.RunWorkItemAsync(
                            project.Path,
                            ScanPriority.User,
                            () => BuildProjectCleanupItem(project, request.ForceRefresh, ref foldersChecked, cancellationToken),
                            cancellationToken).ConfigureAwait(false);

                        if (projectItem == null)
                            continue;

                        int pCount = Interlocked.Increment(ref projectsFound);
                        int iCount = Interlocked.Increment(ref itemsFound);
                        Interlocked.Add(ref bytesFound, projectItem.SizeBytes);

                        await outputChannel.Writer.WriteAsync(projectItem, cancellationToken).ConfigureAwait(false);
                        ReportProgress($"Found project {project.Name} ({pCount:N0} projects · {StorageMetrics.FormatBytes(Volatile.Read(ref bytesFound))})");
                    }
                }, cancellationToken)).ToArray();

                // Global developer caches & Windows.old sharing the exact same scheduler budget.
                Task extrasTask = Task.Run(async () =>
                {
                    if (_options.IncludeDefaultGlobalCaches)
                    {
                        var globalSpecs = BuildGlobalCacheSpecs();
                        await Parallel.ForEachAsync(
                            globalSpecs,
                            new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = cancellationToken },
                            async (spec, ct) =>
                            {
                                CleanupItem? cacheItem = await _scheduler.RunWorkItemAsync(
                                    spec.Path,
                                    ScanPriority.User,
                                    () => BuildGlobalCacheItem(spec, request.ForceRefresh, ref foldersChecked, ct),
                                    ct).ConfigureAwait(false);

                                if (cacheItem == null)
                                    return;

                                Interlocked.Increment(ref itemsFound);
                                Interlocked.Add(ref bytesFound, cacheItem.SizeBytes);
                                await outputChannel.Writer.WriteAsync(cacheItem, ct).ConfigureAwait(false);
                                ReportProgress($"Checked {spec.Name}…");
                            }).ConfigureAwait(false);
                    }

                    CleanupItem? windowsOld = await _scheduler.RunWorkItemAsync(
                        _options.WindowsDirectory,
                        ScanPriority.User,
                        () => BuildWindowsOldItem(request.ForceRefresh, ref foldersChecked, cancellationToken),
                        cancellationToken).ConfigureAwait(false);
                    if (windowsOld != null)
                    {
                        Interlocked.Increment(ref itemsFound);
                        Interlocked.Add(ref bytesFound, windowsOld.SizeBytes);
                        await outputChannel.Writer.WriteAsync(windowsOld, cancellationToken).ConfigureAwait(false);
                    }

                    if (request.IncludeProtectedItems)
                    {
                        foreach (CleanupItem prot in BuildProtectedVisibilityItems())
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            Interlocked.Increment(ref itemsFound);
                            await outputChannel.Writer.WriteAsync(prot, cancellationToken).ConfigureAwait(false);
                        }
                    }
                }, cancellationToken);

                await Task.WhenAll(discoveryTask, Task.WhenAll(sizingTasks), extrasTask).ConfigureAwait(false);

                _cache.Save();
                ReportProgress($"Developer scan complete · {projectsFound:N0} projects · {StorageMetrics.FormatBytes(bytesFound)}");
                outputChannel.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                outputChannel.Writer.TryComplete(ex);
            }
        }, cancellationToken);

        await foreach (CleanupItem item in outputChannel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return item;
        }

        await producerTask.ConfigureAwait(false);
    }

    private void DiscoverProjectsUnderRoot(
        string root,
        string[] prunedRoots,
        ChannelWriter<DiscoveredProject> writer,
        ref int foldersChecked,
        Action<string> reportProgress,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(root) || IsPrunedOrCloudPath(root, prunedRoots))
            return;

        var pending = new Stack<string>();
        pending.Push(root);
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string current = pending.Pop();
            if (!seenDirs.Add(current) || IsPrunedOrCloudPath(current, prunedRoots))
                continue;

            int visited = Interlocked.Increment(ref foldersChecked);
            if (visited % 150 == 0)
                reportProgress($"Scanning {current}…");

            ProjectInspectionResult? inspection;
            try
            {
                inspection = ProjectDetector.InspectDirectory(current);
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"Skipped unreadable folder '{current}': {ex.Message}");
                continue;
            }

            if (inspection == null)
                continue;

            if (!string.IsNullOrEmpty(inspection.ProjectName) && inspection.ArtifactDirectories.Count > 0)
            {
                writer.TryWrite(new DiscoveredProject(
                    inspection.ProjectName,
                    inspection.ProjectPath,
                    inspection.ProjectKind,
                    inspection.HasLockfile,
                    inspection.LockfileName,
                    inspection.ReinstallHint,
                    inspection.LastTouchedUtc,
                    inspection.ArtifactDirectories));
            }

            // Descend into non-artifact, non-pruned subdirectories (never into node_modules/dist/.git/etc.).
            for (int i = inspection.SubdirectoriesToTraverse.Count - 1; i >= 0; i--)
            {
                string sub = inspection.SubdirectoriesToTraverse[i];
                if (!IsPrunedOrCloudPath(sub, prunedRoots))
                    pending.Push(sub);
            }
        }
    }

    private CleanupItem? BuildProjectCleanupItem(
        DiscoveredProject project,
        bool forceRefresh,
        ref int foldersChecked,
        CancellationToken cancellationToken)
    {
        var artifactItems = new List<CleanupItem>();
        long totalBytes = 0;
        int totalFiles = 0;

        foreach (string artifactDir in project.ArtifactDirectories)
        {
            cancellationToken.ThrowIfCancellationRequested();

            (long sizeBytes, int fileCount, DateTime lastModifiedUtc) = MeasureWithCache(artifactDir, forceRefresh, ref foldersChecked, cancellationToken);
            if (sizeBytes == 0 && fileCount == 0)
                continue;

            TierClassification classification = _classifier.Classify(
                artifactDir,
                new ClassificationContext(
                    IsDirectory: true,
                    IsProjectArtifact: true,
                    HasLockfile: project.HasLockfile,
                    ProjectKind: project.ProjectKind));

            artifactItems.Add(new CleanupItem
            {
                Id = CleanupItem.BuildId("Developer projects", artifactDir),
                Name = Path.GetFileName(artifactDir),
                Path = artifactDir,
                SizeBytes = sizeBytes,
                IsDirectory = true,
                Category = "Developer projects",
                Tier = classification.Tier,
                Reason = classification.Reason,
                RiskNotes = classification.RiskNotes,
                ReinstallHint = classification.ReinstallHint ?? project.ReinstallHint,
                HasLockfile = project.HasLockfile,
                Owner = project.Name,
                OwnerPath = project.Path,
                LastModifiedUtc = lastModifiedUtc,
                FileCount = fileCount
            });

            totalBytes = StorageMetrics.AddSaturated(totalBytes, sizeBytes);
            totalFiles += fileCount;
        }

        if (artifactItems.Count == 0)
            return null;

        var sortedArtifacts = artifactItems
            .OrderByDescending(a => a.SizeBytes)
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        string? projectRiskNote = project.HasLockfile == false
            ? "No lockfile detected (package-lock.json, yarn.lock, or pnpm-lock.yaml). Reinstalling may pick different versions."
            : null;

        string ageDisplay = FormatRelativeAge(project.LastTouchedUtc);
        string reason = $"{project.ProjectKind} project · {sortedArtifacts.Length:N0} artifact folder(s) · last touched {ageDisplay}. {project.ReinstallHint}";

        SafetyTier containerTier = sortedArtifacts.Any(a => a.Tier == SafetyTier.Safe) ? SafetyTier.Safe : SafetyTier.Caution;

        return new CleanupItem
        {
            Id = CleanupItem.BuildId("Developer projects", project.Path),
            Name = $"{project.Name} — {StorageMetrics.FormatBytes(totalBytes)} reclaimable",
            Path = project.Path,
            SizeBytes = totalBytes,
            IsDirectory = true,
            IsContainerOnly = true,
            Category = "Developer projects",
            Tier = containerTier,
            Reason = reason,
            RiskNotes = projectRiskNote,
            HasLockfile = project.HasLockfile,
            ReinstallHint = project.ReinstallHint,
            Owner = project.Name,
            OwnerPath = project.Path,
            LastModifiedUtc = project.LastTouchedUtc,
            FileCount = totalFiles,
            Children = sortedArtifacts
        };
    }

    private CleanupItem? BuildGlobalCacheItem(
        GlobalCacheSpec spec,
        bool forceRefresh,
        ref int foldersChecked,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(spec.Path) || !Directory.Exists(spec.Path))
            return null;

        try
        {
            if (SafeFileEnumerator.IsReparseOrPlaceholder(File.GetAttributes(spec.Path)))
                return null;
        }
        catch
        {
            return null;
        }

        (long sizeBytes, int fileCount, DateTime lastModifiedUtc) = MeasureWithCache(spec.Path, forceRefresh, ref foldersChecked, cancellationToken);
        if (sizeBytes == 0 && fileCount == 0)
            return null;

        TierClassification classification = _classifier.Classify(spec.Path, new ClassificationContext(IsDirectory: true));

        return new CleanupItem
        {
            Id = CleanupItem.BuildId("Global developer caches", spec.Path),
            Name = spec.Name,
            Path = spec.Path,
            SizeBytes = sizeBytes,
            IsDirectory = true,
            Category = "Global developer caches",
            Tier = classification.Tier,
            Reason = classification.Reason,
            RiskNotes = classification.RiskNotes,
            LastModifiedUtc = lastModifiedUtc,
            FileCount = fileCount
        };
    }

    private CleanupItem? BuildWindowsOldItem(bool forceRefresh, ref int foldersChecked, CancellationToken cancellationToken)
    {
        string? sysRoot = Path.GetPathRoot(_options.WindowsDirectory);
        if (string.IsNullOrWhiteSpace(sysRoot))
            return null;

        string windowsOld = Path.Combine(sysRoot, "Windows.old");
        if (!Directory.Exists(windowsOld))
            return null;

        (long sizeBytes, int fileCount, DateTime lastModifiedUtc) = MeasureWithCache(windowsOld, forceRefresh, ref foldersChecked, cancellationToken);
        if (sizeBytes == 0 && fileCount == 0)
            return null;

        TierClassification classification = _classifier.Classify(windowsOld, new ClassificationContext(IsDirectory: true));

        return new CleanupItem
        {
            Id = CleanupItem.BuildId("Previous Windows installation", windowsOld),
            Name = "Windows.old",
            Path = windowsOld,
            SizeBytes = sizeBytes,
            IsDirectory = true,
            Category = "Previous Windows installation",
            Tier = classification.Tier,
            Reason = classification.Reason,
            RiskNotes = classification.RiskNotes,
            LastModifiedUtc = lastModifiedUtc,
            FileCount = fileCount
        };
    }

    private IEnumerable<CleanupItem> BuildProtectedVisibilityItems()
    {
        string[] paths =
        {
            _options.WindowsDirectory,
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            CombineSafe(_options.ProgramDataDirectory, "Microsoft")
        };

        foreach (string path in paths.Where(p => !string.IsNullOrWhiteSpace(p) && Directory.Exists(p)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            TierClassification classification = _classifier.Classify(path, new ClassificationContext(IsDirectory: true));
            if (classification.Tier != SafetyTier.Protected)
                continue;

            yield return new CleanupItem
            {
                Id = CleanupItem.BuildId("Protected Windows locations", path),
                Name = Path.GetFileName(path.TrimEnd('\\')) is { Length: > 0 } leaf ? leaf : path,
                Path = path,
                SizeBytes = 0,
                IsDirectory = true,
                Category = "Protected Windows locations",
                Tier = SafetyTier.Protected,
                Reason = classification.Reason,
                LastModifiedUtc = Directory.GetLastWriteTimeUtc(path)
            };
        }
    }

    private (long SizeBytes, int FileCount, DateTime LastModifiedUtc) MeasureWithCache(
        string folderPath,
        bool forceRefresh,
        ref int foldersChecked,
        CancellationToken cancellationToken)
    {
        if (!forceRefresh && _cache.TryGetFresh(folderPath, out long cachedBytes, out int cachedFiles))
        {
            Interlocked.Increment(ref foldersChecked);
            DateTime mtime = DateTime.UtcNow;
            try { mtime = Directory.GetLastWriteTimeUtc(folderPath); } catch { }
            return (cachedBytes, cachedFiles, mtime);
        }

        int localFolders = 0;
        DirectoryStats stats = SafeFileEnumerator.MeasureDirectory(folderPath, cancellationToken, count => localFolders = count);
        Interlocked.Add(ref foldersChecked, Math.Max(1, localFolders));

        try
        {
            long ticks = Directory.GetLastWriteTimeUtc(folderPath).Ticks;
            _cache.Set(folderPath, ticks, stats.SizeBytes, stats.FileCount);
        }
        catch { }

        return (stats.SizeBytes, stats.FileCount, stats.LastModifiedUtc);
    }

    private string[] ResolveSearchRoots(ScanRequest request)
    {
        IEnumerable<string> rawRoots;
        if (request.TargetRoots is { Count: > 0 })
        {
            rawRoots = request.TargetRoots;
        }
        else if (_options.SearchRoots is { Count: > 0 })
        {
            rawRoots = _options.SearchRoots;
        }
        else
        {
            string profile = _options.UserProfileDirectory;
            var candidates = new List<string>
            {
                Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                CombineSafe(profile, "Downloads"),
                CombineSafe(profile, "source"),
                CombineSafe(profile, "src"),
                CombineSafe(profile, "repos"),
                CombineSafe(profile, "projects"),
                CombineSafe(profile, "code"),
                CombineSafe(profile, "dev"),
                CombineSafe(profile, "workspace"),
                CombineSafe(profile, "workspaces")
            };

            // Also include fixed non-system drives (top-level only walked carefully, pruning system trees).
            try
            {
                string? sysDrive = Path.GetPathRoot(_options.WindowsDirectory);
                foreach (DriveInfo drive in DriveInfo.GetDrives())
                {
                    if (!drive.IsReady || drive.DriveType != DriveType.Fixed)
                        continue;

                    if (!string.Equals(drive.RootDirectory.FullName, sysDrive, StringComparison.OrdinalIgnoreCase))
                        candidates.Add(drive.RootDirectory.FullName);
                }
            }
            catch { }

            rawRoots = candidates;
        }

        // Normalize and remove redundant nested roots so nothing is scanned twice.
        var ordered = rawRoots
            .Where(p => !string.IsNullOrWhiteSpace(p) && Directory.Exists(p))
            .Select(p => Path.GetFullPath(p).TrimEnd('\\'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p.Length)
            .ToArray();

        var unique = new List<string>();
        foreach (string candidate in ordered)
        {
            string check = candidate.Length == 2 && candidate[1] == ':' ? candidate + "\\" : candidate;
            if (!unique.Any(existing => IsSameOrDescendant(check, existing)))
                unique.Add(check);
        }

        return unique.ToArray();
    }

    private string[] BuildPrunedRoots()
    {
        var pruned = new List<string>
        {
            _options.WindowsDirectory,
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            CombineSafe(_options.ProgramDataDirectory, "Microsoft"),
            CombineSafe(_options.LocalAppDataDirectory, "Microsoft")
        };

        foreach (string envVar in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial", "Dropbox", "GoogleDrive" })
        {
            string? val = Environment.GetEnvironmentVariable(envVar);
            if (!string.IsNullOrWhiteSpace(val))
                pruned.Add(val);
        }

        if (!string.IsNullOrWhiteSpace(_options.UserProfileDirectory) && Directory.Exists(_options.UserProfileDirectory))
        {
            foreach (FileSystemInfo entry in SafeFileEnumerator.EnumerateTopLevelSafe(_options.UserProfileDirectory))
            {
                if (entry is DirectoryInfo dir &&
                    (dir.Name.StartsWith("OneDrive", StringComparison.OrdinalIgnoreCase) ||
                     dir.Name.StartsWith("Dropbox", StringComparison.OrdinalIgnoreCase) ||
                     dir.Name.StartsWith("Google Drive", StringComparison.OrdinalIgnoreCase)))
                {
                    pruned.Add(dir.FullName);
                }
            }
        }

        return pruned
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim().Replace('/', '\\').TrimEnd('\\'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private List<GlobalCacheSpec> BuildGlobalCacheSpecs()
    {
        string local = _options.LocalAppDataDirectory;
        string roaming = _options.RoamingAppDataDirectory;
        string profile = _options.UserProfileDirectory;
        string programData = _options.ProgramDataDirectory;

        var raw = new List<GlobalCacheSpec>
        {
            new("npm cache", CombineSafe(local, "npm-cache")),
            new("npm cache (Roaming)", CombineSafe(roaming, "npm-cache")),
            new("Yarn cache", CombineSafe(local, "Yarn", "Cache")),
            new("Yarn cache (.cache)", CombineSafe(profile, ".cache", "yarn")),
            new("pnpm store", CombineSafe(local, "pnpm", "store")),
            new("pnpm store (legacy)", CombineSafe(local, "pnpm-store")),
            new("pnpm store (.pnpm-store)", CombineSafe(profile, ".pnpm-store")),
            new("Python pip cache", CombineSafe(local, "pip", "Cache")),
            new("Python pip cache (.cache)", CombineSafe(profile, ".cache", "pip")),
            new("NuGet packages cache", CombineSafe(profile, ".nuget", "packages")),
            new("NuGet v3 HTTP cache", CombineSafe(local, "NuGet", "v3-cache")),
            new("NuGet plugins cache", CombineSafe(local, "NuGet", "plugins-cache")),
            new("Gradle caches", CombineSafe(profile, ".gradle", "caches")),
            new("Gradle wrapper distributions", CombineSafe(profile, ".gradle", "wrapper")),
            new("Maven local repository", CombineSafe(profile, ".m2", "repository")),
            new("Cargo crate registry", CombineSafe(profile, ".cargo", "registry")),
            new("Cargo git cache", CombineSafe(profile, ".cargo", "git")),
            new("Docker Desktop data", CombineSafe(local, "Docker")),
            new("Docker Desktop shared data", CombineSafe(programData, "DockerDesktop")),
            new("Android SDK", CombineSafe(local, "Android", "Sdk")),
            new("Android AVD images", CombineSafe(profile, ".android", "avd")),
            new("Visual Studio package cache", CombineSafe(local, "Microsoft", "VisualStudio", "Packages")),
            new("VS Code cache", CombineSafe(roaming, "Code", "Cache")),
            new("VS Code cached data", CombineSafe(roaming, "Code", "CachedData")),
            new("VS Code cached extensions", CombineSafe(roaming, "Code", "CachedExtensionVSIXs")),
            new("Playwright browsers", CombineSafe(local, "ms-playwright")),
            new("Puppeteer browsers", CombineSafe(profile, ".cache", "puppeteer"))
        };

        var deduped = new List<GlobalCacheSpec>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (GlobalCacheSpec spec in raw)
        {
            if (!string.IsNullOrWhiteSpace(spec.Path) && seen.Add(spec.Path.TrimEnd('\\')))
                deduped.Add(spec);
        }
        return deduped;
    }

    private static bool IsPrunedOrCloudPath(string candidate, string[] prunedRoots)
    {
        string norm = candidate.Trim().Replace('/', '\\').TrimEnd('\\');
        string leaf = Path.GetFileName(norm);
        if (ProjectDetector.IsPrunedDirectoryName(leaf))
            return true;

        return prunedRoots.Any(root => IsSameOrDescendant(norm, root));
    }

    private static bool IsSameOrDescendant(string candidate, string root)
    {
        string normCandidate = candidate.TrimEnd('\\');
        string normRoot = root.TrimEnd('\\');
        if (string.Equals(normCandidate, normRoot, StringComparison.OrdinalIgnoreCase))
            return true;

        string prefix = normRoot + "\\";
        return normCandidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static string CombineSafe(string root, params string[] parts)
    {
        if (string.IsNullOrWhiteSpace(root))
            return string.Empty;

        string path = root;
        foreach (string part in parts)
            path = Path.Combine(path, part);
        return path;
    }

    private static string FormatRelativeAge(DateTime utc)
    {
        if (utc == default) return "unknown";
        TimeSpan age = DateTime.UtcNow - utc;
        if (age.TotalDays < 1) return "today";
        if (age.TotalDays < 30) return $"{(int)age.TotalDays} days ago";
        if (age.TotalDays < 365) return $"{(int)(age.TotalDays / 30)} months ago";
        return $"{age.TotalDays / 365:0.#} years ago";
    }
}
