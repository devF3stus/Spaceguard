using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SpaceGuard.Core.Abstractions;
using SpaceGuard.Core.Models;

namespace SpaceGuard.Core.Engine;

/// <summary>Read-only storage inventory for folders explicitly selected by the user.</summary>
public sealed class StorageAnalyzer : IStorageAnalyzer
{
    private const int ResultLimit = 100;
    private sealed class FolderAggregate { public long Bytes; public long Files; }

    private readonly ISystemOperations _system;
    public StorageAnalyzer(ISystemOperations system) => _system = system;

    public Task<StorageScanResult> AnalyzeAsync(IEnumerable<string> roots, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        var normalized = roots?.Where(root => !string.IsNullOrWhiteSpace(root))
            .Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            ?? throw new ArgumentNullException(nameof(roots));
        return Task.Run(() => Analyze(normalized, progress, cancellationToken), cancellationToken);
    }

    private StorageScanResult Analyze(string[] requestedRoots, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var roots = requestedRoots.Where(_system.DirectoryExists)
            .OrderBy(path => path.Length)
            .Aggregate(new List<string>(), (accepted, path) =>
            {
                if (!accepted.Any(root => IsContainedOrSame(root, path))) accepted.Add(path);
                return accepted;
            });

        var folders = new Dictionary<string, FolderAggregate>(StringComparer.OrdinalIgnoreCase);
        var largestFiles = new PriorityQueue<StorageEntry, long>();
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long totalBytes = 0;
        long filesScanned = 0;

        foreach (string root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report($"Analyzing folder: {root}");
            foreach (var file in _system.EnumerateFilesRecursively(root, cancellationToken, progress))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string fullPath = Path.GetFullPath(file.Path);
                if (!IsContained(root, fullPath) || !seenFiles.Add(fullPath)) continue;
                filesScanned++;
                totalBytes = AddSaturated(totalBytes, Math.Max(0, file.SizeBytes));
                AddLargest(largestFiles, new StorageEntry { Path = fullPath, SizeBytes = Math.Max(0, file.SizeBytes), ItemCount = 1 });

                string? directory = Path.GetDirectoryName(fullPath);
                while (!string.IsNullOrWhiteSpace(directory) && IsContainedOrSame(root, directory))
                {
                    if (!folders.TryGetValue(directory, out var aggregate))
                    {
                        aggregate = new FolderAggregate();
                        folders.Add(directory, aggregate);
                    }
                    aggregate.Bytes = AddSaturated(aggregate.Bytes, Math.Max(0, file.SizeBytes));
                    aggregate.Files++;
                    if (string.Equals(directory.TrimEnd(Path.DirectorySeparatorChar), root.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)) break;
                    directory = Path.GetDirectoryName(directory);
                }
            }
        }

        var largestFolders = folders.Select(entry => new StorageEntry
            {
                Path = entry.Key,
                SizeBytes = entry.Value.Bytes,
                ItemCount = entry.Value.Files
            })
            .OrderByDescending(entry => entry.SizeBytes)
            .ThenBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase)
            .Take(ResultLimit).ToArray();

        return new StorageScanResult
        {
            Roots = roots,
            FilesScanned = filesScanned,
            TotalBytes = totalBytes,
            LargestFolders = largestFolders,
            LargestFiles = largestFiles.UnorderedItems.Select(item => item.Element).OrderByDescending(entry => entry.SizeBytes)
                .ThenBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase).Take(ResultLimit).ToArray()
        };
    }

    private static void AddLargest(PriorityQueue<StorageEntry, long> entries, StorageEntry candidate)
    {
        if (entries.Count < ResultLimit)
        {
            entries.Enqueue(candidate, candidate.SizeBytes);
            return;
        }
        entries.TryPeek(out _, out long smallestSize);
        if (candidate.SizeBytes > smallestSize)
        {
            entries.Dequeue();
            entries.Enqueue(candidate, candidate.SizeBytes);
        }
    }

    private static long AddSaturated(long left, long right) => long.MaxValue - left < right ? long.MaxValue : left + right;

    private static bool IsContained(string root, string candidate)
    {
        try
        {
            string relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(candidate));
            return !Path.IsPathRooted(relative) && relative != "." && relative != ".." &&
                   !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
                   !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
        }
        catch { return false; }
    }

    private static bool IsContainedOrSame(string root, string candidate) =>
        string.Equals(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(candidate).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase) ||
        IsContained(root, candidate);
}
