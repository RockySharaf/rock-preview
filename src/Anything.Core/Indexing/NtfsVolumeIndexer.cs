using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Anything.Core.Indexing;

/// <summary>
/// Indexes an NTFS volume from its raw MFT (falling back to FSCTL_ENUM_USN_DATA) and keeps it current by
/// tailing the USN change journal. Keeps a record-number → index-id map for applying journal records.
/// The volume is read directly (administrator) or through the Rock Preview service (<see cref="IVolumeSource"/>).
/// </summary>
internal sealed unsafe partial class NtfsVolumeIndexer : RootIndexer
{
    const int ErrorInvalidParameter = 87, ErrorBrokenPipe = 109;
    /// <summary>Between two tries when the journal can't be read (settable for tests), and how many may fail in a row.</summary>
    internal int ReadAgainMs = 5000;
    /// <summary>How often the sizes and dates of what changed are read (settable for tests).</summary>
    internal int FlushEveryMs = 250;
    /// <summary>Test hook, with the path of a folder just listed, before the ones in it are.</summary>
    internal Action<string>? FolderListedForTest;
    const int MaxFailedReads = 4;

    IVolumeSource? _volume; // null once released or disposed; changed under _gate
    readonly bool _viaService;
    RecordMap _map = new();
    ulong _journalId;
    long _nextUsn;
    bool _hasJournal;
    readonly StrongBox<long> _progress = new();
    // Records whose size and dates are to be read (again), with the journal record that said so: until then the entries are
    // right only up to there (JournalPosition). One whose path wasn't there (a rename or move of it, or of a folder above
    // it, that the journal still has to tell about) is tried again once the journal was read to its end since (_caughtUp
    // differs from At), a few times.
    readonly Dictionary<long, (long Usn, int Tries, int At)> _dirty = [];
    const int MaxDirtyTries = 3;
    int _caughtUp;
    readonly Dictionary<long, (long Parent, string Name)> _pendingOld = [];
    // Names of files (hard links) that may not be there, by index id. The journal says that something happened to a name, not
    // whether it was made or deleted; and followed at the next start, it is long behind the disk, where the folder can have
    // been renamed since. So a name counts as there until it has been looked for, as often and as late as above. Folders
    // that came in and weren't where the journal had them are looked for as well, for what is in them.
    readonly Dictionary<int, (long Rec, long Usn, int Tries, int At)> _unsure = [];
    // Folders that go with what is in them, which only a pass over the whole index finds: one for all of a batch of journal
    // records (RemoveLeaving). Until then they and what is below them count as gone (IsAlive).
    readonly HashSet<int> _leaving = [];
    /// <summary>A folder came in without what is in it: only a rescan, asked for then, brings that.</summary>
    bool _incomplete;
    /// <summary>When everything was last read from the file table (FILETIME UTC, kept in the database); 0 = not known.</summary>
    long _wholeReadUtc;
    /// <summary>Not to be read again before this (Environment.TickCount64).</summary>
    long _notReadBefore = long.MinValue;
    readonly List<int> _ids = [];
    // Recent changes seen in one batch of journal records, recorded together (Date Recently Changed).
    readonly List<(int Id, long Time)> _recent = [];
    // Recent changes taken from the whole journal once, at the first monitoring after startup (see LoadRecentChanges).
    bool _recentLoaded;

    /// <summary>
    /// Journal reasons that count as a change for Date Recently Changed: all but a delete and a rename's old name. As in
    /// Everything (compared on a real PC), a change of permissions or attributes counts too.
    /// </summary>
    const UsnReason RecentReasons = ~(UsnReason.FileDelete | UsnReason.RenameOldName);

    /// <summary>
    /// What gives the folder it happens in a new date: something put into it, taken out or renamed. The journal has no record
    /// of the folder for that.
    /// </summary>
    const UsnReason FolderReasons = UsnReason.FileCreate | UsnReason.FileDelete | UsnReason.RenameOldName | UsnReason.RenameNewName | UsnReason.HardLinkChange;
    readonly object _gate = new();
    Thread? _thread;
    CancellationTokenSource? _cts;
    CancellationToken _stop; // of the last monitoring, for what the flushes do that takes a while
    volatile uint _nativeThreadId;
    Timer? _flushTimer;
    int _flushing;
    bool _behind; // the last read of the journal didn't get to its end
    long _lastFlush; // Environment.TickCount64
    /// <summary>How long sizes wait at most while the journal is being caught up on (settable for tests).</summary>
    internal long FlushBehindMs = 5000;
    /// <summary>How long a flush goes on at most: the journal waits for it.</summary>
    const long FlushForMs = 1000;
    long _lastScanTicks; // when the last scan ended, finished or failed
    int _failedScans; // in a row
    int _lostJournals; // scans in a row that no journal could be followed after

    public NtfsVolumeIndexer(IIndexerHost host, string drive, IVolumeSource source) : base(host, drive)
    {
        _volume = source;
        _viaService = source.Kind == "service";
    }

    public override RootKind Kind => RootKind.Ntfs;
    public override long ProgressCount => Interlocked.Read(ref _progress.Value);
    /// <summary>"MFT" or "USN" depending on how the last scan enumerated the volume.</summary>
    public string ScanMethod { get; private set; } = "";
    public override string Method => ScanMethod.Length > 0 ? ScanMethod : "MFT";
    /// <summary>True when the volume is read through the Rock Preview service.</summary>
    public bool ViaService => _viaService;

