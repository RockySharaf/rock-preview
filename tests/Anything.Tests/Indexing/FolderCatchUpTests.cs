using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Anything.Core;
using Anything.Core.Indexing;
using Microsoft.Win32.SafeHandles;
using static Anything.Tests.Indexing.DriveIndexingTestSupport;

namespace Anything.Tests.Indexing;

/// <summary>
/// A scanned folder catches up from the drive's change journal: whatever changed while the app was closed, the index ends
/// up as a scan of the whole folder would leave it, though only the changed folders are read again. On a drive without a
/// journal (or where this account can't read it) the tests with the real one have nothing to check and pass.
/// </summary>
public sealed class FolderCatchUpTests : IDisposable
{
    readonly string _root = Directory.CreateTempSubdirectory("anything-journal-").FullName;
    readonly string _outside = Directory.CreateTempSubdirectory("anything-journal-out-").FullName;

    public void Dispose()
    {
        Tidy(_root);
        Tidy(_outside);
    }

    /// <summary>Deletes a test's folder, trying again for a moment: what was just followed can still be held open.</summary>
    internal static void Tidy(string folder)
    {
        for (int i = 0; i < 40 && Directory.Exists(folder); i++)
            try { Directory.Delete(folder, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Thread.Sleep(50); }
    }

    string At(string relative) => Path.Combine(_root, relative);
    string Out(string relative) => Path.Combine(_outside, relative);

    /// <summary>Whether a drive without a journal leaves nothing to check here.</summary>
    static bool NoJournal(string folder)
    {
        using var journal = FolderJournal.TryOpen(folder);
        return journal == null || !journal.TryQuery(out _);
    }

    FolderIndexer Indexer(ScanSessionTests.Host host, Func<string, IFolderJournal?>? journal = null) =>
        new(host, _root) { Journal = journal ?? FolderJournal.TryOpen };

    /// <summary>What the app does when it is closed and started again: a new index with the saved entries and position.</summary>
    static LoadedRoot Reload(FileIndex from, FolderIndexer root, FileIndex into, RootKind kind = RootKind.Folder, long? wholeRead = null)
    {
        string file = Path.Combine(Directory.CreateTempSubdirectory("anything-journal-db-").FullName, "index.db");
        try
        {
            ulong id;
            long usn, read;
            lock (root.Sync) ((id, usn), read) = (root.JournalPosition, wholeRead ?? root.WholeReadUtc);
            IndexDatabase.Save(file, from, [new DbRoot { Path = root.RootName, Kind = RootKind.Folder, JournalId = id, NextUsn = usn, WholeReadUtc = read, RootId = root.RootId }]);
            var loaded = Assert.Single(IndexDatabase.Load(file, into)!);
            return kind == RootKind.Folder ? loaded : new LoadedRoot { Path = loaded.Path, Kind = kind, JournalId = id, NextUsn = usn, RootId = loaded.RootId, Ids = loaded.Ids, Frns = [.. loaded.Ids.Select(_ => -1L)] };
        }
        finally { try { Directory.Delete(Path.GetDirectoryName(file)!, true); } catch { } }
    }

    /// <summary>Everything the index says about each entry (but a folder's dates, which NTFS writes down late), by path.</summary>
    static string[] Everything(FileIndex index)
    {
        index.Lock.EnterReadLock();
        try
        {
            return [.. Enumerable.Range(0, index.Count).Where(index.IsAlive)
                .Select(i => index.IsDirectory(i) ? $"{index.GetFullPath(i)} [{index.Attributes(i)}]"
                    : $"{index.GetFullPath(i)} [{index.Attributes(i)}] {index.Size(i)} {index.Modified(i)} {index.Created(i)}")
                .Order(StringComparer.Ordinal)];
        }
        finally { index.Lock.ExitReadLock(); }
    }

    string[] FreshScan(ExclusionFilter? filter = null)
    {
        var host = new ScanSessionTests.Host(filter);
        using var root = new FolderIndexer(host, _root);
        root.Scan(CancellationToken.None);
        return Everything(host.Index);
    }

    /// <summary>The index has what a scan of everything finds now: nothing missing (-), nothing left over or old (+).</summary>
    void AsAFreshScan(FileIndex index, ExclusionFilter? filter = null)
    {
        string[] expected = FreshScan(filter), actual = Everything(index);
        if (actual.SequenceEqual(expected)) return;
        Assert.Fail(string.Join('\n', actual.Except(expected).Select(e => "+ " + e).Concat(expected.Except(actual).Select(e => "- " + e))
            .Concat(actual.GroupBy(e => e).Where(g => g.Count() > 1).Select(g => $"{g.Count()} times {g.Key}")).Take(20)).Replace(_root, ""));
    }

    /// <summary>
    /// Scans, "closes", makes the changes with nothing watching, "starts" again and catches up. The index then has what a
    /// fresh scan has, and the folders weren't read as a whole (unless <paramref name="whole"/> says they should be).
    /// </summary>
    void CatchesUp(Action changes, ExclusionFilter? filter = null, bool whole = false, Func<string, IFolderJournal?>? journal = null)
    {
        if (journal == null && NoJournal(_root)) return;
        var before = new ScanSessionTests.Host(filter);
        var after = new ScanSessionTests.Host(filter);
        LoadedRoot loaded;
        using (var first = Indexer(before))
        {
            first.Scan(CancellationToken.None);
            first.StopMonitoring();
            Assert.NotEqual(0UL, first.JournalPosition.JournalId);
            loaded = Reload(before.Index, first, after.Index);
        }
        changes();
        using var root = Indexer(after, journal);
        root.AttachLoaded(loaded);
        Assert.True(root.Complete);
        bool readWhole = false;
        root.BeforeSwapForTest = () => readWhole = true;
        root.Scan(CancellationToken.None);
        root.StopMonitoring();
        root.ProcessPending();
        Assert.Equal(whole, readWhole);
        AsAFreshScan(after.Index, filter);
        Assert.Single(after.Index.CountByRoot());
        Assert.True(root.Complete);
        Assert.Equal(RootStatus.Ready, root.Status);
    }

    [Fact]
    public void Files_made_changed_renamed_and_deleted_while_closed()
    {
        Write(At(@"docs\keep.txt"));
        Write(At(@"docs\grows.txt"), "1");
        Write(At(@"docs\old name.txt"), "renamed");
        Write(At(@"docs\gone.txt"));
        Write(At(@"deep\a\b\c\far.txt"));
        Write(At(@"quiet\same.txt"));
        CatchesUp(() =>
        {
            Write(At(@"docs\new.txt"), "new");
            File.AppendAllText(At(@"docs\grows.txt"), " and more");
            File.Move(At(@"docs\old name.txt"), At(@"docs\new name.txt"));
            File.Delete(At(@"docs\gone.txt"));
            File.Move(At(@"docs\keep.txt"), At(@"deep\a\keep.txt"));
            File.SetAttributes(At(@"deep\a\b\c\far.txt"), FileAttributes.Hidden);
            Write(At("in the root.txt"));
        });
    }

    [Fact]
    public void Folders_made_and_deleted_with_everything_in_them()
    {
        for (int i = 0; i < 20; i++) Write(At($@"tree\s{i}\f.txt"));
        Write(At(@"other\x.txt"));
        CatchesUp(() =>
        {
            Directory.Delete(At("tree"), true);
            for (int i = 0; i < 60; i++) Write(At($@"made\n{i % 7}\m{i}\f{i}.txt"), new string('x', i));
            Directory.CreateDirectory(At(@"made\empty\inside"));
        });
    }

    [Fact]
    public void A_folder_deleted_and_made_again_holds_only_its_new_files()
    {
        Write(At(@"build\out\old.dll"));
        Write(At(@"build\out\sub\older.dll"));
        Write(At(@"build\stays.txt"));
        CatchesUp(() =>
        {
            Directory.Delete(At(@"build\out"), true);
            Directory.CreateDirectory(At(@"build\out\sub")); // the same names, nothing in them
        });
    }

    [Fact]
    public void A_folder_moved_in_is_read_with_all_it_holds()
    {
        // Moving a folder leaves nothing in the journal about the files in it.
        Write(At("a.txt"));
        Write(Out(@"pack\one\two\file.txt"));
        Write(Out(@"pack\top.txt"));
        if (NoJournal(_outside)) return;
        CatchesUp(() => Directory.Move(Out("pack"), At("pack")));
    }

    [Fact]
    public void Folders_that_swap_names_keep_their_own_files()
    {
        Write(At(@"a\from a.txt"));
        Write(At(@"a\sub\deep in a.txt"));
        Write(At(@"b\from b.txt"));
        Write(At(@"b\sub\deep in b.txt"));
        CatchesUp(() =>
        {
            Directory.Move(At("a"), At("tmp"));
            Directory.Move(At("b"), At("a"));
            Directory.Move(At("tmp"), At("b"));
        });
    }

    [Fact]
    public void A_folder_moved_deeper_and_changed_after_the_move()
    {
        Write(At(@"src\app\main.cs"));
        Write(At(@"src\app\old.cs"));
        Write(At(@"archive\2025\x.txt"));
        CatchesUp(() =>
        {
            Directory.Move(At(@"src\app"), At(@"archive\2025\app"));
            Write(At(@"archive\2025\app\added.cs"));
            File.Delete(At(@"archive\2025\app\old.cs"));
            Directory.Move(At("archive"), At("attic"));
            Write(At(@"attic\2025\app\later\z.cs"));
        });
    }

    [Fact]
    public void A_folder_moved_out_is_gone_with_everything_in_it()
    {
        Write(At(@"out\one\a.txt"));
        Write(At(@"stay\b.txt"));
        CatchesUp(() => Directory.Move(At("out"), Out("out")));
    }

    [Fact]
    public void A_name_that_changed_only_in_case_shows_as_it_is()
    {
        Write(At(@"photos\img.jpg"));
        CatchesUp(() =>
        {
            File.Move(At(@"photos\img.jpg"), At(@"photos\IMG.JPG"));
            Directory.Move(At("photos"), At("Photos"));
        });
    }

    [Fact]
    public void A_file_where_a_folder_was_and_a_folder_where_a_file_was()
    {
        Write(At(@"was a folder\x.txt"));
        Write(At("was a file"));
        CatchesUp(() =>
        {
            Directory.Delete(At("was a folder"), true);
            Write(At("was a folder"));
            File.Delete(At("was a file"));
            Write(At(@"was a file\y.txt"));
        });
    }

    [Fact]
    public void A_folder_that_became_a_link_has_nothing_below_it_any_more()
    {
        Write(At(@"place\inside.txt"));
        Write(Out(@"target\behind the link.txt"));
        CatchesUp(() =>
        {
            Directory.Delete(At("place"), true);
            Junction(At("place"), Out("target"));
        });
    }

    [Fact]
    public void Left_out_folders_and_hidden_files_stay_left_out()
    {
        Write(At(@"node_modules\pkg\index.js"));
        Write(At(@"src\a.cs"));
        Write(At(@"src\turns hidden.cs"));
        Write(At(@"src\shows up.cs"));
        File.SetAttributes(At(@"src\shows up.cs"), FileAttributes.Hidden);
        var filter = new ExclusionFilter(new IndexSettings { ExcludeHidden = true, ExcludeFolders = { At("node_modules") } });
        CatchesUp(() =>
        {
            Write(At(@"node_modules\pkg\new.js"));
            Write(At(@"node_modules\other\new.js"));
            File.SetAttributes(At(@"src\turns hidden.cs"), FileAttributes.Hidden);
            File.SetAttributes(At(@"src\shows up.cs"), FileAttributes.Normal);
        }, filter);
    }

    [Fact]
    public void Nothing_changed_is_nothing_to_do()
    {
        Write(At(@"a\b.txt"));
        CatchesUp(() => { });
    }

    [Fact]
    public void Many_folders_at_once()
    {
        for (int i = 0; i < 700; i++) Write(At($@"many\d{i % 30}\e{i}\f.txt"));
        CatchesUp(() =>
        {
            for (int i = 0; i < 700; i += 2) File.Delete(At($@"many\d{i % 30}\e{i}\f.txt"));
            for (int i = 1; i < 700; i += 2) File.AppendAllText(At($@"many\d{i % 30}\e{i}\f.txt"), "more");
            Directory.Delete(At(@"many\d3"), true);
        });
    }

    [Fact]
    public void Another_folder_moved_to_the_root_s_own_path_is_read_as_a_whole_if_need_be()
    {
        Write(At(@"first\a.txt"));
        Write(Out(@"second\sub\b.txt"));
        CatchesUp(() =>
        {
            Directory.Move(_root, Out("away"));
            Directory.Move(Out("second"), _root);
        });
    }

    [Fact]
    public void More_changed_folders_than_the_limit_has_everything_read_again()
    {
        if (NoJournal(_root)) return;
        for (int i = 0; i < 12; i++) Write(At($@"d{i}\a.txt"));
        var host = new ScanSessionTests.Host();
        using var root = new FolderIndexer(host, _root) { Journal = FolderJournal.TryOpen, MaxChangedFolders = 5 };
        root.Scan(CancellationToken.None);
        root.StopMonitoring();
        for (int i = 0; i < 12; i++) Write(At($@"d{i}\b.txt"));
        bool readWhole = false;
        root.BeforeSwapForTest = () => readWhole = true;
        root.Scan(CancellationToken.None);
        root.StopMonitoring();
        Assert.True(readWhole);
        AsAFreshScan(host.Index);
    }

    /// <summary>
    /// A packaged app (the Store version, or whatever a packaged app starts, such as these tests at times) sees AppData
    /// through a filter that opens nothing by number: every start read a folder in there as a whole again.
    /// </summary>
    [Fact]
    public void What_changed_is_found_from_AppData_too()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (FolderJournal.Below(_root, appData) is not { Length: > 0 } here || NoJournal(appData)) return;
        using var journal = FolderJournal.TryOpen(appData)!;
        Assert.True(journal.TryQuery(out var info));
        Write(At("new.txt"));
        var records = new List<JournalRecord>();
        for (long from = info.NextUsn; journal.Read(info.JournalId, from, records, out long next) && next > from; from = next) { }
        Assert.Contains(records, r => journal.Locate(r.Folder, out string path) == Place.Found && path == here);
    }

