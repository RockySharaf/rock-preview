using Anything.Core;
using Anything.Core.Search;

namespace Anything.Tests.Search;

/// <summary>The presorted order used for large indexes must produce exactly the classic sorter's results.</summary>
public class SortOrderCacheTests
{
    static readonly SortKey[] Keys = Enum.GetValues<SortKey>();
    static readonly string[] Queries = ["", "a", "*.txt", "file:", "folder:", "ext:jpg;TXT", "size:>500", "Dir"];

    static FileIndex BuildIndex(int seed)
    {
        var rnd = new Random(seed);
        var index = new FileIndex();
        // Dates accessed indexed (else they are read from the disk and never presorted) and recent changes recorded.
        index.Configure(dateAccessed: true, folderSizes: false, recentChanges: true);
        var folders = new List<int> { index.AddRoot("C:"), index.AddRoot("D:") };
        foreach (int root in folders) index.Update(root, accessedFileTimeUtc: 1); // known: never read from this PC's disk
        string[] exts = ["txt", "TXT", "jpg", "Jpg", "", "md", "tar.gz", "cs"];
        string[] stems = ["a", "A", "alpha", "Beta", "beta", "index", "Index", "readme", "Ärger", "zeta", "dir", "x10", "x9"];
        for (int i = 0; i < 2500; i++)
        {
            int parent = folders[rnd.Next(folders.Count)];
            bool folder = rnd.Next(5) == 0;
            string stem = stems[rnd.Next(stems.Length)] + (rnd.Next(3) == 0 ? rnd.Next(50).ToString() : "");
            if (folder)
                folders.Add(index.Add(stem + "Dir", parent, FileAttributes.Directory, -1, rnd.Next(1, 1000), rnd.Next(1, 1000), rnd.Next(1, 1000)));
            else
            {
                string ext = exts[rnd.Next(exts.Length)];
                var attrs = rnd.Next(4) == 0 ? FileAttributes.Hidden | FileAttributes.Archive : FileAttributes.Archive;
                int id = index.Add(ext.Length == 0 ? stem : stem + "." + ext, parent, attrs, rnd.Next(0, 1000), rnd.Next(1, 1000), rnd.Next(1, 1000), rnd.Next(1, 1000));
                if (rnd.Next(6) == 0) index.SetRecentChange(id, rnd.Next(1, 1000));
                if (rnd.Next(8) == 0) index.RunHistory.Set(index.GetFullPath(id), rnd.Next(1, 5), rnd.Next(0, 1000));
            }
        }
        return index;
    }

    static int[] Classic(FileIndex index, string q, SortKey key, bool desc)
        => new SearchEngine { SortCacheThreshold = int.MaxValue }.Search(index, q, new SearchOptions(), key, desc, CancellationToken.None).Ids;

    static void AssertSameAsClassic(FileIndex index, SearchEngine cached)
    {
        foreach (var key in Keys)
            foreach (var q in Queries)
            {
                var expected = Classic(index, q, key, false);
                var actual = cached.Search(index, q, new SearchOptions(), key, false, CancellationToken.None).Ids;
                Assert.True(expected.SequenceEqual(actual), $"ascending {key} '{q}' differs");

                // Descending walks the order backwards, equal keys staying in name order (ResultSorter.Descend): exactly
                // the classic sorter's descending order, and the exact reverse of ascending for Name and Path.
                var desc = cached.Search(index, q, new SearchOptions(), key, true, CancellationToken.None).Ids;
                Assert.True(Classic(index, q, key, true).SequenceEqual(desc), $"descending {key} '{q}' differs");
                if (!ResultSorter.TiesByName(key)) Assert.True(actual.Reverse().SequenceEqual(desc), $"descending {key} '{q}' is not the reverse");
            }
    }

    [Fact]
    public void Rebuilt_order_matches_classic_sort_for_every_key()
    {
        var index = BuildIndex(1);
        AssertSameAsClassic(index, new SearchEngine { SortCacheThreshold = 0 });
    }

