using System.Collections.Concurrent;
using Anything.Core;
using Anything.Core.Indexing;
using static Anything.Tests.Indexing.DriveIndexingTestSupport;

namespace Anything.Tests.Indexing;

/// <summary>
/// The index manager with drives it scans: a start catches up from the change journal instead of reading them again, the
/// service is waited for and picked up when it answers late, and a drive that goes by another name, or comes straight back,
/// keeps its files.
/// </summary>
public sealed class IndexManagerCatchUpTests : IDisposable
{
    readonly string _dir = Directory.CreateTempSubdirectory("anything-catchup-").FullName;
    string Db => Path.Combine(_dir, "test.db");

    public void Dispose()
    {
        FolderCatchUpTests.Tidy(_dir);
    }

    string Folder(string name) => Directory.CreateDirectory(Path.Combine(_dir, name)).FullName;

    static bool Has(IndexManager mgr, string path) => Paths(mgr.Index).Contains(path, StringComparer.OrdinalIgnoreCase);

    static bool NoJournal(string folder)
    {
        using var journal = FolderJournal.TryOpen(folder);
        return journal == null || !journal.TryQuery(out _);
    }

    /// <summary>The real journal, with its records left out when asked to: what is found then was read some other way.</summary>
    sealed class Quiet(IFolderJournal real, bool silent) : IFolderJournal
    {
        public bool TryQuery(out UsnJournalInfo info) => real.TryQuery(out info);
        public bool Read(ulong journalId, long start, List<JournalRecord> into, out long next)
        {
            bool read = real.Read(journalId, start, into, out next);
            if (silent) into.Clear();
            return read;
        }
        public Place Locate(FileNumber number, out string path) => real.Locate(number, out path);
        public bool IsInside(FileNumber number) => real.IsInside(number);
        public void Dispose() => real.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_start_reads_only_what_the_journal_says_changed(bool silent)
    {
        string data = Folder("data");
        if (NoJournal(data)) return;
        Write(Path.Combine(data, "a", "old.txt"));
        Write(Path.Combine(data, "b", "stays.txt"));
        var settings = new IndexSettings { DatabasePath = Db };
        using (var mgr = Manager(() => [FakeDrive(data)]))
        {
            mgr.Start(settings);
            WaitUntilSettled(mgr);
        }
        Assert.NotEqual(0UL, Assert.Single(IndexDatabase.Load(Db, new FileIndex())!).JournalId);

        string made = Path.Combine(data, "a", "made while closed.txt");
        Write(made);
        File.Delete(Path.Combine(data, "a", "old.txt"));
        using (var mgr = Manager(() => [FakeDrive(data)]))
        {
            mgr.JournalSource = f => FolderJournal.TryOpen(f) is { } real ? new Quiet(real, silent) : null;
            mgr.Start(settings);
            WaitUntilSettled(mgr);
            Assert.Equal(!silent, Has(mgr, made)); // silent: a whole read would have found it all the same
            Assert.Equal(silent, Has(mgr, Path.Combine(data, "a", "old.txt")));
            Assert.Equal(new RootState(RootStatus.Ready, true, true), mgr.StateOfRoot(data));

            string live = Path.Combine(data, "b", "live.txt");
            Write(live);
            Assert.True(WaitFor(() => Has(mgr, live)), "not watched after catching up");
        }
    }

    [Fact]
    public void Changed_exclusions_have_everything_read_at_the_next_start()
    {
        string data = Folder("data");
        if (NoJournal(data)) return;
        Write(Path.Combine(data, "keep.txt"));
        Write(Path.Combine(data, "left out", "x.tmp"));
        using (var mgr = Manager(() => [FakeDrive(data)]))
        {
            mgr.Start(new IndexSettings { DatabasePath = Db });
            WaitUntilSettled(mgr);
            Assert.True(Has(mgr, Path.Combine(data, "left out", "x.tmp")));
        }
        using (var mgr = Manager(() => [FakeDrive(data)]))
        {
            mgr.Start(new IndexSettings { DatabasePath = Db, ExcludePatterns = { "*.tmp" } });
            WaitUntilSettled(mgr);
            Assert.Equal(Expected(data, "keep.txt", "left out"), Paths(mgr.Index));
        }
    }