    // ---- when the journal can't tell ----

    /// <summary>
    /// The real journal, but for what a test changes about it. <paramref name="silent"/>: it has nothing to tell, as about
    /// what another system wrote. <paramref name="located"/> gets each folder's path and place, and gives the place told.
    /// </summary>
    sealed class Changed(IFolderJournal real, Func<UsnJournalInfo, UsnJournalInfo>? info = null, Place? place = null, bool reads = true,
        Func<bool>? silent = null, Func<string, Place, Place>? located = null) : IFolderJournal
    {
        public bool TryQuery(out UsnJournalInfo now)
        {
            if (!real.TryQuery(out now)) return false;
            if (info != null) now = info(now);
            return true;
        }
        public bool Read(ulong journalId, long start, List<JournalRecord> into, out long next)
        {
            next = start;
            bool read = reads && real.TryQuery(out var now) && real.Read(now.JournalId, start, into, out next); // by its own id, whatever it is told as
            if (silent?.Invoke() == true) into.Clear();
            return read;
        }
        public Place Locate(FileNumber number, out string path)
        {
            var there = real.Locate(number, out path);
            return place ?? located?.Invoke(path, there) ?? there;
        }
        public bool IsInside(FileNumber number) => real.IsInside(number);
        public void Dispose() => real.Dispose();
    }

