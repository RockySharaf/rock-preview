using System.ComponentModel;
using System.Reflection;
using Anything.Core;
using Anything.Core.Indexing;
using static Anything.Tests.Indexing.DriveIndexingTestSupport;
using Host = Anything.Tests.Indexing.ScanSessionTests.Host;

namespace Anything.Tests.Indexing;

/// <summary>
/// A scanned folder's watcher: an overflow costs one catch-up scan and never turns it off (it keeps running), a local
/// buffer grows, a local watcher that failed is tried again soon, a share's is paused after repeated errors, and every
/// batch of changes says so at once.
/// </summary>
public sealed class FolderWatcherTests : IDisposable
{
    readonly string _root = Directory.CreateTempSubdirectory("anything-watch-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    static readonly FieldInfo RetryAfter = typeof(FolderIndexer).GetField("_watcherRetryAfter", BindingFlags.NonPublic | BindingFlags.Instance)!;

    bool Has(Host host, string relative) => Paths(host.Index).Contains(Path.Combine(_root, relative), StringComparer.OrdinalIgnoreCase);

    /// <summary>A clock a test moves by hand.</summary>
    sealed class Clock
    {
        public long Now = 1_000_000;
        public long Read() => Interlocked.Read(ref Now);
    }

    [Fact]
    public void An_overflow_keeps_the_watcher_and_its_queue_and_asks_for_one_rescan()
    {
        Write(Path.Combine(_root, "a.txt"));
        var host = new Host();
        using var root = new FolderIndexer(host, _root);
        root.Scan(CancellationToken.None);
        Assert.True(root.Watching);

        // A change waiting in the queue when the overflow comes (the queue can't be applied while Sync is held here).
        lock (root.Sync)
        {
            Write(Path.Combine(_root, "queued.txt"));
            Assert.True(WaitFor(() => root.QueuedEvents > 0), "the change was not queued");
            root.OnWatcherError(new InternalBufferOverflowException());
        }
        Assert.True(WaitFor(() => Has(host, "queued.txt")), "the queued change was thrown away");
        Assert.True(WaitFor(() => host.Rescans.Contains("change buffer overflow")), "no catch-up scan asked for");
        Assert.Single(host.Rescans);
        Assert.True(root.Watching);
        Assert.False(root.WatcherDue);
        Assert.Equal(0L, (long)RetryAfter.GetValue(root)!);

        // Seen by the watcher, with no scan (the host runs none).
        Write(Path.Combine(_root, "after.txt"));
        Assert.True(WaitFor(() => Has(host, "after.txt")), "a change after the overflow was not applied");
    }

    [Fact]
    public void Two_overflows_close_together_never_pause_a_local_root()
    {
        var host = new Host();
        using var root = new FolderIndexer(host, _root);
        root.Scan(CancellationToken.None);
        for (int i = 1; i <= 2; i++)
        {
            root.OnWatcherError(new InternalBufferOverflowException());
            Assert.True(WaitFor(() => host.Rescans.Count == i), $"overflow {i}: no catch-up scan asked for");
        }
        Assert.True(root.Watching);
        Assert.False(root.WatcherDue);
        Assert.Equal(0L, (long)RetryAfter.GetValue(root)!);
        Write(Path.Combine(_root, "after two.txt"));
        Assert.True(WaitFor(() => Has(host, "after two.txt")), "a change after two overflows was not applied");
    }

    [Fact]
    public void A_network_root_pauses_after_two_errors_and_not_on_the_first_after_the_pause()
    {
        var clock = new Clock();
        var host = new Host();
        using var root = new FolderIndexer(host, _root) { IsNetwork = true, Ticks = clock.Read };
        root.Scan(CancellationToken.None);
        Assert.True(root.Watching);

        // A first lost watch: off, and a rescan (which watches it again at once).
        root.OnWatcherError(new Win32Exception(64)); // ERROR_NETNAME_DELETED
        Assert.False(root.Watching);
        Assert.Single(host.Rescans);
        root.StartMonitoring();
        Assert.True(root.Watching);

        // A second one a minute later: off for ten minutes.
        clock.Now += 60_000;
        root.OnWatcherError(new Win32Exception(64));
        root.StartMonitoring();
        Assert.False(root.Watching);
        Assert.False(root.WatcherDue);
        clock.Now += 9 * 60_000;
        Assert.False(root.WatcherDue);
        clock.Now += 60_000;
        Assert.True(root.WatcherDue);
        Assert.True(root.TryWatchNow());

        // The first error after the pause starts a new count rather than pausing again at once.
        clock.Now += 1_000;
        root.OnWatcherError(new Win32Exception(64));
        Assert.Equal(0L, (long)RetryAfter.GetValue(root)!);
        root.StartMonitoring();
        Assert.True(root.Watching);
    }

    [Fact]
    public void A_share_that_overflows_again_within_10_minutes_is_paused_not_rescanned_back_to_back()
    {
        // A share's buffer can't grow past 64 KB: busy, it could overflow during every catch-up scan, each asking for
        // another full listing over the network (and leaving one more dead copy behind until the scans stop).
        var clock = new Clock();
        var host = new Host();
        using var root = new FolderIndexer(host, _root) { IsNetwork = true, Ticks = clock.Read };
        root.Scan(CancellationToken.None);

        // Overflows further apart than 10 minutes: one catch-up scan each, watched all along.
        root.OnWatcherError(new InternalBufferOverflowException());
        Assert.True(WaitFor(() => host.Rescans.Count == 1), "no catch-up scan asked for");
        clock.Now += 11 * 60_000;
        root.OnWatcherError(new Win32Exception(1022)); // ERROR_NOTIFY_ENUM_DIR, a share's overflow
        Assert.True(WaitFor(() => host.Rescans.Count == 2), "no catch-up scan asked for");
        Assert.True(root.Watching);
        Assert.False(root.WatcherDue);

        // Another a minute later (during that scan, say): one more scan, then no watcher, so no more overflows, for 10 minutes.
        clock.Now += 60_000;
        root.OnWatcherError(new InternalBufferOverflowException());
        Assert.True(WaitFor(() => host.Rescans.Count == 3), "no catch-up scan asked for");
        Assert.False(root.Watching);
        root.Scan(CancellationToken.None); // the scan it asked for, and the manager's StartMonitoring after it: not before its time
        root.StartMonitoring();
        Assert.False(root.Watching);
        clock.Now += 10 * 60_000 - 1;
        Assert.False(root.WatcherDue);
        clock.Now += 1;
        Assert.True(root.WatcherDue);
        Assert.True(root.TryWatchNow());

        // The first overflow after the pause starts a new count.
        clock.Now += 1_000;
        root.OnWatcherError(new InternalBufferOverflowException());
        Assert.True(WaitFor(() => host.Rescans.Count == 4), "no catch-up scan asked for");
        Assert.True(root.Watching);
        Assert.Equal(4, host.Rescans.Count);
    }

    [Fact]
    public void A_local_watcher_that_failed_is_tried_again_soon_and_later_if_it_keeps_failing()
    {
        var clock = new Clock();
        var host = new Host();
        using var root = new FolderIndexer(host, _root) { Ticks = clock.Read };
        root.Scan(CancellationToken.None);

        root.OnWatcherError(new Win32Exception(5)); // a lost watch on a local folder
        Assert.False(root.Watching);
        root.StartMonitoring(); // the rescan it asked for doesn't watch it before its time
        Assert.False(root.Watching);
        clock.Now += 29_000;
        Assert.False(root.WatcherDue);
        clock.Now += 1_000;
        Assert.True(root.WatcherDue);
        Assert.True(root.TryWatchNow());

        // Failing again soon after: a minute this time, never the ten-minute pause of a share.
        clock.Now += 5_000;
        root.OnWatcherError(new Win32Exception(5));
        clock.Now += 59_000;
        Assert.False(root.WatcherDue);
        clock.Now += 1_000;
        Assert.True(root.WatcherDue);
        Assert.Equal([30_000L, 60_000, 120_000, 240_000, 480_000, 600_000, 600_000],
            Enumerable.Range(1, 7).Select(FolderIndexer.LocalRetryDelay));
    }

    [Fact]
    public void A_local_watcher_that_could_not_be_made_is_tried_again()
    {
        var clock = new Clock();
        var host = new Host();
        string missing = Path.Combine(_root, "not yet");
        using var root = new FolderIndexer(host, missing) { Ticks = clock.Read };
        root.Scan(CancellationToken.None); // the folder isn't there: just the root, nothing watched
        Assert.Equal(RootStatus.Ready, root.Status);
        root.StartMonitoring(); // a watcher can't be made for a folder that isn't there
        Assert.False(root.Watching);
        Assert.False(root.WatcherDue);

        clock.Now += 30_000;
        Assert.True(root.WatcherDue);
        Directory.CreateDirectory(missing);
        Assert.True(root.TryWatchNow());
        Assert.False(root.WatcherDue);
    }

    [Fact]
    public void A_watcher_that_fails_as_it_starts_is_not_kept_and_is_tried_again()
    {
        // Windows reports a refused watch on a thread of its own, after EnableRaisingEvents has returned: here the error
        // comes before the watcher is kept. Kept anyway, it was dead and never tried again (only a missing one is).
        var clock = new Clock();
        var host = new Host();
        using var root = new FolderIndexer(host, _root) { Ticks = clock.Read };
        int fail = 1;
        root.WatcherStartedForTest = _ => { if (Interlocked.Exchange(ref fail, 0) == 1) root.OnWatcherError(new Win32Exception(5)); };
        root.Scan(CancellationToken.None);
        Assert.False(root.Watching);
        Assert.Single(host.Rescans);
        root.StartMonitoring(); // the rescan it asked for doesn't watch it before its time
        Assert.False(root.Watching);
        clock.Now += 30_000;
        Assert.True(root.WatcherDue);
        Assert.True(root.TryWatchNow());
        Assert.True(root.Watching);
        Assert.False(root.WatcherDue);
    }

    /// <summary>What a share answers a change buffer over 64 KB with: ERROR_INVALID_PARAMETER, after the watcher started.</summary>
    static void RefuseOver64KB(FolderIndexer root, FileSystemWatcher w, List<int> sizes)
    {
        lock (sizes) sizes.Add(w.InternalBufferSize);
        if (w.InternalBufferSize > 64 * 1024) root.OnWatcherError(new Win32Exception(87));
    }

    [Fact]
    public void A_link_to_a_share_that_refuses_a_1_MB_buffer_is_watched_again_at_once_with_64_KB()
    {
        // A folder that is a link to a share is planned as local and given 1 MB (measured: refused with error 87).
        var clock = new Clock();
        var host = new Host();
        var sizes = new List<int>();
        using var root = new FolderIndexer(host, _root) { WatchBuffer = 1 << 20, Ticks = clock.Read };
        root.WatcherStartedForTest = w => RefuseOver64KB(root, w, sizes);
        root.Scan(CancellationToken.None);
        Assert.False(root.Watching);
        Assert.Equal(64 * 1024, root.WatchBufferBytes);
        Assert.True(root.WatcherDue); // at once: the buffer was refused, not the watch
        root.StartMonitoring(); // as the rescan it asked for does
        Assert.True(root.Watching);
        Assert.Equal([1 << 20, 64 * 1024], sizes);

        // Overflows never grow it past 64 KB again.
        root.OnWatcherError(new InternalBufferOverflowException());
        Assert.True(WaitFor(() => host.Rescans.Count == 2), "no catch-up scan asked for");
        Assert.Equal(64 * 1024, root.WatchBufferBytes);
        Assert.True(root.Watching);
        Assert.Equal([1 << 20, 64 * 1024], sizes);
    }

    [Fact]
    public void A_refused_buffer_reported_after_the_watcher_was_kept_is_also_watched_again_at_once_with_64_KB()
    {
        // The order measured on a share: the error came a moment after EnableRaisingEvents returned, the watcher kept.
        var clock = new Clock();
        var host = new Host();
        using var root = new FolderIndexer(host, _root) { WatchBuffer = 1 << 20, Ticks = clock.Read };
        root.Scan(CancellationToken.None);
        Assert.True(root.Watching);
        root.OnWatcherError(new Win32Exception(87));
        Assert.False(root.Watching);
        Assert.Equal(64 * 1024, root.WatchBufferBytes);
        Assert.True(root.WatcherDue);
        root.StartMonitoring();
        Assert.True(root.Watching);
    }

    [Fact]
    public void A_buffer_grown_past_64_KB_that_a_share_refuses_goes_back_to_64_KB_for_good()
    {
        // A folder tab's root starts at 64 KB and doubles at an overflow: behind a link to a share, 128 KB is refused.
        var clock = new Clock();
        var host = new Host();
        using var root = new FolderIndexer(host, _root) { Ticks = clock.Read };
        root.Scan(CancellationToken.None);
        root.OnWatcherError(new InternalBufferOverflowException());
        Assert.True(WaitFor(() => host.Rescans.Count == 1), "no catch-up scan asked for");
        Assert.Equal(128 * 1024, root.WatchBufferBytes);
        root.OnWatcherError(new Win32Exception(87)); // what the restarted watch is answered with
        Assert.Equal(64 * 1024, root.WatchBufferBytes);
        Assert.True(root.WatcherDue);
        root.StartMonitoring();
        Assert.True(root.Watching);
        root.OnWatcherError(new InternalBufferOverflowException());
        Assert.True(WaitFor(() => host.Rescans.Count == 3), "no catch-up scan asked for");
        Assert.Equal(64 * 1024, root.WatchBufferBytes);
        Assert.True(root.Watching);
    }

    [Fact]
    public void A_link_to_a_share_held_at_64_KB_is_paused_after_two_overflows_as_a_share_is()
    {
        // Its buffer can't grow either: busy (a sync job writing into it), it overflowed during every catch-up scan, and
        // each overflow asked for another full listing over the network, back to back for as long as the writes went on.
        var clock = new Clock();
        var host = new Host();
        var sizes = new List<int>();
        using var root = new FolderIndexer(host, _root) { WatchBuffer = 1 << 20, Ticks = clock.Read };
        root.WatcherStartedForTest = w => RefuseOver64KB(root, w, sizes);
        root.Scan(CancellationToken.None);
        root.StartMonitoring(); // as the rescan the refusal asked for does: watched again at 64 KB
        Assert.True(root.Watching);
        Assert.Equal(64 * 1024, root.WatchBufferBytes);
        int asked = host.Rescans.Count;

        // A first overflow: one catch-up scan, still watched.
        root.OnWatcherError(new InternalBufferOverflowException());
        Assert.True(WaitFor(() => host.Rescans.Count == asked + 1), "no catch-up scan asked for");
        Assert.True(root.Watching);
        Assert.False(root.WatcherDue);

        // Another a minute later: one more scan, then no watcher (so no more overflows) for 10 minutes.
        clock.Now += 60_000;
        root.OnWatcherError(new Win32Exception(1022)); // ERROR_NOTIFY_ENUM_DIR, a share's overflow
        Assert.True(WaitFor(() => host.Rescans.Count == asked + 2), "no catch-up scan asked for");
        Assert.True(WaitFor(() => !root.Watching), "the watcher was not turned off");
        root.Scan(CancellationToken.None); // the scan it asked for, and the manager's StartMonitoring after it: not before its time
        root.StartMonitoring();
        Assert.False(root.Watching);
        clock.Now += 10 * 60_000 - 1;
        Assert.False(root.WatcherDue);
        clock.Now += 1;
        Assert.True(root.WatcherDue); // the manager then watches it and rescans it (it gets no scheduled network rescans)
        Assert.True(root.TryWatchNow());
        Assert.Equal(64 * 1024, root.WatchBufferBytes);
        lock (sizes) Assert.All(sizes.Skip(1), s => Assert.Equal(64 * 1024, s)); // never asked for more than 64 KB again
    }

    [Fact]
    public void A_watch_refused_at_64_KB_too_fails_as_any_other_does()
    {
        // No loop: the buffer is let down once; refused again at 64 KB, the usual wait before the next try.
        var clock = new Clock();
        var host = new Host();
        using var root = new FolderIndexer(host, _root) { WatchBuffer = 1 << 20, Ticks = clock.Read };
        root.WatcherStartedForTest = _ => root.OnWatcherError(new Win32Exception(87));
        root.Scan(CancellationToken.None);
        Assert.True(root.WatcherDue);
        Assert.False(root.TryWatchNow());
        Assert.False(root.Watching);
        Assert.False(root.WatcherDue);
        clock.Now += 29_000;
        Assert.False(root.WatcherDue);
        clock.Now += 1_000;
        Assert.True(root.WatcherDue);
        Assert.Equal(64 * 1024, root.WatchBufferBytes);
    }

    [Fact]
    public void Local_watch_buffers_start_at_the_host_size_and_double_on_overflow_up_to_8_MB()
    {
        var host = new Host();
        using var root = new FolderIndexer(host, _root) { WatchBuffer = 1 << 20 };
        Assert.Equal(1 << 20, root.WatchBufferBytes);
        root.Scan(CancellationToken.None);
        foreach (int expected in new[] { 2 << 20, 4 << 20, 8 << 20, 8 << 20 })
        {
            int asked = host.Rescans.Count;
            root.OnWatcherError(new InternalBufferOverflowException());
            Assert.True(WaitFor(() => host.Rescans.Count > asked), "no catch-up scan asked for");
            Assert.Equal(expected, root.WatchBufferBytes);
            Assert.True(root.Watching);
        }

        // A share takes 64 KB at most, whatever the host asks and however often it overflows.
        string share = Directory.CreateDirectory(Path.Combine(_root, "share")).FullName;
        var shareHost = new Host();
        using var network = new FolderIndexer(shareHost, share) { IsNetwork = true, WatchBuffer = 1 << 20 };
        Assert.Equal(64 * 1024, network.WatchBufferBytes);
        network.Scan(CancellationToken.None);
        network.OnWatcherError(new InternalBufferOverflowException());
        Assert.True(WaitFor(() => !shareHost.Rescans.IsEmpty), "no catch-up scan asked for");
        Assert.Equal(64 * 1024, network.WatchBufferBytes);
    }

    [Fact]
    public void The_index_gives_a_local_drive_a_1_MB_change_buffer()
    {
        string db = Directory.CreateTempSubdirectory("anything-watch-db-").FullName;
        try
        {
            using var mgr = Manager(() => [FakeDrive(_root)]);
            mgr.Start(new IndexSettings { IndexNtfsVolumes = true, DatabasePath = Path.Combine(db, "Anything.db") });
            WaitUntilSettled(mgr);
            var roots = (List<RootIndexer>)typeof(IndexManager).GetField("_roots", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(mgr)!;
            FolderIndexer folder;
            lock (roots) folder = roots.OfType<FolderIndexer>().Single();
            Assert.Equal(1 << 20, folder.WatchBufferBytes);
        }
        finally
        {
            try { Directory.Delete(db, true); } catch { }
        }
    }

    [Fact]
    public void A_created_file_raises_Changed_without_the_host()
    {
        var host = new Host(); // its MarkChanged does nothing
        using var root = new FolderIndexer(host, _root);
        root.Scan(CancellationToken.None);
        using var changed = new ManualResetEventSlim(false);
        host.Index.Changed += changed.Set;
        File.Create(Path.Combine(_root, "empty.txt")).Dispose(); // one Created event: Index.Add, which raises nothing itself
        // Windows reports the change within milliseconds, but the whole suite runs in parallel: 2 s once wasn't enough.
        Assert.True(changed.Wait(10_000), "no Changed for a new file");
        Assert.True(Has(host, "empty.txt"));
    }
}
