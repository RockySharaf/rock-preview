using System.Collections.Concurrent;
using Anything.Core;
using Anything.Core.Indexing;
using static Anything.Tests.Indexing.DriveIndexingTestSupport;

namespace Anything.Tests.Indexing;

/// <summary>
/// Changes made while a scanned folder is read show at once (the Microsoft Store copy scans every drive at each start,
/// minutes for a big one): a rescan applies them to the copy it replaces and makes them right on the new copy after the
/// swap; a first scan applies them once the folders they touch are in, and the others when it is done.
/// </summary>
public sealed class ScanSessionTests : IDisposable
{
    readonly string _root = Directory.CreateTempSubdirectory("anything-session-").FullName;
    readonly string _outside = Directory.CreateTempSubdirectory("anything-session-out-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
        try { Directory.Delete(_outside, true); } catch { }
    }

    /// <summary>A host that records the rescans asked for (and runs none).</summary>
    internal sealed class Host(ExclusionFilter? filter = null) : IIndexerHost
    {
        public FileIndex Index { get; } = new();
        public ExclusionFilter Filter { get; } = filter ?? ExclusionFilter.None;
        public readonly ConcurrentQueue<string> Rescans = new();
        public void MarkChanged() { }
        public void RequestRescan(RootIndexer root, string reason) => Rescans.Enqueue(reason);
        public void ReportProgress(RootIndexer root, long objects) { }
    }

    string At(string relative) => Path.Combine(_root, relative);

    bool Has(Host host, string relative) => Paths(host.Index).Contains(At(relative), StringComparer.OrdinalIgnoreCase);