    public static TheoryData<string> Unusable => ["another journal", "too old", "unreadable", "no numbers", "none"];

    [Theory]
    [MemberData(nameof(Unusable))]
    public void A_journal_that_cannot_tell_has_everything_read_again(string why)
    {
        Write(At(@"a\old.txt"));
        IFolderJournal? Open(string folder)
        {
            if (why == "none") return null;
            var real = FolderJournal.TryOpen(folder);
            if (real == null) return null;
            return why switch
            {
                "another journal" => new Changed(real, i => i with { JournalId = i.JournalId + 1 }),
                "too old" => new Changed(real, i => i with { FirstUsn = i.NextUsn }),
                "unreadable" => new Changed(real, reads: false),
                _ => new Changed(real, place: Place.Unknown),
            };
        }
        CatchesUp(() => Write(At(@"a\new.txt")), whole: true, journal: Open);
    }

    [Fact]
    public void A_copy_read_from_the_file_table_is_caught_up_and_then_read_once_more()
    {
        if (NoJournal(_root)) return;
        Write(At(@"a\old.txt"));
        var before = new ScanSessionTests.Host();
        var after = new ScanSessionTests.Host();
        LoadedRoot loaded;
        using (var first = Indexer(before))
        {
            first.Scan(CancellationToken.None);
            first.StopMonitoring();
            loaded = Reload(before.Index, first, after.Index, RootKind.Ntfs);
        }
        Write(At(@"a\new.txt"));
        using var root = Indexer(after);
        root.AttachLoaded(loaded);
        Assert.False(root.Complete);
        Assert.Equal((0UL, 0L), root.JournalPosition); // saved now, it would still have to be read
        bool there = false;
        root.BeforeSwapForTest = () => there = Paths(after.Index).Contains(At(@"a\new.txt"));
        root.Scan(CancellationToken.None);
        root.StopMonitoring();
        Assert.True(there, "not caught up before the whole read");
        Assert.True(root.Complete);
        Assert.NotEqual(0UL, root.JournalPosition.JournalId);
        AsAFreshScan(after.Index);
    }

    [Fact]
    public void A_version_from_before_journals_reads_the_drive_again()
    {
        // Two versions share one database: to the older one a journal's id is another share's stamp, so it resumes nothing.
        if (NoJournal(_root)) return;
        Write(At("a.txt"));
        var before = new ScanSessionTests.Host();
        var after = new ScanSessionTests.Host();
        using var first = Indexer(before);
        first.Scan(CancellationToken.None);
        using var older = new FolderIndexer(after, _root); // no journal, as before
        older.AttachLoaded(Reload(before.Index, first, after.Index));
        Assert.False(older.Complete);
        Assert.Equal(0, older.LastScanUtc);
    }

    // ---- while the app runs ----

    // The Store version offers instant indexing because each start reads the drives again: only where that is so.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Only_a_drive_without_a_journal_is_read_again_at_each_start(bool journal)
    {
        if (journal && NoJournal(_root)) return;
        Write(At("file.txt"));
        using var drive = new FolderIndexer(new ScanSessionTests.Host(), _root)
        {
            Journal = journal ? FolderJournal.TryOpen : _ => null,
            Plan = new PlannedRoot(_root, Volume: true, DriveKind.Fixed, Network: false, Ready: true, Explicit: false),
        };
        Assert.False(drive.ReadAgainEachStart); // not read yet: not known
        drive.Scan(CancellationToken.None);
        Assert.Equal(!journal, drive.ReadAgainEachStart);
        // A folder added in Settings, or a USB drive: nothing instant indexing would change.
        using var folder = new FolderIndexer(new ScanSessionTests.Host(), _root) { Plan = new PlannedRoot(_root, false, DriveKind.Fixed, false, true, true) };
        folder.Scan(CancellationToken.None);
        Assert.False(folder.ReadAgainEachStart);
    }

