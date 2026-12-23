using System.Collections.Concurrent;
using System.Diagnostics;

namespace Anything.Core.Indexing;

/// <summary>
/// Catching up from the drive's change journal. A folder scan has to read a whole drive to find what changed while the app
/// was closed, or while its watcher missed something: minutes for a big one, at every start. The journal has the numbers of
/// every file and folder that changed since, for any program to read (<see cref="IFolderJournal"/>), so only the folders
/// those are in are listed again and compared with the index: a second or two. Every few days all of them are, quietly
/// (<see cref="CheckEverything"/>): what another system wrote to the drive is in no journal.
/// </summary>
internal sealed partial class FolderIndexer
{
    /// <summary>
    /// Opens the journal for this root's folder, or null for a root without one: a share, a listing (which reads its folder
    /// again when asked to), most tests.
    /// </summary>
    internal Func<string, IFolderJournal?>? Journal { get; init; }

    /// <summary>
    /// More folders than this to read again at a start and the whole drive is read instead, which takes about as long by
    /// then and leaves nothing to doubt.
    /// </summary>
    internal int MaxChangedFolders { get; init; } = 50_000;

    /// <summary>How often the journal is looked at while the app runs, and followed unless it fills up sooner.</summary>
    internal const long LookEveryMs = 60_000, FollowEveryMs = 5 * 60_000;
    /// <summary>
    /// How long after the last whole read all folders are compared with the disk at the earliest: when one was stopped or the
    /// journal was lost, and when some folders couldn't be read.
    /// </summary>
    const long CheckAgainMs = 60 * 60_000, CheckAgainLaterMs = 24 * CheckAgainMs;

    /// <summary>Whether nobody is at the PC: the time for work that isn't pressing (set by the manager).</summary>
    internal Func<bool> NobodyThere { get; init; } = () => true;

    /// <summary>Whether the root is on a drive that is plugged in and out, which something else may write to in between; asked once.</summary>
    internal Func<string, bool> OnPortableDrive { get; init; } = Drives.CanBeUnplugged;
    bool? _portable;

    // The entries have every change up to this point of the journal (0 = not known). They may have later ones too, which the
    // watcher saw: comparing a folder that is right already changes nothing, so an older point is only more work.
    ulong _journalId;
    long _journalUsn;
    /// <summary>The point the database has, and how much of the journal Windows keeps: what decides when to save again.</summary>
    ulong _savedJournalId;
    long _savedUsn;
    long _journalLength;
    /// <summary>Loaded from the database with everything in it, up to that point (<see cref="Complete"/>).</summary>
    bool _loadedWhole;
    /// <summary>
    /// The loaded copy was read from the drive's file table (by the service, or the Store copy's helper), which has files a
    /// folder scan can't see: caught up at once, then read whole once.
    /// </summary>
    bool _readAnotherWay;
    volatile bool _followingJournal;
    /// <summary>The journal went on without us (Windows started another, or dropped the part we were at) while the app ran.</summary>
    bool _journalLost;
    int _followFailures;
    long _lookedAt;
    long _followedAt;
    /// <summary>When all folders were last read, or compared with the disk (FILETIME UTC, kept in the database); 0 = not known.</summary>
    long _wholeReadUtc;
    /// <summary>Not to be done again before this, by <see cref="Ticks"/>.</summary>
    long _nextCheckAt = long.MinValue;
    /// <summary>
    /// Folders that couldn't be listed just then (in use, too little memory: not deleted, nor refused to this account), and
    /// how often they were tried (under Sync). They are tried again with the next looks, a minute apart.
    /// </summary>
    readonly Dictionary<string, int> _unread = new(StringComparer.OrdinalIgnoreCase);
    const int MaxUnread = 1000, MaxUnreadTries = 5;
    /// <summary>More of them than are kept, since the check of all folders began (under Sync).</summary>
    bool _unreadLeftOut;

    /// <summary>Test hook, with the path of a new folder just read: called while watcher events go on.</summary>
    internal Action<string>? NewFolderReadForTest { get; set; }

    enum Followed { Done, TooOld, Failed }

    /// <summary>Whether a scan catches up from the journal, rather than reading everything: the one running, else the next.</summary>
    internal bool FollowingJournal => _scanning ? _followingJournal : CanFollowJournal;

    /// <summary>A journal to follow while the app runs, and time to look at it: the manager calls <see cref="KeepUp"/>.</summary>
    internal bool KeepUpDue => HasJournal && Status == RootStatus.Ready && !Released && Ticks() - _lookedAt >= LookEveryMs;

    internal bool HasJournal => Journal != null && (_journalId != 0 || _journalLost);

    /// <summary>A fixed NTFS drive scanned for want of the service, read once, with no journal for the next start to catch up from.</summary>
    internal bool ReadAgainEachStart => Plan is { Volume: true, Kind: DriveKind.Fixed } && Status == RootStatus.Ready && !HasJournal;

    /// <summary>
    /// The journal can bring the entries up to date. Not after the exclusions changed or dates accessed were turned on:
    /// that takes reading everything.
    /// </summary>
    internal bool CanFollowJournal => Journal != null && RootId >= 0 && _journalId != 0
        && (RulesStamp == 0 || RulesStamp == Filter.Stamp) && (HasDateAccessed || !Index.HasDateAccessed);