    /// <summary>
    /// Up to where the entries have everything the journal told. A new or changed file is in the index at once, but its size
    /// and dates come a moment later: saved in between, the next start goes on from there, not from after it, or a new file
    /// would show 0 bytes for good. Followed twice, a record does no harm. (0, 0), to be read as a whole at the next start,
    /// while a folder still lacks what is in it.
    /// </summary>
    public override (ulong JournalId, long NextUsn) JournalPosition
    {
        get
        {
            if (_incomplete) return default;
            long usn = _nextUsn;
            foreach (var waiting in _dirty.Values) usn = Math.Min(usn, waiting.Usn);
            foreach (var (id, waiting) in _unsure)
            {
                if (Index.IsAlive(id) && Index.IsDirectory(id)) return default;
                usn = Math.Min(usn, waiting.Usn);
            }
            return (_journalId, usn);
        }
    }

    public override long[]? BuildIdToFrn(int indexCount) => _map.BuildInverse(indexCount);

    internal override long WholeReadUtc => _wholeReadUtc;

    /// <summary>
    /// Time to read the drive's file table again though its journal was followed all along (the manager does it while nobody
    /// is at the PC): once a month. The size and date of a file this account may not open come from there only, what
    /// another system wrote to the drive is in no journal, and a mistake made anywhere would stay for good.
    /// </summary>
    internal bool ReadDue => Status == RootStatus.Ready && !Released && RetryAtTicks == 0 && Environment.TickCount64 >= _notReadBefore
        // Later than now, the clock was wrong then: due as well.
        && (ulong)(DateTime.UtcNow.ToFileTimeUtc() - _wholeReadUtc) >= (ulong)TimeSpan.FromDays(30).Ticks;

    public override bool CanReadDateAccessed => _volume?.ProvidesAccessTimes ?? false;

    public override void Remap(int[] remap)
    {
        base.Remap(remap);
        _map.Remap(remap);
        var unsure = _unsure.ToArray();
        _unsure.Clear();
        foreach (var (id, waiting) in unsure)
            if (RemapId(remap, id) is >= 0 and int now) _unsure[now] = waiting;
    }

    public override bool AttachLoaded(LoadedRoot loaded)
    {
        lock (Sync)
        {
            RootId = loaded.RootId;
            if (loaded.Kind != RootKind.Ntfs || loaded.Frns == null) return false;
            var map = new RecordMap(loaded.Ids.Length);
            for (int i = 0; i < loaded.Ids.Length; i++)
                if (loaded.Frns[i] >= 0) map.Add(loaded.Frns[i], loaded.Ids[i]);
            _map = map;
            _journalId = loaded.JournalId;
            _nextUsn = loaded.NextUsn;
            _wholeReadUtc = loaded.WholeReadUtc;
            HasDateAccessed = loaded.HasDateAccessed;
        }
        var volume = _volume;
        if (volume == null || !volume.TryQueryJournal(create: false, out var info)) return false;
        // Current when the journal is the same one and still holds every record since the saved position.
        bool current = info.JournalId == loaded.JournalId && loaded.NextUsn >= info.FirstUsn && loaded.NextUsn <= info.NextUsn;
        _hasJournal = current;
        if (current) Status = RootStatus.Ready;
        return current;
    }

    public override void Scan(CancellationToken ct) => Scan(ct, routine: false);

    /// <param name="ct">Stops it.</param>
    /// <param name="routine">
    /// Nothing is known to be wrong: when the file table can't be read now, the entries stay as they are, the journal is
    /// followed on, and nothing is said of it. (The other way to list a drive's files has no sizes or dates.)
    /// </param>
    internal void Scan(CancellationToken ct, bool routine)
    {
        StopMonitoring();
        var volume = _volume ?? throw new InvalidOperationException("volume not open");
        // The index this scan writes into: a scan the manager stopped waiting for must not write into the next one.
        long generation;
        lock (Sync) generation = Index.Generation;
        Status = RootStatus.Scanning;
        try
        {
            // Capture the journal position *before* reading the MFT so changes made during the scan are replayed (and those
            // shortly before it: FollowFrom).
            bool hasJournal = volume.TryQueryJournal(create: true, out var info);
            if (routine && (!hasJournal || info.JournalId != _journalId)) throw new IOException("the change journal isn't there");
            _hasJournal = hasJournal;
            long startUsn = _hasJournal ? info.NextUsn : 0, began = DateTime.UtcNow.ToFileTimeUtc();
            Interlocked.Exchange(ref _progress.Value, 0);
            Host.ReportProgress(this, 0);

            var records = volume.ReadRecords(startUsn, ct, n => { Interlocked.Exchange(ref _progress.Value, n); }, out string method);
            if (routine && method != "MFT") throw new IOException("the file table can't be read");
            ScanMethod = method;
            ct.ThrowIfCancellationRequested();
            long followFrom = _hasJournal ? FollowFrom(volume, info.JournalId, startUsn, began) : 0;

            lock (Sync)
            {
                bool Abandoned() => ct.IsCancellationRequested || Index.Generation != generation;
                if (Abandoned()) throw new OperationCanceledException(ct);
                // Checked again under the index's write lock, which Clear takes too.
                var (rootId, map, count) = records.BuildInto(Index, RootName, Filter, n => Interlocked.Exchange(ref _progress.Value, n), Abandoned);
                if (rootId < 0) throw new OperationCanceledException(ct);
                int old = RootId;
                var oldMap = _map;
                RootId = rootId;
                _map = map;
                HasDateAccessed = Index.HasDateAccessed && records.HasAccessTimes;
                if (old >= 0 && old != rootId) CarryRecentChanges(oldMap, map);
                _journalId = info.JournalId;
                _nextUsn = followFrom;
                _dirty.Clear();
                _unsure.Clear();
                _pendingOld.Clear();
                _incomplete = false;
                if (old >= 0 && old != rootId) Index.Remove(old);
                Interlocked.Exchange(ref _progress.Value, count);
                _lastScanTicks = Environment.TickCount64;
                _failedScans = 0;
                LastScanUtc = _wholeReadUtc = DateTime.UtcNow.ToFileTimeUtc();
                Status = RootStatus.Ready;
                Detail = null;
            }
            Host.ReportProgress(this, ProgressCount);
        }
        catch (Exception ex)
        {
            // Back to what the index still holds (the previous scan, or nothing yet); the manager retries.
            Status = RootId >= 0 ? RootStatus.Ready : RootStatus.Waiting;
            if (routine) _notReadBefore = Environment.TickCount64 + (long)TimeSpan.FromDays(1).TotalMilliseconds;
            else if (ex is not OperationCanceledException)
            {
                Detail = ex.Message;
                _lastScanTicks = Environment.TickCount64;
                _failedScans++;
            }
            throw;
        }
    }

