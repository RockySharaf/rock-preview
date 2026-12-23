using System.Buffers;
using System.Diagnostics;

namespace Anything.Core.Search;

/// <summary>
/// Everything-compatible search engine: parses the query (see <see cref="QueryParser"/>), scans every live
/// entry in parallel under the index read lock, applies post-filters (dupe:) and sorts the result.
/// </summary>
public sealed class SearchEngine : ISearchEngine
{
    const int Chunk = 16384;

    // Folder paths are cached across searches while typing, but released shortly after the last search:
    // for millions of entries the cache holds ~100 MB of path strings an idle window does not need.
    FolderPathCache? _paths;
    Timer? _releasePaths;
    const int PathCacheIdleMs = 15_000;

    // Presorted orders of the last sort keys used, the latest first (large indexes only); see SortOrderCache. A few of
    // them, so that two windows sorted differently don't sort every entry again at each change. Each costs 12 bytes an
    // entry, so all but the latest go once no search has used them for a while (a window closed or sorted otherwise).
    readonly object _orderGate = new();
    readonly List<SortOrderCache> _orders = [];
    Timer? _releaseOrders;
    internal const int MaxOrders = 3;

    /// <summary>Index size from which searches use the presorted order (tests lower it).</summary>
    internal int SortCacheThreshold { get; set; } = 200_000;

    /// <summary>
    /// Most results a new sort key sorts directly instead of building the presorted order of every entry for it (tests
    /// lower it). More than this, and the order is built, so that later searches under that key only filter it.
    /// </summary>
    internal int DirectSortLimit { get; set; } = 50_000;

    /// <summary>The key of the presorted order used last, if any (tests).</summary>
    internal SortKey? PresortedKey { get { lock (_orderGate) return _orders.Count > 0 ? _orders[0].Key : null; } }

    /// <summary>The keys presorted orders are kept for, the latest used first (tests).</summary>
    internal SortKey[] PresortedKeys { get { lock (_orderGate) return _orders.Select(o => o.Key).ToArray(); } }

    /// <summary>How long an order that isn't the latest is kept without a search using it (tests lower it).</summary>
    internal int OrderIdleMs { get; set; } = 120_000;

    /// <summary>Clock used for relative dates (today, last2weeks, ...). Tests inject a fixed "now".</summary>
    internal Func<DateTime> Clock { get; set; } = () => DateTime.Now;

    /// <summary>How long plain words wait for their lookups inside files (tests change it).</summary>
    internal TimeSpan ContentBudget { get; set; } = Content.Search.ContentSearch.PlainBudget;

    /// <summary>Test hook: "before-lock", "locked" (read lock held) and "unlocking" (still held).</summary>
    internal Action<string>? Probe { get; set; }

    public SearchEngine() { }