    /// <summary>Takes the point of the journal a loaded copy goes up to (the caller holds Sync).</summary>
    void AttachPosition(LoadedRoot loaded)
    {
        SetPosition(default);
        _loadedWhole = false;
        _wholeReadUtc = loaded.WholeReadUtc;
        if (Journal == null || IsNetwork || ShareStamp != 0 || loaded.JournalId == 0) return;
        SetPosition((loaded.JournalId, loaded.NextUsn));
        _readAnotherWay = loaded.Kind != RootKind.Folder;
        _loadedWhole = !_readAnotherWay;
        if (_loadedWhole) (_savedJournalId, _savedUsn) = (_journalId, _journalUsn);
    }

    /// <summary>What the entries go up to from now on (the caller holds Sync): (0, 0) when that isn't known.</summary>
    void SetPosition((ulong Id, long Usn) position)
    {
        (_journalId, _journalUsn) = position;
        _readAnotherWay = false;
        _journalLost = false;
        _followedAt = _lookedAt = Ticks();
    }

    /// <summary>Everything was just read (the caller holds Sync), but for the folders in <paramref name="unread"/>.</summary>
    void ReadWhole(IReadOnlyCollection<string> unread)
    {
        _unread.Clear();
        if (Journal == null) return; // read again as a whole each time
        bool all = unread.Count <= MaxUnread;
        _nextCheckAt = Ticks() + (all ? CheckAgainMs : CheckAgainLaterMs);
        _wholeReadUtc = all ? DateTime.UtcNow.ToFileTimeUtc() : 0;
        if (all) foreach (string path in unread) _unread[path] = 0;
    }

    /// <summary>
    /// For the database (called with Sync held): when everything was last read. Not known while folders are still to be tried
    /// again: closed before that, the app has them compared with all the others after its next start.
    /// </summary>
    internal override long WholeReadUtc => _unread.Count > 0 ? 0 : _wholeReadUtc;

    /// <summary>Test hook (with Sync held): the next look compares all folders with the disk.</summary>
    internal void ForgetWholeReadForTest() => (_wholeReadUtc, _nextCheckAt) = (0, long.MinValue);

    /// <summary>
    /// The end of the journal now, before a whole read starts listing: what it finds has every change up to here. (0, 0)
    /// without a journal.
    /// </summary>
    (ulong Id, long Usn) JournalNow()
    {
        if (Journal == null || IsNetwork) return default;
        try
        {
            using var journal = Journal(RootName);
            return journal != null && journal.TryQuery(out var info) ? (info.JournalId, info.NextUsn) : default;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return default; }
    }

