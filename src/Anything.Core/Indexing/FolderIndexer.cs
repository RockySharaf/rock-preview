using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Anything.Core.Indexing;

/// <summary>(parent id, name) key, compared case-insensitively.</summary>
internal readonly record struct ChildKey(int Parent, string Name);

internal sealed class ChildKeyComparer : IEqualityComparer<ChildKey>
{
    public static readonly ChildKeyComparer Instance = new();
    public bool Equals(ChildKey x, ChildKey y) => x.Parent == y.Parent && string.Equals(x.Name, y.Name, StringComparison.OrdinalIgnoreCase);
    public int GetHashCode(ChildKey k) => HashCode.Combine(k.Parent, StringComparer.OrdinalIgnoreCase.GetHashCode(k.Name));
}

/// <summary>
/// Indexes a folder tree (or a whole non-NTFS / non-elevated drive) by directory scanning, and keeps it current
/// with a <see cref="FileSystemWatcher"/>. Paths are resolved to ids through a (parent, name) → id dictionary.
/// A root that can't be reached (a network share offline, a drive unplugged) keeps its indexed entries and is
/// marked <see cref="RootStatus.Offline"/> until a later scan succeeds. Changes show while a scan runs too: a rescan
/// applies them to the copy being replaced and makes them right again on the new copy once it is swapped in, and a
/// first scan applies them as soon as the folders they are in have been read (<see cref="ScanSession"/>). On a drive with
/// a change journal only the first scan reads everything: after that Windows tells which folders changed, and only those
/// are read again (<see cref="FollowJournal"/>).
/// </summary>
internal sealed partial class FolderIndexer : RootIndexer
{
    enum EventKind : byte { Created, Deleted, Changed, Renamed }
    readonly record struct FsEvent(EventKind Kind, string Path, string? OldPath);

    /// <summary>A local root's change buffer grows to this at most, doubling at each overflow.</summary>
    const int MaxWatchBuffer = 8 << 20;
    /// <summary>A share refuses a change buffer bigger than this (ERROR_INVALID_PARAMETER).</summary>
    const int NetworkWatchBuffer = 64 * 1024;
    /// <summary>ERROR_INVALID_PARAMETER: what a share answers a change buffer over 64 KB with.</summary>
    const int ErrorInvalidParameter = 87;
    /// <summary>A share's errors this close together turn its watcher off for as long (scheduled rescans keep it current).</summary>
    const long NetworkPauseMs = 10 * 60_000;
    /// <summary>A local watcher that failed is tried again after this long, doubling with each failure in a row...</summary>
    const long LocalRetryMs = 30_000;
    /// <summary>...up to this.</summary>
    const long MaxLocalRetryMs = 10 * 60_000;
    /// <summary>A watcher that ran this long before failing starts the count of failures in a row over.</summary>
    const long HealthyWatcherMs = 10 * 60_000;
    /// <summary>
    /// A share's directory cache (10 s by default) can list a folder without a file its change was already seen for:
    /// changes seen this recently are made right again on a new copy of a network root.
    /// </summary>
    const long NetworkRecentMs = 15_000;

    Dictionary<ChildKey, int> _children = new(ChildKeyComparer.Instance);
    readonly ConcurrentQueue<FsEvent> _events = new();
    readonly AutoResetEvent _wake = new(false);
    readonly object _gate = new();
    readonly StrongBox<long> _progress = new();
    FileSystemWatcher? _watcher;
    Thread? _thread;
    CancellationTokenSource? _cts;
    volatile bool _scanning;
    bool _disposed;
    // A share whose change notifications fail or overflow every time would otherwise be rescanned in a loop: after two
    // watcher errors close together (overflows count too, as a share's buffer can't grow), the watcher stays off for a
    // while and scheduled rescans keep the root current. A local root is never paused that long: its watcher is tried
    // again after 30 seconds, then a minute, and so on, and an overflow grows its buffer instead (but a link to a share,
    // whose buffer can't grow either, is paused after two overflows as a share is: _bufferRefused).
    long _lastWatcherError; // 0 = none yet
    long _watcherRetryAfter;
    int _watcherFailures;
    long _watcherStartedAt;
    bool _creatingWatcher;
    /// <summary>
    /// Watcher errors other than overflows, counted: one that comes while a watcher is being made (Windows can report a
    /// refused watch on a thread of its own before the watcher is kept) means that watcher is dead, and it isn't kept.
    /// </summary>
    int _watcherErrors;
    /// <summary>
    /// The system refused this root a change buffer over 64 KB: a folder that is a link to a share, which the plan takes
    /// for a local one. Its buffer stays at 64 KB from then on, and its overflows pause it as a share's do.
    /// </summary>
    bool _bufferRefused;
    int _watchBuffer;
    /// <summary>The watcher's buffer overflowed: handled on the monitor thread (a catch-up scan; a bigger buffer if local).</summary>
    volatile bool _overflowed;
    /// <summary>Bumped by StopMonitoring: a watcher built meanwhile (outside the lock) is thrown away, not published.</summary>
    int _monitorEpoch;
    /// <summary>The scan under way, as the change events see it; null when none (under <see cref="RootIndexer.Sync"/>).</summary>
    ScanSession? _session;
    /// <summary>The replay of a session's changes under way (only then; under Sync).</summary>
    Replay? _replay;
    /// <summary>A network root's changes of the last 15 seconds, for the next rescan's session (under Sync).</summary>
    readonly Queue<(long At, FsEvent Event)> _recent = new();
    /// <summary>
    /// Changes that couldn't be read, as their file or folder wasn't at its path any more by then, and when that was: a
    /// folder above renamed meanwhile (a package unpacked into pkg.tmp, then renamed) has its own change coming, which
    /// reads them under the new name (under Sync).
    /// </summary>
    readonly Dictionary<string, long> _missed = new(StringComparer.OrdinalIgnoreCase);
    const long MissedMs = 30_000;
    const int MaxMissed = 10_000;

    public FolderIndexer(IIndexerHost host, string rootPath, bool explicitRoot = false) : base(host, rootPath, explicitRoot) { }

    /// <summary>
    /// The change buffer a watcher starts with: 64 KB unless the host says more. A local root's doubles at each overflow
    /// (up to 8 MB); a share's stays at 64 KB, the most it accepts, and so does a local folder's once the system refused
    /// it more (a link to a share).
    /// </summary>
    internal int WatchBuffer { get; init; } = NetworkWatchBuffer;

    /// <summary>The change buffer the next (or current) watcher has.</summary>
    internal int WatchBufferBytes
    {
        get { lock (_gate) return CurrentWatchBuffer; }
    }

    int CurrentWatchBuffer => IsNetwork ? NetworkWatchBuffer : Math.Clamp(_watchBuffer > 0 ? _watchBuffer : WatchBuffer, 4096, LargestWatchBuffer);

    /// <summary>The most this root's buffer may grow to: 8 MB, or 64 KB once the system refused it more (a link to a share).</summary>
    int LargestWatchBuffer => _bufferRefused ? NetworkWatchBuffer : MaxWatchBuffer;

    /// <summary>
    /// Test hook: called with each new watcher just after it starts, before it is kept (outside the lock). A test raises
    /// the error a share sends back there, which can come before the watcher is kept.
    /// </summary>
    internal Action<FileSystemWatcher>? WatcherStartedForTest { get; set; }

    /// <summary>The clock for watcher retries and pauses (Environment.TickCount64; tests move their own).</summary>
    internal Func<long> Ticks { get; init; } = () => Environment.TickCount64;

