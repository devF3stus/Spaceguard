using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SpaceGuard.Core.Abstractions;
using SpaceGuard.Core.Models;

namespace SpaceGuard.Core.Engine;

/// <summary>Read-only exact duplicate discovery using file size prefiltering and SHA-256.</summary>
public sealed class DuplicateScanner : IDuplicateScanner
{
    private static readonly HashSet<string> PhotoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".tif", ".tiff", ".webp", ".heic", ".heif",
        ".raw", ".cr2", ".cr3", ".nef", ".arw", ".dng", ".orf", ".rw2", ".raf"
    };

    private readonly ISystemOperations _system;

    public DuplicateScanner(ISystemOperations system) => _system = system;

    public Task<DuplicateScanResult> ScanAsync(IEnumerable<string> roots, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        var normalizedRoots = roots?.Where(root => !string.IsNullOrWhiteSpace(root))
            .Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            ?? throw new ArgumentNullException(nameof(roots));
        return Task.Run(() => Scan(normalizedRoots, progress, cancellationToken), cancellationToken);
    }

    private DuplicateScanResult Scan(string[] roots, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var byPath = new Dictionary<string, FileSystemEntryInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (string root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report($"Reading file list: {root}");
            foreach (var file in _system.GetFilesRecursively(root, cancellationToken, progress))
            {
                cancellationToken.ThrowIfCancellationRequested();
                byPath.TryAdd(Path.GetFullPath(file.Path), file);
            }
        }

        var sizeCandidates = byPath.Values.Where(file => file.SizeBytes >= 0)
            .GroupBy(file => file.SizeBytes).Where(group => group.Count() > 1).ToArray();
        var hashes = new Dictionary<string, List<DuplicateFile>>(StringComparer.OrdinalIgnoreCase);
        int totalCandidates = sizeCandidates.Sum(group => group.Count());
        int hashed = 0;
        int unreadable = 0;

        foreach (var sizeGroup in sizeCandidates)
        {
            foreach (var file in sizeGroup.OrderBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                hashed++;
                progress?.Report($"Comparing {hashed:N0} of {totalCandidates:N0} same-size files: {file.Path}");
                try
                {
                    string hash = _system.ComputeSha256Async(file.Path, cancellationToken).GetAwaiter().GetResult();
                    if (!hashes.TryGetValue(hash, out var matches))
                    {
                        matches = new List<DuplicateFile>();
                        hashes.Add(hash, matches);
                    }
                    matches.Add(new DuplicateFile
                    {
                        Path = file.Path,
                        SizeBytes = file.SizeBytes,
                        ContentHash = hash,
                        LastWriteTimeUtc = file.LastWriteTimeUtc
                    });
                }
                catch (OperationCanceledException) { throw; }
                catch
                {
                    // Files that cannot be read are ignored without changing them.
                    unreadable++;
                }
            }
        }

        var groups = hashes.Where(pair => pair.Value.Count > 1)
            .Select(pair =>
            {
                var files = pair.Value.OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase).ToArray();
                return new DuplicateGroup
                {
                    Id = pair.Key,
                    Category = files.All(file => PhotoExtensions.Contains(Path.GetExtension(file.Path))) ? "Photos" : "General files",
                    SizeBytesPerFile = files[0].SizeBytes,
                    Files = files
                };
            })
            .OrderByDescending(group => group.SizeBytesPerFile)
            .ThenBy(group => group.Files[0].Path, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        long potentialBytes = 0;
        foreach (var group in groups)
        {
            long groupPotential = group.SizeBytesPerFile > long.MaxValue / (group.Files.Count - 1)
                ? long.MaxValue
                : group.SizeBytesPerFile * (group.Files.Count - 1);
            potentialBytes = long.MaxValue - potentialBytes < groupPotential ? long.MaxValue : potentialBytes + groupPotential;
        }

        return new DuplicateScanResult
        {
            Groups = groups,
            FilesScanned = byPath.Count,
            UnreadableFilesSkipped = unreadable,
            DuplicateGroups = groups.Length,
            PotentialDuplicateBytes = potentialBytes
        };
    }
}