    /// <summary>
    /// Where the journal is followed from after the file table was read: from five minutes before the reading, which began at
    /// <paramref name="began"/> and at <paramref name="startUsn"/> in the journal. The table is read straight from the disk,
    /// and Windows writes what changed there only a while later (20 seconds, measured with files just made): followed from
    /// the moment of the reading, a file made shortly before it was missing for good. What is followed though the table had
    /// it already does no harm.
    /// </summary>
    static long FollowFrom(IVolumeSource volume, ulong journalId, long startUsn, long began)
    {
        const int Page = 4096; // no record is on two of them, so the journal can be read from the start of each
        // Asked for again after the reading: on a busy drive the oldest part of a full journal went meanwhile, and goes on going.
        if (!volume.TryQueryJournal(create: false, out var info) || info.JournalId != journalId) return startUsn;
        long held = info.NextUsn - info.FirstUsn;
        long oldest = held < (long)(info.MaximumSize / 2) ? info.FirstUsn : (info.FirstUsn + held / 8) / Page * Page;
        long since = began - TimeSpan.FromMinutes(5).Ticks;
        long from = startUsn, at = from;
        byte* buf = stackalloc byte[Page];
        for (long back = 1 << 16; at > oldest; back *= 2)
        {
            at = Math.Max(oldest, (startUsn - back) / Page * Page);
            int read = volume.ReadJournal(journalId, at, buf, Page);
            if (read < 8) break; // not from there, then
            from = at;
            if (UsnRecordParser.TryParse(new ReadOnlySpan<byte>(buf + 8, read - 8), out var first, out _) && first.TimeStamp < since) break;
        }
        return from;
    }

    /// <summary>
    /// A rescan made new entries; what changed before still did: their recent changes go to the new entries of the same
    /// file record (and name, for a file with several hard links).
    /// </summary>
    void CarryRecentChanges(RecordMap from, RecordMap to)
    {
        var recent = Index.RecentChanges();
        if (recent.Length == 0) return;
        var records = from.BuildInverse(Index.Count);
        var moved = new List<(int, long)>();
        var ids = new List<int>();
        foreach (var (id, time) in recent)
        {
            long rec = (uint)id < (uint)records.Length ? records[id] : -1;
            if (rec < 0) continue; // another root's
            to.GetAll(rec, ids);
            int match = ids.Count == 1 ? ids[0] : ids.FirstOrDefault(n => string.Equals(Index.Name(n), Index.Name(id), StringComparison.OrdinalIgnoreCase), -1);
            if (match >= 0) moved.Add((match, time));
        }
        Index.SetRecentChanges(moved);
    }

    public override void StartMonitoring()
    {
        lock (_gate)
        {
            // Released for an eject: a monitor now would reopen the drive (or use its closed handle).
            if (Released || _volume == null || _thread != null) return;
            // The manager has just set when to try a failed scan again: one that fails every time gets later and later.
            if (_failedScans > 0 && RetryAtTicks != 0) RetryAtTicks = Math.Max(RetryAtTicks, Environment.TickCount64 + RetryDelay(_failedScans));
            if (RootId < 0) return;
            if (!_hasJournal) { RescanLater(); return; }
            _cts = new CancellationTokenSource();
            var token = _stop = _cts.Token;
            _thread = new Thread(() => MonitorLoop(token)) { IsBackground = true, Name = "Rock Preview USN monitor " + RootName };
            _thread.Start();
            Volatile.Write(ref _lastFlush, Environment.TickCount64);
            _flushTimer = new Timer(_ => FlushDirty(), null, FlushEveryMs, FlushEveryMs);
        }
    }

    public override void StopMonitoring()
    {
        Thread? t;
        CancellationTokenSource? cts;
        lock (_gate)
        {
            cts = _cts;
            _cts = null;
            cts?.Cancel();
            t = _thread;
            _thread = null;
            _flushTimer?.Dispose();
            _flushTimer = null;
        }
        if (t != null && t != Thread.CurrentThread)
        {
            // Journal reads return at once, so the loop normally ends within one round trip. Through the service, let
            // it finish: cancelling the pipe read would cut the connection, and the service could no longer be asked
            // to close the volume (it keeps it open until it notices, which can veto an eject).
            if (_viaService) t.Join(1500);
            // A read that hangs anyway (a dying drive): cancel it.
            for (int i = 0; i < 50 && !t.Join(100); i++)
            {
                uint tid = _nativeThreadId;
                if (tid == 0) continue;
                nint th = Native.OpenThread(Native.THREAD_TERMINATE, 0, tid);
                if (th != 0) { Native.CancelSynchronousIo(th); Native.CloseHandle(th); }
            }
        }
        // After the join: a loop still running sees a disposed token and exits (MonitorLoop catches that).
        cts?.Dispose();
        FlushDirty();
    }

