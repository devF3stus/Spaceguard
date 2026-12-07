using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using SpaceGuard.Core.Abstractions;
using SpaceGuard.Core.Safety;

namespace SpaceGuard.Core.Scanning;

/// <summary>
/// Storage analyzer on the unified <see cref="IScanner"/> contract.
/// Streams the 100 largest folders (with expandable top files) and 100 largest files.
/// </summary>
public sealed class StorageAnalyzerScanner : IScanner
{
    private const int ResultLimit = 100;

    private sealed class FolderAggregate
    {
        public long Bytes;
        public int Files;
        public DateTime LatestUtc;
    }

    private sealed record FileRecord(string Path, long SizeBytes, DateTime LastModifiedUtc);

    private readonly TierClassifier _classifier;
    private readonly ILoggerService _logger;
    private readonly ScanScheduler _scheduler;

    public StorageAnalyzerScanner(TierClassifier classifier, ILoggerService logger, ScanScheduler? scheduler = null)
    {
        _classifier = classifier ?? throw new ArgumentNullException(nameof(classifier));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _scheduler = scheduler ?? ScanScheduler.Default;
    }

    public string Id => "storage";
    public string Name => "Storage analysis";
    public string Subtitle => "Largest folders & largest files drill-down";
    public string Description => "Analyze selected folders to find the 100 largest folders and files, with drill-down inspection and Recycle Bin actions.";
    public string EstimatedDuration => "~10–30 sec";
    public ScanRiskBadge RiskBadge => ScanRiskBadge.ReadOnly;
    public bool ShowWindowsSafetyBanner => false;
    public bool RequiresRootSelection => true;