    /// <summary>Distinct paths a scan session keeps; past that the root is read once more instead.</summary>
    internal int MaxSessionPaths { get; init; } = 100_000;

    /// <summary>
    /// Folders a session may read again whole once the new copy is in (each removal walks the whole index); past that the
    /// root is read once more instead.
    /// </summary>
    internal int MaxRefreshedFolders { get; init; } = 256;

    /// <summary>Test hook: called once a rescan has read the tree, before the new copy is swapped in (outside the lock).</summary>
    internal Action? BeforeSwapForTest { get; set; }

    /// <summary>Test hook: called with each folder's path before a first scan adds its entries (outside the lock).</summary>
    internal Action<string>? BeforeFolderCommitForTest { get; set; }

    public override RootKind Kind => RootKind.Folder;

    public override long ProgressCount => Interlocked.Read(ref _progress.Value);

    /// <summary>Whether a scan of it runs now (for tests and probes).</summary>
    internal bool Scanning => _scanning;

    /// <summary>
    /// Whether its scan (the one under way, else the next) reads again a root that already has its entries: all searchable
    /// meanwhile, and changes show as they come. Not its first scan. A copy saved by a run that read the drive another way
    /// (the Store's helper) counts too, though a folder scan doesn't take it as <see cref="Complete"/>.
    /// </summary>
    internal bool CatchingUp => _scanning ? _catchingUp : RootId >= 0;
    volatile bool _catchingUp;

    /// <summary>
    /// Only once a scan finished: a first scan adds entries as it goes, and one cut short is saved with no scan time (as
    /// is the copy of a mapped drive since mapped to another share, which is scanned again).
    /// </summary>
    public override bool Complete => RootId >= 0 && (LastScanUtc > 0 || _loadedWhole);

    /// <summary>
    /// The database keeps how far the drive's change journal was followed. Without a journal, when the last full scan
    /// finished, and for a mapped drive which share it was: Z: mapped to another share since must not come back with the old
    /// files. (A version from before journals takes a journal's id for another share, and reads the drive again.)
    /// </summary>
    public override (ulong JournalId, long NextUsn) JournalPosition =>
        _journalId != 0 && !_readAnotherWay ? (_journalId, _journalUsn) : (ShareStamp, LastScanUtc);

    ulong ShareStamp => StampOf(Plan?.Share);

    static ulong StampOf(string? share)
    {
        if (share is not { Length: > 0 }) return 0;
        ulong h = 14695981039346656037; // FNV-1a: stable across runs, unlike string.GetHashCode
        foreach (char c in share.ToUpperInvariant()) h = (h ^ c) * 1099511628211;
        return h == 0 ? 1 : h;
    }

    /// <summary>A mapped network drive, by its letter or by its share: not a folder in one.</summary>
    internal bool WholeShare => IsNetwork && Plan != null && IsWholeShare(Plan);

    static bool IsWholeShare(PlannedRoot p) => p.Share is { Length: > 0 } share && IsWholeShare(p.Name, share);