    /// <summary>Stops the journal monitor and closes the volume (through the service too), so the drive can be ejected.</summary>
    public override void Release()
    {
        IVolumeSource? volume;
        lock (_gate)
        {
            // Under the gate, so a StartMonitoring racing with this either sees Released or is stopped just below.
            Released = true;
            volume = _volume;
            _volume = null;
        }
        StopMonitoring();
        volume?.Dispose();
    }

    /// <summary>
    /// The eject (or volume lock) didn't happen: carries on with <paramref name="source"/>, keeping the entries, the map
    /// and the journal position, so the next <see cref="StartMonitoring"/> replays the journal from where it stopped
    /// (a journal that moved on asks for a rescan, which replaces the entries when done). True: the root owns
    /// <paramref name="source"/> (and disposes it if it was never released). False when there is nothing to carry on
    /// with (no source, or released before its first scan finished): the caller keeps the source.
    /// </summary>
    public override bool Revive(IVolumeSource? source)
    {
        if (source == null) return false;
        IVolumeSource? old;
        lock (_gate)
        {
            if (!Released)
            {
                old = source; // still has its own
            }
            else
            {
                if (RootId < 0) return false;
                old = _volume;
                _volume = source;
                base.Revive(source);
            }
        }
        old?.Dispose();
        return true;
    }

    public override void Dispose()
    {
        base.Dispose();
        IVolumeSource? volume;
        lock (_gate)
        {
            volume = _volume;
            _volume = null;
        }
        volume?.Dispose();
    }

    /// <summary>A minute, then twice as long each time, up to an hour.</summary>
    static long RetryDelay(int times) => Math.Min(3_600_000, 60_000L << Math.Clamp(times - 1, 0, 6));

    /// <summary>
    /// The journal no longer has the records from where it was read, or the volume lost it: the drive has to be scanned
    /// again. At once when it was followed for a minute or more; when that was right after a scan, only later: a drive
    /// that changes faster than its journal holds would be scanned without end.
    /// </summary>
    void JournalLost()
    {
        _hasJournal = false;
        if (_lastScanTicks != 0 && Environment.TickCount64 - _lastScanTicks < 60_000) { RescanLater(); return; }
        _lostJournals = 0;
        Host.RequestRescan(this, "USN journal out of date");
    }

    /// <summary>No journal to follow: says so, and has the manager scan the drive again in a while.</summary>
    void RescanLater()
    {
        if (RetryAtTicks == 0) RetryAtTicks = Environment.TickCount64 + RetryDelay(++_lostJournals);
        Detail ??= "New changes don't show: Windows' list of changes on this drive can't be read. The drive is read again in a while.";
    }

    void MonitorLoop(CancellationToken ct)
    {
        _nativeThreadId = Native.GetCurrentThreadId();
        const int Size = 1 << 16;
        byte* buf = (byte*)NativeMemory.Alloc(Size);
        try
        {
            if (!_recentLoaded && Host.RecentChangesFromJournal && Index.RecordsRecentChanges)
            {
                _recentLoaded = true;
                LoadRecentChanges(buf, Size, ct);
            }
            int failed = 0;
            while (!ct.IsCancellationRequested)
            {
                long start; ulong jid;
                lock (Sync) { start = _nextUsn; jid = _journalId; }
                var volume = _volume;
                if (volume == null) return;
                int ret = volume.ReadJournal(jid, start, buf, Size);
                if (ct.IsCancellationRequested) return;
                if (ret < 0)
                {
                    int err = -ret;
                    if (err is Native.ERROR_JOURNAL_ENTRY_DELETED or Native.ERROR_JOURNAL_NOT_ACTIVE
                        or Native.ERROR_JOURNAL_DELETE_IN_PROGRESS or ErrorInvalidParameter)
                    {
                        JournalLost();
                        return;
                    }
                    if (err == Native.ERROR_OPERATION_ABORTED) continue;
                    // Not to be had for a moment. Or for good: a disk that was unplugged and is back (or reset itself as the
                    // PC woke up) answers only when it is opened anew, and Windows doesn't always tell of it. (A service that
                    // stopped is asked for again at each read.)
                    if (++failed >= MaxFailedReads && err != ErrorBrokenPipe)
                    {
                        Host.DriveLost(this);
                        return;
                    }
                    ct.WaitHandle.WaitOne(ReadAgainMs);
                    continue;
                }
                failed = 0;
                if (ret < 8) { ct.WaitHandle.WaitOne(250); continue; }
                long next = *(long*)buf;
                bool changed = false, end = ret == 8 || next == start;
                lock (Sync)
                {
                    var span = new ReadOnlySpan<byte>(buf + 8, ret - 8);
                    while (span.Length > 0)
                    {
                        if (!UsnRecordParser.TryParse(span, out var r, out int len) || len <= 0) break;
                        if (r.Name != null)
                        {
                            try { changed |= Apply(r, ct); }
                            catch (Exception ex) when (ex is not OutOfMemoryException) { }
                            // Told to stop: a folder it was adding is out again (TryAdd), so the journal is read from here next time.
                            if (ct.IsCancellationRequested) { next = r.Usn; break; }
                        }
                        span = span[len..];
                    }
                    RemoveLeaving();
                    _nextUsn = next;
                    _behind = !end;
                    if (end) _caughtUp++;
                    if (_recent.Count > 0)
                    {
                        Index.SetRecentChanges(_recent);
                        _recent.Clear();
                        changed = true;
                    }
                }
                if (changed) Host.MarkChanged();
                if (end) ct.WaitHandle.WaitOne(250);
            }
        }
        // The volume was closed for an eject (or the token disposed) while a read was under way: nothing left to watch.
        catch (ObjectDisposedException) { }
        finally
        {
            _nativeThreadId = 0;
            NativeMemory.Free(buf);
        }
    }

