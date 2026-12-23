namespace Anything.Core.Content.Indexing;

/// <summary>FileIndex ids, one bit each (a million ids cost 125 KB), and how many there are.</summary>
internal sealed class IdSet
{
    ulong[] _bits = new ulong[16];

    /// <summary>Ids in the set.</summary>
    public int Count { get; private set; }

    /// <summary>Whether an id is in the set.</summary>
    public bool Contains(int id) => (uint)id < (uint)(_bits.Length << 6) && (_bits[id >> 6] & (1UL << id)) != 0;

    /// <summary>Adds an id; false when it was there already.</summary>
    public bool Add(int id)
    {
        if (id < 0 || Contains(id)) return false;
        int word = id >> 6;
        if (word >= _bits.Length) Array.Resize(ref _bits, Math.Max(word + 1, _bits.Length * 2));
        _bits[word] |= 1UL << id;
        Count++;
        return true;
    }

    /// <summary>Takes an id out; false when it wasn't there.</summary>
    public bool Remove(int id)
    {
        if (!Contains(id)) return false;
        _bits[id >> 6] &= ~(1UL << id);
        Count--;
        return true;
    }

    /// <summary>Takes out the first ids, at most <paramref name="max"/>.</summary>
    public List<int> Take(int max)
    {
        var taken = new List<int>(Math.Min(max, Count));
        for (int word = 0; word < _bits.Length && Count > 0 && taken.Count < max; word++)
            while (_bits[word] != 0 && taken.Count < max)
            {
                int id = (word << 6) + System.Numerics.BitOperations.TrailingZeroCount(_bits[word]);
                Remove(id);
                taken.Add(id);
            }
        return taken;
    }

    /// <summary>Translates every id through a FileIndex.Compact remap; removed ids leave the set.</summary>
    public void Remap(int[] remap)
    {
        foreach (int id in Take(Count))
            if ((uint)id < (uint)remap.Length) Add(remap[id]);
    }

    /// <summary>Empties the set.</summary>
    public void Clear()
    {
        Array.Clear(_bits);
        Count = 0;
    }
}

/// <summary>
/// Files waiting to be read, by priority (most opened, newest, extractor upgrades, OCR later), local and network apart so
/// the two lanes run side by side; network files round-robin over shares. It holds FileIndex ids of the follower's
/// generation and a priority only (12 bytes a file): the key, path and stamp are worked out again at dispatch, so a
/// queue of 850,000 files costs about 10 MB. Each heap knows which of its ids are queued, so duplicates and removals are
/// cheap (a removed id's heap entry is skipped when it comes up), and how many files wait on each share is known.
/// </summary>
internal sealed class WorkQueue
{
    /// <summary>Queue levels: most opened first, then newest, then extractor upgrades, then OCR (reserved).</summary>
    public const int Opened = 0, Newest = 1, Upgrade = 2, Ocr = 3;
    const int LevelShift = 58;
    const long MaxTime = (1L << LevelShift) - 1;

    readonly Heap _local = new();
    readonly Dictionary<string, Heap> _network = new(StringComparer.OrdinalIgnoreCase);
    readonly List<string> _shares = [];
    int _next;

    /// <summary>The priority of a file at a level, newer (by FILETIME) first within it; lower comes out sooner.</summary>
    public static long Priority(int level, long recencyFileTime)
        => ((long)Math.Clamp(level, 0, 3) << LevelShift) | (MaxTime - Math.Clamp(recencyFileTime, 0, MaxTime));

    /// <summary>The level of a priority.</summary>
    public static int LevelOf(long priority) => (int)(priority >> LevelShift);

    /// <summary>Files queued.</summary>
    public int Count => LocalCount + NetworkCount;

    /// <summary>Local files queued.</summary>
    public int LocalCount => _local.Queued.Count;

    /// <summary>Network files queued.</summary>
    public int NetworkCount => NetworkCountOn(_ => true);

    /// <summary>Files queued on the shares that <paramref name="ready"/> allows.</summary>
    public int NetworkCountOn(Func<string, bool> ready)
    {
        int n = 0;
        foreach (var (share, heap) in _network)
            if (heap.Queued.Count > 0 && ready(share)) n += heap.Queued.Count;
        return n;
    }

    /// <summary>The shares that have files queued.</summary>
    public IEnumerable<string> Shares => _shares.Where(HasNetwork);