    [Fact]
    public void Keeping_up_finds_what_the_watcher_missed()
    {
        if (NoJournal(_root)) return;
        Write(At(@"a\old.txt"));
        long now = 1_000_000;
        var host = new ScanSessionTests.Host();
        using var root = new FolderIndexer(host, _root) { Journal = FolderJournal.TryOpen, Ticks = () => now };
        root.Scan(CancellationToken.None);
        root.StopMonitoring(); // nothing watches from here
        Assert.True(root.HasJournal);
        var position = root.JournalPosition;
        Write(At(@"a\missed.txt"));
        File.Delete(At(@"a\old.txt"));

        root.KeepUp(CancellationToken.None); // not time yet
        Assert.Contains(At(@"a\old.txt"), Paths(host.Index));
        now += FolderIndexer.FollowEveryMs;
        root.KeepUp(CancellationToken.None);
        AsAFreshScan(host.Index);
        Assert.True(root.JournalPosition.NextUsn > position.NextUsn);
        Assert.Equal(RootStatus.Ready, root.Status);
        Assert.Empty(host.Rescans);
    }

    [Fact]
    public void A_journal_lost_while_running_is_followed_again_after_all_folders_were_compared()
    {
        if (NoJournal(_root)) return;
        Write(At("a.txt"));
        long now = 1_000_000;
        ulong other = 0;
        var host = new ScanSessionTests.Host();
        using var root = new FolderIndexer(host, _root)
        {
            Journal = f => FolderJournal.TryOpen(f) is { } real ? new Changed(real, i => i with { JournalId = i.JournalId + other }) : null,
            Ticks = () => now,
        };
        root.Scan(CancellationToken.None);
        other = 1; // Windows started another journal
        now += FolderIndexer.FollowEveryMs;
        root.KeepUp(CancellationToken.None);
        Assert.Equal(0UL, root.JournalPosition.JournalId);
        Assert.True(root.HasJournal);
        root.StopMonitoring();
        Write(At("b.txt"));
        root.KeepUp(CancellationToken.None);
        Assert.Equal(0UL, root.JournalPosition.JournalId); // the watcher has everything: no hurry
        now += 60 * 60_000;
        root.KeepUp(CancellationToken.None);
        root.StopMonitoring();
        Assert.NotEqual(0UL, root.JournalPosition.JournalId);
        AsAFreshScan(host.Index);
        Assert.Empty(host.Rescans); // done quietly
        Assert.Equal(RootStatus.Ready, root.Status);

        // Followed again from there.
        Write(At("c.txt"));
        now += FolderIndexer.FollowEveryMs;
        root.KeepUp(CancellationToken.None);
        AsAFreshScan(host.Index);
    }

    [Fact]
    public void The_database_is_due_once_half_of_the_journal_has_gone_by()
    {
        if (NoJournal(_root)) return;
        Write(At("a.txt"));
        long now = 1_000_000, first = -1;
        var host = new ScanSessionTests.Host();
        using var root = new FolderIndexer(host, _root)
        {
            // A journal that keeps very little.
            Journal = f => FolderJournal.TryOpen(f) is { } real ? new Changed(real, i => first < 0 ? i : i with { FirstUsn = first }) : null,
            Ticks = () => now,
        };
        root.Scan(CancellationToken.None);
        Assert.True(root.SaveDue); // never saved with a position
        lock (root.Sync) root.Saved();
        Assert.False(root.SaveDue);
        first = root.JournalPosition.NextUsn;
        for (int i = 0; i < 20; i++) Write(At($"b{i}.txt"));
        now += FolderIndexer.FollowEveryMs;
        root.KeepUp(CancellationToken.None);
        Assert.True(root.SaveDue);
        lock (root.Sync) root.Saved();
        Assert.False(root.SaveDue);
    }

    // ---- folders that can't be read as they were ----

    long _now = 1_000_000;

    /// <summary>A root just read, to be followed from here on with nothing watching it, at the pace of <see cref="_now"/>.</summary>
    FolderIndexer Read(ScanSessionTests.Host host, Func<IFolderJournal, IFolderJournal>? journal = null)
    {
        var root = new FolderIndexer(host, _root)
        {
            Journal = f => FolderJournal.TryOpen(f) is { } real ? journal?.Invoke(real) ?? real : null,
            Ticks = () => _now, NobodyThere = () => true, OnPortableDrive = _ => false,
        };
        root.Scan(CancellationToken.None);
        root.StopMonitoring();
        root.ForgetEvents(); // Windows can tell late of a folder made just before the scan
        return root;
    }

    void Follow(FolderIndexer root)
    {
        _now += FolderIndexer.FollowEveryMs;
        root.KeepUp(CancellationToken.None);
    }

    [Fact]
    public void A_folder_replaced_by_a_link_in_between_is_not_read_through_the_link()
    {
        if (NoJournal(_root)) return;
        Write(At(@"place\inside.txt"));
        Write(Out(@"target\behind the link.txt"));
        var host = new ScanSessionTests.Host();
        bool first = false, replaced = false;
        // Found as a folder, and a link by the time it is listed. (What the folder above tells of it comes later.)
        using var root = Read(host, real => new Changed(real, located: (path, place) =>
        {
            if (!first) return place;
            if (path == "") return Place.Gone;
            if (path != "place" || replaced) return place;
            replaced = true;
            Directory.Delete(At("place"), true);
            Junction(At("place"), Out("target"));
            return place;
        }));
        Write(At(@"place\new.txt"));
        first = true;
        Follow(root);
        first = false;
        Assert.True(replaced);
        Assert.DoesNotContain(At(@"place\behind the link.txt"), Paths(host.Index));
        Follow(root);
        AsAFreshScan(host.Index);
        Assert.DoesNotContain(At(@"place\inside.txt"), Paths(host.Index));
    }

