using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using SpaceGuard.Core.Common;

namespace SpaceGuard.Core.Safety;

/// <summary>
/// Win32/COM Recycle Bin implementation using <c>IFileOperation</c> with
/// <c>FOF_ALLOWUNDO | FOFX_RECYCLEONDELETE</c> and never falling back to permanent deletion.
/// </summary>
public sealed class WindowsRecycleBinBackend : IRecycleBinBackend
{
    private const string BitBucketRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket";
    private const string BitBucketVolumesRegistryPath = BitBucketRegistryPath + @"\Volume";
    private const int CopyEngineERecycleSizeTooBig = unchecked((int)0x80270022);
    private const int CopyEngineERecycleBinNotFound = unchecked((int)0x80270021);
    private const int CopyEngineESharingViolation = unchecked((int)0x80270005);
    private const int CopyEngineEAccessDenied = unchecked((int)0x80270009);
    private const int Win32SharingViolation = unchecked((int)0x80070020);
    private const int Win32AccessDenied = unchecked((int)0x80070005);
    private const int OperationAborted = unchecked((int)0x80270000);
    private const long FortyGigabytes = 40L * 1024L * 1024L * 1024L;

    public long? ReadRecycleBinLimitBytes(string driveRoot)
    {
        if (string.IsNullOrWhiteSpace(driveRoot))
            return null;

        string normalizedRoot;
        try
        {
            string? root = Path.GetPathRoot(driveRoot.Trim());
            if (string.IsNullOrWhiteSpace(root))
                return null;
            normalizedRoot = root.EndsWith('\\') ? root : root + "\\";
        }
        catch
        {
            return null;
        }

        // 1. Check per-volume BitBucket registry settings by volume GUID.
        string? volumeGuid = TryGetVolumeGuid(normalizedRoot);
        if (!string.IsNullOrEmpty(volumeGuid))
        {
            try
            {
                using RegistryKey? volKey = Registry.CurrentUser.OpenSubKey($@"{BitBucketVolumesRegistryPath}\{volumeGuid}");
                if (volKey != null)
                {
                    if (volKey.GetValue("NukeOnDelete") is int nuke && nuke == 1)
                        return 0;

                    if (volKey.GetValue("MaxCapacity") is int maxCapacityMb && maxCapacityMb > 0)
                        return (long)maxCapacityMb * 1024L * 1024L;
                }
            }
            catch
            {
                // Fall back to global/default calculation below.
            }
        }

        // 2. Fallback: global BitBucket setting or Windows default volume percentage formula.
        try
        {
            using RegistryKey? globalKey = Registry.CurrentUser.OpenSubKey(BitBucketRegistryPath);
            if (globalKey?.GetValue("NukeOnDelete") is int globalNuke && globalNuke == 1)
                return 0;

            long totalDriveBytes = new DriveInfo(normalizedRoot).TotalSize;
            if (totalDriveBytes <= 0)
                return null;

            if (globalKey?.GetValue("Percent") is int percent && percent > 0 && percent <= 100)
                return (long)(totalDriveBytes * (percent / 100.0));

            // Standard Windows Recycle Bin default: 10% of the first 40 GB + 5% of capacity beyond 40 GB.
            long firstSlice = Math.Min(totalDriveBytes, FortyGigabytes);
            long remainingSlice = Math.Max(0, totalDriveBytes - FortyGigabytes);
            return (long)(firstSlice * 0.10 + remainingSlice * 0.05);
        }
        catch
        {
            return null;
        }
    }

    public long GetRecycleBinSizeBytes(string? driveRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(driveRoot))
        {
            return QuerySingleDriveRecycleBin(driveRoot);
        }

        ulong total = 0;
        foreach (DriveInfo drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady || drive.DriveType != DriveType.Fixed)
                    continue;