    /// <summary>Whether an id is queued.</summary>
    public bool Contains(int id) => HeapOf(id) != null;

    /// <summary>
    /// Queues a file (network = its root's name, null for local). An id already queued keeps its place, unless the new
    /// priority is the most-opened level, which moves it up.
    /// </summary>
    public void Enqueue(int id, long priority, string? networkRoot)
    {
        if (id < 0) return;
        if (HeapOf(id) is { } had)
        {
            if (LevelOf(priority) == Opened) had.Push(priority, id);
            return;
        }
        Heap heap;
        if (networkRoot == null) heap = _local;
        else if (!_network.TryGetValue(networkRoot, out heap!))
        {
            heap = new Heap();
            _network[networkRoot] = heap;
            _shares.Add(networkRoot);
        }
        heap.Queued.Add(id);
        heap.Push(priority, id);
    }

    /// <summary>Takes the next local file; false when none.</summary>
    public bool TryDequeueLocal(out int id, out long priority) => TryPop(_local, out id, out priority);

    /// <summary>Takes the next network file, round-robin over the shares that <paramref name="ready"/> allows; false when none.</summary>
    public bool TryDequeueNetwork(Func<string, bool> ready, out int id, out long priority, out string share)
    {
        for (int tried = 0; tried < _shares.Count; tried++)
        {
            int i = (_next + tried) % _shares.Count;
            string s = _shares[i];
            var heap = _network[s];
            if (heap.Queued.Count == 0 || !ready(s)) continue;
            if (TryPop(heap, out id, out priority))
            {
                _next = (i + 1) % _shares.Count;
                share = s;
                return true;
            }
        }
        id = -1;
        priority = 0;
        share = "";
        return false;
    }

    /// <summary>Whether a share has files queued.</summary>
    public bool HasNetwork(string share) => _network.TryGetValue(share, out var h) && h.Queued.Count > 0;

    /// <summary>Unqueues an id (its heap entry is skipped later); false when it wasn't queued.</summary>
    public bool Remove(int id) => HeapOf(id)?.Queued.Remove(id) == true;

    /// <summary>Translates every id through a FileIndex.Compact remap; removed ids leave the queue.</summary>
    public void Remap(int[] remap)
    {
        _local.Remap(remap);
        foreach (var heap in _network.Values) heap.Remap(remap);
    }

    /// <summary>Empties the queue (after Clear: a full reconcile queues again).</summary>
    public void Clear()
    {
        _local.Clear();
        _network.Clear();
        _shares.Clear();
    }

    /// <summary>The heap an id is queued in (a handful of shares at most); null when none.</summary>
    Heap? HeapOf(int id)
    {
        if (_local.Queued.Contains(id)) return _local;
        foreach (var heap in _network.Values)
            if (heap.Queued.Contains(id)) return heap;
        return null;
    }

    bool TryPop(Heap heap, out int id, out long priority)
    {
        while (heap.Pop(out priority, out id))
        {
            if (heap.Queued.Remove(id)) return true;
        }
        id = -1;
        priority = 0;
        return false;
    }

    /// <summary>A binary min-heap of (priority, id) in two parallel arrays.</summary>
    sealed class Heap
    {
        long[] _prio = new long[64];
        int[] _ids = new int[64];
        int _n;

        /// <summary>The ids queued here (an id taken out leaves its entry behind).</summary>
        public IdSet Queued { get; } = new();

        public void Push(long priority, int id)
        {
            if (_n == _prio.Length)
            {
                Array.Resize(ref _prio, _n * 2);
                Array.Resize(ref _ids, _n * 2);
            }
            int i = _n++;
            while (i > 0)
            {
                int parent = (i - 1) >> 1;
                if (_prio[parent] <= priority) break;
                _prio[i] = _prio[parent];
                _ids[i] = _ids[parent];
                i = parent;
            }
            _prio[i] = priority;
            _ids[i] = id;
        }

        public bool Pop(out long priority, out int id)
        {
            if (_n == 0) { priority = 0; id = -1; return false; }
            priority = _prio[0];
            id = _ids[0];
            _n--;
            if (_n > 0) Sift(_prio[_n], _ids[_n], 0);
            else if (_prio.Length > 4096) { _prio = new long[64]; _ids = new int[64]; }
            return true;
        }

