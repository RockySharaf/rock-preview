using Anything.Core.Content.Indexing;

namespace Anything.Core.Indexing;

/// <summary>
/// For files the program keeps open on a drive that may be taken out (the thumbnails, when they are kept on an external
/// disk): closes them when Windows is about to eject the drive, or lock or dismount its volume, so Safely Remove Hardware
/// works, and opens them again once that was called off or the drive is back.
/// <para>All of it runs on the thread of a device watcher of its own, one step after the other; a disk that sleeps keeps
/// only that thread waiting.</para>
/// </summary>
public sealed class DriveUse : IDisposable
{
    readonly Func<string?> _root;
    readonly Action _letGo, _takeUp;
    readonly DeviceWatcher _devices = new();
    readonly Timer _again;
    readonly int _againMs;
    IDisposable? _watch;
    bool _away;
    volatile bool _disposed;

    /// <summary>
    /// Watches the drive of <paramref name="folder"/>. <paramref name="letGo"/> closes the files and returns once they
    /// are: Windows waits for it. <paramref name="takeUp"/> opens them again. Both are called on a thread of this object's
    /// own, <paramref name="takeUp"/> only after <paramref name="letGo"/>.
    /// </summary>
    public DriveUse(string folder, Action letGo, Action takeUp) : this(() => ContentNative.VolumePathOf(folder), letGo, takeUp) { }

    /// <summary>Tests: a folder stands for the drive.</summary>
    internal DriveUse(Func<string?> root, Action letGo, Action takeUp, int againMs = 30_000)
    {
        _root = root;
        _letGo = letGo;
        _takeUp = takeUp;
        _againMs = againMs;
        _again = new Timer(_ => _devices.Post(LookAgain));
        _devices.VolumesChanged += Look; // raised on the watcher's thread
        _devices.Post(Look);
    }

    /// <summary>
    /// Whether the drive of <paramref name="folder"/> can be taken out: any local one but Windows' own, as external hard
    /// disks report as fixed. Doesn't wait for the drive.
    /// </summary>
    public static bool CanBeTakenOut(string folder)
    {
        try
        {
            if (Path.GetPathRoot(Path.GetFullPath(folder)) is not { Length: 3 } root) return false; // \\server\share
            string? windows = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
            return !root.Equals(windows, StringComparison.OrdinalIgnoreCase) && new DriveInfo(root).DriveType != DriveType.Network;
        }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Tests: the watcher, and its registration for the drive (0 while there is none).</summary>
    internal (DeviceWatcher Devices, nint Notify) Registration => (_devices, (Volatile.Read(ref _watch) as DeviceWatcher.Watch)?.Notify ?? 0);

    /// <summary>With the drive there and not watched yet: watches it, and takes up what was let go of.</summary>
    void Look()
    {
        if (_disposed || _watch != null) return;
        if (Root() is { } root) Volatile.Write(ref _watch, _devices.WatchRemoval(root, release: LetGo, ejectFailed: Stays, gone: Gone));
        if (_watch == null) { Again(); return; } // the next drive to arrive may be it
        if (!_away) return;
        _away = false;
        _takeUp();
    }

    /// <summary>The drive, when it can be read.</summary>
    string? Root() => _root() is { } root && Directory.Exists(root) ? root : null;

    /// <summary>
    /// Looks again after half a minute, for as long as the files are let go of or the drive isn't watched: one that was
    /// unlocked (BitLocker), or mounted again, doesn't always say so.
    /// </summary>
    void Again() => _again.Change(_againMs, Timeout.Infinite);

    void LookAgain()
    {
        if (_disposed || _watch != null && !_away) return;
        if (_watch is { } old)
        {
            if (Root() == null) { Again(); return; }
            old.Dispose(); // nobody said how the eject or the lock ended
            Volatile.Write(ref _watch, null);
        }
        Look();
    }

    void LetGo()
    {
        if (_disposed || _away) return;
        _away = true;
        _letGo();
        _again.Change(4 * _againMs, Timeout.Infinite); // Windows may be asking other programs still, slow ones
    }

    /// <summary>The drive stays after all. Its watch ended with that notification.</summary>
    void Stays()
    {
        Volatile.Write(ref _watch, null);
        Look();
    }

    /// <summary>The drive was taken out, ejected first or not: what is open on it is dead either way.</summary>
    void Gone()
    {
        Volatile.Write(ref _watch, null);
        LetGo();
    }

    public void Dispose()
    {
        _disposed = true;
        _again.Dispose();
        _devices.Dispose();
    }
}
