using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using SpaceGuard.Core.Common;

namespace SpaceGuard.Core.Dashboard;

/// <summary>
/// Fast NTFS Master File Table directory index using <c>FSCTL_ENUM_USN_DATA</c>.
/// Returns <c>null</c> cleanly on unprivileged runs, non-NTFS volumes, or errors so the caller can fall back.
/// </summary>
public static class NtfsMftDirectoryIndex
{
    private const ulong RootFrnMask = 0x0000FFFFFFFFFFFFUL;

    private readonly record struct DirNode(ulong ParentFrn, string Name);

    public static IReadOnlyList<string>? TryEnumerateDirectories(string driveRoot, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(driveRoot))
            return null;

        string normalizedRoot;
        try
        {
            string? root = Path.GetPathRoot(driveRoot);
            if (string.IsNullOrWhiteSpace(root))
                return null;
            normalizedRoot = root.EndsWith('\\') ? root : root + "\\";

            var driveInfo = new DriveInfo(normalizedRoot);
            if (!driveInfo.IsReady ||
                driveInfo.DriveType != DriveType.Fixed ||
                !string.Equals(driveInfo.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }
        catch
        {
            return null;
        }

        string volumeDevicePath = @"\\.\" + normalizedRoot.TrimEnd('\\');

        try
        {
            using SafeFileHandle volumeHandle = NativeMethods.CreateFileW(
                volumeDevicePath,
                NativeMethods.GENERIC_READ,
                NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE | NativeMethods.FILE_SHARE_DELETE,
                IntPtr.Zero,
                NativeMethods.OPEN_EXISTING,
                0,
                IntPtr.Zero);

            if (volumeHandle.IsInvalid)
                return null;

            if (!NativeMethods.DeviceIoControlQueryUsn(
                    volumeHandle,
                    NativeMethods.FSCTL_QUERY_USN_JOURNAL,
                    IntPtr.Zero,
                    0,
                    out NativeMethods.USN_JOURNAL_DATA_V0 journal,
                    (uint)Marshal.SizeOf<NativeMethods.USN_JOURNAL_DATA_V0>(),
                    out _,
                    IntPtr.Zero))
            {
                return null;
            }

            var directories = new Dictionary<ulong, DirNode>(65536);
            var enumData = new NativeMethods.MFT_ENUM_DATA_V0
            {
                StartFileReferenceNumber = 0,
                LowUsn = 0,
                HighUsn = journal.NextUsn
            };

            byte[] buffer = new byte[64 * 1024];
            uint enumDataSize = (uint)Marshal.SizeOf<NativeMethods.MFT_ENUM_DATA_V0>();

            while (NativeMethods.DeviceIoControlEnumUsn(
                       volumeHandle,
                       NativeMethods.FSCTL_ENUM_USN_DATA,
                       ref enumData,
                       enumDataSize,
                       buffer,
                       (uint)buffer.Length,
                       out uint bytesReturned,
                       IntPtr.Zero))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (bytesReturned <= 8)
                    break;

                int offset = 8;
                while (offset + 60 <= bytesReturned)
                {
                    uint recordLength = BitConverter.ToUInt32(buffer, offset);
                    if (recordLength < 60 || offset + recordLength > bytesReturned)
                        break;

                    ushort majorVersion = BitConverter.ToUInt16(buffer, offset + 4);
                    if (majorVersion != 2)
                        return null;

                    uint attributes = BitConverter.ToUInt32(buffer, offset + 52);
                    const uint dirAttr = (uint)FileAttributes.Directory;
                    const uint reparseAttr = (uint)FileAttributes.ReparsePoint;

                    if ((attributes & dirAttr) != 0 && (attributes & reparseAttr) == 0)
                    {
                        ulong frn = BitConverter.ToUInt64(buffer, offset + 8) & RootFrnMask;
                        ulong parentFrn = BitConverter.ToUInt64(buffer, offset + 16) & RootFrnMask;
                        ushort nameLen = BitConverter.ToUInt16(buffer, offset + 56);
                        ushort nameOffset = BitConverter.ToUInt16(buffer, offset + 58);

                        if (nameLen > 0 && nameOffset >= 60 && offset + nameOffset + nameLen <= offset + recordLength)
                        {
                            string name = Encoding.Unicode.GetString(buffer, offset + nameOffset, nameLen);
                            directories[frn] = new DirNode(parentFrn, name);
                        }
                    }

                    offset += (int)recordLength;
                }

                ulong nextStart = BitConverter.ToUInt64(buffer, 0);
                if (nextStart <= enumData.StartFileReferenceNumber)
                    break;
                enumData.StartFileReferenceNumber = nextStart;
            }

            if (directories.Count == 0)
                return null;

            return ReconstructFullPaths(normalizedRoot, directories, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static IReadOnlyList<string> ReconstructFullPaths(
        string driveRoot,
        Dictionary<ulong, DirNode> nodes,
        CancellationToken cancellationToken)
    {
        string rootTrimmed = driveRoot.TrimEnd('\\');
        var resolved = new Dictionary<ulong, string>(nodes.Count);
        var result = new List<string>(nodes.Count + 1) { driveRoot };
        var stack = new Stack<(ulong Frn, string Name)>(32);

        foreach (ulong startFrn in nodes.Keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (resolved.ContainsKey(startFrn))
                continue;

            stack.Clear();
            ulong current = startFrn;
            string? basePath = null;
            int depth = 0;

            while (depth++ < 256)
            {
                if (resolved.TryGetValue(current, out string? known))
                {
                    basePath = known;
                    break;
                }

                if (!nodes.TryGetValue(current, out DirNode node))
                {
                    // Reached the volume root FRN (typically 5).
                    basePath = rootTrimmed;
                    break;
                }

                stack.Push((current, node.Name));
                if (node.ParentFrn == current)
                {
                    basePath = rootTrimmed;
                    break;
                }
                current = node.ParentFrn;
            }

            if (basePath == null)
                continue;

            string running = basePath;
            while (stack.Count > 0)
            {
                (ulong frn, string name) = stack.Pop();
                running = running + "\\" + name;
                if (!resolved.ContainsKey(frn))
                {
                    resolved[frn] = running;
                    result.Add(running);
                }
            }
        }

        return result;
    }
}
