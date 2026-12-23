using System.Diagnostics;

namespace Anything.Core;

/// <summary>
/// The lock (a named mutex) that keeps one Rock Preview running in a session: whoever holds it is the one, and a second
/// start hands it its command line. A copy started with another account's password (Run as administrator, from an account
/// that isn't one) makes a lock this account may not open: that is no reason not to start, let alone to crash.
/// </summary>
public sealed class InstanceLock : IDisposable
{
    readonly Mutex? _mutex;

    InstanceLock(Mutex? mutex, bool owned)
    {
        _mutex = mutex;
        Owned = owned;
    }

    /// <summary>This process holds the lock.</summary>
    public bool Owned { get; }

    /// <summary>The name is taken by another account, or by something that isn't Rock Preview's: the lock says nothing about this account's copy.</summary>
    public bool NotOurs => _mutex is null;

    /// <summary>
    /// Takes the lock, waiting up to <paramref name="wait"/> for the copy that has it to end (a restart's, which can still be
    /// saving). Released by <see cref="Dispose"/>, on the thread that took it.
    /// </summary>
    public static InstanceLock Take(string name, TimeSpan wait)
    {
        var waiting = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                var mutex = new Mutex(false, name);
                var left = wait - waiting.Elapsed;
                try { return new InstanceLock(mutex, mutex.WaitOne(left > TimeSpan.Zero ? left : TimeSpan.Zero)); }
                catch (AbandonedMutexException) { return new InstanceLock(mutex, owned: true); }
            }
            catch (Exception e) when (e is UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
            {
                // It can't be waited on either: it is gone when the copy that made it has ended.
                if (waiting.Elapsed >= wait) return new InstanceLock(null, owned: false);
                Thread.Sleep(100);
            }
        }
    }

    public void Dispose()
    {
        if (_mutex is null) return;
        try { if (Owned) _mutex.ReleaseMutex(); }
        catch (Exception e) when (e is ApplicationException or ObjectDisposedException) { } // released already
        _mutex.Dispose();
    }
}