    [Fact]
    public void The_journal_is_followed_quietly_while_the_app_runs()
    {
        string data = Folder("data");
        if (NoJournal(data)) return;
        Write(Path.Combine(data, "a.txt"));
        long ahead = 0;
        int opened = 0;
        using var mgr = Manager(() => [FakeDrive(data)]);
        mgr.RootTicks = () => Environment.TickCount64 + Interlocked.Read(ref ahead);
        mgr.JournalSource = f => { Interlocked.Increment(ref opened); return FolderJournal.TryOpen(f); };
        mgr.Start(new IndexSettings { DatabasePath = Db });
        WaitUntilSettled(mgr);
        var states = new ConcurrentQueue<IndexState>();
        mgr.StateChanged += () => states.Enqueue(mgr.State);
        int before = Volatile.Read(ref opened);
        mgr.CheckDrivesNow();
        Assert.True(mgr.WaitForBackgroundWork(5000));
        Assert.Equal(before, Volatile.Read(ref opened)); // not time to look

        Write(Path.Combine(data, "b.txt"));
        Interlocked.Add(ref ahead, FolderIndexer.FollowEveryMs);
        Assert.True(WaitFor(() => { mgr.CheckDrivesNow(); return Volatile.Read(ref opened) >= before + 2; }), "not followed"); // a look, then the reading
        Assert.True(mgr.WaitForBackgroundWork(5000));
        Assert.True(WaitFor(() => Has(mgr, Path.Combine(data, "b.txt"))));
        Assert.DoesNotContain(IndexState.Scanning, states);
        Assert.Equal(IndexState.Ready, mgr.State);
    }

    // ---- the service ----

    /// <summary>An NTFS drive the plan would read through the service, on a letter this PC doesn't use; null when all are.</summary>
    static DriveEntry? NtfsDrive() => UnusedDriveLetter() is { } letter ? new DriveEntry(letter + ":\\", DriveKind.Fixed, "NTFS", "Test", true, null, null) : null;

    [Fact]
    public void A_service_still_starting_is_waited_for_before_the_drives_are_planned()
    {
        if (NtfsDrive() is not { } drive) return;
        int asked = 0;
        using var mgr = Manager(() => [drive]);
        if (mgr.IsElevated) return;
        mgr.ServiceExpected = () => true;
        mgr.ServicePipe = () => Interlocked.Increment(ref asked) < 3 ? VolumePipe.Missing : VolumePipe.Refused;
        mgr.Start(new IndexSettings { DatabasePath = Db });
        Assert.True(WaitFor(() => mgr.StatusText == "Waiting for the indexing service..."), mgr.StatusText);
        WaitUntilSettled(mgr);
        Assert.Equal(3, Volatile.Read(ref asked)); // and not again: another account's
        Assert.True(mgr.ScansInsteadOfReading);
        Assert.False(mgr.ReadsDrivesAgain); // nothing was read yet: not known
    }

    [Fact]
    public void Without_a_service_nothing_waits()
    {
        if (NtfsDrive() is not { } drive) return;
        int asked = 0;
        using var mgr = Manager(() => [drive]);
        if (mgr.IsElevated) return;
        mgr.ServiceExpected = () => false;
        mgr.ServicePipe = () => { Interlocked.Increment(ref asked); return VolumePipe.Missing; };
        mgr.Start(new IndexSettings { DatabasePath = Db });
        WaitUntilSettled(mgr);
        Assert.Equal(1, Volatile.Read(ref asked));
    }

