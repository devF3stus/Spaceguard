using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using SpaceGuard.Core.Abstractions;
using SpaceGuard.Core.Safety;

namespace SpaceGuard.Core.Scanning;

/// <summary>
/// Duplicate file scanner using 3-stage verification:
/// 1) exact file size, 2) 64 KB head+tail partial SHA-256, 3) full SHA-256.
/// Marks one copy per group as Keep (<see cref="CleanupItem.IsRecommendedKeep"/>) and never auto-selects all copies.
/// </summary>
public sealed class DuplicateFileScanner : IScanner
{
    private const int PartialChunkBytes = 65_536;

    private static readonly HashSet<string> PhotoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".tif", ".tiff", ".webp", ".heic", ".heif",
        ".raw", ".cr2", ".cr3", ".nef", ".arw", ".dng", ".orf", ".rw2", ".raf"
    };

    private sealed record FileCandidate(string Path, long SizeBytes, DateTime LastWriteTimeUtc);

    private readonly TierClassifier _classifier;
    private readonly ILoggerService _logger;
    private readonly ScanScheduler _scheduler;

    public DuplicateFileScanner(TierClassifier classifier, ILoggerService logger, ScanScheduler? scheduler = null)
    {
        _classifier = classifier ?? throw new ArgumentNullException(nameof(classifier));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _scheduler = scheduler ?? ScanScheduler.Default;
    }

    public string Id => "duplicates";
    public string Name => "Exact duplicates";
    public string Subtitle => "Size → 64 KB partial hash → full SHA-256 · Keep one copy and recycle the rest";
    public string Description => "Find exact duplicate files using three-stage SHA-256 verification. One copy in every group is marked Keep and never auto-selected.";
    public string EstimatedDuration => "~10–40 sec";
    public ScanRiskBadge RiskBadge => ScanRiskBadge.Medium;
    public bool ShowWindowsSafetyBanner => false;
    public bool RequiresRootSelection => true;

    public async IAsyncEnumerable<CleanupItem> ScanAsync(
        ScanRequest request,
        IProgress<ScanProgress>? progress = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        string[] roots = NormalizeNonOverlappingRoots(request.TargetRoots);
        if (roots.Length == 0)
            yield break;

        using IDisposable userScope = _scheduler.BeginUserScanScope();
        string driveHint = roots[0];
        var throttledProgress = new ThrottledProgress<ScanProgress>(progress, TimeSpan.FromMilliseconds(100));

        int foldersChecked = 0;
        int filesEnumerated = 0;

        throttledProgress.Report(new ScanProgress { StatusText = "Stage 1/3: Indexing file sizes…" });

        var candidatesBySize = await _scheduler.RunWorkItemAsync(driveHint, ScanPriority.User, () =>
        {
            var bySize = new Dictionary<long, List<FileCandidate>>();
            var enumOptions = new EnumerationOptions
            {
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = true,
                RecurseSubdirectories = true,
                ReturnSpecialDirectories = false
            };

            // NormalizeNonOverlappingRoots guarantees disjoint roots and ShouldRecursePredicate skips reparse points,
            // so each file is visited once without an unbounded full-path seen HashSet.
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

                Interlocked.Increment(ref foldersChecked);

                var enumerable = new FileSystemEnumerable<FileCandidate>(
                    root,
                    (ref FileSystemEntry entry) =>
                        new FileCandidate(entry.ToFullPath(), entry.Length, entry.LastWriteTimeUtc.UtcDateTime),
                    enumOptions)
                {
                    ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        return !entry.IsDirectory &&
                               !SafeFileEnumerator.IsReparseOrPlaceholder(entry.Attributes) &&
                               entry.Length > 0;
                    },
                    ShouldRecursePredicate = (ref FileSystemEntry entry) =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (SafeFileEnumerator.IsReparseOrPlaceholder(entry.Attributes))
                            return false;

                        int fc = Interlocked.Increment(ref foldersChecked);
                        if (fc % 200 == 0)
                        {
                            throttledProgress.Report(new ScanProgress
                            {
                                StatusText = $"Stage 1/3: Indexed {filesEnumerated:N0} files…",
                                FoldersChecked = fc
                            });
                        }
                        return true;
                    }
                };

                try
                {
                    foreach (FileCandidate candidate in enumerable)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        filesEnumerated++;
                        if (!bySize.TryGetValue(candidate.SizeBytes, out var bucket))
                        {
                            bucket = new List<FileCandidate>();
                            bySize[candidate.SizeBytes] = bucket;
                        }
                        bucket.Add(candidate);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // Skip unreadable root cleanly.
                }
            }

            return bySize.Values.Where(b => b.Count > 1).ToArray();
        }, cancellationToken).ConfigureAwait(false);

        int stage2Total = candidatesBySize.Sum(g => g.Count);
        int stage2Done = 0;
        var partialBuckets = new List<List<FileCandidate>>();

        foreach (List<FileCandidate> sizeGroup in candidatesBySize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var matchedBuckets = await _scheduler.RunWorkItemAsync(driveHint, ScanPriority.User, () =>
            {
                var byPartial = new Dictionary<string, List<FileCandidate>>(StringComparer.Ordinal);

                foreach (FileCandidate file in sizeGroup)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    stage2Done++;
                    throttledProgress.Report(new ScanProgress
                    {
                        StatusText = $"Stage 2/3: Partial hash ({stage2Done:N0} / {stage2Total:N0})…",
                        FoldersChecked = foldersChecked,
                        PercentComplete = StorageMetrics.ComputePercent(stage2Done, Math.Max(1, stage2Total)) * 0.5
                    });

                    try
                    {
                        string partialHash = ComputePartialSha256(file.Path, file.SizeBytes, cancellationToken);
                        if (!byPartial.TryGetValue(partialHash, out var list))
                        {
                            list = new List<FileCandidate>();
                            byPartial[partialHash] = list;
                        }
                        list.Add(file);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        _logger.LogWarning($"Skipped unreadable duplicate candidate '{file.Path}': {ex.Message}");
                    }
                }

                return byPartial.Values.Where(b => b.Count > 1).ToList();
            }, cancellationToken).ConfigureAwait(false);

            partialBuckets.AddRange(matchedBuckets);
        }

        int stage3Total = partialBuckets.Sum(b => b.Count);
        int stage3Done = 0;
        int groupsFound = 0;
        long totalWasteBytes = 0;

        foreach (List<FileCandidate> bucket in partialBuckets.OrderByDescending(b => b[0].SizeBytes))
        {
            cancellationToken.ThrowIfCancellationRequested();
            List<CleanupItem> bucketGroups = await _scheduler.RunWorkItemAsync(driveHint, ScanPriority.User, () =>
            {
                var byFullHash = new Dictionary<string, List<FileCandidate>>(StringComparer.Ordinal);

                foreach (FileCandidate file in bucket)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    stage3Done++;
                    throttledProgress.Report(new ScanProgress
                    {
                        StatusText = $"Stage 3/3: Full SHA-256 ({stage3Done:N0} / {stage3Total:N0}): {Path.GetFileName(file.Path)}",
                        FoldersChecked = foldersChecked,
                        ItemsFound = groupsFound,
                        BytesFound = totalWasteBytes,
                        PercentComplete = 50.0 + StorageMetrics.ComputePercent(stage3Done, Math.Max(1, stage3Total)) * 0.5
                    });

                    try
                    {
                        string fullHash = ComputeFullSha256(file.Path, cancellationToken);
                        if (!byFullHash.TryGetValue(fullHash, out var matches))
                        {
                            matches = new List<FileCandidate>();
                            byFullHash[fullHash] = matches;
                        }
                        matches.Add(file);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        _logger.LogWarning($"Skipped unreadable duplicate candidate '{file.Path}': {ex.Message}");
                    }
                }

                var items = new List<CleanupItem>();
                foreach (var (fullHash, matches) in byFullHash.Where(kvp => kvp.Value.Count > 1))
                {
                    items.Add(BuildDuplicateGroupItem(fullHash, matches));
                }
                return items;
            }, cancellationToken).ConfigureAwait(false);

            foreach (CleanupItem groupItem in bucketGroups)
            {
                groupsFound++;
                totalWasteBytes = StorageMetrics.AddSaturated(totalWasteBytes, groupItem.SizeBytes);
                yield return groupItem;
            }
        }

        throttledProgress.ReportFinal(new ScanProgress
        {
            StatusText = $"Duplicate scan complete · {groupsFound:N0} group(s) found",
            FoldersChecked = foldersChecked,
            ItemsFound = groupsFound,
            BytesFound = totalWasteBytes,
            PercentComplete = 100
        });
    }

    private CleanupItem BuildDuplicateGroupItem(string fullHash, List<FileCandidate> matches)
    {
        var ordered = matches
            .OrderBy(m => m.LastWriteTimeUtc)
            .ThenBy(m => m.Path.Length)
            .ThenBy(m => m.Path, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        bool allPhotos = ordered.All(m => PhotoExtensions.Contains(Path.GetExtension(m.Path)));
        string category = allPhotos ? "Duplicate photos" : "Duplicate files";
        long sizePerFile = ordered[0].SizeBytes;
        long wasteBytes = 0;
        for (int i = 1; i < ordered.Length; i++)
            wasteBytes = StorageMetrics.AddSaturated(wasteBytes, sizePerFile);

        var children = new List<CleanupItem>(ordered.Length);
        string keeperPath = ordered[0].Path;

        for (int i = 0; i < ordered.Length; i++)
        {
            FileCandidate copy = ordered[i];
            bool isKeeper = i == 0;
            TierClassification cls = _classifier.Classify(copy.Path, new ClassificationContext(IsDirectory: false));
            SafetyTier childTier = cls.Tier == SafetyTier.Protected ? SafetyTier.Protected : SafetyTier.Caution;

            string reason = childTier == SafetyTier.Protected
                ? cls.Reason
                : isKeeper
                    ? "Recommended copy to keep (oldest / shortest path). Never auto-selected."
                    : $"Exact duplicate of '{keeperPath}' (SHA-256 verified). Select to move to Recycle Bin.";

            var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["DuplicateRole"] = isKeeper ? "Keep" : "Duplicate",
                ["Sha256"] = fullHash
            };

            children.Add(new CleanupItem
            {
                Id = CleanupItem.BuildId(category, copy.Path),
                Name = isKeeper ? $"{Path.GetFileName(copy.Path)} [KEEP]" : Path.GetFileName(copy.Path),
                Path = copy.Path,
                SizeBytes = sizePerFile,
                IsDirectory = false,
                Category = category,
                Tier = childTier,
                Reason = reason,
                LastModifiedUtc = copy.LastWriteTimeUtc,
                FileCount = 1,
                GroupKey = fullHash,
                IsRecommendedKeep = isKeeper,
                Metadata = meta
            });
        }

        return new CleanupItem
        {
            Id = CleanupItem.BuildId(category, fullHash),
            Name = $"{Path.GetFileName(keeperPath)} ({ordered.Length} identical copies)",
            Path = keeperPath,
            SizeBytes = wasteBytes,
            IsDirectory = false,
            IsContainerOnly = true,
            Category = category,
            Tier = SafetyTier.Caution,
            Reason = $"{ordered.Length} identical copies ({StorageMetrics.FormatBytes(sizePerFile)} each, SHA-256 verified). One copy is marked Keep; select extra copies to recycle.",
            LastModifiedUtc = ordered[0].LastWriteTimeUtc,
            FileCount = ordered.Length,
            GroupKey = fullHash,
            Children = children
        };
    }

    private static string ComputePartialSha256(string path, long sizeBytes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (sizeBytes <= PartialChunkBytes * 2L)
            return ComputeFullSha256(path, cancellationToken);

        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            PartialChunkBytes,
            FileOptions.None);

        byte[] buffer = new byte[PartialChunkBytes * 2 + 8];
        int headRead = ReadExactOrEof(stream, buffer.AsSpan(0, PartialChunkBytes), cancellationToken);
        stream.Seek(-PartialChunkBytes, SeekOrigin.End);
        int tailRead = ReadExactOrEof(stream, buffer.AsSpan(PartialChunkBytes, PartialChunkBytes), cancellationToken);
        BitConverter.TryWriteBytes(buffer.AsSpan(PartialChunkBytes * 2, 8), sizeBytes);

        byte[] hash = SHA256.HashData(buffer.AsSpan(0, PartialChunkBytes * 2 + 8));
        return $"{headRead}:{tailRead}:{Convert.ToHexString(hash)}";
    }

    private static string ComputeFullSha256(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            65_536,
            FileOptions.SequentialScan);

        byte[] hash = SHA256.HashData(stream);
        return Convert.ToHexString(hash);
    }

    private static int ReadExactOrEof(Stream stream, Span<byte> dest, CancellationToken cancellationToken)
    {
        int total = 0;
        while (total < dest.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = stream.Read(dest[total..]);
            if (read == 0) break;
            total += read;
        }
        return total;
    }

    private static string[] NormalizeNonOverlappingRoots(IReadOnlyList<string>? roots)
    {
        if (roots == null || roots.Count == 0)
            return Array.Empty<string>();

        var ordered = roots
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
