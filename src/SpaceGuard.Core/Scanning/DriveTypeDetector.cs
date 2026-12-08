using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using SpaceGuard.Core.Common;

namespace SpaceGuard.Core.Scanning;

public enum StorageMediaKind
{
    Unknown,
    Hdd,
    Ssd
}

public interface IDriveTypeDetector
{
    StorageMediaKind Detect(string? pathOrDriveRoot);
}

/// <summary>
/// Detects whether a fixed drive incurs seek penalty (HDD vs SSD/NVMe) via Windows
/// <c>IOCTL_STORAGE_QUERY_PROPERTY</c>, caching results per volume root.
/// Fails safely to <see cref="StorageMediaKind.Unknown"/> when unavailable or denied.
/// </summary>
public sealed class WindowsDriveTypeDetector : IDriveTypeDetector
{
    private readonly ConcurrentDictionary<string, StorageMediaKind> _cache = new(StringComparer.OrdinalIgnoreCase);

    public StorageMediaKind Detect(string? pathOrDriveRoot)
    {
        string? root = ResolveDriveRoot(pathOrDriveRoot);
        if (string.IsNullOrEmpty(root))
            return StorageMediaKind.Unknown;

        return _cache.GetOrAdd(root, DetectUncached);
    }

    private static string? ResolveDriveRoot(string? pathOrDriveRoot)
    {
        try
        {
            string probe = string.IsNullOrWhiteSpace(pathOrDriveRoot)
                ? Environment.GetFolderPath(Environment.SpecialFolder.Windows)
                : pathOrDriveRoot.Trim();

            if (probe.StartsWith(@"\\", StringComparison.Ordinal))
                return null;

            string? root = Path.GetPathRoot(Path.GetFullPath(probe));
            if (string.IsNullOrWhiteSpace(root) || root.Length < 2 || root[1] != ':')
                return null;

            return char.ToUpperInvariant(root[0]) + ":\\";
        }
        catch
        {
            return null;
        }
    }

    private static StorageMediaKind DetectUncached(string driveRoot)
    {
        try
        {
            var info = new DriveInfo(driveRoot);
            if (!info.IsReady || info.DriveType != DriveType.Fixed)
                return StorageMediaKind.Unknown;

            string volumePath = @"\\.\" + driveRoot.TrimEnd('\\');
            StorageMediaKind direct = QuerySeekPenalty(volumePath);
            if (direct != StorageMediaKind.Unknown)
                return direct;

            uint? diskNumber = TryGetFirstPhysicalDiskNumber(volumePath);
            if (diskNumber.HasValue)
            {
                return QuerySeekPenalty($@"\\.\PhysicalDrive{diskNumber.Value}");
            }
        }
        catch
        {
            // Never throw from hardware detection.
        }

        return StorageMediaKind.Unknown;
    }

    private static StorageMediaKind QuerySeekPenalty(string devicePath)
    {
        using SafeFileHandle handle = NativeMethods.CreateFileW(
            devicePath,
            0,
            NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE | NativeMethods.FILE_SHARE_DELETE,
            IntPtr.Zero,
            NativeMethods.OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (handle.IsInvalid)
            return StorageMediaKind.Unknown;

        var query = new NativeMethods.STORAGE_PROPERTY_QUERY
        {
            PropertyId = NativeMethods.StorageDeviceSeekPenaltyProperty,
            QueryType = NativeMethods.PropertyStandardQuery,
            AdditionalParameters = 0
        };

        bool ok = NativeMethods.DeviceIoControlSeekPenalty(
            handle,
            NativeMethods.IOCTL_STORAGE_QUERY_PROPERTY,
            ref query,
            (uint)Marshal.SizeOf<NativeMethods.STORAGE_PROPERTY_QUERY>(),
            out NativeMethods.DEVICE_SEEK_PENALTY_DESCRIPTOR desc,
            (uint)Marshal.SizeOf<NativeMethods.DEVICE_SEEK_PENALTY_DESCRIPTOR>(),
            out uint bytesReturned,
            IntPtr.Zero);

        if (!ok || bytesReturned < (uint)Marshal.SizeOf<NativeMethods.DEVICE_SEEK_PENALTY_DESCRIPTOR>())
            return StorageMediaKind.Unknown;

        return desc.IncursSeekPenalty ? StorageMediaKind.Hdd : StorageMediaKind.Ssd;
    }

    private static uint? TryGetFirstPhysicalDiskNumber(string volumeDevicePath)
    {
        using SafeFileHandle handle = NativeMethods.CreateFileW(
            volumeDevicePath,
            0,
            NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE | NativeMethods.FILE_SHARE_DELETE,
            IntPtr.Zero,
            NativeMethods.OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (handle.IsInvalid)
            return null;

        bool ok = NativeMethods.DeviceIoControlDiskExtents(
            handle,
            NativeMethods.IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS,
            IntPtr.Zero,
            0,
            out NativeMethods.VOLUME_DISK_EXTENTS extents,
            (uint)Marshal.SizeOf<NativeMethods.VOLUME_DISK_EXTENTS>(),
            out uint bytesReturned,
            IntPtr.Zero);

        if (!ok || bytesReturned < 8 || extents.NumberOfDiskExtents == 0)
            return null;

        return extents.Extents.DiskNumber;
    }
}
