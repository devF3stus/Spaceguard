using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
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

        cancellationToken.ThrowIfCancellationRequested();

        var options = new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true,
            RecurseSubdirectories = true,
            ReturnSpecialDirectories = false
        };

        try
        {
            using var enumerator = new DirectoryMeasureEnumerator(directoryPath, options, cancellationToken, onFoldersVisited);
            onFoldersVisited?.Invoke(1);
            while (enumerator.MoveNext())
            {
            }

            return enumerator.ToStats();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return default;
        }
    }

    private sealed class DirectoryMeasureEnumerator : FileSystemEnumerator<byte>
    {
        private readonly CancellationToken _cancellationToken;
        private readonly Action<int>? _onFoldersVisited;
        private long _totalBytes;
        private int _fileCount;
        private int _folderCount = 1;
        private DateTime _latestUtc = DateTime.MinValue;

        public DirectoryMeasureEnumerator(
            string directory,
            EnumerationOptions options,
            CancellationToken cancellationToken,
            Action<int>? onFoldersVisited)
            : base(directory, options)
        {
            _cancellationToken = cancellationToken;
            _onFoldersVisited = onFoldersVisited;
        }

        protected override byte TransformEntry(ref FileSystemEntry entry) => 0;

        protected override bool ShouldIncludeEntry(ref FileSystemEntry entry)
        {
            _cancellationToken.ThrowIfCancellationRequested();

            if (entry.IsDirectory || IsReparseOrPlaceholder(entry.Attributes))
                return false;

            _fileCount++;
            long len = Math.Max(0, entry.Length);
            _totalBytes = StorageMetrics.AddSaturated(_totalBytes, len);

            DateTime mtime = entry.LastWriteTimeUtc.UtcDateTime;
            if (mtime > _latestUtc)
                _latestUtc = mtime;

            return false;
        }

        protected override bool ShouldRecurseIntoEntry(ref FileSystemEntry entry)
        {
            _cancellationToken.ThrowIfCancellationRequested();

            if (IsReparseOrPlaceholder(entry.Attributes))
                return false;

            _folderCount++;
            _onFoldersVisited?.Invoke(_folderCount);

            DateTime mtime = entry.LastWriteTimeUtc.UtcDateTime;
            if (mtime > _latestUtc)
                _latestUtc = mtime;

            return true;
        }

        public DirectoryStats ToStats() =>
            new(_totalBytes, _fileCount, _folderCount, _latestUtc == DateTime.MinValue ? DateTime.UtcNow : _latestUtc);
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