    [Fact]
    public void A_service_that_answers_later_is_picked_up_once()
    {
        if (NtfsDrive() is not { } drive) return;
        bool there = false;
        int loads = 0;
        using var mgr = Manager(() => [drive]);
        if (mgr.IsElevated) return;
        mgr.ServiceExpected = () => Volatile.Read(ref there);
        mgr.ServicePipe = () => Volatile.Read(ref there) ? VolumePipe.Answers : VolumePipe.Missing;
        mgr.ServiceLookEveryMs = 0;
        mgr.StateChanged += () => { if (mgr.State == IndexState.Loading && mgr.StatusText == "Loading database...") Interlocked.Increment(ref loads); };
        mgr.Start(new IndexSettings { DatabasePath = Db });
        WaitUntilSettled(mgr);
        Assert.True(mgr.ScansInsteadOfReading);
        Assert.Equal(1, Volatile.Read(ref loads));

        Volatile.Write(ref there, true);
        Assert.True(WaitFor(() => { mgr.CheckDrivesNow(); return Volatile.Read(ref loads) >= 2; }), "not started over");
        WaitUntilSettled(mgr);
        int now = Volatile.Read(ref loads);
        // The drive isn't there, so it is scanned again all the same: no reason to start over once more.
        for (int i = 0; i < 3; i++) mgr.CheckDrivesNow();
        WaitUntilSettled(mgr);
        Assert.Equal(now, Volatile.Read(ref loads));
    }

    // ---- a share under another name ----

    const string Share = @"\\127.0.0.1\rock-preview-no-such-share";

    static DriveEntry ByShare() => new(Share + "\\", DriveKind.Network, "", "Q: from your normal session", true, Share, null);

    /// <summary>A database with the share's files saved under <paramref name="name"/>, as a scan in the past left them.</summary>
    void SaveShare(string name)
    {
        var host = new ScanSessionTests.Host();
        using var root = new FolderIndexer(host, name) { IsNetwork = true, Plan = new PlannedRoot(name, false, DriveKind.Network, true, true, false, Share) };
        int id = host.Index.Add(name, FileIndex.NoParent, FileAttributes.Directory, -1, 0, 0);
        int sub = host.Index.Add("Photos", id, FileAttributes.Directory, -1, 0, 0);
        host.Index.Add("cat.jpg", sub, FileAttributes.Normal, 5, 0, 0);
        long scanned = DateTime.UtcNow.AddMinutes(-5).ToFileTimeUtc();
        IndexDatabase.Save(Db, host.Index, [new DbRoot { Path = name, Kind = RootKind.Folder, JournalId = root.JournalPosition.JournalId, NextUsn = scanned, RootId = id }]);
    }

    [Fact]
    public void A_mapped_drive_without_its_letter_keeps_its_saved_files_with_the_server_off()
    {
        if (UnusedDriveLetter() is not { } letter) return;
        SaveShare(letter + ":");
        using (var mgr = Manager(() => [ByShare()]))
        {
            mgr.Start(new IndexSettings { DatabasePath = Db });
            WaitUntilSettled(mgr, 60_000);
            Assert.Equal([Share + "\\", Share + @"\Photos", Share + @"\Photos\cat.jpg"], Paths(mgr.Index));
            Assert.Equal(RootStatus.Offline, Assert.Single(mgr.GetRoots()).Status);
        }
        // Saved again, not thrown away: the next start has it by either name.
        var index = new FileIndex();
        Assert.Equal(Share, Assert.Single(IndexDatabase.Load(Db, index)!).Path);
        Assert.Equal(3, Paths(index).Length);
    }

    [Fact]
    public void A_letter_that_comes_while_running_takes_the_share_s_files_over()
    {
        if (UnusedDriveLetter() is not { } letter) return;
        SaveShare(Share);
        var drives = new List<DriveEntry> { ByShare() };
        using var mgr = Manager(() => [.. drives]);
        mgr.Start(new IndexSettings { DatabasePath = Db });
        WaitUntilSettled(mgr, 60_000);
        Assert.Contains(Share + @"\Photos\cat.jpg", Paths(mgr.Index));

        drives[0] = new DriveEntry(letter + ":\\", DriveKind.Network, "", "", true, Share, null);
        mgr.CheckDrivesNow();
        WaitUntilSettled(mgr, 60_000);
        Assert.Equal([$"{letter}:\\", $@"{letter}:\Photos", $@"{letter}:\Photos\cat.jpg"], Paths(mgr.Index));
        Assert.Equal(letter + ":\\", Assert.Single(mgr.GetRoots()).Path);
    }

