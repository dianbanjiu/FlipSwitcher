using System;
using System.Threading;

namespace FlipSwitcher.Services;

/// <summary>Owns the named mutex on the application thread, including restart handoff.</summary>
internal sealed class SingleInstanceService : IDisposable
{
    private readonly string _name;
    private Mutex? _mutex;
    internal bool IsOwned { get; private set; }

    internal SingleInstanceService(string name) => _name = name;

    internal bool TryAcquire()
    {
        if (IsOwned) return true;
        _mutex ??= new Mutex(false, _name);
        try
        {
            IsOwned = _mutex.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            IsOwned = true;
        }
        return IsOwned;
    }

    internal bool TryRestart(Func<bool> start)
    {
        Dispose();
        bool started = false;
        try
        {
            started = start();
            return started;
        }
        finally
        {
            if (!started) TryAcquire();
        }
    }

    public void Dispose()
    {
        var mutex = _mutex;
        _mutex = null;
        try
        {
            if (IsOwned) mutex?.ReleaseMutex();
        }
        finally
        {
            IsOwned = false;
            mutex?.Dispose();
        }
    }
}
