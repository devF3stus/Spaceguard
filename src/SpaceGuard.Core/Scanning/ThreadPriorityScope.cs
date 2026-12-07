using System;
using System.Threading;
using SpaceGuard.Core.Common;

namespace SpaceGuard.Core.Scanning;

public interface IThreadPriorityBackend
{
    bool TryBeginBackgroundMode();
    void EndBackgroundMode();
}

public sealed class WindowsThreadPriorityBackend : IThreadPriorityBackend
{
    public bool TryBeginBackgroundMode()
    {
        try
        {
            return NativeMethods.SetThreadPriority(
                NativeMethods.GetCurrentThread(),
                NativeMethods.THREAD_MODE_BACKGROUND_BEGIN);
        }
        catch
        {
            return false;
        }
    }

    public void EndBackgroundMode()
    {
        try
        {
            NativeMethods.SetThreadPriority(
                NativeMethods.GetCurrentThread(),
                NativeMethods.THREAD_MODE_BACKGROUND_END);
        }
        catch
        {
            // Ignore cleanup failures cleanly.
        }
    }
}

/// <summary>
/// Lowers the current worker thread's managed CPU priority and Windows I/O priority
/// (<c>THREAD_MODE_BACKGROUND_BEGIN/END</c>) for synchronous work, always restoring on dispose.
/// Must not span <c>await</c> boundaries.
/// </summary>
public sealed class ThreadPriorityScope : IDisposable
{
    private readonly IThreadPriorityBackend _backend;
    private readonly ThreadPriority _previousPriority;
    private readonly bool _changedManagedPriority;
    private readonly bool _backgroundModeActive;
    private int _disposed;

    public ThreadPriorityScope(IThreadPriorityBackend backend, bool enableBackgroundMode)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));

        if (!enableBackgroundMode)
        {
            _disposed = 1;
            return;
        }

        try
        {
            Thread current = Thread.CurrentThread;
            _previousPriority = current.Priority;
            if (_previousPriority > ThreadPriority.BelowNormal)
            {
                current.Priority = ThreadPriority.BelowNormal;
                _changedManagedPriority = true;
            }
        }
        catch
        {
            _changedManagedPriority = false;
        }

        try
        {
            _backgroundModeActive = _backend.TryBeginBackgroundMode();
        }
        catch
        {
            _backgroundModeActive = false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (_backgroundModeActive)
        {
            try
            {
                _backend.EndBackgroundMode();
            }
            catch
            {
                // Ignore end-mode failures cleanly.
            }
        }

        if (_changedManagedPriority)
        {
            try
            {
                Thread.CurrentThread.Priority = _previousPriority;
            }
            catch
            {
                // Ignore priority restoration failures cleanly.
            }
        }
    }
}