    [Theory]
    [InlineData(SortKey.Name)]
    [InlineData(SortKey.Path)]
    [InlineData(SortKey.Size)]
    [InlineData(SortKey.Extension)]
    [InlineData(SortKey.Type)]
    [InlineData(SortKey.DateModified)]
    [InlineData(SortKey.DateAccessed)]
    [InlineData(SortKey.DateRecentlyChanged)]
    [InlineData(SortKey.RunCount)]
    [InlineData(SortKey.DateRun)]
    public void Incremental_updates_keep_the_order_exact(SortKey key)
    {
        var index = BuildIndex(2);
        var engine = new SearchEngine { SortCacheThreshold = 0 };
        engine.Search(index, "", new SearchOptions(), key, false, CancellationToken.None); // build the cache
        var rnd = new Random(3);

        for (int round = 0; round < 35; round++)
        {
            int victim;
            do victim = rnd.Next(index.Count); while (!index.IsAlive(victim) || index.Parent(victim) == FileIndex.NoParent);
            switch (round % 7)
            {
                case 0: index.Add($"new{round}.TXT", index.Parent(victim), FileAttributes.Archive, rnd.Next(1000), rnd.Next(1000), 1, rnd.Next(1000)); break;
                case 1: index.Rename(victim, $"renamed{round}.jpg", index.Parent(victim)); break;
                case 2: index.Update(victim, size: rnd.Next(1000), modifiedFileTimeUtc: rnd.Next(1000), accessedFileTimeUtc: rnd.Next(1000)); break;
                case 3: index.Remove(victim); break; // may remove a whole folder
                case 4: index.Add($"Folder{round}Dir", index.Parent(victim), FileAttributes.Directory, -1, rnd.Next(1000), 1); break;
                case 5: index.SetRecentChange(victim, rnd.Next(1000, 2000)); break;
                case 6: index.RunHistory.Increment(index.GetFullPath(victim), rnd.Next(1000, 2000)); break;
            }
            foreach (var q in Queries)
            {
                var expected = Classic(index, q, key, false);
                var actual = engine.Search(index, q, new SearchOptions(), key, false, CancellationToken.None).Ids;
                Assert.True(expected.SequenceEqual(actual), $"round {round}: {key} '{q}' differs after an update");
                // Descending too: the runs of equal keys the order keeps for it are patched by the same merges.
                var desc = engine.Search(index, q, new SearchOptions(), key, true, CancellationToken.None).Ids;
                Assert.True(Classic(index, q, key, true).SequenceEqual(desc), $"round {round}: {key} '{q}' descending differs after an update");
            }
        }
    }

    [Theory]
    [InlineData(SortKey.Path)]
    [InlineData(SortKey.Size)]
    [InlineData(SortKey.Name)]
    public void Folder_sizes_keep_orders_exact_while_every_change_touches_the_folders_above(SortKey key)
    {
        var index = BuildIndex(5);
        index.Configure(dateAccessed: true, folderSizes: true, recentChanges: true);
        var engine = new SearchEngine { SortCacheThreshold = 0 };
        engine.Search(index, "", new SearchOptions(), key, false, CancellationToken.None);
        var rnd = new Random(6);
        for (int round = 0; round < 30; round++)
        {
            int victim;
            do victim = rnd.Next(index.Count); while (!index.IsAlive(victim) || index.Parent(victim) == FileIndex.NoParent);
            switch (round % 5)
            {
                case 0: index.Add($"grow{round}.bin", index.Parent(victim), FileAttributes.Archive, rnd.Next(1, 5000), 1, 1); break;
                case 1: if (!index.IsDirectory(victim)) index.Update(victim, size: rnd.Next(5000)); break;
                case 2: index.Remove(victim); break;
                case 3: index.Rename(victim, $"moved{round}", index.Parent(index.Parent(victim)) is var p && p != FileIndex.NoParent ? p : index.Parent(victim)); break;
                case 4: index.Rename(victim, $"renamed{round}.TXT", index.Parent(victim)); break;
            }
            foreach (var q in Queries)
            {
                var expected = Classic(index, q, key, false);
                var actual = engine.Search(index, q, new SearchOptions(), key, false, CancellationToken.None).Ids;
                Assert.True(expected.SequenceEqual(actual), $"round {round}: {key} '{q}' differs");
                var desc = engine.Search(index, q, new SearchOptions(), key, true, CancellationToken.None).Ids;
                Assert.True(Classic(index, q, key, true).SequenceEqual(desc), $"round {round}: {key} '{q}' descending differs");
            }
        }
    }