        void Sift(long p, int v, int i)
        {
            while (true)
            {
                int child = 2 * i + 1;
                if (child >= _n) break;
                if (child + 1 < _n && _prio[child + 1] < _prio[child]) child++;
                if (_prio[child] >= p) break;
                _prio[i] = _prio[child];
                _ids[i] = _ids[child];
                i = child;
            }
            _prio[i] = p;
            _ids[i] = v;
        }

        public void Remap(int[] remap)
        {
            // Entries first: an id that isn't queued any more, or a second entry of one, is dropped on the way.
            int k = 0;
            for (int i = 0; i < _n; i++)
            {
                int id = _ids[i];
                int to = (uint)id < (uint)remap.Length ? remap[id] : -1;
                if (!Queued.Remove(id) || to < 0) continue;
                _prio[k] = _prio[i];
                _ids[k] = to;
                k++;
            }
            _n = k;
            Queued.Clear();
            for (int i = 0; i < _n; i++) Queued.Add(_ids[i]);
            for (int i = (_n >> 1) - 1; i >= 0; i--) Sift(_prio[i], _ids[i], i);
        }

        public void Clear()
        {
            _n = 0;
            Queued.Clear();
        }
    }
}

/// <summary>How a settling file is to be handled when it comes due.</summary>
[Flags]
internal enum SettleKind : byte { None = 0, New = 1, Changed = 2, StatFirst = 4 }

/// <summary>
/// Files touched recently wait here until they have been left alone for 5 s (a file being written, a safe-save), then
/// go to the queue; keyed by FileIndex id of the follower's generation.
/// </summary>
internal sealed class SettleTable
{
    /// <summary>How long a file must be left alone before it is read.</summary>
    public const int SettleMs = 5000;
    readonly Dictionary<int, (long Due, SettleKind Kind)> _items = [];

    /// <summary>Files settling.</summary>
    public int Count => _items.Count;

    /// <summary>A touch: (re)starts the file's settle time; kinds add up.</summary>
    public void Touch(int id, long nowMs, SettleKind kind, long notBeforeMs = 0)
    {
        var kinds = _items.TryGetValue(id, out var had) ? had.Kind | kind : kind;
        _items[id] = (Math.Max(nowMs + SettleMs, notBeforeMs), kinds);
    }

    /// <summary>Forgets a file.</summary>
    public void Remove(int id) => _items.Remove(id);

    /// <summary>Whether a file is settling.</summary>
    public bool Contains(int id) => _items.ContainsKey(id);

    /// <summary>The files that came due, removed from the table.</summary>
    public List<(int Id, SettleKind Kind)> TakeDue(long nowMs)
    {
        var due = new List<(int, SettleKind)>();
        foreach (var (id, s) in _items)
            if (s.Due <= nowMs) due.Add((id, s.Kind));
        foreach (var (id, _) in due) _items.Remove(id);
        return due;
    }

    /// <summary>When the next file comes due; long.MaxValue when none.</summary>
    public long NextDue()
    {
        long next = long.MaxValue;
        foreach (var s in _items.Values) next = Math.Min(next, s.Due);
        return next;
    }

    /// <summary>Files that come due within their settle time, not those waiting minutes for their next read (RepeatLimiter).</summary>
    public int CountSoon(long nowMs)
    {
        int n = 0;
        foreach (var s in _items.Values)
            if (s.Due <= nowMs + SettleMs) n++;
        return n;
    }

    /// <summary>Translates ids through a FileIndex.Compact remap.</summary>
    public void Remap(int[] remap)
    {
        var old = _items.ToArray();
        _items.Clear();
        foreach (var (id, s) in old)
            if ((uint)id < (uint)remap.Length && remap[id] >= 0) _items[remap[id]] = s;
    }

    /// <summary>Forgets everything (Clear).</summary>
    public void Clear() => _items.Clear();
}

/// <summary>
/// Temporary trouble (in use, changed while read, offline, a reader exception): nothing is recorded, and the file is
/// tried again after 1 minute, 10 minutes and 1 hour, then not before the next session (§10). Keyed by document key, so
/// it survives a Compact or Clear; the id (of the follower's generation) is kept to queue it again when due.
/// </summary>
internal sealed class RetryTable
{
    static readonly long[] Delays = [60_000, 600_000, 3_600_000];
    readonly Dictionary<ulong, (int Attempts, long Due, int FileId)> _items = [];