    static void AssertNoRepeats(FileIndex index)
    {
        var paths = Paths(index);
        Assert.Equal(paths.Length, paths.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    /// <summary>
    /// Folders opened once before anything watches: writing into a folder changes its times, and NTFS tells its parent
    /// only when the folder is next opened, which the scan's own listing would otherwise do (a change seen mid-test).
    /// </summary>
    void Settle()
    {
        foreach (var dir in Directory.EnumerateDirectories(_root, "*", SearchOption.AllDirectories)) _ = Directory.GetFileSystemEntries(dir);
        _ = Directory.GetFileSystemEntries(_root);
    }

    [Fact]
    public void Changes_made_while_a_rescan_reads_show_at_once_and_stay_after_the_swap()
    {
        for (int i = 1; i <= 3; i++) Write(At($@"a\a{i}.txt"));
        for (int i = 1; i <= 3; i++) Write(At($@"b\b{i}.txt"));
        Write(At(@"c\deep\c1.txt"));
        Write(At(@"c\c2.txt"));
        Write(At("top.txt"));
        Settle();
        var host = new Host();
        using var root = new FolderIndexer(host, _root);
        root.Scan(CancellationToken.None);

        root.BeforeSwapForTest = () =>
        {
            // The new copy was read before these: only the session can bring them over.
            Write(At(@"a\new.txt"));
            File.Delete(At(@"b\b1.txt"));
            File.Move(At(@"a\a2.txt"), At(@"b\moved.txt"));
            Directory.Move(At("c"), At("c2"));
            Assert.True(WaitFor(() => Has(host, @"a\new.txt") && !Has(host, @"b\b1.txt") && Has(host, @"b\moved.txt") && !Has(host, @"a\a2.txt")
                                      && Has(host, @"c2\deep\c1.txt") && !Has(host, "c")), "the copy being replaced didn't show the changes");
        };
        root.Scan(CancellationToken.None);

        Assert.Equal(Expected(_root, "a", @"a\a1.txt", @"a\a3.txt", @"a\new.txt", "b", @"b\b2.txt", @"b\b3.txt", @"b\moved.txt",
            "c2", @"c2\c2.txt", @"c2\deep", @"c2\deep\c1.txt", "top.txt"), Paths(host.Index));
        AssertNoRepeats(host.Index);
        Assert.Empty(host.Rescans);
    }

    [Fact]
    public void A_folder_deleted_and_made_again_during_a_rescan_holds_only_its_new_files()
    {
        Write(At(@"f\old1.txt"));
        Write(At(@"f\inner\old2.txt"));
        Write(At("keep.txt"));
        Settle();
        var host = new Host();
        using var root = new FolderIndexer(host, _root);
        root.Scan(CancellationToken.None);

        root.BeforeSwapForTest = () =>
        {
            // Moved out of the root: the watcher says only that f went, nothing about what was in it.
            Directory.Move(At("f"), Path.Combine(_outside, "f"));
            Assert.True(WaitFor(() => !Has(host, "f")), "f still there");
            Write(At(@"f\new1.txt"));
            Assert.True(WaitFor(() => Has(host, @"f\new1.txt")), "the new f not shown");
        };
        root.Scan(CancellationToken.None);

        Assert.Equal(Expected(_root, "f", @"f\new1.txt", "keep.txt"), Paths(host.Index));
    }

    [Fact]
    public void Create_then_delete_during_a_rescan_leaves_nothing_and_delete_then_create_leaves_the_new_one()
    {
        Write(At("keep.txt"), "short");
        Settle();
        var host = new Host();
        using var root = new FolderIndexer(host, _root);
        root.Scan(CancellationToken.None);

        root.BeforeSwapForTest = () =>
        {
            Write(At("brief.txt"));
            Assert.True(WaitFor(() => Has(host, "brief.txt")));
            File.Delete(At("brief.txt"));
            File.Delete(At("keep.txt"));
            Assert.True(WaitFor(() => !Has(host, "brief.txt") && !Has(host, "keep.txt")));
            Write(At("keep.txt"), "a good deal longer");
            Assert.True(WaitFor(() => Has(host, "keep.txt")));
        };
        root.Scan(CancellationToken.None);

        Assert.Equal(Expected(_root, "keep.txt"), Paths(host.Index));
        int keep = Enumerable.Range(0, host.Index.Count).Single(i => host.Index.IsAlive(i) && host.Index.Name(i) == "keep.txt");
        Assert.Equal("a good deal longer".Length, host.Index.Size(keep));
    }

    /// <summary>A first scan whose folders other than the root wait before their entries are added, until let go.</summary>
    sealed class HeldScan : IDisposable
    {
        readonly ManualResetEventSlim _go = new(false);
        readonly ConcurrentDictionary<string, bool> _held = new(StringComparer.OrdinalIgnoreCase);
        readonly Task _scan;

        public HeldScan(FolderIndexer root, string rootPath)
        {
            root.BeforeFolderCommitForTest = path =>
            {
                if (string.Equals(path.TrimEnd('\\'), rootPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return;
                _held[path.TrimEnd('\\')] = true;
                _go.Wait(30_000);
            };
            _scan = Task.Run(() => root.Scan(CancellationToken.None));
        }

        /// <summary>Whether the folder was listed and waits to be added (so the scan holds no handle in it).</summary>
        public bool IsHeld(string path) => _held.ContainsKey(path.TrimEnd('\\'));

        public void LetGo() => _go.Set();

        public void Finish()
        {
            LetGo();
            Assert.True(_scan.Wait(30_000), "the scan didn't finish");
        }

        public void Dispose()
        {
            _go.Set();
            try { _scan.Wait(30_000); } catch { }
        }
    }

    [Fact]
    public void During_a_first_scan_changes_in_read_folders_show_at_once_and_the_others_after()
    {
        Write(At(@"sub\s.txt"));
        Write(At("r.txt"));
        Settle();
        var host = new Host();
        using var root = new FolderIndexer(host, _root);
        using var held = new HeldScan(root, _root);
        // Waited for until sub has been listed too: written before that, later.txt would be in sub's own listing, and the
        // test would pass with nothing kept and made right at the end.
        Assert.True(WaitFor(() => Has(host, "sub") && Has(host, "r.txt") && held.IsHeld(At("sub"))), "the root's entries not added, or sub not listed");
        Assert.False(root.Complete);

        // sub was listed already (it waits to be added): what is made in it now is kept for the end. The change in the
        // root, made after it, is applied at once, so by the time it shows the one in sub has been seen too.
        Write(At(@"sub\later.txt"));
        Write(At("new.txt"));
        Assert.True(WaitFor(() => Has(host, "new.txt")), "a change in a folder read was not applied during the scan");
        Assert.False(Has(host, @"sub\later.txt"));
        Assert.False(Has(host, @"sub\s.txt"));

        held.Finish();
        Assert.True(root.Complete);
        Assert.Equal(Expected(_root, "new.txt", "r.txt", "sub", @"sub\later.txt", @"sub\s.txt"), Paths(host.Index));
        AssertNoRepeats(host.Index);
    }

    [Fact]
    public void A_folder_deleted_before_its_entries_are_added_leaves_no_orphans()
    {
        Write(At(@"sub\s.txt"));
        Write(At(@"sub\deep\d.txt"));
        Write(At("r.txt"));
        Settle();
        var host = new Host();
        using var root = new FolderIndexer(host, _root);
        using var held = new HeldScan(root, _root);
        Assert.True(WaitFor(() => Has(host, "sub") && held.IsHeld(At("sub"))), "the root's entries not added, or sub not listed");

        Directory.Delete(At("sub"), true);
        Assert.True(WaitFor(() => !Has(host, "sub")), "the deleted folder was not taken out during the scan");
        held.Finish();

        Assert.Equal(Expected(_root, "r.txt"), Paths(host.Index));
        var roots = host.Index.CountByRoot();
        Assert.Equal(new[] { root.RootId }, roots.Keys);
        Assert.Equal(host.Index.LiveCount, roots[root.RootId]);
    }

    [Fact]
    public void A_folder_renamed_during_a_first_scan_is_complete_under_its_new_name()
    {
        Write(At(@"sub\s.txt"));
        Write(At(@"sub\deep\d.txt"));
        Write(At("r.txt"));
        Settle();
        var host = new Host();
        using var root = new FolderIndexer(host, _root);
        using var held = new HeldScan(root, _root);
        Assert.True(WaitFor(() => Has(host, "sub") && held.IsHeld(At("sub"))), "the root's entries not added, or sub not listed");

        Directory.Move(At("sub"), At("renamed"));
        Assert.True(WaitFor(() => Has(host, @"renamed\deep\d.txt")), "the renamed folder was not read under its new name");
        Assert.False(Has(host, "sub"));
        held.Finish();

        Assert.Equal(Expected(_root, "r.txt", "renamed", @"renamed\deep", @"renamed\deep\d.txt", @"renamed\s.txt"), Paths(host.Index));
        AssertNoRepeats(host.Index);
        Assert.Single(host.Index.CountByRoot());
    }

    [Fact]
    public void Too_many_changes_during_a_rescan_keep_the_copy_in_use_and_ask_for_another_scan()
    {
        Write(At("a.txt"));
        Write(At("doomed.txt"));
        Settle();
        var host = new Host();
        using var root = new FolderIndexer(host, _root) { MaxSessionPaths = 10 };
        root.Scan(CancellationToken.None);
        int copy = root.RootId;

        root.BeforeSwapForTest = () =>
        {
            for (int i = 0; i < 20; i++) Write(At($"many{i:D2}.txt"));
            File.Delete(At("doomed.txt"));
            Assert.True(WaitFor(() => Enumerable.Range(0, 20).All(i => Has(host, $"many{i:D2}.txt")) && !Has(host, "doomed.txt")),
                "not shown during the scan");
        };
        root.Scan(CancellationToken.None);
        Assert.Equal(["many changes while it was read"], host.Rescans);

        // The copy just read predates most of them: swapped in, the new files would vanish and doomed.txt come back until
        // that next scan ended (minutes on a big drive). The copy in use, which has them all, stays instead.
        Assert.Equal(copy, root.RootId);
        var expected = Expected(_root, [.. Enumerable.Range(0, 20).Select(i => $"many{i:D2}.txt"), "a.txt"]);
        Assert.Equal(expected, Paths(host.Index));

        // That scan (which the manager runs) swaps in a copy with them all.
        root.BeforeSwapForTest = null;
        root.Scan(CancellationToken.None);
        Assert.NotEqual(copy, root.RootId);
        Assert.Equal(expected, Paths(host.Index));
        Assert.Single(host.Rescans);
    }

    [Fact]
    public void A_rescan_with_too_many_folders_to_read_again_keeps_the_copy_in_use()
    {
        Write(At(@"t1\s\old.txt"));
        Write(At(@"t2\s\old.txt"));
        Write(At("keep.txt"));
        Settle();
        var host = new Host();
        using var root = new FolderIndexer(host, _root) { MaxRefreshedFolders = 1 };
        root.Scan(CancellationToken.None);
        int copy = root.RootId;

        root.BeforeSwapForTest = () =>
        {
            // Two trees deleted and made again (as npm ci does to node_modules): each would be read again whole.
            Directory.Delete(At("t1"), true);
            Directory.Delete(At("t2"), true);
            Write(At(@"t1\s\new.txt"));
            Write(At(@"t2\s\new.txt"));
            Assert.True(WaitFor(() => Has(host, @"t1\s\new.txt") && Has(host, @"t2\s\new.txt") && !Has(host, @"t1\s\old.txt") && !Has(host, @"t2\s\old.txt")),
                "the copy being replaced didn't show the changes");
        };
        root.Scan(CancellationToken.None);

        Assert.Equal(["many changes while it was read"], host.Rescans);
        Assert.Equal(copy, root.RootId);
        var expected = Expected(_root, "keep.txt", "t1", @"t1\s", @"t1\s\new.txt", "t2", @"t2\s", @"t2\s\new.txt");
        Assert.Equal(expected, Paths(host.Index));
        AssertNoRepeats(host.Index);
    }

    [Fact]
    public void A_tree_deleted_and_made_again_during_a_rescan_counts_as_one_folder_to_read_again()
    {
        for (int i = 0; i < 5; i++) Write(At($@"t\s{i}\old.txt"));
        Write(At("keep.txt"));
        Settle();
        var host = new Host();
        // Fewer than the tree's 6 folders: only its top one is read again (the replay skips what is below it).
        using var root = new FolderIndexer(host, _root) { MaxRefreshedFolders = 2 };
        root.Scan(CancellationToken.None);
        int copy = root.RootId;

        root.BeforeSwapForTest = () =>
        {
            Directory.Delete(At("t"), true); // a Deleted change for each file and folder in it
            for (int i = 0; i < 5; i++) Write(At($@"t\s{i}\new.txt"));
            Assert.True(WaitFor(() => Enumerable.Range(0, 5).All(i => Has(host, $@"t\s{i}\new.txt") && !Has(host, $@"t\s{i}\old.txt"))),
                "the copy being replaced didn't show the changes");
        };
        root.Scan(CancellationToken.None);

        Assert.Empty(host.Rescans);
        Assert.NotEqual(copy, root.RootId); // swapped in and made right
        Assert.Equal(Expected(_root, [.. Enumerable.Range(0, 5).SelectMany(i => new[] { $@"t\s{i}", $@"t\s{i}\new.txt" }), "t", "keep.txt"]),
            Paths(host.Index));
        AssertNoRepeats(host.Index);
    }

    [Fact]
    public void A_first_scan_with_too_many_changes_still_makes_right_those_it_kept()
    {
        Write(At(@"sub\s.txt"));
        Write(At("r.txt"));
        Settle();
        var host = new Host();
        using var root = new FolderIndexer(host, _root) { MaxSessionPaths = 5 };
        using var held = new HeldScan(root, _root);
        Assert.True(WaitFor(() => Has(host, "sub") && held.IsHeld(At("sub"))), "the root's entries not added, or sub not listed");

        // sub was listed before these: they are kept for the end, the first 5 of them.
        for (int i = 0; i < 10; i++) Write(At($@"sub\later{i:D2}.txt"));
        Write(At("marker.txt")); // in the root, so applied at once: once it shows, those before it were kept
        Assert.True(WaitFor(() => Has(host, "marker.txt")), "marker not shown");
        held.Finish();

        // There is no other copy to keep: what was kept is made right, and another scan brings the rest.
        Assert.Equal(["many changes while it was read"], host.Rescans);
        string[] later = [.. Enumerable.Range(0, 10).Select(i => $@"sub\later{i:D2}.txt")];
        Assert.Equal(5, later.Count(l => Has(host, l)));
        root.Scan(CancellationToken.None);
        Assert.All(later, l => Assert.True(Has(host, l), l + " missing after the next scan"));
        AssertNoRepeats(host.Index);
    }

    [Fact]
    public void Changes_in_a_left_out_folder_are_not_kept()
    {
        Directory.CreateDirectory(At("skip"));
        Write(At("a.txt"));
        Settle();
        var host = new Host(new ExclusionFilter(new IndexSettings { ExcludeFolders = [At("skip")] }));
        using var root = new FolderIndexer(host, _root) { MaxSessionPaths = 5 };
        root.Scan(CancellationToken.None);

        root.BeforeSwapForTest = () =>
        {
            for (int i = 0; i < 20; i++) Write(At($@"skip\churn{i:D2}.tmp"));
            Write(At("marker.txt")); // after them: once it shows, they have been seen
            Assert.True(WaitFor(() => Has(host, "marker.txt")), "marker not shown");
        };
        root.Scan(CancellationToken.None);

        Assert.Empty(host.Rescans);
        Assert.Equal(Expected(_root, "a.txt", "marker.txt"), Paths(host.Index));
    }
}