    [Fact]
    public void A_folder_in_the_share_is_not_the_share()
    {
        SaveShare(@"Q:\Work"); // a folder added in Settings, on the same mapped drive
        using var mgr = Manager(() => [ByShare()]);
        mgr.Start(new IndexSettings { DatabasePath = Db });
        WaitUntilSettled(mgr, 60_000);
        Assert.DoesNotContain(Paths(mgr.Index), p => p.Contains("cat.jpg", StringComparison.Ordinal));
    }

    // ---- a drive pulled out and back ----

    [Fact]
    public void A_drive_back_before_anyone_looked_is_picked_up_with_what_changed_and_watched_again()
    {
        string usb = Folder("usb");
        Write(Path.Combine(usb, "a.txt"));
        using var mgr = Manager(() => [FakeDrive(usb, DriveKind.Removable)]);
        mgr.Start(new IndexSettings { DatabasePath = Db });
        WaitUntilSettled(mgr);

        mgr.DriveGoneForTest(usb);
        Write(Path.Combine(usb, "while away.txt")); // nothing is open on it now
        mgr.CheckDrivesNow();
        WaitUntilSettled(mgr);
        Assert.Equal(Expected(usb, "a.txt", "while away.txt"), Paths(mgr.Index));
        Assert.Equal(RootStatus.Ready, Assert.Single(mgr.GetRoots()).Status);
        Write(Path.Combine(usb, "back.txt"));
        Assert.True(WaitFor(() => Has(mgr, Path.Combine(usb, "back.txt"))), "not watched any more");
    }

    [Fact]
    public void A_drive_pulled_out_for_good_is_dropped()
    {
        string usb = Folder("usb"), disk = Folder("disk");
        Write(Path.Combine(usb, "a.txt"));
        Write(Path.Combine(disk, "b.txt"));
        var drives = new List<DriveEntry> { FakeDrive(disk), FakeDrive(usb, DriveKind.Removable) };
        using var mgr = Manager(() => [.. drives]);
        mgr.Start(new IndexSettings { DatabasePath = Db });
        WaitUntilSettled(mgr);
        mgr.DriveGoneForTest(usb);
        drives.RemoveAt(1);
        mgr.CheckDrivesNow();
        WaitUntilSettled(mgr);
        Assert.Equal(Expected(disk, "b.txt"), Paths(mgr.Index));
    }

    // ---- a folder that isn't there at the start ----

    [Fact]
    public void A_folder_made_only_after_the_start_is_found()
    {
        string later = Path.Combine(_dir, "later");
        long ahead = 0;
        using var mgr = Manager(() => []);
        mgr.RootTicks = () => Environment.TickCount64 + Interlocked.Read(ref ahead);
        mgr.Start(new IndexSettings { DatabasePath = Db, Folders = { later } });
        WaitUntilSettled(mgr);
        Write(Path.Combine(later, "here now.txt"));
        Interlocked.Add(ref ahead, 60_000); // the watcher is tried again after 30 seconds
        Assert.True(WaitFor(() => { mgr.CheckDrivesNow(); return Has(mgr, Path.Combine(later, "here now.txt")); }), "never found");
    }

    [Fact]
    public void A_drive_compared_quietly_keeps_no_other_drive_s_scan_on_the_screen()
    {
        string slow = Folder("slow"), other = Folder("other");
        if (NoJournal(slow)) return;
        Write(Path.Combine(slow, "a.txt"));
        Write(Path.Combine(other, "b.txt"));
        long ahead = 0;
        int waiting = 0;
        using var go = new ManualResetEventSlim(true);
        using var mgr = Manager(() => [FakeDrive(slow)]);
        mgr.RootTicks = () => Environment.TickCount64 + Interlocked.Read(ref ahead);
        mgr.JournalSource = f =>
        {
            if (!go.IsSet && f.StartsWith(slow, StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref waiting);
                go.Wait();
            }
            return FolderJournal.TryOpen(f);
        };
        mgr.Start(new IndexSettings { DatabasePath = Db });
        WaitUntilSettled(mgr);
        try
        {
            go.Reset();
            Interlocked.Add(ref ahead, FolderIndexer.LookEveryMs);
            Assert.True(WaitFor(() => { mgr.CheckDrivesNow(); return Volatile.Read(ref waiting) > 0; }), "never looked");
            var states = new ConcurrentQueue<IndexState>();
            mgr.StateChanged += () => states.Enqueue(mgr.State);
            mgr.Apply(new IndexSettings { DatabasePath = Db, Folders = { other } });
            Assert.True(WaitFor(() => { mgr.CheckDrivesNow(); return Has(mgr, Path.Combine(other, "b.txt")) && mgr.State == IndexState.Ready; }),
                $"{mgr.State}: {mgr.StatusText}");
            Assert.Contains(IndexState.Scanning, states);
        }
        finally { go.Set(); }
        Assert.True(mgr.WaitForBackgroundWork(10_000));
        Assert.Equal(IndexState.Ready, mgr.State);
    }