                ulong size = (ulong)Math.Max(0, QuerySingleDriveRecycleBin(drive.RootDirectory.FullName));
                total = ulong.MaxValue - total < size ? ulong.MaxValue : total + size;
            }
            catch
            {
                // Ignore inaccessible drives.
            }
        }

        return total > long.MaxValue ? long.MaxValue : (long)total;
    }

    public RecycleBinOperationResult SendToRecycleBin(string path, bool isDirectory)
    {
        return RunOnStaThread(() => SendToRecycleBinCore(path));
    }

    public RecycleBinOperationResult EmptyRecycleBin(string? driveRoot = null)
    {
        long before = GetRecycleBinSizeBytes(driveRoot);
        if (before == 0)
        {
            return new RecycleBinOperationResult(true, RecycleBinFailureKind.None, "Recycle Bin is already empty.");
        }

        int hr = NativeMethods.SHEmptyRecycleBinW(
            IntPtr.Zero,
            driveRoot,
            NativeMethods.SHERB_NOCONFIRMATION | NativeMethods.SHERB_NOPROGRESSUI | NativeMethods.SHERB_NOSOUND);

        if (hr == 0)
        {
            return new RecycleBinOperationResult(true, RecycleBinFailureKind.None, "Recycle Bin emptied.");
        }

        // E_UNEXPECTED (0x8000FFFF) can be returned when the Recycle Bin became empty concurrently.
        if (hr == unchecked((int)0x8000FFFF) && GetRecycleBinSizeBytes(driveRoot) == 0)
        {
            return new RecycleBinOperationResult(true, RecycleBinFailureKind.None, "Recycle Bin is empty.");
        }

        return new RecycleBinOperationResult(
            false,
            RecycleBinFailureKind.Failed,
            $"Windows could not empty the Recycle Bin (HRESULT 0x{hr:X8}).",
            hr);
    }

    private static RecycleBinOperationResult SendToRecycleBinCore(string path)
    {
        NativeMethods.IShellItem? shellItem = null;
        NativeMethods.IFileOperation? fileOp = null;

        try
        {
            Guid iidShellItem = NativeMethods.IID_IShellItem;
            int hrItem = NativeMethods.SHCreateItemFromParsingName(path, IntPtr.Zero, ref iidShellItem, out shellItem);
            if (hrItem != 0 || shellItem == null)
                return MapFailure(hrItem, "Could not create Shell item for Recycle Bin operation.");

            Type? opType = Type.GetTypeFromCLSID(NativeMethods.CLSID_FileOperation);
            if (opType == null)
                return new RecycleBinOperationResult(false, RecycleBinFailureKind.Failed, "Windows Shell FileOperation COM class is unavailable.");

            fileOp = (NativeMethods.IFileOperation)Activator.CreateInstance(opType)!;

            // Never omit FOF_ALLOWUNDO / FOFX_RECYCLEONDELETE: guarantees Recycle Bin only.
            uint flags = NativeMethods.FOF_ALLOWUNDO |
                         NativeMethods.FOF_NOCONFIRMATION |
                         NativeMethods.FOF_NOERRORUI |
                         NativeMethods.FOF_SILENT |
                         NativeMethods.FOFX_RECYCLEONDELETE;

            int hrFlags = fileOp.SetOperationFlags(flags);
            if (hrFlags != 0)
                return MapFailure(hrFlags, "Failed to configure Recycle Bin flags.");

            int hrQueue = fileOp.DeleteItem(shellItem, IntPtr.Zero);
            if (hrQueue != 0)
                return MapFailure(hrQueue, "Failed to queue item for the Recycle Bin.");

            int hrPerform = fileOp.PerformOperations();
            if (fileOp.GetAnyOperationsAborted(out bool aborted) == 0 && aborted)
            {
                return new RecycleBinOperationResult(false, RecycleBinFailureKind.Cancelled, "Recycle Bin operation was aborted by Windows.", OperationAborted);
            }

            if (hrPerform != 0)
                return MapFailure(hrPerform, "Windows refused to move the item to the Recycle Bin.");

            return new RecycleBinOperationResult(true, RecycleBinFailureKind.None, "Moved to Recycle Bin.");
        }
        catch (COMException ex)
        {
            return MapFailure(ex.HResult, ex.Message);
        }
        catch (Exception ex)
        {
            return new RecycleBinOperationResult(false, RecycleBinFailureKind.Failed, ex.Message, ex.HResult);
        }
        finally
        {
            if (fileOp != null && Marshal.IsComObject(fileOp))
                Marshal.ReleaseComObject(fileOp);
            if (shellItem != null && Marshal.IsComObject(shellItem))
                Marshal.ReleaseComObject(shellItem);
        }
    }

    private static RecycleBinOperationResult MapFailure(int hr, string fallbackMessage)
    {
        return hr switch
        {
            CopyEngineERecycleSizeTooBig => new RecycleBinOperationResult(
                false,
                RecycleBinFailureKind.TooLargeForRecycleBin,
                "Item exceeds the Windows Recycle Bin size limit; permanent deletion is disabled.",
                hr),
            CopyEngineERecycleBinNotFound => new RecycleBinOperationResult(
                false,
                RecycleBinFailureKind.RecycleBinDisabled,
                "Recycle Bin is unavailable or disabled on this drive.",
                hr),
            Win32SharingViolation or CopyEngineESharingViolation => new RecycleBinOperationResult(
                false,
                RecycleBinFailureKind.InUse,
                "File or folder is currently in use by another process.",
                hr),
            Win32AccessDenied or CopyEngineEAccessDenied => new RecycleBinOperationResult(
                false,
                RecycleBinFailureKind.AccessDenied,
                "Access denied while moving item to the Recycle Bin.",
                hr),
            _ => new RecycleBinOperationResult(
                false,
                RecycleBinFailureKind.Failed,
                $"{fallbackMessage} (HRESULT 0x{hr:X8})",
                hr)
        };
    }

    private static long QuerySingleDriveRecycleBin(string driveRoot)
    {
        try
        {
            var info = new NativeMethods.SHQUERYRBINFO { cbSize = (uint)Marshal.SizeOf<NativeMethods.SHQUERYRBINFO>() };
            int hr = NativeMethods.SHQueryRecycleBinW(driveRoot, ref info);
            if (hr == 0)
                return info.i64Size > long.MaxValue ? long.MaxValue : (long)info.i64Size;
        }
        catch
        {
            // Ignore shell query errors on individual volumes.
        }
        return 0;
    }

    private static string? TryGetVolumeGuid(string driveRoot)
    {
        var sb = new StringBuilder(64);
        if (!NativeMethods.GetVolumeNameForVolumeMountPointW(driveRoot, sb, (uint)sb.Capacity))
            return null;

        string raw = sb.ToString();
        int openBrace = raw.IndexOf('{');
        int closeBrace = raw.IndexOf('}');
        if (openBrace < 0 || closeBrace <= openBrace)
            return null;

        return raw.Substring(openBrace, closeBrace - openBrace + 1);
    }

    private static T RunOnStaThread<T>(Func<T> action)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            return action();

        T? result = default;
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try { result = action(); }
            catch (Exception ex) { captured = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join();

        if (captured != null)
            throw captured;

        return result!;
    }
}
