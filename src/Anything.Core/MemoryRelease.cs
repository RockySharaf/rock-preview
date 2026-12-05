using System.Runtime;

namespace Anything.Core;

/// <summary>
/// Gives memory back after big work (a rescan swapped in, a reading pass done). The collection that compacts and decommits
/// everything stops every thread for about a quarter of a second with a few million entries, and a watched folder can't take
/// changes meanwhile (a copy then overflows its buffer). With no folder watched, that one at once, as before. Otherwise a
/// background collection frees the garbage now without stopping anything, and the full one runs once no change has come in
/// for 2 seconds: a watched system drive is never quiet for 30, but often for 2 (measured on a busy C:\: 7 times a minute).
/// A second background collection 5 seconds after the first often hands much of the memory back meanwhile (the first only
/// frees it inside the process). Given up after 10 minutes of changes.
/// </summary>
/// <remarks>The only place in the app's process that forces a full collection (the service's own process has its own).</remarks>
internal static class MemoryRelease
{
    /// <summary>
    /// How long the watched folders must be quiet before the full collection runs. Short, so that it runs at all on a watched
    /// C:\; a burst big enough to overflow a local buffer (a megabyte, about 2,000 files) in the quarter of a second after
    /// 2 quiet seconds is unlikely, and costs only a catch-up scan nobody sees.
    /// </summary>
    internal const long QuietMs = 2_000;
    /// <summary>When the second background collection runs, after the first.</summary>
    internal const long SettleMs = 5_000;
    /// <summary>A full collection still waiting after this long is dropped.</summary>
    internal const long GiveUpMs = 10 * 60_000;
    /// <summary>The soonest a check is made again (the clock and the timer move in steps of about 16 ms).</summary>
    internal const long MinCheckMs = 20;

    /// <summary>What <see cref="Release"/> (or its timer) does now.</summary>
    internal enum ReleaseStep
    {
        /// <summary>The full, compacting collection.</summary>
        Full,
        /// <summary>A background collection now (the first, or the second, 5 seconds later), the full one later.</summary>
        Background,
        /// <summary>Changes are still coming in: the full one waits.</summary>
        Wait,
        /// <summary>Waited too long: no full collection after all.</summary>
        Drop,
    }

    static readonly object Gate = new();
    static int _watchers;
    static long _lastChange;
    static long _pendingSince; // 0 = nothing waiting (under Gate)
    static bool _settled;      // the waiting request had its second background collection (under Gate)
    static Timer? _timer;      // set only while something waits (under Gate)
    static int _full;
    static int _background;

    /// <summary>Full collections run so far (for tests and probes).</summary>
    internal static int FullCollections => Volatile.Read(ref _full);
    /// <summary>Background collections run so far (for tests and probes).</summary>
    internal static int BackgroundCollections => Volatile.Read(ref _background);
    /// <summary>Whether a full collection is waiting for the watched folders to be quiet.</summary>
    internal static bool FullPending { get { lock (Gate) return _pendingSince != 0; } }
    /// <summary>Folder watchers running now.</summary>
    internal static int Watchers => Math.Max(0, Volatile.Read(ref _watchers));

    /// <summary>A folder watcher started (a FileSystemWatcher that can overflow while the process is stopped).</summary>
    public static void WatcherStarted() => Interlocked.Increment(ref _watchers);

    /// <summary>A folder watcher that <see cref="WatcherStarted"/> counted was closed.</summary>
    public static void WatcherStopped() => Interlocked.Decrement(ref _watchers);

    /// <summary>A watched folder changed (called for every event, so nearly free).</summary>
    public static void ChangeSeen() => Volatile.Write(ref _lastChange, Environment.TickCount64);

    /// <summary>Gives back what big work left behind: at once with no folder watched, else as the class says.</summary>
    public static void Release()
    {
        lock (Gate)
        {
            long now = Environment.TickCount64;
            long lastChange = Volatile.Read(ref _lastChange);
            if (Decide(Watchers, now, lastChange, 0, settled: false) == ReleaseStep.Full)
            {
                _pendingSince = 0;
                CollectFully();
                return;
            }
            // New garbage: freed now without stopping anything, and the full collection's wait starts over.
            CollectInBackground();
            _pendingSince = now;
            _settled = false;
            long next = NextCheckMs(now, lastChange, now, settled: false);
            if (_timer == null) _timer = new Timer(_ => Check(), null, next, Timeout.Infinite);
            else _timer.Change(next, Timeout.Infinite);
        }
    }

    /// <summary>
    /// The decision, without side effects: with no folder watched, or nothing changed for <see cref="QuietMs"/>, the full
    /// collection; a new request otherwise gets a background one, and a second after <see cref="SettleMs"/>; a waiting one
    /// is dropped after <see cref="GiveUpMs"/>.
    /// </summary>
    /// <param name="pendingSince">When the waiting request was made (Environment.TickCount64); 0 for a new request.</param>
    /// <param name="settled">Whether the waiting request had its second background collection.</param>
    internal static ReleaseStep Decide(int watchers, long now, long lastChange, long pendingSince, bool settled)
    {
        if (watchers <= 0 || now - lastChange >= QuietMs) return ReleaseStep.Full;
        if (pendingSince == 0) return ReleaseStep.Background;
        if (now - pendingSince >= GiveUpMs) return ReleaseStep.Drop;
        return !settled && now - pendingSince >= SettleMs ? ReleaseStep.Background : ReleaseStep.Wait;
    }

    /// <summary>
    /// When to look again at a waiting request: as a quiet spell that began with the last change would reach
    /// <see cref="QuietMs"/> (so no such spell is missed, however short the wait for it), or sooner for the second
    /// background collection or giving up. A change meanwhile only moves the next look on.
    /// </summary>
    internal static long NextCheckMs(long now, long lastChange, long pendingSince, bool settled)
    {
        long due = Math.Min(lastChange + QuietMs, pendingSince + GiveUpMs);
        if (!settled) due = Math.Min(due, pendingSince + SettleMs);
        return Math.Max(MinCheckMs, due - now);
    }

    static void Check()
    {
        lock (Gate)
        {
            if (_pendingSince == 0) { StopTimer(); return; }
            long now = Environment.TickCount64, lastChange = Volatile.Read(ref _lastChange);
            switch (Decide(Watchers, now, lastChange, _pendingSince, _settled))
            {
                case ReleaseStep.Full:
                    _pendingSince = 0;
                    StopTimer();
                    CollectFully();
                    return;
                case ReleaseStep.Drop:
                    _pendingSince = 0;
                    StopTimer();
                    return;
                case ReleaseStep.Background:
                    _settled = true;
                    CollectInBackground();
                    break;
            }
            _timer?.Change(NextCheckMs(now, lastChange, _pendingSince, _settled), Timeout.Infinite);
        }
    }

    static void StopTimer()
    {
        _timer?.Dispose();
        _timer = null;
    }

    /// <summary>A gen 2 collection that runs beside the app's threads (stopping them for a millisecond or so).</summary>
    static void CollectInBackground()
    {
        Interlocked.Increment(ref _background);
        GC.Collect(2, GCCollectionMode.Forced, blocking: false);
    }

    /// <summary>Full blocking GC that also compacts the large object heap and decommits free memory.</summary>
    static void CollectFully()
    {
        Interlocked.Increment(ref _full);
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }
}