    public SearchResults Search(FileIndex index, string query, SearchOptions options, SortKey sort, bool descending, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(index);
        options ??= new SearchOptions();
        var sw = Stopwatch.StartNew();
        cancellationToken.ThrowIfCancellationRequested();

        // The query and the filter are parsed apart, so only the query's plain words can look inside files (both parser versions).
        QueryNode q = QueryParser.Parse(query, options);
        QueryNode? filter = string.IsNullOrWhiteSpace(options.Filter) ? null : QueryParser.ParseWithFilter(null, options);
        QueryNode node = filter is null ? q : QueryNode.And(q, filter);
        var now = Clock();
        Content.Search.ContentPrefetch? content; // every content lookup happens here, before the index lock
        try { content = Content.Search.ContentSearch.Begin(index, q, options, now, cancellationToken, filter, ContentBudget); }
        catch (QueryException ex) { return new SearchResults { Ids = [], Error = ex.Message, Elapsed = sw.Elapsed }; }
        using var lease = content;

        Probe?.Invoke("before-lock");
        index.Lock.EnterReadLock();
        try
        {
            Probe?.Invoke("locked");
            var paths = _paths;
            if (paths == null || !paths.IsValidFor(index))
            {
                paths = new FolderPathCache(index);
                _paths = paths;
            }
            (_releasePaths ??= new Timer(_ => _paths = null)).Change(PathCacheIdleMs, Timeout.Infinite);
            var ctx = new SearchContext(index, paths, now) { Cancellation = cancellationToken };
            Content.Search.ContentSearch.Attach(ctx, content);
            if (sort is SortKey.RunCount or SortKey.DateRun) ctx.NeedRuns = true;
            var compiler = new QueryCompiler(ctx, largeIndex: index.Count > 200_000);
            Matcher matcher = options.InsideFolders
                ? new InsideFoldersMatcher(compiler.Compile(q), filter is null ? null : compiler.Compile(filter), ctx.Count)
                : compiler.Compile(node);
            ctx.Prepare(cancellationToken);

            // Date accessed is never presorted (Everything's fast date accessed sort is off by default too): what the index
            // doesn't know is read from the disk per result, which a lasting order can't follow.
            if (index.Count >= SortCacheThreshold && sort != SortKey.DateAccessed)
            {
                // Large index: filter a persistent presorted order instead of sorting the results.
                lock (_orderGate)
                {
                    var cache = _orders.Find(o => o.Key == sort);
                    int[]? found = null;
                    if (matcher is not AllMatcher || ctx.Dupe)
                    {
                        found = Scan(index, matcher, ctx, cancellationToken);
                        if (ctx.Dupe) found = DupeFilter(index, found, cancellationToken);
                        cancellationToken.ThrowIfCancellationRequested();
                        if (cache == null && found.Length < index.LiveCount / 4 && found.Length <= DirectSortLimit)
                        {
                            // A new sort key and a small result (a click on another column header): building the order
                            // of every entry takes seconds on millions, sorting the few results doesn't. Turned round for
                            // descending as the presorted order is (ResultSorter.Descend), so both ways agree with it exactly.
                            // A big result (a whole folder scope, ext:jpg) builds the order instead: sorting it again on
                            // every keystroke and refresh would cost more than building the order once.
                            ResultSorter.Sort(index, ctx, found, sort, descending, cancellationToken);
                            if (options.FoldersFirst) found = FoldersFirst(index, found);
                            return Content.Search.ContentSearch.Results(found, matcher, ctx, sw, cancellationToken);
                        }
                    }
                    cache ??= new SortOrderCache(sort);
                    cache.Refresh(index, ctx, cancellationToken);
                    Used(cache);
                    found = found is null ? cache.All(descending) : cache.Order(found, descending);
                    if (options.FoldersFirst) found = FoldersFirst(index, found);
                    return Content.Search.ContentSearch.Results(found, matcher, ctx, sw, cancellationToken);
                }
            }

            int[] ids = Scan(index, matcher, ctx, cancellationToken);
            if (ctx.Dupe) ids = DupeFilter(index, ids, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            ResultSorter.Sort(index, ctx, ids, sort, descending, cancellationToken);
            if (options.FoldersFirst) ids = FoldersFirst(index, ids);
            return Content.Search.ContentSearch.Results(ids, matcher, ctx, sw, cancellationToken);
        }
        catch (QueryException ex)
        {
            return new SearchResults { Ids = [], Error = ex.Message, Elapsed = sw.Elapsed };
        }
        finally
        {
            Probe?.Invoke("unlocking");
            index.Lock.ExitReadLock();
        }
    }

    /// <summary>Puts the order a search used first, and lets the ones past the limit go (under the order gate).</summary>
    void Used(SortOrderCache order)
    {
        order.LastUsed = Environment.TickCount64;
        _orders.Remove(order);
        _orders.Insert(0, order);
        if (_orders.Count > MaxOrders) _orders.RemoveRange(MaxOrders, _orders.Count - MaxOrders);
        if (_orders.Count > 1) (_releaseOrders ??= new Timer(_ => ReleaseOrders())).Change(OrderIdleMs, Timeout.Infinite);
    }

    /// <summary>Lets go of the orders no search has used for a while, but never of the latest: building it again takes seconds.</summary>
    void ReleaseOrders()
    {
        // A search holds the gate as long as it runs: no thread waits for it here, the orders are looked at again later.
        if (Monitor.TryEnter(_orderGate))
        {
            try
            {
                long now = Environment.TickCount64;
                for (int i = _orders.Count - 1; i > 0; i--)
                    if (now - _orders[i].LastUsed >= OrderIdleMs) _orders.RemoveAt(i);
                if (_orders.Count <= 1) return;
            }
            finally { Monitor.Exit(_orderGate); }
        }
        _releaseOrders?.Change(OrderIdleMs, Timeout.Infinite);
    }

    static int[] Scan(FileIndex index, Matcher matcher, SearchContext ctx, CancellationToken ct)
    {
        int n = ctx.Count;
        int chunks = (n + Chunk - 1) / Chunk;
        var parts = new int[]?[chunks];
        var counts = new int[chunks];
        bool all = matcher is AllMatcher;
        Parallel.For(0, chunks, new ParallelOptions { CancellationToken = ct }, c =>
        {
            int lo = c * Chunk, hi = Math.Min(n, lo + Chunk);
            int[]? buf = null;
            int cnt = 0;
            for (int id = lo; id < hi; id++)
            {
                // Checked every few entries, matching or not: a slow test (date accessed from the disk) must stop too.
                if ((id & 63) == 0 && ctx.Stopping) break;
                if (!index.IsAlive(id)) continue;
                if (!all && !matcher.IsMatch(id, ctx)) continue;
                buf ??= ArrayPool<int>.Shared.Rent(hi - lo);
                buf[cnt++] = id;
            }
            if (buf != null)
            {
                parts[c] = buf;
                counts[c] = cnt;
            }
        });
        ct.ThrowIfCancellationRequested();
        ctx.SlowNames(); // stopped by a regular expression that is too slow

        int total = 0;
        foreach (int c in counts) total += c;
        var result = new int[total];
        int pos = 0;
        for (int c = 0; c < chunks; c++)
        {
            var b = parts[c];
            if (b == null) continue;
            Array.Copy(b, 0, result, pos, counts[c]);
            pos += counts[c];
            ArrayPool<int>.Shared.Return(b);
        }
        return result;
    }

    /// <summary>
    /// The folders, then the files, each kept in the order they had: a new array, since the sorted order may be the
    /// presorted cache's own.
    /// </summary>
    internal static int[] FoldersFirst(FileIndex index, int[] ids)
    {
        var result = new int[ids.Length];
        int folders = 0;
        foreach (int id in ids) if (index.IsDirectory(id)) result[folders++] = id;
        if (folders == 0 || folders == ids.Length) return ids;
        int files = folders;
        foreach (int id in ids) if (!index.IsDirectory(id)) result[files++] = id;
        return result;
    }

    /// <summary>dupe: keeps only entries whose name (case-insensitive) occurs more than once in the result set.</summary>
    internal static int[] DupeFilter(FileIndex index, int[] ids, CancellationToken ct)
    {
        var counts = new Dictionary<string, int>(ids.Length, StringComparer.OrdinalIgnoreCase);
        int seen = 0;
        string NameOf(int id)
        {
            if ((seen++ & 4095) == 0) ct.ThrowIfCancellationRequested(); // a second or more on millions of names
            return index.Name(id);
        }
        foreach (int id in ids)
        {
            string name = NameOf(id);
            counts[name] = counts.TryGetValue(name, out int c) ? c + 1 : 1;
        }
        return ids.Where(id => counts[NameOf(id)] > 1).ToArray();
    }

    public IReadOnlyList<(int Start, int Length)> GetHighlights(string query, SearchOptions options, string text)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrWhiteSpace(query)) return [];
        options ??= new SearchOptions();
        if (options.Regex) return [];
        QueryNode node = QueryParser.Parse(query, options);
        var terms = new List<TextNode>();
        CollectPositive(node, negated: false, terms);
        var ranges = new List<(int Start, int Length)>();
        foreach (var t in terms)
        {
            var f = t.Flags;
            var pieces = new List<string>();
            if (t.HasWildcards)
                pieces.AddRange(t.Text.Split('*', '?').Where(s => s.Length > 0));
            else
            {
                pieces.Add(t.Text);
                if (t.Text.Contains('\\')) pieces.AddRange(t.Text.Split('\\').Where(s => s.Length > 0));
            }
            bool ww = f.WholeWord && !t.HasWildcards;
            foreach (var piece in pieces)
            {
                var needle = new Needle(piece, f.MatchCase, f.MatchDiacritics);
                if (needle.Length == 0) continue;
                int pos = 0;
                while (pos <= text.Length - needle.Length)
                {
                    int i = needle.IndexOf(text, pos);
                    if (i < 0) break;
                    if (!ww || TextUtil.IsWordBoundary(text, i, needle.Length))
                    {
                        ranges.Add((i, needle.Length));
                        pos = i + needle.Length;
                    }
                    else pos = i + 1;
                }
            }
        }
        return MergeRanges(ranges);
    }

    static void CollectPositive(QueryNode node, bool negated, List<TextNode> terms)
    {
        switch (node)
        {
            case TextNode t when !negated && !t.Flags.Regex:
                terms.Add(t);
                break;
            case AndNode a:
                foreach (var c in a.Children) CollectPositive(c, negated, terms);
                break;
            case OrNode o:
                foreach (var c in o.Children) CollectPositive(c, negated, terms);
                break;
            case NotNode n:
                CollectPositive(n.Child, !negated, terms);
                break;
        }
    }

    static List<(int Start, int Length)> MergeRanges(List<(int Start, int Length)> ranges)
    {
        if (ranges.Count <= 1) return ranges;
        ranges.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : b.Length.CompareTo(a.Length));
        var merged = new List<(int Start, int Length)>(ranges.Count);
        var (s, e) = (ranges[0].Start, ranges[0].Start + ranges[0].Length);
        for (int i = 1; i < ranges.Count; i++)
        {
            var r = ranges[i];
            if (r.Start <= e) e = Math.Max(e, r.Start + r.Length);
            else
            {
                merged.Add((s, e - s));
                (s, e) = (r.Start, r.Start + r.Length);
            }
        }
        merged.Add((s, e - s));
        return merged;
    }
}