    /// <summary>
    /// Reads the journal from its oldest record up to where monitoring starts, for when each file there last changed
    /// (Everything's "load recent changes from USN journal"): Date Recently Changed then reaches back as far as the
    /// journal does, not just to the start of the app. The records aren't applied again: the index is current.
    /// </summary>
    void LoadRecentChanges(byte* buf, int size, CancellationToken ct)
    {
        var volume = _volume;
        if (volume == null || !volume.TryQueryJournal(create: false, out var info)) return;
        long stop, pos;
        ulong jid;
        lock (Sync) { stop = _nextUsn; jid = _journalId; }
        if (info.JournalId != jid) return;
        pos = info.FirstUsn;
        // Per link (record, folder, name): a record names one hard link, and only that one changed as far as Everything says.
        var latest = new Dictionary<(long Rec, long Parent, string Name), long>();
        while (pos < stop && !ct.IsCancellationRequested)
        {
            int ret = volume.ReadJournal(jid, pos, buf, size);
            if (ret < 8) break;
            long next = *(long*)buf;
            var span = new ReadOnlySpan<byte>(buf + 8, ret - 8);
            while (span.Length > 0)
            {
                if (!UsnRecordParser.TryParse(span, out var r, out int len) || len <= 0) break;
                if (r.Usn >= stop) { next = stop; break; }
                if (r.Name != null && (r.Reason & RecentReasons) != 0 && (r.Reason & UsnReason.FileDelete) == 0)
                {
                    var key = (r.Record, r.ParentRecord, r.Name);
                    if (!latest.TryGetValue(key, out long had) || r.TimeStamp > had) latest[key] = r.TimeStamp;
                }
                span = span[len..];
            }
            if (next <= pos) break;
            pos = next;
        }
        if (ct.IsCancellationRequested || latest.Count == 0) return;
        lock (Sync)
        {
            var found = new List<(int, long)>(latest.Count);
            foreach (var ((rec, parent, name), time) in latest)
            {
                int id = FindLink(rec, parent, name, exact: true);
                if (id >= 0 && id != RootId) found.Add((id, time));
            }
            Index.SetRecentChanges(found);
        }
        Host.MarkChanged();
    }

    /// <summary>Applies one journal record (called with <see cref="RootIndexer.Sync"/> held). Returns true if the index changed.</summary>
    bool Apply(in UsnRecord r, CancellationToken ct)
    {
        bool changed = ApplyChange(r, ct);
        // Date Recently Changed: whatever the journal says changed, at the journal's time (catching up at startup too).
        // Only the link the record names: another hard link of the file isn't listed as changed (as in Everything).
        if (Index.RecordsRecentChanges && (r.Reason & RecentReasons) != 0 && (r.Reason & UsnReason.FileDelete) == 0)
        {
            int id = FindLink(r.Record, r.ParentRecord, r.Name, exact: true);
            if (id >= 0 && id != RootId) _recent.Add((id, r.TimeStamp));
        }
        return changed;
    }

    bool ApplyChange(in UsnRecord r, CancellationToken ct)
    {
        long rec = r.Record;
        if (rec < VolumeRecords.FirstUserRecord) return false; // metafiles and the root itself
        var reason = r.Reason;
        if ((reason & FolderReasons) != 0 && _map.Get(r.ParentRecord) >= 0) ReadAgain(r.ParentRecord, r.Usn);

        if ((reason & UsnReason.FileDelete) != 0)
        {
            _map.GetAll(rec, _ids);
            _dirty.Remove(rec);
            _pendingOld.Remove(rec);
            if (_ids.Count == 0) return false;
            foreach (int id in _ids) if (id != RootId) Remove(id);
            _map.RemoveAll(rec);
            return true;
        }
        if ((reason & UsnReason.RenameNewName) != 0) return ApplyRename(r, ct);
        if ((reason & UsnReason.RenameOldName) != 0)
        {
            _pendingOld[rec] = (r.ParentRecord, r.Name);
            return false;
        }
        if ((reason & UsnReason.HardLinkChange) != 0)
        {
            // Written to as well before it was closed. (Not for the link alone: that would read every other link of it too.)
            if ((reason & UsnReason.MetadataChanged & ~UsnReason.Close) != 0) ReadAgain(rec, r.Usn);
            return ApplyHardLink(r);
        }

        int existing = FindLink(rec, r.ParentRecord, r.Name);
        bool created = (reason & UsnReason.FileCreate) != 0;
        if (existing < 0) return TryAdd(r, enumerateChildren: !created, ct);
        // A new one that is there already: the record is followed for the second time.
        if (created || (reason & UsnReason.MetadataChanged) != 0) ReadAgain(rec, r.Usn);
        // There by another name (followed so again, or in a folder that was listed later than this), a file can have both.
        return created && !Index.IsDirectory(existing) && FindLink(rec, r.ParentRecord, r.Name, exact: true) < 0 && ApplyHardLink(r);
    }

