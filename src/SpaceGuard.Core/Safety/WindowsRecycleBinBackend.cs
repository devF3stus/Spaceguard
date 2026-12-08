using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.ExceptionServices;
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
    internal const int DefaultBatchChunkSize = 128;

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

    private readonly int _batchChunkSize;

    public WindowsRecycleBinBackend()
        : this(DefaultBatchChunkSize)
    {
    }

    internal WindowsRecycleBinBackend(int batchChunkSize)
    {
        if (batchChunkSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(batchChunkSize), "Batch chunk size must be positive.");
        _batchChunkSize = batchChunkSize;
    }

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

    public IReadOnlyList<RecycleBinOperationResult> SendBatchToRecycleBin(
        IReadOnlyList<(string Path, bool IsDirectory)> items,
        Action<int, RecycleBinOperationResult>? onItemCompleted = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
            return Array.Empty<RecycleBinOperationResult>();

        cancellationToken.ThrowIfCancellationRequested();

        var results = new RecycleBinOperationResult?[items.Count];

        RunOnStaThread(() =>
        {
            for (int offset = 0; offset < items.Count; offset += _batchChunkSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int count = Math.Min(_batchChunkSize, items.Count - offset);
                SendBatchChunkOnSta(items, offset, count, results, onItemCompleted, cancellationToken);
            }

            return 0;
        });

        var finalResults = new RecycleBinOperationResult[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            finalResults[i] = results[i] ?? new RecycleBinOperationResult(
                false,
                RecycleBinFailureKind.Failed,
                "Recycle Bin operation did not return a completion result.");
        }

        return finalResults;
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

    private static void SendBatchChunkOnSta(
        IReadOnlyList<(string Path, bool IsDirectory)> items,
        int offset,
        int count,
        RecycleBinOperationResult?[] results,
        Action<int, RecycleBinOperationResult>? onItemCompleted,
        CancellationToken cancellationToken)
    {
        Type? opType = Type.GetTypeFromCLSID(NativeMethods.CLSID_FileOperation);
        if (opType == null)
        {
            var unavailable = new RecycleBinOperationResult(false, RecycleBinFailureKind.Failed, "Windows Shell FileOperation COM class is unavailable.");
            for (int i = offset; i < offset + count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                results[i] = unavailable;
                onItemCompleted?.Invoke(i, unavailable);
            }
            return;
        }

        NativeMethods.IFileOperation? fileOp = null;
        var queuedShellItems = new List<NativeMethods.IShellItem>(count);
        var queuedIndices = new List<int>(count);
        var parentCache = new Dictionary<string, NativeMethods.IShellItem?>(StringComparer.OrdinalIgnoreCase);
        var sink = new BatchDeleteProgressSink(results, onItemCompleted, cancellationToken);
        uint adviseCookie = 0;
        bool advised = false;

        try
        {
            fileOp = (NativeMethods.IFileOperation)Activator.CreateInstance(opType)!;

            // Never omit FOF_ALLOWUNDO / FOFX_RECYCLEONDELETE: guarantees Recycle Bin only.
            uint flags = NativeMethods.FOF_ALLOWUNDO |
                         NativeMethods.FOF_NOCONFIRMATION |
                         NativeMethods.FOF_NOERRORUI |
                         NativeMethods.FOF_SILENT |
                         NativeMethods.FOFX_RECYCLEONDELETE;

            int hrFlags = fileOp.SetOperationFlags(flags);
            if (hrFlags != 0)
            {
                RecycleBinOperationResult flagFail = MapFailure(hrFlags, "Failed to configure Recycle Bin flags.");
                for (int i = offset; i < offset + count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    results[i] = flagFail;
                    onItemCompleted?.Invoke(i, flagFail);
                }
                return;
            }

            advised = fileOp.Advise(sink, out adviseCookie) == 0;
            Guid iidShellItem = NativeMethods.IID_IShellItem;

            for (int i = offset; i < offset + count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string path = items[i].Path;

                int hrItem = TryCreateShellItemWithParentCache(path, parentCache, ref iidShellItem, out NativeMethods.IShellItem? shellItem);
                if (hrItem != 0 || shellItem == null)
                {
                    if (shellItem != null && Marshal.IsComObject(shellItem))
                        Marshal.ReleaseComObject(shellItem);

                    RecycleBinOperationResult itemFail = MapFailure(hrItem, "Could not create Shell item for Recycle Bin operation.");
                    results[i] = itemFail;
                    onItemCompleted?.Invoke(i, itemFail);
                    continue;
                }

                queuedShellItems.Add(shellItem);
                string? canonicalPath = TryGetFileSystemPath(shellItem);
                sink.RegisterQueuedItem(i, canonicalPath ?? path);

                int hrQueue = fileOp.DeleteItem(shellItem, IntPtr.Zero);
                if (hrQueue != 0)
                {
                    RecycleBinOperationResult queueFail = MapFailure(hrQueue, "Failed to queue item for the Recycle Bin.");
                    results[i] = queueFail;
                    onItemCompleted?.Invoke(i, queueFail);
                    continue;
                }

                queuedIndices.Add(i);
            }

            if (queuedIndices.Count == 0)
                return;

            cancellationToken.ThrowIfCancellationRequested();

            int hrPerform = fileOp.PerformOperations();
            _ = fileOp.GetAnyOperationsAborted(out bool aborted);

            if (cancellationToken.IsCancellationRequested)
                throw new OperationCanceledException(cancellationToken);

            // If Windows aborted or skipped callbacks for any queued items without user cancellation,
            // execute those remaining items individually on the same STA thread so every item gets an exact outcome.
            foreach (int idx in queuedIndices)
            {
                if (results[idx] != null)
                    continue;

                cancellationToken.ThrowIfCancellationRequested();
                RecycleBinOperationResult fallback = SendToRecycleBinCore(items[idx].Path);
                if (!fallback.Succeeded && aborted && hrPerform != 0 && fallback.FailureKind == RecycleBinFailureKind.Failed)
                    fallback = MapFailure(hrPerform, fallback.Message);

                results[idx] = fallback;
                onItemCompleted?.Invoke(idx, fallback);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (COMException ex)
        {
            RecycleBinOperationResult comFail = MapFailure(ex.HResult, ex.Message);
            for (int i = offset; i < offset + count; i++)
            {
                if (results[i] == null)
                {
                    results[i] = comFail;
                    onItemCompleted?.Invoke(i, comFail);
                }
            }
        }
        catch (Exception ex)
        {
            var errFail = new RecycleBinOperationResult(false, RecycleBinFailureKind.Failed, ex.Message, ex.HResult);
            for (int i = offset; i < offset + count; i++)
            {
                if (results[i] == null)
                {
                    results[i] = errFail;
                    onItemCompleted?.Invoke(i, errFail);
                }
            }
        }
        finally
        {
            if (advised && fileOp != null)
            {
                try { _ = fileOp.Unadvise(adviseCookie); } catch { }
            }

            if (fileOp != null && Marshal.IsComObject(fileOp))
                Marshal.ReleaseComObject(fileOp);

            foreach (NativeMethods.IShellItem item in queuedShellItems)
            {
                if (Marshal.IsComObject(item))
                    Marshal.ReleaseComObject(item);
            }

            foreach (NativeMethods.IShellItem? parentItem in parentCache.Values)
            {
                if (parentItem != null && Marshal.IsComObject(parentItem))
                    Marshal.ReleaseComObject(parentItem);
            }
        }
    }

    private static int TryCreateShellItemWithParentCache(
        string path,
        Dictionary<string, NativeMethods.IShellItem?> parentCache,
        ref Guid iidShellItem,
        out NativeMethods.IShellItem? shellItem)
    {
        string? parentDir = Path.GetDirectoryName(path);
        string fileName = Path.GetFileName(path);

        if (!string.IsNullOrEmpty(parentDir) && !string.IsNullOrEmpty(fileName))
        {
            if (!parentCache.TryGetValue(parentDir, out NativeMethods.IShellItem? parentItem))
            {
                int hrParent = NativeMethods.SHCreateItemFromParsingName(parentDir, IntPtr.Zero, ref iidShellItem, out NativeMethods.IShellItem? resolvedParent);
                if (hrParent == 0 && resolvedParent != null)
                {
                    parentItem = resolvedParent;
                }
                else
                {
                    if (resolvedParent != null && Marshal.IsComObject(resolvedParent))
                        Marshal.ReleaseComObject(resolvedParent);
                    parentItem = null;
                }

                parentCache[parentDir] = parentItem;
            }

            if (parentItem != null)
            {
                int hrRel = NativeMethods.SHCreateItemFromRelativeName(parentItem, fileName, IntPtr.Zero, ref iidShellItem, out shellItem);
                if (hrRel == 0 && shellItem != null)
                    return 0;

                if (shellItem != null && Marshal.IsComObject(shellItem))
                    Marshal.ReleaseComObject(shellItem);
                shellItem = null;
            }
        }

        return NativeMethods.SHCreateItemFromParsingName(path, IntPtr.Zero, ref iidShellItem, out shellItem);
    }

    private static string? TryGetFileSystemPath(NativeMethods.IShellItem? shellItem)
    {
        if (shellItem == null)
            return null;

        IntPtr pszName = IntPtr.Zero;
        try
        {
            int hr = shellItem.GetDisplayName(NativeMethods.SIGDN_FILESYSPATH, out pszName);
            return hr == 0 && pszName != IntPtr.Zero
                ? Marshal.PtrToStringUni(pszName)
                : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (pszName != IntPtr.Zero)
                Marshal.FreeCoTaskMem(pszName);
        }
    }

    private sealed class BatchDeleteProgressSink : NativeMethods.IFileOperationProgressSink
    {
        private readonly Dictionary<string, Queue<int>> _indicesByPath = new(StringComparer.OrdinalIgnoreCase);
        private readonly Queue<int> _fallbackOrder = new();
        private readonly RecycleBinOperationResult?[] _results;
        private readonly Action<int, RecycleBinOperationResult>? _onItemCompleted;
        private readonly CancellationToken _cancellationToken;

        public BatchDeleteProgressSink(
            RecycleBinOperationResult?[] results,
            Action<int, RecycleBinOperationResult>? onItemCompleted,
            CancellationToken cancellationToken)
        {
            _results = results;
            _onItemCompleted = onItemCompleted;
            _cancellationToken = cancellationToken;
        }

        public void RegisterQueuedItem(int globalIndex, string keyPath)
        {
            if (!string.IsNullOrEmpty(keyPath))
            {
                if (!_indicesByPath.TryGetValue(keyPath, out Queue<int>? queue))
                {
                    queue = new Queue<int>();
                    _indicesByPath[keyPath] = queue;
                }
                queue.Enqueue(globalIndex);
            }

            _fallbackOrder.Enqueue(globalIndex);
        }

        public int StartOperations() => _cancellationToken.IsCancellationRequested ? OperationAborted : 0;
        public int FinishOperations(int hrResult) => 0;
        public int PreRenameItem(uint dwFlags, NativeMethods.IShellItem psiItem, string pszNewName) => 0;
        public int PostRenameItem(uint dwFlags, NativeMethods.IShellItem psiItem, string pszNewName, int hrRename, NativeMethods.IShellItem? psiNewlyCreated) => 0;
        public int PreMoveItem(uint dwFlags, NativeMethods.IShellItem psiItem, NativeMethods.IShellItem psiDestinationFolder, string pszNewName) => 0;
        public int PostMoveItem(uint dwFlags, NativeMethods.IShellItem psiItem, NativeMethods.IShellItem psiDestinationFolder, string pszNewName, int hrMove, NativeMethods.IShellItem? psiNewlyCreated) => 0;
        public int PreCopyItem(uint dwFlags, NativeMethods.IShellItem psiItem, NativeMethods.IShellItem psiDestinationFolder, string pszNewName) => 0;
        public int PostCopyItem(uint dwFlags, NativeMethods.IShellItem psiItem, NativeMethods.IShellItem psiDestinationFolder, string pszNewName, int hrCopy, NativeMethods.IShellItem? psiNewlyCreated) => 0;

        public int PreDeleteItem(uint dwFlags, NativeMethods.IShellItem psiItem) =>
            _cancellationToken.IsCancellationRequested ? OperationAborted : 0;

        public int PostDeleteItem(uint dwFlags, NativeMethods.IShellItem psiItem, int hrDelete, NativeMethods.IShellItem? psiNewlyCreated)
        {
            int index = DequeueItemIndex(psiItem);
            if (index >= 0 && _results[index] == null)
            {
                RecycleBinOperationResult res = hrDelete >= 0
                    ? new RecycleBinOperationResult(true, RecycleBinFailureKind.None, "Moved to Recycle Bin.")
                    : MapFailure(hrDelete, "Windows refused to move the item to the Recycle Bin.");

                _results[index] = res;
                _onItemCompleted?.Invoke(index, res);
            }

            return _cancellationToken.IsCancellationRequested ? OperationAborted : 0;
        }

        public int PreNewItem(uint dwFlags, NativeMethods.IShellItem psiDestinationFolder, string pszNewName) => 0;
        public int PostNewItem(uint dwFlags, NativeMethods.IShellItem psiDestinationFolder, string pszNewName, string? pszTemplateName, uint dwFileAttributes, int hrNew, NativeMethods.IShellItem? psiNewItem) => 0;
        public int UpdateProgress(uint iWorkTotal, uint iWorkSoFar) => _cancellationToken.IsCancellationRequested ? OperationAborted : 0;
        public int ResetTimer() => 0;
        public int PauseTimer() => 0;
        public int ResumeTimer() => 0;

        private int DequeueItemIndex(NativeMethods.IShellItem psiItem)
        {
            string? path = TryGetFileSystemPath(psiItem);
            if (!string.IsNullOrEmpty(path) && _indicesByPath.TryGetValue(path, out Queue<int>? queue))
            {
                while (queue.Count > 0)
                {
                    int idx = queue.Dequeue();
                    if (_results[idx] == null)
                        return idx;
                }
            }

            while (_fallbackOrder.Count > 0)
            {
                int idx = _fallbackOrder.Dequeue();
                if (_results[idx] == null)
                    return idx;
            }

            return -1;
        }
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
            ExceptionDispatchInfo.Capture(captured).Throw();

        return result!;
    }
}