    // ---- memory ----

    // It renumbers the rows chosen in the results, which are let go of then: not under the hands of somebody working.
    [Fact]
    public void Removed_entries_are_cleared_once_nobody_is_at_the_PC()
    {
        string data = Folder("data");
        Write(Path.Combine(data, "a.txt"));
        long idle = 0;
        using var mgr = Manager(() => [FakeDrive(data)]);
        mgr.CompactLookEveryMs = 0;
        mgr.IdleTime = () => TimeSpan.FromMinutes(Interlocked.Read(ref idle));
        mgr.Start(new IndexSettings { DatabasePath = Db });
        WaitUntilSettled(mgr);
        int root = Enumerable.Range(0, mgr.Index.Count).First(i => mgr.Index.IsAlive(i) && mgr.Index.Parent(i) == FileIndex.NoParent);
        int first = -1;
        mgr.Index.BulkAdd(b => { for (int i = 0; i < 300_000; i++) { int id = b.Add("t" + i, root, FileAttributes.Normal, 1, 0, 0); if (first < 0) first = id; } });
        mgr.Index.Remove([.. Enumerable.Range(first, 60_000)]);
        long generation = mgr.Index.Generation;
        for (int i = 0; i < 5; i++) mgr.CheckDrivesNow();
        Assert.True(mgr.Index.StillAt(generation));
        Assert.True(mgr.Index.DeadCount >= 60_000);
        Interlocked.Exchange(ref idle, 10);
        Assert.True(WaitFor(() => { mgr.CheckDrivesNow(); return mgr.Index.DeadCount == 0; }), "never cleared");
        Assert.False(mgr.Index.StillAt(generation));

        // A third of the index: at once, whoever is there.
        Interlocked.Exchange(ref idle, 0);
        first = Enumerable.Range(0, mgr.Index.Count).First(i => mgr.Index.Name(i) == "t60000");
        mgr.Index.Remove([.. Enumerable.Range(first, 100_000)]);
        Assert.True(WaitFor(() => { mgr.CheckDrivesNow(); return mgr.Index.DeadCount == 0; }), "never cleared");
    }

    [Fact]
    public void Removed_entries_are_cleared_while_the_app_runs()
    {
        string data = Folder("data");
        Write(Path.Combine(data, "a.txt"));
        using var mgr = Manager(() => [FakeDrive(data)]);
        mgr.CompactLookEveryMs = 0;
        mgr.Start(new IndexSettings { DatabasePath = Db });
        WaitUntilSettled(mgr);
        // Files made and deleted, as builds and installs do all day: added and removed, their slots stay.
        int root = Enumerable.Range(0, mgr.Index.Count).First(i => mgr.Index.IsAlive(i) && mgr.Index.Parent(i) == FileIndex.NoParent);
        int first = -1;
        mgr.Index.BulkAdd(b => { for (int i = 0; i < 60_000; i++) { int id = b.Add("t" + i, root, FileAttributes.Normal, 1, 0, 0); if (first < 0) first = id; } });
        mgr.Index.Remove([.. Enumerable.Range(first, 60_000)]);
        Assert.True(mgr.Index.DeadCount >= 60_000);
        Assert.True(WaitFor(() => { mgr.CheckDrivesNow(); return mgr.Index.DeadCount == 0; }), "never cleared");
        Assert.Equal(Expected(data, "a.txt"), Paths(mgr.Index));
        Write(Path.Combine(data, "b.txt"));
        Assert.True(WaitFor(() => Has(mgr, Path.Combine(data, "b.txt"))));
    }
}