    /// <summary>Has the record's size and dates read with the next flush, for what the journal said at <paramref name="usn"/>.</summary>
    void ReadAgain(long rec, long usn) => _dirty[rec] = (usn, 0, 0);

    /// <summary>The live id of <paramref name="rec"/> whose parent/name match, else its first live id, else -1.</summary>
    int FindLink(long rec, long parentRec, string name, bool exact = false)
    {
        _map.GetAll(rec, _ids);
        int parentId = _map.Get(parentRec);
        int fallback = -1;
        foreach (int id in _ids)
        {
            if (!IsAlive(id)) continue;
            if (Index.Parent(id) == parentId && string.Equals(Index.Name(id), name, StringComparison.OrdinalIgnoreCase)) return id;
            if (fallback < 0) fallback = id;
        }
        return exact ? -1 : fallback;
    }

    int LiveParent(long parentRec)
    {
        int parentId = _map.Get(parentRec);
        return parentId >= 0 && IsAlive(parentId) && Index.IsDirectory(parentId) ? parentId : -1;
    }

    /// <summary>In the index, and not about to go with a folder it is in (<see cref="_leaving"/>).</summary>
    bool IsAlive(int id)
    {
        if (!Index.IsAlive(id)) return false;
        if (_leaving.Count == 0) return true;
        for (int cur = id, guard = 0; cur != FileIndex.NoParent && guard < 4096; cur = Index.Parent(cur), guard++)
            if (_leaving.Contains(cur)) return false;
        return true;
    }

    /// <summary>
    /// Another entry for the record. One that is gone makes way: a folder that leaves the index takes everything in it along,
    /// and the records in it still have their old entries here when it comes back.
    /// </summary>
    void Map(long rec, int id)
    {
        if (_map.Get(rec) is >= 0 and int had && !IsAlive(had)) _map.Set(rec, id);
        else _map.Add(rec, id);
    }

    /// <summary>Takes an entry out: a folder with something in it together with the others of the batch.</summary>
    void Remove(int id)
    {
        if (Index.ChildCount(id) == 0) Index.Remove(id);
        else _leaving.Add(id);
    }

    /// <summary>
    /// Takes out the folders that wait for it. A deleted folder was empty: what it still has here are mostly names (hard links)
    /// deleted just before it that weren't looked for yet. Without them first, the folder goes like a file, with no pass at all.
    /// </summary>
    void RemoveLeaving()
    {
        if (_leaving.Count == 0) return;
        var gone = new List<int>();
        foreach (var (id, waiting) in _unsure)
        {
            if (!Index.IsAlive(id) || !_leaving.Contains(Index.Parent(id))) continue;
            _map.RemoveId(waiting.Rec, id);
            gone.Add(id);
        }
        foreach (int id in gone) _unsure.Remove(id);
        gone.AddRange(_leaving); // the inner ones first, as they were deleted
        _leaving.Clear();
        Index.Remove(gone);
    }

    bool TryAdd(in UsnRecord r, bool enumerateChildren, CancellationToken ct)
    {
        int parentId = LiveParent(r.ParentRecord);
        if (parentId < 0) return false; // parent unknown or excluded
        var attrs = r.Attributes;
        bool isDir = (attrs & FileAttributes.Directory) != 0;
        string path = ExclusionFilter.Join(Index.GetFullPath(parentId), r.Name);
        if (Filter.Excludes(r.Name, attrs, isDir ? path : null)) return false;
        bool created = (r.Reason & UsnReason.FileCreate) != 0;
        int id = Index.Add(r.Name, parentId, attrs, isDir ? -1 : 0, r.TimeStamp, created ? r.TimeStamp : 0, r.TimeStamp);
        Map(r.Record, id);
        ReadAgain(r.Record, r.Usn); // its real size and dates
        if (!isDir || !enumerateChildren) return true;
        switch (AddContents(path, id, r.Record, attrs, r.Usn, ct))
        {
            case null:
                _unsure[id] = (r.Record, r.Usn, 0, 0);
                break;
            case false:
                Remove(id); // half of it would stay half
                _map.RemoveId(r.Record, id);
                break;
        }
        return true;
    }

    bool ApplyRename(in UsnRecord r, CancellationToken ct)
    {
        long rec = r.Record;
        int id = _pendingOld.Remove(rec, out var old) ? FindLink(rec, old.Parent, old.Name, exact: true) : -1;
        if (id < 0)
        {
            // The name it had isn't here. Of a folder, which has only one, it is an earlier or a later one.
            id = FindLink(rec, r.ParentRecord, r.Name);
            if (id < 0) return TryAdd(r, enumerateChildren: true, ct); // moved in from an unindexed/excluded place
            if (!Index.IsDirectory(id))
            {
                // Of a file, it was one where nothing is indexed; or the record is followed for the second time, and the
                // file was renamed again since. Which of its names are still there is looked for.
                _map.GetAll(rec, _ids);
                foreach (int name in _ids) if (IsAlive(name)) _unsure[name] = (rec, r.Usn, 0, 0);
                return ApplyHardLink(r);
            }
        }
        else if (FindLink(rec, r.ParentRecord, r.Name, exact: true) is >= 0 and int has && has != id)
        {
            // It took the place of another name of the same file (or, followed for the second time, has its new name).
            Index.Remove(id);
            _map.RemoveId(rec, id);
            _unsure[has] = (rec, r.Usn, 0, 0);
            return true;
        }
        int newParent = LiveParent(r.ParentRecord);
        bool isDir = Index.IsDirectory(id);
        if (newParent < 0 || (isDir && IsSelfOrAncestor(id, newParent))
            || Filter.Excludes(r.Name, Index.Attributes(id), isDir ? ExclusionFilter.Join(Index.GetFullPath(newParent), r.Name) : null))
        {
            Remove(id);
            _map.RemoveId(rec, id);
            return true;
        }
        Index.Rename(id, r.Name, newParent);
        // Written just before (saved under a temporary name, a download done), its size may still be to read, from here now.
        ReadAgain(rec, r.Usn);
        return true;
    }