    [Fact]
    public void Two_indexes_at_the_same_generation_never_share_an_order()
    {
        // Same generation and change log position, different entries: the order built for one must not serve the other.
        var a = new FileIndex();
        int rootA = a.AddRoot("C:");
        for (int i = 0; i < 31; i++) a.Add($"a{i:00}.txt", rootA, FileAttributes.Archive, i, i + 1, i + 1);
        var b = new FileIndex();
        int rootB = b.AddRoot("D:");
        for (int i = 0; i < 30; i++) b.Add($"b{29 - i:00}.txt", rootB, FileAttributes.Archive, 100 - i, 1, 1);
        b.Remove(b.Count - 1);
        Assert.Equal(0, a.Generation);
        Assert.Equal(0, b.Generation);
        Assert.Equal(a.ChangeSequence, b.ChangeSequence);

        var engine = new SearchEngine { SortCacheThreshold = 0 };
        foreach (var key in new[] { SortKey.Name, SortKey.Size, SortKey.Path })
            for (int round = 0; round < 3; round++)
                foreach (var (index, label) in new[] { (a, "C:"), (b, "D:") })
                    foreach (var q in new[] { "", "txt", "!a00" })
                    {
                        var expected = Classic(index, q, key, false);
                        var actual = engine.Search(index, q, new SearchOptions(), key, false, CancellationToken.None).Ids;
                        Assert.True(expected.SequenceEqual(actual), $"round {round}: {key} '{q}' on {label} differs");
                        Assert.All(actual, id => Assert.True(id < index.Count && index.IsAlive(id), $"{label} got id {id}"));
                    }

        // Straight after C:'s order: D:'s files were added in reverse name order, and its last one (b00) removed.
        engine.Search(a, "", new SearchOptions(), SortKey.Name, false, CancellationToken.None);
        int[] byName = [rootB, .. Enumerable.Range(1, 29).Reverse()];
        Assert.Equal(byName, engine.Search(b, "", new SearchOptions(), SortKey.Name, false, CancellationToken.None).Ids);
    }

    [Fact]
    public void Compaction_invalidates_and_rebuilds_the_order()
    {
        var index = BuildIndex(4);
        var engine = new SearchEngine { SortCacheThreshold = 0 };
        engine.Search(index, "", new SearchOptions(), SortKey.Name, false, CancellationToken.None);
        for (int i = 0; i < index.Count; i += 7) if (index.IsAlive(i) && index.Parent(i) != FileIndex.NoParent) index.Remove(i);
        index.Compact();
        AssertSameAsClassic(index, engine);
    }

    [Fact]
    public void A_new_sort_key_with_few_results_sorts_them_without_rebuilding_the_order_of_every_entry()
    {
        // A click on another column header over a short result list must not wait for the whole index to be sorted
        // (seconds on millions of entries, with the arrow already turned and the rows still in the old order).
        var index = BuildIndex(7);
        var engine = new SearchEngine { SortCacheThreshold = 0 };
        engine.Search(index, "", new SearchOptions(), SortKey.DateModified, true, CancellationToken.None);
        Assert.Equal(SortKey.DateModified, engine.PresortedKey);

        var options = new SearchOptions { FoldersFirst = true };
        var asc = engine.Search(index, "x10", options, SortKey.Name, false, CancellationToken.None).Ids;
        var desc = engine.Search(index, "x10", options, SortKey.Name, true, CancellationToken.None).Ids;
        Assert.Equal(SortKey.DateModified, engine.PresortedKey);
        Assert.NotEmpty(asc);

        // The same rows, in the same order, as once the order of every entry is built for names.
        engine.Search(index, "", new SearchOptions(), SortKey.Name, false, CancellationToken.None);
        Assert.Equal(SortKey.Name, engine.PresortedKey);
        Assert.Equal(engine.Search(index, "x10", options, SortKey.Name, false, CancellationToken.None).Ids, asc);
        Assert.Equal(engine.Search(index, "x10", options, SortKey.Name, true, CancellationToken.None).Ids, desc);
    }