    /// <summary>Files waiting to be tried again.</summary>
    public int Count => _items.Count;

    /// <summary>Records one more failure; returns when the file may be tried again (long.MaxValue = next session).</summary>
    public long Fail(ulong key, int fileId, long nowMs)
    {
        int attempts = _items.TryGetValue(key, out var had) ? had.Attempts + 1 : 1;
        long due = attempts <= Delays.Length ? nowMs + Delays[attempts - 1] : long.MaxValue;
        _items[key] = (attempts, due, fileId);
        return due;
    }

    /// <summary>The file was read (or recorded): forgets its failures.</summary>
    public void Succeeded(ulong key) => _items.Remove(key);

    /// <summary>
    /// Whether a file must not be read yet; if so, it is queued by this id when it comes due (a save that replaced the file,
    /// or a rescan, gave it a new one since the failure).
    /// </summary>
    public bool Waiting(ulong key, int fileId, long nowMs)
    {
        if (!_items.TryGetValue(key, out var r) || r.Due <= nowMs) return false;
        if (r.FileId != fileId) _items[key] = r with { FileId = fileId };
        return true;
    }

    /// <summary>Attempts so far.</summary>
    public int Attempts(ulong key) => _items.TryGetValue(key, out var r) ? r.Attempts : 0;

    /// <summary>Files due again (their entry stays, with its attempts, until they succeed or fail again).</summary>
    public List<(ulong Key, int FileId)> TakeDue(long nowMs)
    {
        var due = new List<(ulong, int)>();
        foreach (var (key, r) in _items)
            if (r.Due <= nowMs && r.FileId >= 0) due.Add((key, r.FileId));
        foreach (var (key, _) in due) _items[key] = _items[key] with { FileId = -1 };
        return due;
    }

    /// <summary>When the next file comes due; long.MaxValue when none.</summary>
    public long NextDue()
    {
        long next = long.MaxValue;
        foreach (var r in _items.Values) if (r.FileId >= 0) next = Math.Min(next, r.Due);
        return next;
    }

    /// <summary>Translates ids through a FileIndex.Compact remap.</summary>
    public void Remap(int[] remap)
    {
        foreach (var key in _items.Keys.ToArray())
        {
            var r = _items[key];
            int to = (uint)r.FileId < (uint)remap.Length ? remap[r.FileId] : -1;
            _items[key] = r with { FileId = to };
        }
    }

    /// <summary>Ids are meaningless after a Clear: keeps the back-off by key, drops the ids (the reconcile finds the files again).</summary>
    public void ForgetIds()
    {
        foreach (var key in _items.Keys.ToArray()) _items[key] = _items[key] with { FileId = -1 };
    }

    /// <summary>Forgets everything ("Read problem files again").</summary>
    public void Clear() => _items.Clear();
}

/// <summary>A file that keeps changing is read at most once every 10 minutes (keyed by document key).</summary>
internal sealed class RepeatLimiter
{
    /// <summary>The least time between two reads of one file.</summary>
    public const long IntervalMs = 600_000;
    readonly Dictionary<ulong, long> _lastRead = [], _lastDropped = [];

    /// <summary>The earliest time the file may be read again (0 = now).</summary>
    public long NotBefore(ulong key) => _lastRead.TryGetValue(key, out long last) ? last + IntervalMs : 0;

    /// <summary>The file was read now.</summary>
    public void Read(ulong key, long nowMs)
    {
        _lastRead[key] = nowMs;
        if (_lastRead.Count > 4096) Prune(nowMs);
    }

    /// <summary>
    /// What was read isn't kept: the file was replaced meanwhile. It may be read again at once, but the second time within
    /// the interval counts as a read (a big file saved every few seconds would be read all the time).
    /// </summary>
    public void Dropped(ulong key, long nowMs)
    {
        if (_lastDropped.TryGetValue(key, out long last) && last + IntervalMs > nowMs) Read(key, nowMs);
        _lastDropped[key] = nowMs;
        if (_lastDropped.Count > 4096) Prune(nowMs);
    }

    /// <summary>Drops reads older than the interval.</summary>
    public void Prune(long nowMs)
    {
        foreach (var times in new[] { _lastRead, _lastDropped })
            foreach (var key in times.Where(p => p.Value + IntervalMs <= nowMs).Select(p => p.Key).ToArray()) times.Remove(key);
    }
}