    static bool IsWholeShare(string name, string share) =>
        name.Length == 2 && name[1] == ':' || string.Equals(name, share.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a saved root is the same share as this one, both of them whole, whatever each is called.</summary>
    internal bool IsSameShare(LoadedRoot saved) => WholeShare && saved.JournalId == ShareStamp && IsWholeShare(NormalizeRootName(saved.Path), Plan!.Share!);

    /// <summary>Whether a planned root is the same share as this one, both of them whole, whatever each is called.</summary>
    internal bool IsSameShare(PlannedRoot planned) => WholeShare && planned.Network && IsWholeShare(planned) && StampOf(planned.Share) == ShareStamp;

    /// <summary>
    /// Goes on with the entries of <paramref name="from"/>, stopped: the same share under another name (a mapped drive whose
    /// letter came while the app ran as administrator).
    /// </summary>
    internal void TakeOver(FolderIndexer from)
    {
        lock (from.Sync)
        {
            lock (Sync)
            {
                if (from.RootId < 0) return;
                Index.Rename(from.RootId, RootName, FileIndex.NoParent);
                (RootId, _children, LastScanUtc) = (from.RootId, from._children, from.LastScanUtc);
                (RulesStamp, HasDateAccessed) = (from.RulesStamp, from.HasDateAccessed);
                from.RootId = -1;
                from._children = new Dictionary<ChildKey, int>(ChildKeyComparer.Instance);
            }
        }
    }

    /// <summary>
    /// Whether an error at the root keeps the indexed entries (the root is offline) rather than emptying it (the folder
    /// was deleted, or a local folder can't be read). A network root empties only when its share answers and the folder
    /// is gone: a changed password or a refused connection says nothing about the files.
    /// </summary>
    bool KeepsEntries(int error) => FolderScanner.IsOffline(RootName, error) || (IsNetwork && error != 3);

    /// <summary>The drive (or connection) can break partway, so a broken listing must not replace the indexed copy.</summary>
    bool FailOnBrokenConnection => IsNetwork || DriveKind is DriveKind.Removable or DriveKind.Optical;

    string Prefix => RootName + "\\";

    public override bool AttachLoaded(LoadedRoot loaded)
    {
        lock (Sync)
        {
            var map = new Dictionary<ChildKey, int>(loaded.Ids.Length, ChildKeyComparer.Instance);
            Index.Lock.EnterReadLock();
            try
            {
                for (int i = 1; i < loaded.Ids.Length; i++)
                {
                    int id = loaded.Ids[i];
                    map[new ChildKey(Index.Parent(id), Index.Name(id))] = id;
                }
            }
            finally { Index.Lock.ExitReadLock(); }
            _children = map;
            RootId = loaded.RootId;
            HasDateAccessed = loaded.HasDateAccessed;
            LastScanUtc = loaded.JournalId == ShareStamp ? loaded.NextUsn : 0; // another share now: scan it, don't resume
            AttachPosition(loaded);
        }
        return false; // never current as it is: caught up from the journal, or read again (all searchable meanwhile)
    }

    /// <summary>Whether a loaded root was fully scanned less than <paramref name="age"/> ago.</summary>
    public bool ScannedWithin(TimeSpan age)
    {
        if (RootId < 0 || LastScanUtc <= 0) return false;
        var since = DateTime.UtcNow - DateTime.FromFileTimeUtc(LastScanUtc);
        return since >= TimeSpan.Zero && since < age;
    }

    /// <summary>
    /// For entries loaded from the database and scanned recently (a network root at startup): checks the root can be
    /// reached and watches it, without rescanning. Unreachable: keeps the entries and goes offline.
    /// </summary>
    /// <returns>False when it needs a scan after all (the root answers but the folder is gone, say).</returns>
    public bool ResumeLoaded(CancellationToken ct)
    {
        int error = FolderScanner.ProbeRoot(RootName, ct);
        if (error != 0)
        {
            if (!KeepsEntries(error)) return false;
            GoOffline(new RootUnavailableException(RootName, error, offline: true));
            return true;
        }
        Status = RootStatus.Ready;
        EnsureWatcher();
        return true;
    }

    /// <summary>Whether the root answers now (worth a scan). Cancelling returns at once, even on a slow network.</summary>
    public bool IsReachable(CancellationToken ct)
    {
        int error = FolderScanner.ProbeRoot(RootName, ct);
        return error == 0 || !KeepsEntries(error);
    }

    public override void Scan(CancellationToken ct)
    {
        _catchingUp = RootId >= 0; // before _scanning: CatchingUp and FollowingJournal read them the other way round
        _followingJournal = CanFollowJournal;
        _scanning = true;
        Status = RootStatus.Scanning;
        try
        {
            Interlocked.Exchange(ref _progress.Value, 0);
            Host.ReportProgress(this, 0);
            if (_followingJournal && CatchUp(ct))
            {
                Host.ReportProgress(this, ProgressCount);
                return;
            }
            Interlocked.Exchange(ref _progress.Value, 0);
            // The index this scan writes into: a scan the manager stopped waiting for must not write into the next one.
            long generation;
            lock (Sync) generation = Index.Generation;
            var filter = Filter; // to the end of it: changed meanwhile, the root is read once more
            var unread = new ConcurrentQueue<string>();
            (ulong Id, long Usn) start = default;
            if (RootId < 0)
            {
                // Changes seen from here on are kept until the folders they are in have been read. Opened before the
                // watcher, so the first event it sees already counts.
                OpenSession(progressive: true);
                // Buffer changes that happen while we scan, once the root has answered.
                if (FolderScanner.ProbeRoot(RootName, ct) == 0)
                {
                    EnsureWatcher();
                    start = JournalNow();
                }
                ScanProgressively(filter, unread, ct, generation, start);
                Host.ReportProgress(this, ProgressCount);
                return;
            }
            ScannedDirectory tree;
            try
            {
                int reach = FolderScanner.ProbeRoot(RootName, ct);
                if (reach != 0) throw new RootUnavailableException(RootName, reach);
                // From here every change is applied to the copy being replaced (so it shows at once) and kept, to be made
                // right on the new copy once it is in. Opened before the listing starts and before a watcher is made.
                OpenSession(progressive: false);
                EnsureWatcher();
                start = JournalNow();
                tree = FolderScanner.Scan(RootName, filter, ct, _progress, failOnBrokenConnection: FailOnBrokenConnection, unread: unread);
            }
            catch (RootUnavailableException ex) when (ex.Offline || KeepsEntries(ex.Error))
            {
                // Keep what the index has; a later scan replaces it once the root is back.
                GoOffline(ex);
                return;
            }
            catch (RootUnavailableException)
            {
                tree = new ScannedDirectory(RootName); // the folder is gone or unreadable: nothing in it now
                start = default;
            }
            ct.ThrowIfCancellationRequested();
            BeforeSwapForTest?.Invoke();
            Native.TryGetMetadata(RootPath, out _, out _, out long mod, out long created, out long accessed);
            bool traceable = JournalReaches(start);
            bool again = false, kept = false;
            // One Changed for the swap and the changes made right on the new copy, raised once Sync is let go of.
            using (Index.BatchChanges())
            {
                lock (Sync)
                {
                    bool replayable = Replayable();
                    if (!replayable) _session = null;
                    if (!replayable && !traceable)
                    {
                        // Too many changes while it was read to make right on the new copy, which was read before many of
                        // them, and no journal has them all (it keeps only so much): swapping it in would lose files made
                        // meanwhile and bring back deleted ones until another full scan. The copy in use has every one of
                        // them already, so it stays, and the root is read again.
                        kept = true;
                    }
                    else
                    {
                        SwapIn(tree, ct, generation, mod, created, accessed, out again);
                        SetPosition(start);
                        ReadWhole(unread);
                        again |= !replayable; // the journal has every one of them, and only those folders are read again
                    }
                }
            }
            if (kept)
            {
                Host.RequestRescan(this, "many changes while it was read");
                return;
            }
            ScanFinished();
            Host.ReportProgress(this, ProgressCount);
            if (again && !(start.Id != 0 && FollowJournal(filter, ct) == Followed.Done)) Host.RequestRescan(this, "many changes while it was read");
        }
        finally
        {
            // A scan cancelled, offline or failed drops its session: the copy that stays already has every change.
            lock (Sync) _session = null;
            _scanning = false;
            if (Status == RootStatus.Scanning) Status = RootStatus.Ready;
            Wake();
        }
    }

    /// <summary>
    /// Puts the copy just read in place of the one in use (the caller holds Sync), then makes the changes seen meanwhile
    /// right on it. <paramref name="again"/>: not all of them could be (the root is to be read once more).
    /// </summary>
    void SwapIn(ScannedDirectory tree, CancellationToken ct, long generation, long mod, long created, long accessed, out bool again)
    {
        var map = new Dictionary<ChildKey, int>((int)Math.Min(ProgressCount + 16, 50_000_000), ChildKeyComparer.Instance);
        int newRoot = -1;
        bool withAccessed = false;
        Index.BulkAdd(b =>
        {
            // Checked under the index's write lock, which Clear takes too.
            if (ct.IsCancellationRequested || Index.Generation != generation) return;
            withAccessed = Index.HasDateAccessed;
            newRoot = FolderScanner.AddTree(b, tree, RootName, FileIndex.NoParent, FileAttributes.Directory, mod, created,
                (p, n, id) => map[new ChildKey(p, n)] = id, accessed);
        });
        if (newRoot < 0) throw new OperationCanceledException(ct);
        int old = RootId;
        RootId = newRoot;
        _children = map;
        HasDateAccessed = withAccessed;
        if (old >= 0 && old != newRoot)
        {
            CarryRecentChanges(old, newRoot, map);
            Index.Remove(old);
        }
        // In the same lock as the swap: no change is taken off the queue between the two.
        again = !CloseSession(ct, generation);
    }

    /// <summary>Starts a scan session (under Sync). A network root's new copy also gets the changes of the last seconds.</summary>
    void OpenSession(bool progressive)
    {
        lock (Sync)
        {
            var session = new ScanSession(progressive, MaxSessionPaths);
            if (!progressive && IsNetwork)
            {
                long now = Environment.TickCount64;
                foreach (var (at, e) in _recent)
                    if (now - at <= NetworkRecentMs) session.Keep(e);
            }
            _session = session;
        }
    }

    /// <summary>
    /// Ends the scan session (the caller holds Sync): the changes it kept are made right on the copy that stays. False when
    /// some couldn't be (too many kept, or too many folders to read again): the root is to be read once more.
    /// </summary>
    bool CloseSession(CancellationToken ct, long generation)
    {
        _batch = ct;
        _batchGeneration = generation;
        try { return ReplaySession(); }
        catch (OperationCanceledException) { return true; } // stopped, or the index was cleared: nothing left to make right
        finally
        {
            _batch = CancellationToken.None;
            _session = null;
        }
    }

    /// <summary>
    /// Before a rescan's swap (the caller holds Sync): whether every change kept can be made right on the new copy. Not
    /// when the session is overfull, or when more than <see cref="MaxRefreshedFolders"/> folders would be read again whole
    /// (each starts with a removal that walks the whole index). Counted on the copy in use, which has every kept change
    /// applied, so with no disk access at all (a share over a VPN would take minutes): a folder that went away and is
    /// there again, below no other such folder, since reading that one again covers it (as the replay does).
    /// </summary>
    bool Replayable()
    {
        var session = _session;
        if (session == null) return true;
        if (session.Overfull) return false;
        var counted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, vanished) in session.Ordered())
        {
            if (!vanished || Below(counted, path)) continue;
            int id = Resolve(path);
            if (id < 0 || id == RootId || !Index.IsDirectory(id) || IsLink(id)) continue;
            counted.Add(path);
            if (counted.Count > MaxRefreshedFolders) return false;
        }
        return true;
    }

    /// <summary>
    /// Makes every path the session kept what the disk says now, parents first, skipping what was just read again whole
    /// under a folder (and, with no disk access, what is under a folder the copy no longer has). At most
    /// <see cref="MaxRefreshedFolders"/> folders are read again whole; past that, or with paths left out of an overfull
    /// session, it does what it can and returns false (the root is to be read once more). A first scan has no other copy
    /// to keep, so what it kept is never thrown away.
    /// </summary>
    bool ReplaySession()
    {
        var session = _session;
        if (session == null) return true;
        var replay = new Replay(MaxRefreshedFolders);
        _replay = replay;
        try
        {
            foreach (var (path, vanished) in session.Ordered())
            {
                // Under Sync, which a save and an exit wait for: stopped between paths.
                _batch.ThrowIfCancellationRequested();
                if (Below(replay.Refreshed, path)) continue; // just read from the disk with its folder
                try { Reconcile(path, vanished); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (ex is not OutOfMemoryException) { /* best effort per path, as for events */ }
            }
        }
        finally { _replay = null; }
        return !session.Overfull && !replay.Skipped;
    }

    /// <summary>Whether a folder in <paramref name="folders"/> is above <paramref name="path"/>.</summary>
    static bool Below(HashSet<string> folders, string path)
    {
        if (folders.Count == 0) return false;
        for (int i = path.LastIndexOf('\\'); i > 0; i = path.LastIndexOf('\\', i - 1))
            if (folders.Contains(path[..i])) return true;
        return false;
    }

    /// <summary>A session's replay under way: the folders it read again whole, out of how many it may.</summary>
    sealed class Replay(int maxRefreshes)
    {
        public readonly HashSet<string> Refreshed = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>A folder that should have been read again wasn't (over the limit): the root is to be read once more.</summary>
        public bool Skipped;

        public bool MayRefresh()
        {
            if (Refreshed.Count < maxRefreshes) return true;
            Skipped = true;
            return false;
        }
    }

    /// <summary>
    /// A rescan made new entries (a network drive's are made again every hour); what changed before still did: their
    /// recent changes go to the entries at the same paths in the new copy.
    /// </summary>
    void CarryRecentChanges(int oldRoot, int newRoot, Dictionary<ChildKey, int> newMap)
    {
        var recent = Index.RecentChanges();
        if (recent.Length == 0) return;
        var moved = new List<(int, long)>();
        var parts = new List<string>();
        foreach (var (id, time) in recent)
        {
            parts.Clear();
            int cur = id;
            while (cur != oldRoot && cur != FileIndex.NoParent && parts.Count < 4096)
            {
                parts.Add(Index.Name(cur));
                cur = Index.Parent(cur);
            }
            if (cur != oldRoot) continue; // another root's
            int now = newRoot;
            for (int i = parts.Count - 1; i >= 0 && now >= 0; i--)
                now = newMap.TryGetValue(new ChildKey(now, parts[i]), out int next) ? next : -1;
            if (now >= 0) moved.Add((now, time));
        }
        Index.SetRecentChanges(moved);
    }

    void ScanFinished()
    {
        LastScanUtc = DateTime.UtcNow.ToFileTimeUtc();
        Status = RootStatus.Ready;
        Detail = null;
    }

    /// <summary>The Windows error that took it offline, so it can be told in Windows' own words (a folder listing does).</summary>
    public int OfflineError { get; private set; }

    void GoOffline(RootUnavailableException why)
    {
        StopWatcher();
        _events.Clear();
        OfflineError = why.Error;
        Status = RootStatus.Offline;
        Detail = why.Message;
    }

    /// <summary>
    /// First scan of a root with nothing loaded: add each folder's entries as soon as it is read so results appear
    /// while the scan runs (there is no previous copy to keep searchable, so no swap is needed).
    /// </summary>
    void ScanProgressively(ExclusionFilter filter, ConcurrentQueue<string> unread, CancellationToken ct, long generation, (ulong Id, long Usn) start)
    {
        Native.TryGetMetadata(RootPath, out _, out _, out long rootMod, out long rootCreated, out long rootAccessed);
        var map = new Dictionary<ChildKey, int>(ChildKeyComparer.Instance);
        int rootId;
        lock (Sync)
        {
            ct.ThrowIfCancellationRequested();
            rootId = Index.Add(RootName, FileIndex.NoParent, FileAttributes.Directory, -1, rootMod, rootCreated, rootAccessed);
            RootId = rootId;
            _children = map;
            HasDateAccessed = Index.HasDateAccessed;
        }
        try
        {
            FolderScanner.Scan(RootName, filter, ct, _progress, dir =>
            {
                BeforeFolderCommitForTest?.Invoke(dir.FullPath);
                lock (Sync)
                {
                    // A worker the scan stopped waiting for (cancelled, the root dropped, the index cleared) adds nothing.
                    if (ct.IsCancellationRequested || Index.Generation != generation) return;
                    // Taken out meanwhile (deleted or renamed away, as a change seen during the scan said): nothing goes
                    // under it. Its subfolders keep IndexId -1 and are refused in turn (-1 would make them new roots).
                    if (dir.IndexId < 0 || !Index.IsAlive(dir.IndexId)) return;
                    if (dir.Entries.Count > 0)
                    {
                        Index.BulkAdd(b =>
                        {
                            if (ct.IsCancellationRequested || Index.Generation != generation) return;
                            foreach (var e in dir.Entries)
                            {
                                int id = b.Add(e.Name, dir.IndexId, e.Attributes, e.Size, e.Modified, e.Created, e.Accessed);
                                map[new ChildKey(dir.IndexId, e.Name)] = id;
                                if (e.Directory != null) e.Directory.IndexId = id;
                            }
                        });
                    }
                    // Its entries are in, empty or not: changes in it apply at once from here.
                    _session?.MarkListed(dir.IndexId);
                }
            }, rootId, FailOnBrokenConnection, unread);
        }
        catch (RootUnavailableException ex) when (ex.Offline || KeepsEntries(ex.Error))
        {
            ct.ThrowIfCancellationRequested();
            lock (Sync)
            {
                _session = null;
                // Never reached: nothing to keep. Broke partway: keep what was read until the next full scan.
                if (Interlocked.Read(ref _progress.Value) == 0 && RootId == rootId && Index.Generation == generation)
                {
                    Index.Remove(rootId);
                    RootId = -1;
                    _children = new Dictionary<ChildKey, int>(ChildKeyComparer.Instance);
                }
            }
            GoOffline(ex);
            return;
        }
        catch (RootUnavailableException) { start = default; /* gone or unreadable: just the root */ }
        ct.ThrowIfCancellationRequested();
        bool again;
        lock (Sync)
        {
            // Changes kept for folders not read yet when they came are made right now, before the scan counts as done.
            again = !CloseSession(ct, generation);
            SetPosition(start);
            ReadWhole(unread);
            ScanFinished();
        }
        if (again && !(start.Id != 0 && FollowJournal(filter, ct) == Followed.Done)) Host.RequestRescan(this, "many changes while it was read");
    }

    public override void Remap(int[] remap)
    {
        base.Remap(remap);
        var map = new Dictionary<ChildKey, int>(_children.Count, ChildKeyComparer.Instance);
        foreach (var (key, id) in _children)
        {
            int newId = RemapId(remap, id);
            int newParent = RemapId(remap, key.Parent);
            if (newId >= 0 && newParent >= 0) map[new ChildKey(newParent, key.Name)] = newId;
        }
        _children = map;
    }

    public override void StartMonitoring()
    {
        if (Status == RootStatus.Offline || Released) return;
        EnsureWatcher();
    }

    /// <summary>
    /// The root is unwatched (its watcher failed, or couldn't be made) and the time to try again has come: the host calls
    /// <see cref="TryWatchNow"/>, and rescans the root if that works (changes went unseen meanwhile).
    /// </summary>
    public bool WatcherDue
    {
        get
        {
            lock (_gate)
                return !_disposed && !Released && Status == RootStatus.Ready && _watcher == null && !_creatingWatcher
                       && _watcherRetryAfter != 0 && Ticks() >= _watcherRetryAfter;
        }
    }

    /// <summary>Tries to watch the root now (when <see cref="WatcherDue"/>); true when it is watched.</summary>
    internal bool TryWatchNow()
    {
        EnsureWatcher();
        lock (_gate) return _watcher != null;
    }

    /// <summary>Watcher events waiting to be applied (for tests).</summary>
    internal int QueuedEvents => _events.Count;

    /// <summary>Forgets them: what is found then, the journal told (for tests).</summary>
    internal void ForgetEvents() => _events.Clear();

    /// <summary>Whether a watcher is running (for tests).</summary>
    internal bool Watching
    {
        get { lock (_gate) return _watcher != null; }
    }

    void EnsureWatcher()
    {
        int epoch, buffer, errors;
        lock (_gate)
        {
            if (_disposed || Released) return;
            if (_thread == null)
            {
                _cts = new CancellationTokenSource();
                var token = _cts.Token;
                _thread = new Thread(() => ProcessLoop(token)) { IsBackground = true, Name = "Rock Preview folder monitor " + RootPath };
                _thread.Start();
            }
            if (_watcher != null || _creatingWatcher || Ticks() < _watcherRetryAfter) return;
            if (_watcherRetryAfter != 0)
            {
                // The wait is over: one try. A share's first error after it starts a new count rather than pausing again
                // at once; if this try fails, the root stays unwatched until the next (rescans keep it current).
                _watcherRetryAfter = 0;
                _lastWatcherError = 0;
            }
            _creatingWatcher = true;
            epoch = _monitorEpoch;
            buffer = CurrentWatchBuffer;
            errors = _watcherErrors;
        }
        // Built outside the lock: on an unreachable share the constructor alone can take twenty seconds, and stopping
        // (exit, a settings change) must not wait for it.
        FileSystemWatcher? w = null;
        try
        {
            w = new FileSystemWatcher(RootPath)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = buffer,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite
                    | NotifyFilters.CreationTime | NotifyFilters.Attributes,
            };
            w.Created += (_, e) => Enqueue(new FsEvent(EventKind.Created, e.FullPath, null));
            w.Deleted += (_, e) => Enqueue(new FsEvent(EventKind.Deleted, e.FullPath, null));
            w.Changed += (_, e) => Enqueue(new FsEvent(EventKind.Changed, e.FullPath, null));
            w.Renamed += (_, e) => Enqueue(new FsEvent(EventKind.Renamed, e.FullPath, e.OldFullPath));
            w.Error += (_, e) => OnWatcherError(e.GetException());
            w.EnableRaisingEvents = true;
            WatcherStartedForTest?.Invoke(w);
        }
        catch
        {
            // Not watchable now (some network shares; a folder not there yet): tried again later, and rescans keep it
            // current meanwhile.
            w?.Dispose();
            w = null;
        }
        bool started = false;
        lock (_gate)
        {
            _creatingWatcher = false;
            // A share that refuses the watch says so on a thread of its own, after EnableRaisingEvents has returned (a
            // link to a share refused a 1 MB buffer so, measured): an error already seen means this watcher is dead. Kept,
            // it would never be tried again (only a missing watcher is), and changes would stop showing until a restart.
            // OnWatcherError has asked for the retry and the rescan already.
            bool failedAsItStarted = _watcherErrors != errors;
            if (w != null && !failedAsItStarted && epoch == _monitorEpoch && !_disposed && !Released && _watcher == null)
            {
                _watcher = w;
                w = null;
                started = true;
                _watcherStartedAt = Ticks();
            }
            else if (w == null && !failedAsItStarted && !_disposed && !Released) ScheduleWatcherRetry(Ticks());
        }
        if (started) MemoryRelease.WatcherStarted();
        w?.Dispose(); // stopped, released or disposed while it was being made
    }

    /// <summary>
    /// When to try a failed watcher again (the caller holds the gate): a share after 10 minutes; a local root after 30
    /// seconds, doubling with each failure in a row up to 10 minutes.
    /// </summary>
    void ScheduleWatcherRetry(long now)
    {
        if (IsNetwork)
        {
            _watcherRetryAfter = now + NetworkPauseMs;
            return;
        }
        _watcherFailures = Math.Min(_watcherFailures + 1, 30);
        _watcherRetryAfter = now + LocalRetryDelay(_watcherFailures);
    }

    /// <summary>How long a local root waits before its watcher is tried again, after <paramref name="failures"/> in a row.</summary>
    internal static long LocalRetryDelay(int failures) =>
        failures >= 6 ? MaxLocalRetryMs : Math.Min(LocalRetryMs << Math.Max(0, failures - 1), MaxLocalRetryMs);

    void Enqueue(FsEvent e)
    {
        MemoryRelease.ChangeSeen();
        _events.Enqueue(e);
        Wake();
    }

    void Wake()
    {
        try { _wake.Set(); } catch (ObjectDisposedException) { }
    }

    /// <summary>ERROR_NOTIFY_ENUM_DIR: a share's way of saying its change buffer overflowed.</summary>
    const int ErrorNotifyEnumDir = 1022;

    internal void OnWatcherError(Exception ex)
    {
        if (Released) return;
        if (ex is InternalBufferOverflowException || ex is Win32Exception { NativeErrorCode: ErrorNotifyEnumDir })
        {
            // Some changes were lost, but the watcher keeps running (.NET reads again at once) and what it delivered is
            // real: neither is thrown away. One catch-up scan, on the monitor thread, which also grows a local buffer.
            _overflowed = true;
            Wake();
            return;
        }
        // Anything else (a lost watch: the network went away, the folder was deleted) turned the watcher off, so the only
        // safe recovery is a rescan (which finds the root offline if it is).
        _events.Clear();
        long now = Ticks();
        lock (_gate)
        {
            _watcherErrors++;
            if (IsNetwork)
            {
                if (_lastWatcherError != 0 && now - _lastWatcherError < NetworkPauseMs) _watcherRetryAfter = now + NetworkPauseMs;
                _lastWatcherError = now;
            }
            else if (ex is Win32Exception { NativeErrorCode: ErrorInvalidParameter } && CurrentWatchBuffer > NetworkWatchBuffer)
            {
                // A folder that is a link to a share, planned as local: the share refused the buffer (over 64 KB), not the
                // watch. 64 KB from now on, and tried again at once (the rescan asked for below makes the watcher), which
                // is no failure in a row. Refused again at 64 KB, it fails as any other error does.
                _bufferRefused = true;
                _watcherRetryAfter = Math.Max(1, now);
            }
            else
            {
                // Never a long pause for a local root: tried again soon, later if it keeps failing.
                if (_watcherStartedAt != 0 && now - _watcherStartedAt > HealthyWatcherMs) _watcherFailures = 0;
                ScheduleWatcherRetry(now);
            }
        }
        StopWatcher();
        Host.RequestRescan(this, ex.Message);
    }

    /// <summary>
    /// After an overflow (on the monitor thread): a local root's buffer doubles (up to 8 MB; setting it restarts the
    /// watcher inside .NET), a watcher that stopped (a share's overflow can stop it) is made again, then one catch-up scan.
    /// In that order, so the new watcher is in place before the scan starts listing. A share's buffer can't grow, so a
    /// busy one could overflow during every catch-up scan and be listed over the network back to back: its second error
    /// within 10 minutes turns the watcher off for 10 minutes instead, as any other error does. The same for a folder that
    /// is a link to a share (planned as local) once the share has refused it a bigger buffer: held at 64 KB, it is a
    /// share's in all but name, and a sync job writing into it rescanned it over the network for as long as it wrote.
    /// Paused, it is watched and rescanned again once the 10 minutes are up (WatcherDue).
    /// </summary>
    void HandleOverflow()
    {
        _overflowed = false;
        if (Released) return;
        bool alive, pause = false;
        lock (_gate)
        {
            if (IsNetwork || _bufferRefused)
            {
                long now = Ticks();
                pause = _lastWatcherError != 0 && now - _lastWatcherError < NetworkPauseMs;
                _lastWatcherError = now;
                if (pause) _watcherRetryAfter = now + NetworkPauseMs;
            }
            else
            {
                int grown = (int)Math.Min((long)CurrentWatchBuffer * 2, LargestWatchBuffer);
                if (grown != CurrentWatchBuffer)
                {
                    _watchBuffer = grown;
                    try { if (_watcher != null) _watcher.InternalBufferSize = grown; }
                    catch (Exception) { /* checked below */ }
                }
            }
            try { alive = _watcher is { EnableRaisingEvents: true }; }
            catch (ObjectDisposedException) { alive = false; }
        }
        // Paused: the scan asked for below doesn't watch it again before its time (EnsureWatcher waits), and what was
        // delivered before the overflow is still applied.
        if (pause) StopWatcher();
        else if (!alive)
        {
            StopWatcher();
            EnsureWatcher();
        }
        Host.RequestRescan(this, "change buffer overflow");
    }

    /// <summary>Closes the watcher (and with it the handle on the folder), keeping the event thread.</summary>
    void StopWatcher()
    {
        FileSystemWatcher? w;
        lock (_gate)
        {
            w = _watcher;
            _watcher = null;
        }
        if (w == null) return;
        MemoryRelease.WatcherStopped();
        try { w.Dispose(); } catch (Exception) { }
    }

    public override void StopMonitoring()
    {
        Thread? t;
        CancellationTokenSource? cts;
        bool stopped;
        lock (_gate)
        {
            _monitorEpoch++;
            stopped = _watcher != null;
            try { _watcher?.Dispose(); } catch (Exception) { }
            _watcher = null;
            cts = _cts;
            _cts = null;
            cts?.Cancel();
            t = _thread;
            _thread = null;
        }
        if (stopped) MemoryRelease.WatcherStopped();
        // A loop that didn't stop in time still waits on the token: leave it undisposed rather than crash that thread.
        if (t == null || t == Thread.CurrentThread || t.Join(5000)) cts?.Dispose();
    }

    public override void Dispose()
    {
        lock (_gate) _disposed = true;
        StopMonitoring();
    }

    void ProcessLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (WaitHandle.WaitAny([_wake, ct.WaitHandle]) == 1) return;
            // Let bursts accumulate so one batch covers them.
            if (ct.WaitHandle.WaitOne(100)) return;
            // Applied while a scan runs too (ScanSession): a scan of a big drive takes minutes.
            if (_overflowed) HandleOverflow();
            ProcessPending(ct);
        }
    }

    /// <summary>Applies all queued watcher events (also called by tests through the manager).</summary>
    internal void ProcessPending() => ProcessPending(CancellationToken.None);

    /// <summary>Test hook: a rename, told as the watcher does.</summary>
    internal void RenamedForTest(string from, string to) => Enqueue(new FsEvent(EventKind.Renamed, to, from));

    /// <summary>
    /// Applies the queued events. Stops between events once monitoring stops (<paramref name="ct"/>) or the index was
    /// cleared or renumbered: a batch left running must not resolve paths through ids that mean something else now.
    /// While a scan runs, its session decides (<see cref="ScanSession"/>). The batch raises Changed once, when it is done
    /// and Sync is let go of (no wait for the manager's 250 ms tick, and no notice per entry).
    /// </summary>
    void ProcessPending(CancellationToken ct)
    {
        if (_events.IsEmpty) return;
        try
        {
            using var batch = Index.BatchChanges();
            if (ApplyQueued(ct)) Index.RaiseChanged();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { /* a Changed handler failed: the changes are in */ }
    }

    bool ApplyQueued(CancellationToken ct)
    {
        bool any = false;
        lock (Sync)
        {
            var session = _session;
            if (RootId < 0 || !Index.IsAlive(RootId))
            {
                // A first scan that hasn't added its root yet keeps the events for it; with no scan, nothing can use them.
                if (session == null) _events.Clear();
                else while (_events.TryDequeue(out var early)) session.Keep(early);
                return false;
            }
            long generation = Index.Generation; // stable while Sync is held: Compact needs every root's Sync
            _batch = ct;
            _batchGeneration = generation;
            try
            {
                var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                int round = 0;
                while (!ct.IsCancellationRequested && Index.Generation == generation && _events.TryDequeue(out var e))
                {
                    // One read does for every change of a file already waiting here, but not for one that came after it.
                    if (--round < 0)
                    {
                        round = _events.Count;
                        changed.Clear();
                    }
                    try
                    {
                        if (IsNetwork) Remember(e);
                        if (session == null)
                        {
                            any |= Apply(e, changed);
                            continue;
                        }
                        // Churn in a left-out folder resolves to nothing: not kept either, so it can't fill the session.
                        if (UnderExcludedFolder(e)) continue;
                        if (!session.Progressive)
                        {
                            // A rescan: shown now on the copy being replaced, and made right on the new one after the swap.
                            session.Keep(e);
                            any |= Apply(e, changed);
                        }
                        else if (AllListed(session, e))
                        {
                            // A first scan, every folder it touches read: applied at once. A folder renamed is read again
                            // whole under its new name, since the scan still has its unread subfolders under the old one.
                            any |= IsFolderRename(e) ? RemovePath(e.OldPath!) | Reconcile(e.Path, vanished: true) : Apply(e, changed);
                        }
                        else if (!Superseded(session, e)) session.Keep(e); // made right once the scan is done
                    }
                    catch (OperationCanceledException) { break; }
                    catch (Exception ex) when (ex is not OutOfMemoryException) { /* best effort per event */ }
                }
            }
            finally { _batch = CancellationToken.None; }
        }
        return any;
    }

    /// <summary>Today's handling of one event, with no scan under way (or on the copy a rescan replaces).</summary>
    bool Apply(FsEvent e, HashSet<string> changed) => e.Kind switch
    {
        EventKind.Created => AddOrUpdate(e.Path),
        EventKind.Deleted => _missed.Remove(e.Path) | RemovePath(e.Path),
        EventKind.Changed => changed.Add(e.Path) && AddOrUpdate(e.Path),
        EventKind.Renamed => RenamePath(e.OldPath!, e.Path),
        _ => false,
    };

    /// <summary>A network root's recent changes (the caller holds Sync): the last 15 seconds', at most 10,000.</summary>
    void Remember(FsEvent e)
    {
        long now = Environment.TickCount64;
        _recent.Enqueue((now, e));
        while (_recent.Count > 0 && (_recent.Count > 10_000 || now - _recent.Peek().At > NetworkRecentMs)) _recent.Dequeue();
    }

    /// <summary>
    /// Whether a path is below the root. A move into the watched folder comes as a rename from the folder itself, and a move
    /// out of it as a rename to the folder itself: that side of it is outside.
    /// </summary>
    bool Inside(string path) => path.Length > Prefix.Length && path.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether every folder the event touches is under a left-out folder (or is one), or outside the root.</summary>
    bool UnderExcludedFolder(FsEvent e)
    {
        var filter = Filter;
        if (filter.IsEmpty) return false;
        bool Excluded(string path) => !Inside(path) || filter.ExcludesPathOrAncestor(RootName, Split(path).Parent);
        return Excluded(e.Path) && (e.OldPath == null || Excluded(e.OldPath));
    }

    /// <summary>First scan: whether the folders the event touches (below the root) have had their own entries added.</summary>
    bool AllListed(ScanSession session, FsEvent e)
    {
        bool Listed(string path) => !Inside(path) || Resolve(Split(path).Parent) is int id && id >= 0 && session.IsListed(id);
        return Listed(e.Path) && (e.OldPath == null || Listed(e.OldPath));
    }

    /// <summary>
    /// First scan: an event in a folder the index doesn't have, below a folder whose entries are in, needs nothing kept.
    /// That folder wasn't in the listing, so it is left out, or it is newer than the listing and its own event (applied,
    /// or kept) reads it whole later.
    /// </summary>
    bool Superseded(ScanSession session, FsEvent e)
    {
        bool Covered(string path)
        {
            if (!Inside(path)) return true;
            string parent = Split(path).Parent;
            if (Resolve(parent) >= 0) return false;
            for (string p = Split(parent).Parent; p.Length >= RootName.Length; p = Split(p).Parent)
                if (Resolve(p) is int id && id >= 0) return session.IsListed(id);
            return false;
        }
        return Covered(e.Path) && (e.OldPath == null || Covered(e.OldPath));
    }

    bool IsFolderRename(FsEvent e) => e.Kind == EventKind.Renamed && Resolve(e.OldPath!) is int id && id >= 0 && id != RootId && Index.IsDirectory(id);

    /// <summary>The running batch's token and index generation, for what it starts (under <see cref="RootIndexer.Sync"/>).</summary>
    CancellationToken _batch;
    long _batchGeneration;

    int Resolve(string path)
    {
        var trimmed = path.AsSpan().TrimEnd('\\');
        if (trimmed.Equals(RootName, StringComparison.OrdinalIgnoreCase)) return RootId;
        if (!path.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) return -1;
        int cur = RootId;
        foreach (var part in path[Prefix.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!_children.TryGetValue(new ChildKey(cur, part), out int id) || !Index.IsAlive(id)) return -1;
            cur = id;
        }
        return cur;
    }

    static (string Parent, string Name) Split(string path)
    {
        path = path.TrimEnd('\\');
        int i = path.LastIndexOf('\\');
        return i < 0 ? ("", path) : (path[..i], path[(i + 1)..]);
    }

    bool AddOrUpdate(string path)
    {
        var (parentPath, name) = Split(path);
        if (name.Length == 0) return false;
        int parentId = Resolve(parentPath);
        if (parentId < 0) return false; // parent unknown or excluded
        if (!Native.TryGetMetadata(path, out var attrs, out long size, out long mod, out long created, out long accessed, out int error))
        {
            if (error is Native.ERROR_FILE_NOT_FOUND or Native.ERROR_PATH_NOT_FOUND) Missed(path);
            return false;
        }
        // That read can stall (a share reconnecting, a disk spinning up) past the stop: then the ids looked up above may
        // belong to another index by now.
        _batch.ThrowIfCancellationRequested();
        if (Index.Generation != _batchGeneration) throw new OperationCanceledException();
        bool isDir = (attrs & FileAttributes.Directory) != 0;
        bool follow = isDir && !FolderScanner.IsLinkAt(path, attrs);
        if (follow) attrs &= ~FileAttributes.ReparsePoint; // a cloud service's folder: as the scan has it
        var key = new ChildKey(parentId, name);
        int existing = _children.TryGetValue(key, out int e) && Index.IsAlive(e) ? e : -1;
        // Told under its short name (PROGRA~1): the entry goes by its real one, and isn't there twice.
        if (existing < 0 && LooksShort(name) && FolderScanner.NameOnDisk(path) is { Length: > 0 } real && !real.Equals(name, StringComparison.OrdinalIgnoreCase))
            return AddOrUpdate(parentPath + "\\" + real);
        if (Filter.Excludes(name, attrs, isDir ? path : null))
        {
            if (existing < 0) return false;
            Index.Remove(existing);
            _children.Remove(key);
            return true;
        }
        if (existing >= 0)
        {
            // A folder where a file was, or an ordinary folder where a link was (or the other way round): another thing.
            if (Index.IsDirectory(existing) != isDir || isDir && IsLink(existing) == follow)
            {
                Index.Remove(existing);
                _children.Remove(key);
            }
            else
            {
                Index.Update(existing, attrs, size, mod, created, accessed);
                Index.SetRecentChange(existing, Now);
                return true;
            }
        }
        int added = -1;
        if (follow)
        {
            // A folder that appears (created or moved in) may already have content.
            ScannedDirectory tree;
            try { tree = IsNetwork ? FolderScanner.Scan(path, Filter, _batch) : FolderScanner.ScanNew(path, FolderScanner.IsInCloud(attrs), Filter, _batch); }
            catch (RootUnavailableException) { tree = new ScannedDirectory(path); }
            var map = _children;
            int first = -1, last = -1;
            Index.BulkAdd(b =>
            {
                // Under the write lock: exactly the ids this call adds.
                first = Index.Count;
                added = FolderScanner.AddTree(b, tree, name, parentId, attrs, mod, created, (p, n, id) => map[new ChildKey(p, n)] = id, accessed);
                last = Index.Count;
            });
            // Read whole: during a first scan, changes in it apply at once from here (no scan lists it).
            if (first >= 0) _session?.MarkListed(first, last);
        }
        else
        {
            added = Index.Add(name, parentId, attrs, isDir ? -1 : size, mod, created, accessed);
            _children[key] = added;
        }
        if (added >= 0) Index.SetRecentChange(added, Now);
        return true;
    }

    /// <summary>Whether an entry is a link to a folder elsewhere, which has nothing below it here.</summary>
    bool IsLink(int id) => (Index.Attributes(id) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == (FileAttributes.Directory | FileAttributes.ReparsePoint);

    /// <summary>Whether a name can be the short one Windows makes for old programs ("PROGRA~1", "LONGNA~2.TXT").</summary>
    static bool LooksShort(string name)
    {
        int tilde = name.IndexOf('~');
        return tilde > 0 && name.Length <= 12 && tilde + 1 < name.Length && char.IsAsciiDigit(name[tilde + 1]);
    }

    /// <summary>A change whose file or folder isn't at its path any more (the caller holds Sync): kept for a while.</summary>
    void Missed(string path)
    {
        long now = Ticks();
        if (_missed.Count >= MaxMissed)
        {
            foreach (var (old, at) in _missed) if (now - at > MissedMs) _missed.Remove(old);
            if (_missed.Count >= MaxMissed) return;
        }
        _missed[path] = now;
    }

    /// <summary>
    /// After an entry took its new name: a change seen just before, under the old one, couldn't be read any more. Its own
    /// details are read now, and so is what was missed below a folder.
    /// </summary>
    void ReadUnderNewName(string oldPath, string newPath)
    {
        AddOrUpdate(newPath);
        if (_missed.Count == 0) return;
        string below = oldPath.TrimEnd('\\') + "\\";
        var again = new List<string>();
        long now = Ticks();
        foreach (var (path, at) in _missed)
            if (path.StartsWith(below, StringComparison.OrdinalIgnoreCase))
            {
                _missed.Remove(path);
                if (now - at <= MissedMs) again.Add(path[below.Length..]);
            }
        again.Sort((a, b) => a.AsSpan().Count('\\').CompareTo(b.AsSpan().Count('\\'))); // a new folder before what is in it
        foreach (string rest in again) AddOrUpdate(newPath.TrimEnd('\\') + "\\" + rest);
    }

    /// <summary>
    /// Makes the entry for <paramref name="path"/> what the disk says now: there with its current details, or gone. A folder
    /// that went away during the scan and is back is read again whole (what the scan read of it may be the old one). Any
    /// other error (a share reconnecting, access denied) leaves it as the scan saw it.
    /// </summary>
    bool Reconcile(string path, bool vanished)
    {
        var (parentPath, name) = Split(path);
        // Nothing can be under a folder the copy doesn't have (gone, left out, or not read).
        if (name.Length == 0 || Resolve(parentPath) < 0) return false;
        if (!Native.TryGetMetadata(path, out var attrs, out _, out _, out _, out _, out int error))
        {
            // Not found, or a folder above it gone: gone. A drive or share that went away is left alone (it goes offline).
            bool gone = error == Native.ERROR_FILE_NOT_FOUND || error == Native.ERROR_PATH_NOT_FOUND && !FolderScanner.IsOffline(path, error);
            return gone && RemovePath(path);
        }
        _batch.ThrowIfCancellationRequested();
        if (Index.Generation != _batchGeneration) throw new OperationCanceledException();
        bool refresh = vanished && (attrs & FileAttributes.Directory) != 0 && !FolderScanner.IsLinkAt(path, attrs)
                       && (_replay?.MayRefresh() ?? true); // past the replay's limit: only its own details (a rescan follows)
        if (refresh)
        {
            RemovePath(path);
            _replay?.Refreshed.Add(path);
        }
        else FixCase(path);
        return AddOrUpdate(path) | refresh; // AddOrUpdate reads a folder that isn't there whole
    }

    /// <summary>An entry renamed in case only (a.txt to A.txt) while the scan ran takes the name the change gave.</summary>
    void FixCase(string path)
    {
        int id = Resolve(path);
        if (id >= 0 && id != RootId && !string.Equals(Index.Name(id), Split(path).Name, StringComparison.Ordinal)) RenamePath(path, path);
    }

    /// <summary>When a change was seen (a watcher event has no time of its own).</summary>
    static long Now => DateTime.UtcNow.ToFileTimeUtc();

    bool RemovePath(string path)
    {
        int id = Resolve(path);
        if (id < 0 || id == RootId) return false;
        _children.Remove(new ChildKey(Index.Parent(id), Index.Name(id)));
        Index.Remove(id);
        return true;
    }

    bool RenamePath(string oldPath, string newPath)
    {
        int id = Resolve(oldPath);
        if (id < 0 || id == RootId) return AddOrUpdate(newPath);
        var (newParentPath, newName) = Split(newPath);
        int newParent = Resolve(newParentPath);
        var oldKey = new ChildKey(Index.Parent(id), Index.Name(id));
        if (newParent < 0 || Filter.Excludes(newName, Index.Attributes(id), Index.IsDirectory(id) ? newPath : null))
        {
            _children.Remove(oldKey);
            Index.Remove(id);
            return true;
        }
        var newKey = new ChildKey(newParent, newName);
        if (_children.TryGetValue(newKey, out int clash) && clash != id && Index.IsAlive(clash))
        {
            if (Index.IsDirectory(id) && Index.IsDirectory(clash))
            {
                // Windows renames no folder onto another. The folder found there has been read already, ahead of this news of
                // it, and another one can have the old name by now: only the disk tells what is in which.
                _children.Remove(oldKey);
                Index.Remove(id);
                Reconcile(newPath, vanished: true);
                AddOrUpdate(oldPath);
                return true;
            }
            Index.Remove(clash);
        }
        _children.Remove(oldKey);
        Index.Rename(id, newName, newParent);
        _children[newKey] = id;
        Index.SetRecentChange(id, Now);
        ReadUnderNewName(oldPath, newPath);
        return true;
    }

    /// <summary>
    /// A scan under way, as the change events see it (read and written under Sync), open from before the scan lists
    /// anything until the copy that stays is final. A rescan applies every change to the copy being replaced and keeps
    /// its paths here, to make them right on the new copy right after the swap. A first scan applies a change once the
    /// folders it touches have had their entries added, and keeps the others here until the scan is done.
    /// </summary>
    sealed class ScanSession(bool progressive, int maxPaths)
    {
        public readonly bool Progressive = progressive;

        /// <summary>
        /// Paths to make right on the copy that stays, each marked when it was deleted or renamed away meanwhile (a folder
        /// back at such a path is read again whole). Keyed case-insensitively; the value has the latest change's casing.
        /// </summary>
        public readonly Dictionary<string, (string Path, bool Vanished)> Paths = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>More paths than the session keeps: the root is read again instead.</summary>
        public bool Overfull;

        /// <summary>First scan only: the folders whose own entries are in, by index id (a growable bit set).</summary>
        ulong[] _listed = [];

        List<(string Path, bool Vanished)>? _ordered;

        /// <summary>The paths kept, parents first (sorted once; the session takes no more changes by then).</summary>
        public List<(string Path, bool Vanished)> Ordered()
        {
            if (_ordered != null) return _ordered;
            var paths = Paths.Values.ToList();
            paths.Sort((a, b) =>
            {
                int depth = Depth(a.Path).CompareTo(Depth(b.Path));
                return depth != 0 ? depth : string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
            });
            return _ordered = paths;
        }

        static int Depth(string path) => path.AsSpan().Count('\\');

        public void Keep(FsEvent e)
        {
            switch (e.Kind)
            {
                case EventKind.Deleted:
                    Note(e.Path, vanished: true);
                    break;
                case EventKind.Renamed:
                    Note(e.OldPath!, vanished: true);
                    Note(e.Path, vanished: false);
                    break;
                default:
                    Note(e.Path, vanished: false);
                    break;
            }
        }

        void Note(string path, bool vanished)
        {
            _ordered = null;
            if (Paths.TryGetValue(path, out var had))
            {
                Paths[path] = (path, had.Vanished || vanished);
                return;
            }
            if (Paths.Count >= maxPaths)
            {
                Overfull = true;
                return;
            }
            Paths[path] = (path, vanished);
        }

        public void MarkListed(int id)
        {
            if (id < 0) return;
            int word = id >> 6;
            if (word >= _listed.Length) Array.Resize(ref _listed, Math.Max(word + 1, _listed.Length * 2));
            _listed[word] |= 1UL << (id & 63);
        }

        /// <summary>Marks the ids from <paramref name="first"/> up to, not including, <paramref name="end"/>.</summary>
        public void MarkListed(int first, int end)
        {
            for (int id = Math.Max(0, first); id < end; id++) MarkListed(id);
        }

        public bool IsListed(int id) => id >= 0 && (id >> 6) < _listed.Length && (_listed[id >> 6] & (1UL << (id & 63))) != 0;
    }
}