    bool IsSelfOrAncestor(int ancestor, int id)
    {
        for (int cur = id, guard = 0; cur != FileIndex.NoParent && guard < 4096; cur = Index.Parent(cur), guard++)
            if (cur == ancestor) return true;
        return false;
    }

    /// <summary>A file got one more name, or lost one: here until it was looked for (<see cref="_unsure"/>).</summary>
    bool ApplyHardLink(in UsnRecord r)
    {
        int id = FindLink(r.Record, r.ParentRecord, r.Name, exact: true);
        bool added = id < 0;
        if (added)
        {
            int parentId = LiveParent(r.ParentRecord);
            if (parentId < 0 || Filter.Excludes(r.Name, r.Attributes, null)) return false;
            // The same file as by the names it has.
            int other = FindLink(r.Record, r.ParentRecord, r.Name);
            id = other < 0
                ? Index.Add(r.Name, parentId, r.Attributes, 0, r.TimeStamp, 0, r.TimeStamp)
                : Index.Add(r.Name, parentId, Index.Attributes(other), Index.Size(other), Index.Modified(other), Index.Created(other), Index.Accessed(other));
            Map(r.Record, id);
        }
        _unsure[id] = (r.Record, r.Usn, 0, 0);
        return added;
    }

    /// <summary>
    /// A folder a cloud service syncs (OneDrive) came from a place that isn't indexed. Opening it can make the service fetch
    /// the list of what is in it, or hang when it isn't running; the drive's file table has it all without asking anyone.
    /// </summary>
    void CloudFolderMovedIn()
    {
        _incomplete = true;
        Host.RequestRescan(this, "a cloud folder was moved here");
    }

    /// <summary><see cref="AddChildren"/> for a folder with these attributes: what a link leads to isn't in it.</summary>
    bool? AddContents(string path, int id, long rec, FileAttributes attrs, long usn, CancellationToken ct)
    {
        if ((attrs & FileAttributes.ReparsePoint) == 0) return AddChildren(path, id, rec, usn, ct);
        if (!FolderScanner.IsLinkAt(path, attrs)) CloudFolderMovedIn();
        return true;
    }

    /// <summary>
    /// Adds the contents of a folder that moved into the indexed area, with file ids for future journal records. False when
    /// it was told to stop before the end: a big folder takes a while, and an eject or the end of the app doesn't wait.
    /// Null when the folder isn't at the path (any more), or another one is; one of those in it is then listed later
    /// (<see cref="_unsure"/>, for what the journal said at <paramref name="usn"/>).
    /// </summary>
    bool? AddChildren(string dirPath, int dirId, long dirRec, long usn, CancellationToken ct)
    {
        const int Size = 64 * 1024;
        byte* buf = (byte*)NativeMemory.AlignedAlloc(Size, 8);
        try
        {
            var stack = new Stack<(string Path, int Id, long Rec)>();
            stack.Push((dirPath, dirId, dirRec));
            bool inCloud = false;
            while (stack.Count > 0)
            {
                var (path, id, rec) = stack.Pop();
                using var h = Native.CreateFile(Native.LongPath(path), Native.FILE_LIST_DIRECTORY, Native.FILE_SHARE_ALL, 0,
                    Native.OPEN_EXISTING, Native.FILE_FLAG_BACKUP_SEMANTICS, 0);
                if (h.IsInvalid ? Marshal.GetLastPInvokeError() is Native.ERROR_FILE_NOT_FOUND or Native.ERROR_PATH_NOT_FOUND : Native.RecordOf(h) != rec)
                {
                    if (id == dirId) return null;
                    _unsure[id] = (rec, usn, 0, 0);
                    continue;
                }
                if (h.IsInvalid) continue;
                while (Native.GetFileInformationByHandleEx(h, Native.FileIdBothDirectoryInfo, buf, Size))
                {
                    int off = 0;
                    while (true)
                    {
                        if (ct.IsCancellationRequested) return false;
                        byte* e = buf + off;
                        int nextOfs = *(int*)e;
                        var attrs = (FileAttributes)(*(uint*)(e + 56));
                        int nameBytes = *(int*)(e + 60);
                        string name = new((char*)(e + 104), 0, nameBytes / 2);
                        if (name is not "." and not "..")
                        {
                            long frn = *(long*)(e + 96) & 0x0000FFFFFFFFFFFF;
                            bool isDir = (attrs & FileAttributes.Directory) != 0;
                            string childPath = ExclusionFilter.Join(path, name);
                            // Listed late, it has what the journal told of meanwhile.
                            if (FindLink(frn, rec, name, exact: true) < 0 && !Filter.Excludes(name, attrs, isDir ? childPath : null))
                            {
                                // FILE_ID_BOTH_DIR_INFO: created at 8, accessed at 16, written at 24, size at 40.
                                int cid = Index.Add(name, id, attrs, isDir ? -1 : *(long*)(e + 40), *(long*)(e + 24), *(long*)(e + 8), *(long*)(e + 16));
                                Map(frn, cid);
                                if (isDir && (attrs & FileAttributes.ReparsePoint) == 0) stack.Push((childPath, cid, frn));
                                // The tag is where other entries have the size of their extended attributes.
                                else if (isDir && !FolderScanner.IsLink(attrs, *(uint*)(e + 64))) inCloud = true;
                            }
                        }
                        if (nextOfs == 0) break;
                        off += nextOfs;
                    }
                }
                FolderListedForTest?.Invoke(path);
            }
            if (ct.IsCancellationRequested) return false; // stopping also breaks off a listing that hangs
            if (inCloud) CloudFolderMovedIn();
            return true;
        }
        finally { NativeMemory.AlignedFree(buf); }
    }