    [Fact]
    public void The_drive_Windows_is_on_is_not_one_that_is_unplugged()
    {
        Assert.False(Drives.CanBeUnplugged(Environment.SystemDirectory));
        foreach (string nowhere in (string[])["", "?", "C:", @"1:\", new string('a', 40_000)]) Assert.False(Drives.CanBeUnplugged(nowhere));
    }

    /// <summary>Takes this account the right to list a folder, or gives it back.</summary>
    static void Refuse(string folder, bool refused)
    {
        var info = new DirectoryInfo(folder);
        var rules = info.GetAccessControl();
        var rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
        if (refused) rules.AddAccessRule(rule);
        else rules.RemoveAccessRuleSpecific(rule);
        info.SetAccessControl(rules);
    }

    // Whether Windows still opens it by its number depends on more than its own permissions.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_folder_this_account_may_not_list_any_more_has_nothing_in_it(bool notByNumberEither)
    {
        if (NoJournal(_root)) return;
        Write(At(@"shared\private\a.txt"));
        Write(At(@"shared\private\sub\b.txt"));
        Write(At(@"shared\open\c.txt"));
        Write(At("d.txt"));
        IFolderJournal? Open(string folder) => FolderJournal.TryOpen(folder) is { } real
            ? new Changed(real, located: (path, place) => notByNumberEither && path.StartsWith(@"shared\private") ? Place.Denied : place) : null;
        try
        {
            CatchesUp(() => Refuse(At(@"shared\private"), true), journal: Open);
            Assert.DoesNotContain(FreshScan(), e => e.Contains("a.txt"));
        }
        finally { Refuse(At(@"shared\private"), false); }
    }

    [Fact]
    public void A_folder_this_account_may_list_now_is_read_with_all_it_holds()
    {
        Write(At(@"shared\private\a.txt"));
        Write(At(@"shared\private\sub\b.txt"));
        Refuse(At(@"shared\private"), true);
        bool given = false;
        try
        {
            CatchesUp(() =>
            {
                Refuse(At(@"shared\private"), false);
                given = true;
            });
        }
        finally { if (!given) Refuse(At(@"shared\private"), false); }
        Assert.Contains(FreshScan(), e => e.Contains("b.txt"));
    }

    /// <summary>Opens a folder for this handle alone: nobody else can list it until it is closed.</summary>
    static SafeFileHandle Alone(string folder)
    {
        var handle = CreateFileW(folder, 0x80000000 /* GENERIC_READ */, 0, 0, 3 /* OPEN_EXISTING */, 0x02000000 /* BACKUP_SEMANTICS */, 0);
        Assert.False(handle.IsInvalid);
        Assert.ThrowsAny<IOException>(() => Directory.GetFileSystemEntries(folder));
        return handle;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_folder_in_use_is_tried_again_until_it_can_be_listed(bool duringTheWholeRead)
    {
        if (NoJournal(_root)) return;
        Write(At(@"busy\old.txt"));
        Write(At(@"busy\sub\older.txt"));
        var host = new ScanSessionTests.Host();
        FolderIndexer root;
        if (duringTheWholeRead)
        {
            using (Alone(At("busy"))) root = Read(host);
            Assert.DoesNotContain(At(@"busy\old.txt"), Paths(host.Index));
        }
        else
        {
            root = Read(host);
            Assert.NotEqual(0, root.WholeReadUtc);
            Write(At(@"busy\new.txt"));
            using (Alone(At("busy"))) Follow(root);
            Assert.DoesNotContain(At(@"busy\new.txt"), Paths(host.Index));
            Assert.Contains(At(@"busy\sub\older.txt"), Paths(host.Index)); // not taken for gone
        }
        using (root)
        {
            Assert.Equal(0, root.WholeReadUtc); // closed now, the next start would look at every folder
            _now += FolderIndexer.LookEveryMs;
            root.KeepUp(CancellationToken.None); // the journal has nothing new
            AsAFreshScan(host.Index);
            Assert.NotEqual(0, root.WholeReadUtc);
        }
    }

    [Fact]
    public void A_folder_that_stays_in_use_is_not_tried_for_ever()
    {
        if (NoJournal(_root)) return;
        Write(At(@"busy\old.txt"));
        Write(At(@"free\old.txt"));
        var host = new ScanSessionTests.Host();
        using var root = Read(host);
        Write(At(@"busy\new.txt"));
        using (Alone(At("busy")))
        {
            Follow(root);
            Assert.Equal(0, root.WholeReadUtc);
            for (int i = 0; i < 4; i++) root.KeepUp(CancellationToken.None);
            Assert.NotEqual(0, root.WholeReadUtc);
            Write(At(@"free\new.txt"));
            Follow(root); // everything else goes on
            Assert.Contains(At(@"free\new.txt"), Paths(host.Index));
        }
        // Changed once more, it is read as a whole.
        Write(At(@"busy\newer.txt"));
        Follow(root);
        AsAFreshScan(host.Index);
    }

    [Fact]
    public void A_new_folder_is_read_while_changes_go_on_and_none_of_them_is_lost()
    {
        if (NoJournal(_root)) return;
        Write(At("a.txt"));
        var host = new ScanSessionTests.Host();
        using var root = Read(host);
        Write(At(@"new\one.txt"));
        Write(At(@"new\two.txt"));
        Write(At(@"new\sub\three.txt"));
        int read = 0;
        bool held = false;
        root.NewFolderReadForTest = path =>
        {
            held |= Monitor.IsEntered(root.Sync); // a save, an exit and the watcher wait for that
            if (read++ > 0) return;
            Assert.Equal(At("new"), path);
            // Too late for the listing just made, too early for the watcher to find a place for them.
            File.Delete(At(@"new\one.txt"));
            Write(At(@"new\sub\four.txt"));
            Directory.Move(At(@"new\sub"), At(@"new\renamed"));
        };
        Follow(root);
        Assert.InRange(read, 1, 3);
        Assert.False(held);
        AsAFreshScan(host.Index);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void After_too_many_changes_the_new_copy_is_used_only_if_the_journal_still_has_them_all(bool has)
    {
        if (NoJournal(_root)) return;
        Write(At("a.txt"));
        Write(At("doomed.txt"));
        var host = new ScanSessionTests.Host();
        long first = -1;
        using var root = new FolderIndexer(host, _root)
        {
            MaxSessionPaths = 10, MaxChangedFolders = 0, // every scan reads everything
            Journal = f => FolderJournal.TryOpen(f) is { } real ? new Changed(real, i => first < 0 ? i : i with { FirstUsn = first }) : null,
        };
        root.Scan(CancellationToken.None);
        int copy = root.RootId;
        Write(At("b.txt"));
        root.BeforeSwapForTest = () =>
        {
            for (int i = 0; i < 20; i++) Write(At($"many{i:D2}.txt"));
            File.Delete(At("doomed.txt"));
            Assert.True(WaitFor(() => Paths(host.Index).Contains(At("many19.txt")) && !Paths(host.Index).Contains(At("doomed.txt"))), "not shown during the scan");
            if (has) return;
            using var journal = FolderJournal.TryOpen(_root)!;
            Assert.True(journal.TryQuery(out var now));
            first = now.NextUsn; // so much was written that Windows has dropped the start of it
        };
        root.Scan(CancellationToken.None);
        root.StopMonitoring();
        Assert.Equal(has, copy != root.RootId);
        Assert.Equal(has ? [] : ["many changes while it was read"], host.Rescans);
        // Either way everything is there: put right from the journal, or shown all along on the copy that stays.
        AsAFreshScan(host.Index);
    }

    [Fact]
    public void Nothing_is_compared_by_other_rules_than_the_entries_were_made_by()
    {
        // The exclusions were changed and a whole read is about to start. Changed back before it did, it would not come, and
        // what a comparison by the new ones took out would stay missing.
        if (NoJournal(_root)) return;
        Write(At("a.txt"));
        Write(At("b.tmp"));
        var host = new ScanSessionTests.Host(new ExclusionFilter(new IndexSettings { ExcludePatterns = { "*.tmp" } }));
        using var root = Read(host);
        root.RulesStamp = host.Filter.Stamp + 1;
        Write(At("c.txt"));
        Follow(root);
        Assert.DoesNotContain(At("c.txt"), Paths(host.Index));
        root.RulesStamp = host.Filter.Stamp;
        Follow(root);
        Assert.Equal(Expected(_root, "a.txt", "c.txt"), Paths(host.Index));
    }

    /// <summary>Makes an empty folder tell upper from lower case, as Linux programs want it. False where Windows won't.</summary>
    static bool CaseSensitive(string folder)
    {
        Directory.CreateDirectory(folder);
        using var handle = CreateFileW(folder, 0x100 /* WRITE_ATTRIBUTES */, 7, 0, 3, 0x02000000, 0);
        int on = 1;
        return !handle.IsInvalid && NtSetInformationFile(handle, out _, ref on, 4, 71 /* FileCaseSensitiveInformation */) == 0;
    }

    [Fact]
    public void Names_that_differ_only_in_case_are_two_files()
    {
        if (!CaseSensitive(At("linux"))) return;
        Write(At(@"linux\readme"), "1");
        Write(At(@"linux\README"), "22");
        Write(At(@"linux\Lib\upper.txt"));
        Write(At(@"linux\lib\lower.txt"));
        Write(At(@"linux\only.txt"));
        CatchesUp(() =>
        {
            File.AppendAllText(At(@"linux\README"), "333");
            Write(At(@"linux\Makefile"), "1");
            Write(At(@"linux\makefile"), "22");
            Write(At(@"linux\lib\sub\made.txt"));
            Write(At(@"linux\Lib\upper too.txt"));
            Write(At(@"linux\LIB\another.txt"));
        });
        CatchesUp(() =>
        {
            // One of each pair goes: the other stays, with its own files.
            File.Delete(At(@"linux\readme"));
            File.Delete(At(@"linux\Makefile"));
            Directory.Delete(At(@"linux\Lib"), true);
            Directory.Delete(At(@"linux\LIB"), true);
            Write(At(@"linux\ONLY.txt"), "another");
        });
        CatchesUp(() =>
        {
            File.Delete(At(@"linux\only.txt"));
            File.Move(At(@"linux\lib\lower.txt"), At(@"linux\lib\LOWER.txt"));
        });
        // Folders renamed in case only, with changes in them after that.
        Write(At(@"plain\inner\x.txt"));
        CatchesUp(() =>
        {
            Directory.Move(At(@"plain\inner"), At(@"plain\Inner"));
            Directory.Move(At("plain"), At("Plain"));
            Write(At(@"Plain\Inner\y.txt"));
            Write(At(@"Plain\Inner\new\z.txt"));
        });
    }

    [Fact]
    public void Two_folders_that_differ_only_in_case_keep_their_own_files_while_watched()
    {
        // The watcher takes one for the other; the journal puts it right.
        if (!CaseSensitive(At("linux")) || NoJournal(_root)) return;
        Write(At(@"linux\lib\lower.txt"));
        var host = new ScanSessionTests.Host();
        using var root = new FolderIndexer(host, _root) { Journal = FolderJournal.TryOpen, WatchBuffer = 1 << 20, Ticks = () => _now, OnPortableDrive = _ => false };
        root.Scan(CancellationToken.None);
        root.StartMonitoring();
        Write(At(@"linux\LIB\upper.txt"));
        Write(At(@"linux\LIB\deep\upper too.txt"));
        Write(At("last.txt"));
        Assert.True(WaitFor(() => Paths(host.Index).Contains(At("last.txt"))));
        root.StopMonitoring();
        Follow(root);
        AsAFreshScan(host.Index);
    }

    [Fact]
    public void When_a_file_was_only_read_its_date_follows()
    {
        if (NoJournal(_root)) return;
        Write(At(@"a\read.txt"));
        Write(At(@"a\not.txt"));
        var host = new ScanSessionTests.Host();
        host.Index.Configure(dateAccessed: true, folderSizes: false, recentChanges: false);
        using var root = Read(host);
        var file = new FileInfo(At(@"a\read.txt"));
        var (was, modified) = (file.LastAccessTimeUtc, file.LastWriteTimeUtc);
        File.SetLastAccessTimeUtc(file.FullName, was.AddDays(1)); // what reading it does, where Windows keeps that date
        Follow(root);
        int id = Enumerable.Range(0, host.Index.Count).Single(i => host.Index.Name(i) == "read.txt");
        Assert.Equal(was.AddDays(1).ToFileTimeUtc(), host.Index.Accessed(id));
        Assert.Equal(modified.ToFileTimeUtc(), host.Index.Modified(id));
    }

    // ---- what is in no journal ----

    // Another system on the same PC, a television a USB disk was plugged into: Windows has no record of what those wrote.
    [Theory]
    [InlineData(2.0, true, false, false)]
    [InlineData(4.0, false, false, false)] // somebody works: it can wait
    [InlineData(4.0, true, false, true)]
    [InlineData(8.0, false, false, true)]
    [InlineData(0.5, true, true, false)]
    [InlineData(2.0, false, true, true)]   // a drive that is plugged in and out
    [InlineData(-3.0, false, false, true)] // the clock was wrong then
    [InlineData(double.NaN, false, false, true)] // not known
    public void Every_few_days_all_folders_are_compared_with_the_disk(double days, bool nobodyThere, bool portable, bool found)
    {
        if (NoJournal(_root)) return;
        Write(At(@"a\old.txt"));
        Write(At(@"a\grows.txt"), "1");
        Write(At(@"b\moves\deep\x.txt"));
        for (int i = 0; i < 200; i++) Write(At($@"many\d{i}\f.txt"));
        var before = new ScanSessionTests.Host();
        var after = new ScanSessionTests.Host();
        LoadedRoot loaded;
        using (var first = Indexer(before))
        {
            first.Scan(CancellationToken.None);
            first.StopMonitoring();
            loaded = Reload(before.Index, first, after.Index, wholeRead: double.IsNaN(days) ? 0 : DateTime.UtcNow.AddDays(-days).ToFileTimeUtc());
        }
        void Change(string name)
        {
            Write(At($@"a\{name}.txt"));
            File.AppendAllText(At(@"a\grows.txt"), " more");
            File.Delete(At($@"many\d{name.Length}\f.txt"));
            Write(At($@"made\{name}\x.txt"));
        }
        Change("first");
        File.Delete(At(@"a\old.txt"));
        Directory.Move(At(@"b\moves"), At(@"a\moved"));
        using var root = new FolderIndexer(after, _root)
        {
            Journal = f => FolderJournal.TryOpen(f) is { } real ? new Changed(real, silent: () => true) : null,
            Ticks = () => _now, NobodyThere = () => nobodyThere, OnPortableDrive = _ => portable,
        };
        root.AttachLoaded(loaded);
        root.Scan(CancellationToken.None);
        root.StopMonitoring();
        Assert.DoesNotContain(At(@"a\first.txt"), Paths(after.Index));

        long read = root.WholeReadUtc;
        Follow(root);
        root.StopMonitoring();
        Assert.Equal(found, Paths(after.Index).Contains(At(@"a\first.txt")));
        if (!found)
        {
            Assert.Equal(read, root.WholeReadUtc);
            return;
        }
        AsAFreshScan(after.Index);
        Assert.Empty(after.Rescans);
        Assert.InRange(DateTime.UtcNow - DateTime.FromFileTimeUtc(root.WholeReadUtc), TimeSpan.Zero, TimeSpan.FromMinutes(1));

        // Done for the next few days.
        Change("second");
        Follow(root);
        _now += 24 * 60 * 60_000;
        root.KeepUp(CancellationToken.None);
        Assert.DoesNotContain(At(@"a\second.txt"), Paths(after.Index));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_comparison_of_all_folders_gives_way_to_a_scan_and_to_the_app_closing(bool closing)
    {
        if (NoJournal(_root)) return;
        Write(At("a.txt"));
        var host = new ScanSessionTests.Host();
        LoadedRoot loaded;
        using (var first = Indexer(host))
        {
            first.Scan(CancellationToken.None);
            first.StopMonitoring();
            var after = new ScanSessionTests.Host();
            loaded = Reload(host.Index, first, after.Index, wholeRead: 0);
            host = after;
        }
        using var root = new FolderIndexer(host, _root)
        {
            Journal = f => FolderJournal.TryOpen(f) is { } real ? new Changed(real, silent: () => true) : null,
            Ticks = () => _now, OnPortableDrive = _ => false,
        };
        root.AttachLoaded(loaded);
        root.Scan(CancellationToken.None);
        root.StopMonitoring();
        Write(At("b.txt"));
        if (closing)
        {
            using var stop = new CancellationTokenSource();
            stop.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() => root.KeepUp(stop.Token));
        }
        else
        {
            root.RescanPending = true;
            root.KeepUp(CancellationToken.None);
            root.RescanPending = false;
        }
        Assert.Equal(0, root.WholeReadUtc);
        root.KeepUp(CancellationToken.None);
        Assert.DoesNotContain(At("b.txt"), Paths(host.Index));
        _now += 60 * 60_000;
        root.KeepUp(CancellationToken.None);
        root.StopMonitoring();
        AsAFreshScan(host.Index);
    }

    // ---- anything at all ----

    /// <summary>Changes below the root as programs, sync tools and people make them, picked by <paramref name="random"/>.</summary>
    void Churn(Random random, int count)
    {
        string[] names = ["a", "b", "c", "Docs", "docs 2", "x.txt", "y.txt", "Z.TXT", "long name.md", "é.txt"];
        T Any<T>(IReadOnlyList<T> of) => of[random.Next(of.Count)];
        for (int i = 0; i < count; i++)
        {
            var folders = new List<string> { _root };
            var files = new List<string>();
            var links = new List<string>();
            foreach (var e in new DirectoryInfo(_root).EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                (e is DirectoryInfo ? folders : files).Add(e.FullName);
            foreach (string f in folders)
                foreach (var e in new DirectoryInfo(f).EnumerateDirectories()) if (e.LinkTarget != null) links.Add(e.FullName);
            string into = Path.Combine(Any(folders), Any(names));
            string? folder = folders.Count > 1 ? folders[random.Next(1, folders.Count)] : null;
            try
            {
                switch (random.Next(14))
                {
                    case 0 or 1 or 2: Write(into, new string('x', random.Next(50))); break;
                    case 3: Write(Path.Combine(into, Any(names), Any(names))); break;
                    case 4: Directory.CreateDirectory(Path.Combine(into, "empty")); break;
                    case 5 when files.Count > 0: File.AppendAllText(Any(files), "more"); break;
                    case 6 when files.Count > 0: File.Delete(Any(files)); break;
                    case 7 when files.Count > 0: File.Move(Any(files), into); break;
                    case 8 when files.Count > 0:
                        string file = Any(files);
                        File.Move(file, Path.Combine(Path.GetDirectoryName(file)!, Path.GetFileName(file).ToUpperInvariant()));
                        break;
                    case 9 when folder != null: Directory.Move(folder, into); break;
                    case 10 when folder != null: Directory.Move(folder, folder + random.Next(3)); break;
                    case 11 when folder != null && random.Next(3) == 0: Directory.Delete(folder, true); break;
                    case 12 when !Path.Exists(into): Junction(into, _outside); break;
                    case 13 when links.Count > 0: Directory.Delete(Any(links)); break;
                    case 13 when files.Count > 0: File.SetAttributes(Any(files), random.Next(2) == 0 ? FileAttributes.Hidden : FileAttributes.Normal); break;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { } // there already, moved into itself, hidden
        }
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    [InlineData(5, true)]
    [InlineData(6, true)]
    [InlineData(7, true)]
    public void Whatever_changed_the_index_ends_up_as_a_fresh_scan(int seed, bool nothingInTheJournal)
    {
        if (NoJournal(_root)) return;
        var random = new Random(seed);
        Write(Out("behind a link.txt"));
        if (CaseSensitive(At("cs")))
        {
            Write(At(@"cs\Docs\x.txt"));
            Write(At(@"cs\docs\X.txt"));
            Write(At(@"cs\docs\x.txt"));
        }
        Churn(random, 60);
        var host = new ScanSessionTests.Host();
        using var root = Read(host, real => new Changed(real, silent: () => nothingInTheJournal));
        for (int round = 0; round < 6; round++)
        {
            Churn(random, 25);
            if (nothingInTheJournal) lock (root.Sync) root.ForgetWholeReadForTest();
            Follow(root);
            root.StopMonitoring();
            AsAFreshScan(host.Index);
            Assert.Single(host.Index.CountByRoot());
        }
        Assert.Empty(host.Rescans);
    }

    [Theory]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    public async Task With_the_watcher_and_the_journal_both_telling_of_the_changes_the_index_ends_up_right(int seed)
    {
        if (NoJournal(_root)) return;
        var random = new Random(seed);
        Write(Out("behind a link.txt"));
        Churn(random, 40);
        var host = new ScanSessionTests.Host();
        using var root = new FolderIndexer(host, _root)
        {
            Journal = FolderJournal.TryOpen, WatchBuffer = 1 << 20, Ticks = () => Interlocked.Read(ref _now), OnPortableDrive = _ => false,
        };
        root.Scan(CancellationToken.None);
        root.StartMonitoring();
        using var done = new CancellationTokenSource();
        var following = Task.Run(() =>
        {
            while (!done.IsCancellationRequested)
            {
                Interlocked.Add(ref _now, FolderIndexer.FollowEveryMs);
                root.KeepUp(CancellationToken.None);
                Thread.Sleep(5);
            }
        });
        for (int i = 0; i < 12; i++)
        {
            Churn(random, 10);
            Thread.Sleep(random.Next(30));
        }
        done.Cancel();
        await following;
        string[] expected = FreshScan();
        Assert.True(WaitFor(() =>
        {
            Interlocked.Add(ref _now, FolderIndexer.FollowEveryMs);
            root.KeepUp(CancellationToken.None);
            return root.QueuedEvents == 0 && Everything(host.Index).SequenceEqual(expected);
        }), string.Join('\n', Everything(host.Index).Except(expected).Select(e => "+ " + e).Concat(expected.Except(Everything(host.Index)).Select(e => "- " + e)).Take(10)));
        Assert.Empty(host.Rescans);
    }

    // ---- reading records ----

    [Fact]
    public void Records_with_64_and_128_bit_numbers_are_read()
    {
        var v2 = new byte[64];
        BitConverter.TryWriteBytes(v2.AsSpan(0), 64);
        BitConverter.TryWriteBytes(v2.AsSpan(4), (ushort)2);
        BitConverter.TryWriteBytes(v2.AsSpan(8), 0x0005_0000_0000_1234UL);
        BitConverter.TryWriteBytes(v2.AsSpan(16), 0x0007_0000_0000_0005UL);
        BitConverter.TryWriteBytes(v2.AsSpan(24), 999L);
        BitConverter.TryWriteBytes(v2.AsSpan(32), 132_000_000_000_000_000L);
        BitConverter.TryWriteBytes(v2.AsSpan(40), (uint)(UsnReason.FileCreate | UsnReason.Close));
        BitConverter.TryWriteBytes(v2.AsSpan(52), (uint)FileAttributes.Archive);
        Assert.True(FolderJournal.TryParse(v2, out var r, out int length));
        Assert.Equal(64, length);
        Assert.Equal(new JournalRecord(new(0x0005_0000_0000_1234, 0), new(0x0007_0000_0000_0005, 0), 132_000_000_000_000_000,
            UsnReason.FileCreate | UsnReason.Close, FileAttributes.Archive), r);

        var v3 = new byte[80];
        BitConverter.TryWriteBytes(v3.AsSpan(0), 80);
        BitConverter.TryWriteBytes(v3.AsSpan(4), (ushort)3);
        BitConverter.TryWriteBytes(v3.AsSpan(8), 11UL);
        BitConverter.TryWriteBytes(v3.AsSpan(16), 12UL);
        BitConverter.TryWriteBytes(v3.AsSpan(24), 21UL);
        BitConverter.TryWriteBytes(v3.AsSpan(32), 22UL);
        BitConverter.TryWriteBytes(v3.AsSpan(48), 5L);
        BitConverter.TryWriteBytes(v3.AsSpan(56), (uint)UsnReason.RenameNewName);
        BitConverter.TryWriteBytes(v3.AsSpan(68), (uint)FileAttributes.Directory);
        Assert.True(FolderJournal.TryParse(v3, out r, out length));
        Assert.Equal(80, length);
        Assert.Equal(new JournalRecord(new(11, 12), new(21, 22), 5, UsnReason.RenameNewName, FileAttributes.Directory), r);
    }

    [Theory]
    [InlineData(0, 2)] // no length: would never end
    [InlineData(4, 2)]
    [InlineData(200, 2)] // longer than what was read
    [InlineData(56, 2)] // too short for its version
    [InlineData(72, 3)]
    [InlineData(-8, 2)]
    public void Broken_records_are_refused(int size, ushort version)
    {
        var buffer = new byte[96];
        BitConverter.TryWriteBytes(buffer.AsSpan(0), size);
        BitConverter.TryWriteBytes(buffer.AsSpan(4), version);
        Assert.False(FolderJournal.TryParse(buffer, out var r, out _));
        Assert.Null(r);
        Assert.False(FolderJournal.TryParse(new byte[3], out _, out _));
    }

    [Fact]
    public void A_record_of_a_newer_kind_is_passed_over()
    {
        var buffer = new byte[96];
        BitConverter.TryWriteBytes(buffer.AsSpan(0), 48);
        BitConverter.TryWriteBytes(buffer.AsSpan(4), (ushort)4);
        Assert.True(FolderJournal.TryParse(buffer, out var r, out int length));
        Assert.Null(r);
        Assert.Equal(48, length);
    }

    [Theory]
    [InlineData(@"\Data\a\b", @"\Data", @"a\b")]
    [InlineData(@"\data\a", @"\Data", "a")]
    [InlineData(@"\Data", @"\Data", "")]
    [InlineData(@"\a", @"\", "a")]
    [InlineData(@"\", @"\", "")]
    [InlineData(@"\Data2\a", @"\Data", null)]
    [InlineData(@"\Dat", @"\Data", null)]
    [InlineData(@"\", @"\Data", null)]
    public void Paths_below_a_folder(string path, string folder, string? below) => Assert.Equal(below, FolderJournal.Below(path, folder));

    internal static void Junction(string link, string target)
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        })!;
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [DllImport("ntdll.dll")]
    static extern int NtSetInformationFile(SafeFileHandle file, out IoStatus status, ref int value, int length, int kind);

    [StructLayout(LayoutKind.Sequential)]
    struct IoStatus { public nint Status, Information; }
}