    /// <summary>Whether the journal still has everything from <paramref name="from"/> on.</summary>
    bool JournalReaches((ulong Id, long Usn) from)
    {
        if (from.Id == 0) return false;
        try
        {
            using var journal = Journal!(RootName);
            return journal != null && journal.TryQuery(out var info) && info.JournalId == from.Id && info.FirstUsn <= from.Usn && from.Usn <= info.NextUsn;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
    }

    /// <summary>
    /// The rules the entries were made by; null when there are others now. The root is about to be read again then, and a
    /// comparison meanwhile would take out what the new ones leave out: changed back before the reading, nothing would
    /// bring that back.
    /// </summary>
    ExclusionFilter? RulesOfEntries()
    {
        var now = Filter;
        return RulesStamp == 0 || RulesStamp == now.Stamp ? now : null;
    }

    /// <summary>
    /// A scan's quick way: only what the journal says changed is read again. False when everything has to be read after all:
    /// the journal doesn't go back far enough, too much changed, the root isn't there, or its copy was read another way.
    /// </summary>
    bool CatchUp(CancellationToken ct)
    {
        try
        {
            if (FolderScanner.ProbeRoot(RootName, ct) != 0) return false; // the scan tells what that means
            EnsureWatcher(); // first: a change made from here on is seen, or in the journal, or both
            if (RulesOfEntries() is not { } filter || FollowJournal(filter, ct, MaxChangedFolders) != Followed.Done || _readAnotherWay) return false;
            ScanFinished();
            return true;
        }
        finally { _followingJournal = false; }
    }

    /// <summary>
    /// While the app runs, now and then: follows the journal, so that the next start has little to catch up on however long
    /// the app ran, and what the watcher missed is found. A look only (one question to the drive) when it isn't time yet or
    /// nothing changed. When the journal no longer goes back far enough, the watcher keeps the entries current as before,
    /// and all folders are compared with the disk once in a while to follow it again.
    /// </summary>
    internal void KeepUp(CancellationToken ct)
    {
        if (Status != RootStatus.Ready || Journal == null || Released) return;
        long now = _lookedAt = Ticks();
        if (!_journalLost) Follow(now, ct);
        if (CheckDue(now)) CheckEverything(ct);
    }

    void Follow(long now, CancellationToken ct)
    {
        if (!CanFollowJournal || RulesOfEntries() is not { } filter) return;
        long behind;
        using (var journal = Journal!(RootName))
        {
            if (journal == null || !journal.TryQuery(out var info)) return; // away for a moment, locked: the next look tells
            behind = info.JournalId == _journalId ? info.NextUsn - _journalUsn : -1;
            _journalLength = Math.Max(info.NextUsn - info.FirstUsn, 1);
        }
        bool unread;
        lock (Sync) unread = _unread.Count > 0;
        if (!unread && (behind == 0 || behind > 0 && now - _followedAt < FollowEveryMs && behind < _journalLength / 4)) return;
        _followedAt = now;
        var followed = FollowJournal(filter, ct);
        if (followed == Followed.Done) _followFailures = 0;
        // A volume that can't say where its folders are never will: the watcher alone then, as before.
        else if (followed == Followed.TooOld || ++_followFailures >= 3)
            lock (Sync)
            {
                _journalId = 0;
                _journalUsn = 0;
                _journalLost = followed == Followed.TooOld;
            }
    }

    /// <summary>
    /// Time to compare every folder with the disk though the journal was followed all along. Windows writes nothing into it
    /// for what another system does to the drive (Linux on the same PC, a television a USB disk was plugged into), and a
    /// mistake made anywhere would stay for good. Every three days while nobody is at the PC, after a week in any case, and
    /// each day for a drive that is plugged in and out.
    /// </summary>
    bool CheckDue(long now)
    {
        if (now < _nextCheckAt) return false;
        if (_journalLost) return true;
        if (!CanFollowJournal || _readAnotherWay) return false;
        long at;
        lock (Sync) at = WholeReadUtc;
        double days = at > 0 ? (DateTime.UtcNow - DateTime.FromFileTimeUtc(at)).TotalDays : double.MaxValue;
        if (days < 0) days = double.MaxValue; // the clock was wrong then
        return days >= 7 || days >= 3 && NobodyThere() || days >= 1 && (_portable ??= OnPortableDrive(RootName));
    }

    /// <summary>
    /// Compares every folder with the disk, some at a time, which leaves the index as a whole scan does. Without a second
    /// copy of everything in memory, though, and with nothing to be seen of it but what it finds.
    /// </summary>
    void CheckEverything(CancellationToken ct)
    {
        _nextCheckAt = Ticks() + CheckAgainMs;
        try
        {
            if (RulesOfEntries() is not { } filter || FolderScanner.ProbeRoot(RootName, ct) != 0) return;
            EnsureWatcher();
            var start = JournalNow();
            long began = DateTime.UtcNow.ToFileTimeUtc();
            lock (Sync) _unreadLeftOut = false;
            if (!CompareAll([new Changed("", true, began)], filter, _wholeReadUtc, ct, gently: true, out _)) return;
            lock (Sync)
            {
                if (_journalLost && start.Id != 0) SetPosition(start);
                _wholeReadUtc = _unreadLeftOut ? 0 : began;
                _nextCheckAt = Ticks() + (_unreadLeftOut ? CheckAgainLaterMs : CheckAgainMs);
            }
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException)) { } // the drive went away, say: later
    }

    /// <summary>The database has the entries as they are now (the caller holds Sync).</summary>
    internal void Saved() => (_savedJournalId, _savedUsn) = (_journalId, _journalUsn);

    /// <summary>
    /// Whether the database should be written though nothing asks for it: half of what the journal keeps has gone by since
    /// the last time. Left until the app is closed, a crash or a power cut after a few days would leave a copy too old to
    /// catch up on, and the next start would read the whole drive.
    /// </summary>
    internal bool SaveDue
    {
        get
        {
            lock (Sync)
                return _journalId != 0 && !_readAnotherWay
                       && (_savedJournalId != _journalId || _journalLength > 0 && _journalUsn - _savedUsn > _journalLength / 2);
        }
    }