    /// <summary>
    /// Re-reads size/dates/attributes of records touched by the journal, and looks for names that may be gone (coalesced,
    /// timer driven).
    /// </summary>
    void FlushDirty()
    {
        // A drive being ejected isn't touched again: each re-read opens a file on it.
        if (Released) return;
        if (Interlocked.Exchange(ref _flushing, 1) != 0) return;
        bool changed = false;
        try
        {
            lock (Sync)
            {
                if (_dirty.Count == 0 && _unsure.Count == 0) return;
                // While it is still catching up, not for each batch: what changed over and over is read once then.
                long now = Environment.TickCount64;
                if (_behind && now - Volatile.Read(ref _lastFlush) < FlushBehindMs) return;
                Volatile.Write(ref _lastFlush, now);
                try { changed = ReadDirty() | LookFor(); }
                finally { RemoveLeaving(); }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        finally { Volatile.Write(ref _flushing, 0); }
        if (changed) Host.MarkChanged();
    }

    /// <summary>Reads the sizes and dates that are to be read (called with Sync held). Returns true if the index changed.</summary>
    bool ReadDirty()
    {
        bool changed = false;
        long began = Environment.TickCount64;
        var done = new List<long>();
        var missing = new List<(long Rec, long Usn, int Tries)>();
        foreach (var (rec, tried) in _dirty)
        {
            if (tried.Tries > 0 && tried.At == _caughtUp) continue;
            if (Environment.TickCount64 - began > FlushForMs) break; // the journal waits for it
            bool gone = false;
            _map.GetAll(rec, _ids);
            foreach (int id in _ids)
            {
                if (id == RootId || !IsAlive(id)) continue;
                if (!Native.TryGetMetadata(Index.GetFullPath(id), out var attrs, out long size, out long mod, out long created, out long accessed, out int error))
                {
                    gone |= error is Native.ERROR_FILE_NOT_FOUND or Native.ERROR_PATH_NOT_FOUND;
                    continue;
                }
                Take(rec, id, attrs, size, mod, created, accessed);
                changed = true;
            }
            if (gone && tried.Tries + 1 < MaxDirtyTries) missing.Add((rec, tried.Usn, tried.Tries + 1));
            else done.Add(rec);
        }
        foreach (long rec in done) _dirty.Remove(rec);
        foreach (var (rec, usn, tries) in missing) _dirty[rec] = (usn, tries, _caughtUp);
        return changed;
    }

    /// <summary>What the disk has for an entry now; one that the settings leave out by its attributes goes.</summary>
    void Take(long rec, int id, FileAttributes attrs, long size, long mod, long created, long accessed)
    {
        if (Filter.ExcludesAttributes(attrs))
        {
            Remove(id);
            _map.RemoveId(rec, id);
        }
        else Index.Update(id, attrs, size, mod, created, accessed);
    }

    /// <summary>
    /// Looks for the names that may be gone and the folders to be listed (<see cref="_unsure"/>; called with Sync held), by
    /// their record: another file can have the name now. Returns true if the index changed.
    /// </summary>
    bool LookFor()
    {
        bool changed = false;
        long began = Environment.TickCount64;
        foreach (var (id, waiting) in _unsure.ToArray())
        {
            var (rec, usn, tries, at) = waiting;
            if (tries > 0 && at == _caughtUp) continue;
            if (Environment.TickCount64 - began > FlushForMs) break;
            if (IsAlive(id))
            {
                string path = Index.GetFullPath(id);
                bool there = Native.TryGetMetadata(path, out long record, out var attrs, out long size, out long mod, out long created,
                    out long accessed, out int error);
                if (there && record == rec)
                {
                    // Told to stop: what isn't listed keeps the journal's position back (JournalPosition).
                    if (Index.IsDirectory(id) && AddContents(path, id, rec, attrs, usn, _stop) != true) continue;
                    Take(rec, id, attrs, size, mod, created, accessed);
                }
                else if (there || error is Native.ERROR_FILE_NOT_FOUND or Native.ERROR_PATH_NOT_FOUND)
                {
                    if (++tries < MaxDirtyTries)
                    {
                        _unsure[id] = (rec, usn, tries, _caughtUp);
                        continue;
                    }
                    Remove(id);
                    _map.RemoveId(rec, id);
                }
                changed = true;
            }
            _unsure.Remove(id);
        }
        return changed;
    }
}
