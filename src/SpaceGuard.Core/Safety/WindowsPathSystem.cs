using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using SpaceGuard.Core.Common;

namespace SpaceGuard.Core.Safety;

/// <summary>Windows filesystem implementation using Win32 handle resolution and reparse-safe traversal.</summary>
public sealed class WindowsPathSystem : IPathSystem
{
    private const int RecallOnDataAccessAttribute = 0x00400000;
    private const int RecallOnOpenAttribute = 0x00040000;
    private const int SharingViolationHResult = unchecked((int)0x80070020);
    private const int LockViolationHResult = unchecked((int)0x80070021);

    public string? ResolveFinalPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch
        {
            return null;
        }

        if (PathExists(fullPath))
            return ResolveExistingFinalPath(fullPath);

        // Walk up to the deepest existing ancestor so a symlinked/junctioned parent
        // is still resolved even when the leaf does not exist yet.
        var trailingSegments = new Stack<string>();
        string? current = fullPath;

        while (!string.IsNullOrEmpty(current) && !PathExists(current))
        {
            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                return null;

            string segment = Path.GetFileName(current);
            if (string.IsNullOrEmpty(segment))
                return null;

            trailingSegments.Push(segment);
            current = parent;
        }

        if (string.IsNullOrEmpty(current))
            return null;

        string? resolvedAncestor = ResolveExistingFinalPath(current);
        if (string.IsNullOrEmpty(resolvedAncestor))
            return null;

        string combined = resolvedAncestor;
        while (trailingSegments.Count > 0)
            combined = Path.Combine(combined, trailingSegments.Pop());

        try
        {
            return Path.GetFullPath(combined);
        }
        catch
        {
            return null;
        }
    }

    public bool IsReparsePoint(string path)
    {
        try
        {
            if (!PathExists(path))
                return false;

            FileAttributes attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return true;
        }
    }

    public bool PathExists(string path) => File.Exists(path) || Directory.Exists(path);

    public bool FileExists(string path) => File.Exists(path);

    public bool DirectoryExists(string path) => Directory.Exists(path);

    public DriveType GetDriveType(string driveRoot)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(driveRoot))
                return DriveType.Unknown;

            if (driveRoot.StartsWith(@"\\", StringComparison.Ordinal))
                return DriveType.Network;

            string? root = Path.GetPathRoot(driveRoot);
            if (string.IsNullOrWhiteSpace(root))
                return DriveType.Unknown;

            return new DriveInfo(root).DriveType;
        }
        catch
        {
            return DriveType.Unknown;
        }
    }

    public long GetFileSize(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || IsPlaceholderOrReparse(info.Attributes))
                return 0;

            return Math.Max(0, info.Length);
        }
        catch
        {
            return 0;
        }
    }

    public bool IsFileInUse(string path)
    {
        if (!File.Exists(path))
            return false;

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException ex) when (ex.HResult == SharingViolationHResult || ex.HResult == LockViolationHResult)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            // Read-only or ACL-protected files are reported as access denied during delete, not necessarily in-use.
            return false;
        }
        catch
        {
            return false;
        }
    }

    public long ComputeDirectorySizeSafe(string path, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(path) || IsReparsePoint(path))
            return 0;

        long total = 0;
        var pending = new Stack<string>();
        pending.Push(path);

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
                    if (IsPlaceholderOrReparse(entry.Attributes))
                        continue;

                    if (entry is DirectoryInfo dir)
                    {
                        pending.Push(dir.FullName);
                    }
                    else if (entry is FileInfo file)
                    {
                        long len = Math.Max(0, file.Length);
                        total = long.MaxValue - total < len ? long.MaxValue : total + len;
                    }
                }
                catch
                {
                    // Skip unreadable entries without crashing.
                }
            }
        }

        return total;
    }

    private static bool IsPlaceholderOrReparse(FileAttributes attributes)
    {
        int raw = (int)attributes;
        return (attributes & FileAttributes.ReparsePoint) != 0 ||
               (attributes & FileAttributes.Offline) != 0 ||
               (raw & RecallOnDataAccessAttribute) != 0 ||
               (raw & RecallOnOpenAttribute) != 0;
    }

    private static string? ResolveExistingFinalPath(string fullPath)
    {
        using SafeFileHandle handle = NativeMethods.CreateFileW(
            fullPath,
            dwDesiredAccess: 0,
            NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE | NativeMethods.FILE_SHARE_DELETE,
            IntPtr.Zero,
            NativeMethods.OPEN_EXISTING,
            NativeMethods.FILE_FLAG_BACKUP_SEMANTICS,
            IntPtr.Zero);

        if (handle.IsInvalid)
            return null;

        var buffer = new char[1024];
        uint required = NativeMethods.GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, NativeMethods.VOLUME_NAME_DOS);
        if (required == 0)
            return null;

        if (required >= buffer.Length)
        {
            buffer = new char[required + 1];
            required = NativeMethods.GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, NativeMethods.VOLUME_NAME_DOS);
            if (required == 0 || required >= buffer.Length)
                return null;
        }

        string raw = new(buffer, 0, (int)required);
        return StripDevicePrefix(raw);
    }

    private static string StripDevicePrefix(string raw)
    {
        if (raw.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            return @"\\" + raw[@"\\?\UNC\".Length..];

        if (raw.StartsWith(@"\\?\", StringComparison.Ordinal))
            return raw[@"\\?\".Length..];

        return raw;
    }
}