    public async IAsyncEnumerable<CleanupItem> ScanAsync(
        ScanRequest request,
        IProgress<ScanProgress>? progress = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        string[] roots = NormalizeRoots(request.TargetRoots, request.DriveRoot);
        if (roots.Length == 0)
            yield break;

        using IDisposable userScope = _scheduler.BeginUserScanScope();
        string driveHint = roots[0];

        progress?.Report(new ScanProgress { StatusText = "Indexing folders and measuring file sizes…" });

        var (largestFolders, largestFiles, totalFiles, totalBytes, foldersChecked) = await _scheduler.RunWorkItemAsync(driveHint, ScanPriority.User, () =>
        {
            var folders = new Dictionary<string, FolderAggregate>(StringComparer.OrdinalIgnoreCase);
            var topFiles = new PriorityQueue<FileRecord, long>();
            long bytesSum = 0;
            int filesSum = 0;
            int dirsVisited = 0;

            var enumOptions = new EnumerationOptions
            {
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = true,
                RecurseSubdirectories = false,
                ReturnSpecialDirectories = false
            };

            // NormalizeRoots removes overlapping/nested roots and reparse points are skipped below,
            // so every file under each root is visited once without maintaining a full-path seen HashSet.
            foreach (string root in roots)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (SafeFileEnumerator.IsReparseOrPlaceholder(File.GetAttributes(root)))
                        continue;
                }
                catch
                {
                    continue;
                }

                string normRoot = root.TrimEnd('\\');
                var stack = new Stack<string>();
                stack.Push(root);

                while (stack.Count > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string current = stack.Pop();
                    dirsVisited++;

                    long dirDirectBytes = 0;
                    int dirDirectFiles = 0;
                    DateTime dirLatestUtc = DateTime.MinValue;

                    try
                    {
                        var dirEnumerable = new FileSystemEnumerable<byte>(
                            current,
                            (ref FileSystemEntry _) => 0,
                            enumOptions)
                        {
                            ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                if (SafeFileEnumerator.IsReparseOrPlaceholder(entry.Attributes))
                                    return false;

                                if (entry.IsDirectory)
                                {
                                    stack.Push(entry.ToFullPath());
                                    return false;
                                }

                                long len = Math.Max(0, entry.Length);
                                DateTime mtime = entry.LastWriteTimeUtc.UtcDateTime;

                                filesSum++;
                                dirDirectFiles++;
                                dirDirectBytes = StorageMetrics.AddSaturated(dirDirectBytes, len);
                                if (mtime > dirLatestUtc)
                                    dirLatestUtc = mtime;

                                if (topFiles.Count < ResultLimit || (topFiles.TryPeek(out _, out long smallest) && len > smallest))
                                {
                                    EnqueueTopFile(topFiles, new FileRecord(entry.ToFullPath(), len, mtime));
                                }

                                return false;
                            }
                        };

                        foreach (byte _ in dirEnumerable)
                        {
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning($"Storage analyzer skipped '{current}': {ex.Message}");
                        continue;
                    }

                    if (dirDirectFiles > 0)
                    {
                        bytesSum = StorageMetrics.AddSaturated(bytesSum, dirDirectBytes);

                        // Propagate totals up the ancestor chain once per directory instead of once per file.
                        string? dir = current;
                        while (!string.IsNullOrWhiteSpace(dir))
                        {
                            if (!folders.TryGetValue(dir, out FolderAggregate? agg))
                            {
                                agg = new FolderAggregate();
                                folders[dir] = agg;
                            }
                            agg.Bytes = StorageMetrics.AddSaturated(agg.Bytes, dirDirectBytes);
                            agg.Files += dirDirectFiles;
                            if (dirLatestUtc > agg.LatestUtc)
                                agg.LatestUtc = dirLatestUtc;

                            if (string.Equals(dir.TrimEnd('\\'), normRoot, StringComparison.OrdinalIgnoreCase))
                                break;

                            string? parent = Path.GetDirectoryName(dir);
                            if (string.Equals(parent, dir, StringComparison.OrdinalIgnoreCase))
                                break;
                            dir = parent;
                        }
                    }

                    if (dirsVisited % 250 == 0)
                    {
                        progress?.Report(new ScanProgress
                        {
                            StatusText = $"Analyzed {filesSum:N0} files ({StorageMetrics.FormatBytes(bytesSum)})…",
                            FoldersChecked = dirsVisited,
                            BytesFound = bytesSum
                        });
                    }
                }
            }

            var topFolderList = folders
                .OrderByDescending(f => f.Value.Bytes)
                .ThenBy(f => f.Key, StringComparer.OrdinalIgnoreCase)
                .Take(ResultLimit)
                .ToArray();

            var topFileList = topFiles.UnorderedItems
                .Select(i => i.Element)
                .OrderByDescending(f => f.SizeBytes)
                .ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
                .Take(ResultLimit)
                .ToArray();

            return (topFolderList, topFileList, filesSum, bytesSum, dirsVisited);
        }, cancellationToken).ConfigureAwait(false);

        int emitted = 0;

        foreach (var (folderPath, agg) in largestFolders)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TierClassification folderClass = _classifier.Classify(folderPath, new ClassificationContext(IsDirectory: true));

            var childFiles = SafeFileEnumerator.EnumerateTopLevelSafe(folderPath)
                .OfType<FileInfo>()
                .OrderByDescending(f => f.Length)
                .Take(25)
                .Select(f =>
                {
                    TierClassification childClass = _classifier.Classify(f.FullName, new ClassificationContext(IsDirectory: false));
                    return new CleanupItem
                    {
                        Id = CleanupItem.BuildId("Largest folders", f.FullName),
                        Name = f.Name,
                        Path = f.FullName,
                        SizeBytes = Math.Max(0, f.Length),
                        IsDirectory = false,
                        Category = "Largest folders",
                        Tier = childClass.Tier,
                        Reason = childClass.Reason,
                        LastModifiedUtc = f.LastWriteTimeUtc,
                        FileCount = 1
                    };
                })
                .ToArray();

            emitted++;
            yield return new CleanupItem
            {
                Id = CleanupItem.BuildId("Largest folders", folderPath),
                Name = Path.GetFileName(folderPath.TrimEnd('\\')) is { Length: > 0 } name ? name : folderPath,
                Path = folderPath,
                SizeBytes = agg.Bytes,
                IsDirectory = true,
                IsContainerOnly = true,
                Category = "Largest folders",
                Tier = folderClass.Tier,
                Reason = folderClass.Tier == SafetyTier.Protected
                    ? folderClass.Reason
                    : $"Contains {agg.Files:N0} file(s) totaling {StorageMetrics.FormatBytes(agg.Bytes)}. Review before removing.",
                LastModifiedUtc = agg.LatestUtc == DateTime.MinValue ? DateTime.UtcNow : agg.LatestUtc,
                FileCount = agg.Files,
                Children = childFiles
            };
        }

        foreach (FileRecord file in largestFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TierClassification cls = _classifier.Classify(file.Path, new ClassificationContext(IsDirectory: false));
            emitted++;

            yield return new CleanupItem
            {
                Id = CleanupItem.BuildId("Largest files", file.Path),
                Name = Path.GetFileName(file.Path),
                Path = file.Path,
                SizeBytes = file.SizeBytes,
                IsDirectory = false,
                Category = "Largest files",
                Tier = cls.Tier,
                Reason = cls.Tier == SafetyTier.Protected
                    ? cls.Reason
                    : $"Large file ({StorageMetrics.FormatBytes(file.SizeBytes)}). Review before moving to Recycle Bin.",
                LastModifiedUtc = file.LastModifiedUtc,
                FileCount = 1
            };
        }

        progress?.Report(new ScanProgress
        {
            StatusText = $"Analyzed {totalFiles:N0} files · total {StorageMetrics.FormatBytes(totalBytes)}",
            FoldersChecked = foldersChecked,
            ItemsFound = emitted,
            BytesFound = totalBytes,
            PercentComplete = 100
        });
    }

    private static void EnqueueTopFile(PriorityQueue<FileRecord, long> queue, FileRecord candidate)
    {
        if (queue.Count < ResultLimit)
        {
            queue.Enqueue(candidate, candidate.SizeBytes);
            return;
        }

        if (queue.TryPeek(out _, out long smallest) && candidate.SizeBytes > smallest)
        {
            queue.Dequeue();
            queue.Enqueue(candidate, candidate.SizeBytes);
        }
    }

    private static string[] NormalizeRoots(IReadOnlyList<string>? roots, string? driveRoot)
    {
        IEnumerable<string> raw = roots is { Count: > 0 }
            ? roots
            : (!string.IsNullOrWhiteSpace(driveRoot) ? new[] { driveRoot } : Array.Empty<string>());

        var ordered = raw
            .Where(r => !string.IsNullOrWhiteSpace(r) && Directory.Exists(r))
            .Select(r => Path.GetFullPath(r).TrimEnd('\\'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(r => r.Length)
            .ToArray();

        var accepted = new List<string>();
        foreach (string r in ordered)
        {
            string norm = r.Length == 2 && r[1] == ':' ? r + "\\" : r;
            if (!accepted.Any(a => IsSameOrDescendant(norm, a)))
                accepted.Add(norm);
        }
        return accepted.ToArray();
    }

    private static bool IsSameOrDescendant(string candidate, string root)
    {
        string c = candidate.TrimEnd('\\');
        string r = root.TrimEnd('\\');
        return string.Equals(c, r, StringComparison.OrdinalIgnoreCase) ||
               c.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase);
    }
}
