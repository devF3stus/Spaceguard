using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace SpaceGuard.Core.Scanning;

public readonly record struct DirectoryStats(
    long SizeBytes,
    int FileCount,
    int FolderCount,
    DateTime LastModifiedUtc);

/// <summary>
/// Fast, reparse-safe and OneDrive-placeholder-safe filesystem enumeration helpers.
/// </summary>
public static class SafeFileEnumerator
{
    private const int RecallOnDataAccessAttribute = 0x00400000;
    private const int RecallOnOpenAttribute = 0x00040000;

    public static bool IsReparseOrPlaceholder(FileAttributes attributes)
    {
        int raw = (int)attributes;
        return (attributes & FileAttributes.ReparsePoint) != 0 ||
               (attributes & FileAttributes.Offline) != 0 ||
               (raw & RecallOnDataAccessAttribute) != 0 ||
               (raw & RecallOnOpenAttribute) != 0;
    }

    public static DirectoryStats MeasureDirectory(
        string directoryPath,
        CancellationToken cancellationToken = default,
        Action<int>? onFoldersVisited = null)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
            return default;

        try
        {
            if (IsReparseOrPlaceholder(File.GetAttributes(directoryPath)))
                return default;
        }
        catch
        {
            return default;
        }

        long totalBytes = 0;
        int fileCount = 0;
        int folderCount = 0;
        DateTime latestUtc = DateTime.MinValue;

        var pending = new Stack<string>();
        pending.Push(directoryPath);

        var options = new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            ReturnSpecialDirectories = false
        };

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string current = pending.Pop();
            folderCount++;
            onFoldersVisited?.Invoke(folderCount);

            IEnumerable<FileSystemInfo> entries;
            try
            {
                entries = new DirectoryInfo(current).EnumerateFileSystemInfos("*", options);
            }
            catch
            {
                continue;
            }

            foreach (FileSystemInfo entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (IsReparseOrPlaceholder(entry.Attributes))
                        continue;

                    if (entry is DirectoryInfo subDir)
                    {
                        if (subDir.LastWriteTimeUtc > latestUtc)
                            latestUtc = subDir.LastWriteTimeUtc;
                        pending.Push(subDir.FullName);
                    }
                    else if (entry is FileInfo file)
                    {
                        fileCount++;
                        long len = Math.Max(0, file.Length);
                        totalBytes = StorageMetrics.AddSaturated(totalBytes, len);
                        if (file.LastWriteTimeUtc > latestUtc)
                            latestUtc = file.LastWriteTimeUtc;
                    }
                }
                catch
                {
                    // Never crash on a single unreadable, long-path, or locked entry.
                }
            }
        }

        return new DirectoryStats(totalBytes, fileCount, folderCount, latestUtc == DateTime.MinValue ? DateTime.UtcNow : latestUtc);
    }

    public static IReadOnlyList<FileSystemInfo> EnumerateTopLevelSafe(string directoryPath, string searchPattern = "*")
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
            return Array.Empty<FileSystemInfo>();

        try
        {
            if (IsReparseOrPlaceholder(File.GetAttributes(directoryPath)))
                return Array.Empty<FileSystemInfo>();

            var options = new EnumerationOptions
            {
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = true,
                RecurseSubdirectories = false,
                ReturnSpecialDirectories = false
            };

            var list = new List<FileSystemInfo>();
            foreach (FileSystemInfo entry in new DirectoryInfo(directoryPath).EnumerateFileSystemInfos(searchPattern, options))
            {
                try
                {
                    if (!IsReparseOrPlaceholder(entry.Attributes))
                        list.Add(entry);
                }
                catch
                {
                    // Skip single inaccessible item.
                }
            }

            return list;
        }
        catch
        {
            return Array.Empty<FileSystemInfo>();
        }
    }
}