    /// <summary>
    /// Brings the entries up to date with everything the journal has since the point they go up to. Watcher events are
    /// applied meanwhile. When it can't be done, what it did change is right all the same.
    /// </summary>
    /// <param name="filter">The rules the entries were made by: the same ones to the end, whatever is changed meanwhile.</param>
    Followed FollowJournal(ExclusionFilter filter, CancellationToken ct, int maxFolders = int.MaxValue)
    {
        try
        {
            var (id, from) = (_journalId, _journalUsn);
            using var journal = Journal!(RootName);
            if (journal == null) return Followed.Failed;
            for (int round = 1; ; round++)
            {
                if (!journal.TryQuery(out var info)) return Followed.Failed;
                _journalLength = Math.Max(info.NextUsn - info.FirstUsn, 1);
                if (info.JournalId != id || from < info.FirstUsn || from > info.NextUsn) return Followed.TooOld;
                var changes = new JournalChanges();
                var records = new List<JournalRecord>();
                long to = from;
                while (to < info.NextUsn)
                {
                    ct.ThrowIfCancellationRequested();
                    records.Clear();
                    if (!journal.Read(id, to, records, out long next)) return Followed.Failed;
                    foreach (var r in records) changes.Add(r);
                    if (changes.Count > maxFolders) return Followed.Failed;
                    if (next <= to) break;
                    to = next;
                }
                var folders = changes.Count > 0 ? FoldersToCompare(journal, changes, ct) : [];
                if (folders == null) return Followed.Failed;
                if (round == 1) AddUnread(folders);
                bool newFolders = false;
                if (folders.Count > 0 && !CompareAll(folders, filter, changes.Since, ct, gently: false, out newFolders)) return Followed.Failed;
                lock (Sync)
                {
                    if (_journalId != id) return Followed.Failed;
                    _journalUsn = to;
                }
                // New folders are read while watcher events go on, and one about a file in such a folder finds no place for it
                // yet. The journal has those changes too: once more, for what came meanwhile.
                if (!newFolders || round == 3) return Followed.Done;
                from = to;
            }
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException)) { return Followed.Failed; } // the drive went away, say
    }

    /// <summary>The folders that couldn't be listed the last time are compared again, with all that is in them.</summary>
    void AddUnread(List<Changed> folders)
    {
        long now = DateTime.UtcNow.ToFileTimeUtc();
        lock (Sync)
            foreach (string path in _unread.Keys)
                folders.Add(new Changed(path.Length > Prefix.Length ? path[Prefix.Length..] : "", true, now));
    }

    /// <summary>A folder couldn't be listed (the caller holds Sync): it is tried again, a few times.</summary>
    void NotRead(string path)
    {
        _unread.TryGetValue(path, out int tries);
        if (tries + 1 >= MaxUnreadTries) _unread.Remove(path);
        else if (tries > 0 || _unread.Count < MaxUnread) _unread[path] = tries + 1;
        else _unreadLeftOut = true;
    }

    /// <summary>The folders the journal's records are about.</summary>
    sealed class JournalChanges
    {
        /// <summary>Folders whose listing changed, and when it last did.</summary>
        public readonly Dictionary<FileNumber, long> Folders = [];
        /// <summary>
        /// Folders renamed or moved. The journal tells nothing about what is in them, and the index may have that at another
        /// place or not at all: compared with everything below them.
        /// </summary>
        public readonly Dictionary<FileNumber, long> Moved = [];
        /// <summary>Folders whose permissions changed, each with the folder it is in: the way to one that can't be opened any more.</summary>
        public readonly Dictionary<FileNumber, FileNumber> Secured = [];
        /// <summary>When the first of these changes was made.</summary>
        public long Since = long.MaxValue;

        public int Count => Folders.Count + Moved.Count;

        public void Add(JournalRecord r)
        {
            Since = Math.Min(Since, r.Time);
            // Who may read a file isn't in a listing; everything else asked for is.
            if ((r.Reason & ~(UsnReason.SecurityChange | UsnReason.Close)) != 0) Folders[r.Folder] = r.Time;
            if ((r.Attributes & FileAttributes.Directory) == 0) return;
            if ((r.Reason & UsnReason.RenameNewName) != 0) Moved[r.File] = r.Time;
            // A new folder can have taken the name of one deleted before it, whose files the index still has below that name;
            // and a folder that may be read now couldn't be before (or the other way round).
            else if ((r.Reason & (UsnReason.FileCreate | UsnReason.SecurityChange | UsnReason.ReparsePointChange)) != 0) Folders[r.File] = r.Time;
            if ((r.Reason & UsnReason.SecurityChange) != 0) Secured[r.File] = r.Folder;
        }
    }

    /// <summary>
    /// A folder to compare with the index: its path below the root ("" for the root itself), alone, with everything below it
    /// (<paramref name="Deep"/>), or with the folders directly in it. <paramref name="Settled"/>: up to where names that the
    /// index had in another case were looked into.
    /// </summary>
    readonly record struct Changed(string Path, bool Deep, long Time, bool WithSubfolders = false, int Settled = 0)
    {
        /// <summary>The same folder, asked for twice.</summary>
        public Changed And(Changed other) =>
            new(Path, Deep || other.Deep, Math.Max(Time, other.Time), WithSubfolders || other.WithSubfolders);
    }

    /// <summary>
    /// Where the changed folders are now, those above before those below. Null when the volume doesn't say, or when a folder
    /// above the root was moved: another folder is at the root's path now.
    /// </summary>
    static List<Changed>? FoldersToCompare(IFolderJournal journal, JournalChanges changes, CancellationToken ct)
    {
        var numbers = new List<(FileNumber Number, bool Moved, long Time)>(changes.Count);
        foreach (var (number, time) in changes.Moved) numbers.Add((number, true, time));
        foreach (var (number, time) in changes.Folders) if (!changes.Moved.ContainsKey(number)) numbers.Add((number, false, time));
        var found = new Changed?[numbers.Count];
        int unknown = 0;
        void Find(int i)
        {
            var (number, moved, time) = numbers[i];
            switch (journal.Locate(number, out string path))
            {
                case Place.Found: found[i] = new Changed(path, moved, time); break;
                case Place.Unknown: Volatile.Write(ref unknown, 1); break;
                case Place.Elsewhere when moved && journal.IsInside(number): Volatile.Write(ref unknown, 1); break;
                // This account may not open it, since just now perhaps: then what the index has in it must go, as a scan would
                // find nothing there. A folder that can't be opened by its number can't say where it is, so every folder in the
                // one it is in is looked at.
                case Place.Denied when changes.Secured.TryGetValue(number, out var above) && journal.Locate(above, out path) == Place.Found:
                    found[i] = new Changed(path, false, time, WithSubfolders: true);
                    break;
                // Gone: what it was in has a record of its own, and doesn't list it any more.
            }
        }
        InParallel(numbers.Count, 64, ct, Find);
        if (unknown != 0) return null;
        var each = new Dictionary<string, Changed>(numbers.Count);
        foreach (var f in found)
            if (f is { } folder)
                each[folder.Path] = each.TryGetValue(folder.Path, out var had) ? had.And(folder) : folder;
        var list = new List<Changed>(each.Values);
        list.Sort((a, b) =>
        {
            int depth = Depth(a.Path).CompareTo(Depth(b.Path));
            return depth != 0 ? depth : string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
        });
        // What is below a folder compared with everything in it is compared with it.
        var whole = new HashSet<string>(StringComparer.Ordinal); // "lib" isn't below "LIB", where Windows tells them apart
        foreach (var f in list) if (f.Deep) whole.Add(f.Path);
        if (whole.Count > 0) list.RemoveAll(f => f.Path.Length > 0 && (whole.Contains("") || Below(whole, f.Path)));
        return list;

        static int Depth(string path) => path.Length == 0 ? 0 : path.AsSpan().Count('\\') + 1;
    }

    /// <summary>Runs <paramref name="work"/> for 0 to <paramref name="count"/> - 1, on a few threads when there are many.</summary>
    static void InParallel(int count, int many, CancellationToken ct, Action<int> work)
    {
        void Quietly(int i)
        {
            using var quiet = Drives.QuietErrors(); // no "Insert a disk" box for an emptied card reader
            work(i);
        }
        if (count < many)
        {
            for (int i = 0; i < count; i++)
            {
                if ((i & 63) == 0) ct.ThrowIfCancellationRequested();
                Quietly(i);
            }
            return;
        }
        try { Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4), CancellationToken = ct }, Quietly); }
        catch (AggregateException ex)
        {
            ct.ThrowIfCancellationRequested();
            throw new IOException(ex.InnerException?.Message ?? ex.Message, ex);
        }
    }

    /// <summary>
    /// Compares folders with the index and makes the index what the disk says, some at a time: <see cref="RootIndexer.Sync"/>
    /// is held for about a tenth of a second each, so watcher events and a save get their turn. False when it was stopped.
    /// </summary>
    /// <param name="gently">
    /// Work that isn't pressing: with pauses, and stopped when the root is to be read again anyway or its watcher made anew.
    /// </param>
    /// <param name="newFolders">Folders were found new and read, while watcher events went on.</param>
    bool CompareAll(List<Changed> folders, ExclusionFilter filter, long since, CancellationToken ct, bool gently, out bool newFolders)
    {
        newFolders = false;
        // What is found below a folder is compared before the one after it: few wait at a time, and a parent is always first.
        var waiting = new Stack<Changed>(Enumerable.Reverse(folders));
        var fresh = new List<NewFolder>();
        int some = 64;
        double took = 0;
        while (waiting.Count > 0 || fresh.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            if (gently)
            {
                if (RescanPending || WatcherDue || !ReferenceEquals(Filter, filter)) return false;
                // Half of the time at most while somebody works.
                ct.WaitHandle.WaitOne(NobodyThere() ? 10 : Math.Clamp((int)took, 20, 1000));
            }
            if (fresh.Count > 0)
            {
                // With everything in them, which can be a lot: not under Sync, which a save and an exit wait for too.
                InParallel(fresh.Count, 16, ct, i =>
                {
                    string path = fresh[i].Entry.Directory!.FullPath;
                    fresh[i].Read(filter, ct);
                    NewFolderReadForTest?.Invoke(path);
                });
                newFolders = true;
            }
            long started = Stopwatch.GetTimestamp();
            using (Index.BatchChanges()) // one notice for them all, once Sync is let go of
            {
                lock (Sync)
                {
                    // What the watcher saw goes first: a folder renamed just now moves with all it holds then, instead of
                    // being taken out here and read again.
                    if (ApplyQueued(ct)) Index.RaiseChanged();
                    if (RootId < 0 || !Index.IsAlive(RootId)) return false;
                    AddNew(fresh, ct);
                    fresh.Clear();
                    CompareSome(waiting, some, filter, since, fresh, ct);
                }
            }
            took = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (took < 40) some = Math.Min(some * 2, 512);
            else if (took > 150) some = Math.Max(some / 2, 8);
        }
        return true;
    }

    /// <summary>One folder being compared: what the disk has in it.</summary>
    sealed class Listed(Changed folder, string path, int id)
    {
        public readonly Changed Folder = folder;
        public readonly string Path = path;
        public readonly int Id = id;
        /// <summary>Its own attributes (0 when they couldn't be read) and dates, from before it was listed.</summary>
        public FileAttributes Attributes;
        public long Modified, Created, Accessed;
        public readonly List<ScannedEntry> Entries = [];
        public readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>
        /// Names in it that differ only in case from another one: it was made case-sensitive, as Linux programs want their
        /// folders. The index finds entries by name whatever their case, so this one is compared name by name.
        /// </summary>
        public HashSet<string>? Twins;
        public int Error;

        public void Read(string itself, bool isRoot, ExclusionFilter filter, CancellationToken ct, FileAttributes known)
        {
            if (Native.TryGetMetadata(itself, out Attributes, out _, out Modified, out Created, out Accessed, out Error))
            {
                known = Attributes;
                // A file goes by its name now, or a link, and listing that would read the place it leads to. The folder it is
                // in changed too then, and tells.
                if ((known & FileAttributes.Directory) == 0 || !isRoot && FolderScanner.IsLinkAt(Path, known))
                {
                    Error = Native.ERROR_DIRECTORY;
                    return;
                }
            }
            else if (Error != Native.ERROR_ACCESS_DENIED) return;
            Error = FolderScanner.ListFolder(Path, FolderScanner.IsInCloud(known), filter, ct, Entries);
            if (Error == Native.ERROR_ACCESS_DENIED) Entries.Clear(); // may not be read now: a scan would have nothing in it
            foreach (var e in Entries) if (!Names.Add(e.Name)) (Twins ??= new(StringComparer.OrdinalIgnoreCase)).Add(e.Name);
        }
    }

    /// <summary>A folder the index doesn't have: read with everything in it, then added.</summary>
    sealed class NewFolder(string parent, ScannedEntry entry, long time, bool twins)
    {
        /// <summary>The path of the folder it is in, below the root.</summary>
        public readonly string Parent = parent;
        public ScannedEntry Entry = entry;
        public readonly long Time = time;
        /// <summary>It may have a neighbour whose name differs from its own only in case (<see cref="Listed.Twins"/>).</summary>
        public readonly bool Twins = twins;
        /// <summary>Folders in it that couldn't be listed just then.</summary>
        public readonly ConcurrentQueue<string> Unread = new();

        public void Read(ExclusionFilter filter, CancellationToken ct) =>
            Entry.Directory = FolderScanner.ScanNew(Entry.Directory!.FullPath, Entry.Directory.InCloud, filter, ct, Unread);
    }

    /// <summary>What a comparison found, applied in one go.</summary>
    sealed class Edits
    {
        public readonly List<int> Gone = [];
        public readonly List<(int Id, string Name)> Recased = [];
        public readonly List<(int Id, FileAttributes Attributes, long Size, long Modified, long Created, long Accessed)> Different = [];
        public readonly List<(int Parent, ScannedEntry Entry, long Time)> New = [];
        public readonly List<(int Id, long Time)> Recent = [];
        /// <summary>Entries of a folder compared name by name that stay: each is found by its name again.</summary>
        public readonly List<int> Stay = [];

        public bool None => Gone.Count == 0 && Recased.Count == 0 && Different.Count == 0 && New.Count == 0;
    }

    /// <summary>Compares the next folders waiting (the caller holds Sync), as many as <paramref name="most"/>.</summary>
    void CompareSome(Stack<Changed> waiting, int most, ExclusionFilter filter, long since, List<NewFolder> fresh, CancellationToken ct)
    {
        long generation = Index.Generation; // stable while Sync is held, but for Clear
        var listed = new List<Listed>(Math.Min(most, waiting.Count));
        var at = new Dictionary<int, int>();
        var beside = new Dictionary<int, List<int>>();
        var later = new List<Changed>();
        void Take(Changed f, int id)
        {
            string path = f.Path.Length == 0 ? RootName : Prefix + f.Path;
            // Once each: compared twice here, what is new in it would be added twice.
            if (at.TryAdd(id, listed.Count)) listed.Add(new Listed(f, path, id));
            else listed[at[id]] = new Listed(listed[at[id]].Folder.And(f), path, id);
        }
        while (listed.Count < most && waiting.TryPop(out var f))
        {
            int id = ResolveAsWritten(f.Path, beside, out int differsIn);
            if (differsIn >= f.Settled)
            {
                // The index has a name in its path in another case only: renamed since, or another folder beside this one. What
                // the disk has in the folder above settles that, and then this one is found, or was read as a new one.
                Take(new Changed(f.Path[..differsIn], false, f.Time), id);
                later.Add(f with { Settled = differsIn + 1 });
            }
            else if (id >= 0 && differsIn < 0 && Index.IsDirectory(id) && !IsLink(id)) Take(f, id);
            // Not in the index: left out, or in a folder that is new itself and read with everything in it.
            else _unread.Remove(f.Path.Length == 0 ? RootName : Prefix + f.Path);
        }
        foreach (var f in later) waiting.Push(f);
        InParallel(listed.Count, 16, ct, i =>
        {
            var l = listed[i];
            bool isRoot = l.Id == RootId;
            l.Read(isRoot ? RootPath : l.Path, isRoot, filter, ct, Index.Attributes(l.Id));
        });
        Interlocked.Add(ref _progress.Value, listed.Count);

        var edits = new Edits();
        var fewer = new List<Listed>();
        foreach (var l in listed)
        {
            ct.ThrowIfCancellationRequested();
            if (l.Error is not (0 or Native.ERROR_ACCESS_DENIED))
            {
                // Deleted or renamed since (its own change tells), or the drive went away: then nothing here is to be trusted.
                int root = FolderScanner.ProbeRoot(RootName);
                if (root != 0) throw new RootUnavailableException(RootName, root);
                if (FolderScanner.IsPassing(l.Error)) NotRead(l.Path);
                else _unread.Remove(l.Path);
                continue;
            }
            _unread.Remove(l.Path);
            if (l.Twins != null || CompareFolder(l, null, waiting, since, edits, fresh) < Index.ChildCount(l.Id)) fewer.Add(l);
        }
        // Entries the disk no longer has. Finding them takes a pass over the index, so one does for all these folders.
        if (fewer.Count > 0)
        {
            var children = Index.ChildrenOf(fewer.ConvertAll(l => l.Id));
            for (int i = 0; i < fewer.Count; i++)
            {
                var l = fewer[i];
                if (l.Twins != null)
                {
                    var byName = new Dictionary<string, int>(children[i].Count);
                    foreach (int child in children[i]) if (!byName.TryAdd(Index.Name(child), child)) edits.Gone.Add(child);
                    CompareFolder(l, byName, waiting, since, edits, fresh);
                    edits.Gone.AddRange(byName.Values);
                    continue;
                }
                // The disk has one file by each name here, whatever its case: the one the index finds by it, no other.
                foreach (int child in children[i])
                    if (!l.Names.Contains(Index.Name(child)) || !_children.TryGetValue(new ChildKey(l.Id, Index.Name(child)), out int found) || found != child)
                        edits.Gone.Add(child);
            }
        }
        if (!edits.None) Make(edits, generation, ct);
    }

    /// <summary>
    /// Notes what is new or different in one folder; the subfolders of a moved one are queued to be compared too. Returns
    /// how many of the entries listed the index has: if it has more than those in this folder, some are gone.
    /// </summary>
    /// <param name="byName">For a folder with <see cref="Listed.Twins"/>, its entries by their exact names; those the disk has are taken out.</param>
    int CompareFolder(Listed l, Dictionary<string, int>? byName, Stack<Changed> waiting, long since, Edits edits, List<NewFolder> fresh)
    {
        long folderTime = l.Folder.Time;
        // When a file changed: its own dates tell, unless they are from before (a file copied here keeps its old date).
        long When(long modified, long created)
        {
            long latest = Math.Max(modified, created);
            return latest >= since && latest <= folderTime ? latest : folderTime;
        }
        bool Same(int id, FileAttributes attributes, long size, long modified, long created) => Index.Attributes(id) == attributes
            && Index.Modified(id) == modified && Index.Created(id) == created && (Index.IsDirectory(id) || Index.Size(id) == size);
        bool Known(string name, out int id) =>
            byName != null ? byName.Remove(name, out id) : _children.TryGetValue(new ChildKey(l.Id, name), out id) && Index.IsAlive(id);

        int known = 0;
        foreach (var e in l.Entries)
        {
            bool isDir = (e.Attributes & FileAttributes.Directory) != 0;
            bool follow = e.Directory != null;
            if (Known(e.Name, out int id))
            {
                known++;
                if (Index.IsDirectory(id) == isDir && (!isDir || IsLink(id) != follow))
                {
                    if (byName != null) edits.Stay.Add(id);
                    else if (!string.Equals(Index.Name(id), e.Name, StringComparison.Ordinal)) edits.Recased.Add((id, e.Name));
                    // The listing can be behind for a file that is open or has a second name (a hard link), and for a folder's
                    // dates; the file or folder itself isn't.
                    if (!Same(id, e.Attributes, e.Size, e.Modified, e.Created))
                    {
                        if (Native.TryGetMetadata(l.Path + "\\" + e.Name, out var attributes, out long size, out long modified, out long created, out long accessed)
                            && ((attributes & FileAttributes.Directory) != 0) == isDir)
                        {
                            if (follow) attributes &= ~FileAttributes.ReparsePoint;
                            if (!Same(id, attributes, size, modified, created))
                            {
                                edits.Different.Add((id, attributes, size, modified, created, accessed));
                                if (!isDir) edits.Recent.Add((id, When(modified, created)));
                            }
                        }
                    }
                    // Windows tells nobody when a file was only read.
                    else if (Index.HasDateAccessed && e.Accessed > Index.Accessed(id))
                        edits.Different.Add((id, e.Attributes, e.Size, e.Modified, e.Created, e.Accessed));
                    // Of two folders whose names differ only in case, watcher events can have given one what is in the other.
                    bool deep = l.Folder.Deep || l.Twins?.Contains(e.Name) == true;
                    if (follow && (deep || l.Folder.WithSubfolders))
                        waiting.Push(new Changed(l.Folder.Path.Length == 0 ? e.Name : l.Folder.Path + "\\" + e.Name, deep, folderTime));
                    continue;
                }
                edits.Gone.Add(id); // another thing under the same name
            }
            if (follow) fresh.Add(new NewFolder(l.Folder.Path, e, When(e.Modified, e.Created), l.Twins != null));
            else edits.New.Add((l.Id, e, When(e.Modified, e.Created)));
        }

        // The folder's own dates: something was made or deleted in it.
        if (l.Attributes != 0)
        {
            var own = l.Id == RootId ? Index.Attributes(l.Id) : l.Attributes & ~FileAttributes.ReparsePoint;
            if (!Same(l.Id, own, -1, l.Modified, l.Created)) edits.Different.Add((l.Id, own, -1, l.Modified, l.Created, l.Accessed));
        }
        return known;
    }

    /// <summary>
    /// Adds the folders just read (the caller holds Sync), but for one whose parent has gone meanwhile, or whose own news has
    /// brought it already.
    /// </summary>
    void AddNew(List<NewFolder> read, CancellationToken ct)
    {
        if (read.Count == 0) return;
        long generation = Index.Generation;
        var edits = new Edits();
        var beside = new Dictionary<int, List<int>>();
        foreach (var f in read)
        {
            int parent = ResolveAsWritten(f.Parent, beside, out int differsIn);
            if (parent < 0 || differsIn >= 0 || !Index.IsDirectory(parent) || IsLink(parent)) continue;
            if (_children.TryGetValue(new ChildKey(parent, f.Entry.Name), out int there) && Index.IsAlive(there)
                && (!f.Twins || Index.Name(there) == f.Entry.Name || Among(parent, f.Entry.Name, beside) >= 0)) continue;
            edits.New.Add((parent, f.Entry, f.Time));
            foreach (string path in f.Unread) NotRead(path);
        }
        if (!edits.None) Make(edits, generation, ct);
    }

    /// <summary>The entry of exactly this name in a folder, or -1; <paramref name="beside"/> keeps the folders looked through.</summary>
    int Among(int folder, string name, Dictionary<int, List<int>> beside)
    {
        if (!beside.TryGetValue(folder, out var children)) beside[folder] = children = Index.ChildrenOf([folder])[0];
        foreach (int child in children) if (Index.Name(child) == name) return child;
        return -1;
    }

    /// <summary>
    /// <see cref="Resolve"/> for a path below the root ("" for the root itself) as the disk has it: names are the same only if
    /// their case is. <paramref name="differsIn"/>: -1, or where the index has a name in another case only, the length of the
    /// path up to the folder that name is in, whose entry is returned then.
    /// </summary>
    int ResolveAsWritten(string path, Dictionary<int, List<int>> beside, out int differsIn)
    {
        int cur = RootId;
        differsIn = -1;
        for (int at = 0; at < path.Length;)
        {
            int end = path.IndexOf('\\', at);
            if (end < 0) end = path.Length;
            string part = path[at..end];
            if (!_children.TryGetValue(new ChildKey(cur, part), out int id) || !Index.IsAlive(id)) return -1;
            if (Index.Name(id) != part && (id = Among(cur, part, beside)) < 0)
            {
                differsIn = Math.Max(at - 1, 0);
                return cur;
            }
            cur = id;
            at = end + 1;
        }
        return cur;
    }

    /// <summary>Applies what a comparison found (the caller holds Sync).</summary>
    void Make(Edits edits, long generation, CancellationToken ct)
    {
        Index.Lock.EnterWriteLock();
        try
        {
            // Asked under the lock Clear takes: one left behind by a stop writes nothing into the next index.
            ct.ThrowIfCancellationRequested();
            if (Index.Generation != generation) throw new OperationCanceledException();
            foreach (int id in edits.Gone)
            {
                var key = new ChildKey(Index.Parent(id), Index.Name(id));
                if (_children.TryGetValue(key, out int had) && had == id) _children.Remove(key);
            }
            Index.Remove(edits.Gone);
            foreach (int id in edits.Stay) _children[new ChildKey(Index.Parent(id), Index.Name(id))] = id;
            foreach (var (id, name) in edits.Recased)
            {
                if (!Index.IsAlive(id)) continue;
                int parent = Index.Parent(id);
                _children.Remove(new ChildKey(parent, Index.Name(id)));
                Index.Rename(id, name, parent);
                _children[new ChildKey(parent, name)] = id;
            }
            foreach (var d in edits.Different) Index.Update(d.Id, d.Attributes, d.Size, d.Modified, d.Created, d.Accessed);
            Index.BulkAdd(b =>
            {
                foreach (var (parent, e, time) in edits.New)
                {
                    if (!Index.IsAlive(parent)) continue; // taken out just now, and read whole again with what is in it
                    int id;
                    if (e.Directory != null)
                        id = FolderScanner.AddTree(b, e.Directory, e.Name, parent, e.Attributes, e.Modified, e.Created, (p, n, added) => _children[new ChildKey(p, n)] = added, e.Accessed);
                    else _children[new ChildKey(parent, e.Name)] = id = b.Add(e.Name, parent, e.Attributes, e.Size, e.Modified, e.Created, e.Accessed);
                    edits.Recent.Add((id, time));
                }
            });
            Index.SetRecentChanges(edits.Recent);
        }
        finally { Index.Lock.ExitWriteLock(); }
    }
}