    [Fact]
    public void Two_windows_sorted_differently_keep_an_order_each_through_every_change()
    {
        var index = BuildIndex(8);
        var engine = new SearchEngine { SortCacheThreshold = 0 };
        var rnd = new Random(9);
        for (int round = 0; round < 12; round++)
        {
            foreach (var (key, desc) in new[] { (SortKey.DateModified, true), (SortKey.Name, false) })
            {
                Assert.Equal(Classic(index, "", key, desc), engine.Search(index, "", new SearchOptions(), key, desc, CancellationToken.None).Ids);
                Assert.Equal(key, engine.PresortedKey);
            }
            Assert.Equal([SortKey.Name, SortKey.DateModified], engine.PresortedKeys); // neither pushed the other out
            index.Add($"new{round}.txt", index.Parent(index.Count - 1), FileAttributes.Archive, 1, rnd.Next(1, 1000), 1, 1);
        }
        // The last few keys only: an order costs memory.
        engine.Search(index, "", new SearchOptions(), SortKey.Size, false, CancellationToken.None);
        engine.Search(index, "", new SearchOptions(), SortKey.Name, false, CancellationToken.None);
        engine.Search(index, "", new SearchOptions(), SortKey.Extension, false, CancellationToken.None);
        Assert.Equal([SortKey.Extension, SortKey.Name, SortKey.Size], engine.PresortedKeys);
    }

    [Fact]
    public void Orders_no_search_uses_any_more_are_let_go_but_never_the_latest()
    {
        var index = BuildIndex(10);
        var engine = new SearchEngine { SortCacheThreshold = 0, OrderIdleMs = 50 };
        engine.Search(index, "", new SearchOptions(), SortKey.Size, false, CancellationToken.None);
        engine.Search(index, "", new SearchOptions(), SortKey.Name, false, CancellationToken.None);
        Assert.True(SpinWait.SpinUntil(() => engine.PresortedKeys.Length == 1, 30_000), "the unused order was kept");
        Assert.Equal(SortKey.Name, engine.PresortedKey);
        Assert.Equal(Classic(index, "", SortKey.Size, true), engine.Search(index, "", new SearchOptions(), SortKey.Size, true, CancellationToken.None).Ids);
    }

    [Fact]
    public void Sorting_a_short_result_stops_when_the_search_is_cancelled()
    {
        // Date accessed read from the disk for each of thousands of results takes minutes on a share: a new search must end it.
        var index = BuildIndex(11);
        int[] ids = Enumerable.Range(0, 500).Where(index.IsAlive).ToArray();
        foreach (var key in Keys)
        {
            var ctx = new SearchContext(index, new FolderPathCache(index), DateTime.Now) { NeedRuns = true };
            ctx.Prepare(CancellationToken.None);
            Assert.ThrowsAny<OperationCanceledException>(() => ResultSorter.Sort(index, ctx, (int[])ids.Clone(), key, false, new CancellationToken(true)));
        }
    }

    [Fact]
    public void A_new_sort_key_with_many_results_builds_the_order_so_later_searches_only_filter_it()
    {
        // Sorting a big result directly on every keystroke and refresh would cost more than building the order once.
        var index = BuildIndex(7);
        var engine = new SearchEngine { SortCacheThreshold = 0 };
        engine.Search(index, "", new SearchOptions(), SortKey.DateModified, true, CancellationToken.None);
        var few = engine.Search(index, "x10", new SearchOptions(), SortKey.Name, false, CancellationToken.None).Ids;
        Assert.NotEmpty(few);
        Assert.Equal(SortKey.DateModified, engine.PresortedKey);

        engine.DirectSortLimit = few.Length - 1; // the same result, now more than a direct sort takes
        var built = engine.Search(index, "x10", new SearchOptions(), SortKey.Name, false, CancellationToken.None).Ids;
        Assert.Equal(SortKey.Name, engine.PresortedKey);
        Assert.Equal(few, built);
    }
}
