using System.Collections.Concurrent;
using Anything.Core;
using Anything.Core.Indexing;
using static Anything.Tests.Indexing.DriveIndexingTestSupport;
using static Anything.Tests.Indexing.NtfsVolumeIndexerLifecycleTests;

namespace Anything.Tests.Indexing;

/// <summary>
/// The index manager with NTFS drives read through their file table: read again once after an update from a version that
/// could lose sizes, then once a month while nobody is at the PC; and when it saves. The drives are letters not in use here.
/// </summary>
public sealed class IndexManagerReadAgainTests : IDisposable
{
    readonly string _dir = Directory.CreateTempSubdirectory("rp-again-").FullName;
    string Db => Path.Combine(_dir, "test.db");
    static readonly string[] Letters = [.. Enumerable.Range('G', 'W' - 'G' + 1).Reverse().Where(c => (Drives.LetterMask() & 1u << (c - 'A')) == 0).Select(c => (char)c + ":")];

    public void Dispose() => FolderCatchUpTests.Tidy(_dir);

    static FakeVolume Volume(long size) => new() { Records = _ => NtfsCatchUpTests.Table((20, VolumeRecords.RootRecord, "a.txt", size, new DateTime(2024, 2, 3, 0, 0, 0, DateTimeKind.Utc))) };

    IndexManager Start(params FakeVolume[] volumes)
    {
        var mgr = Manager(() => [.. volumes.Select((_, i) => new DriveEntry(Letters[i] + "\\", DriveKind.Fixed, "NTFS", "Test", true, null, null))]);
        mgr.VolumeSource = drive => volumes[Array.IndexOf(Letters, drive)];
        mgr.IdleTime = () => TimeSpan.Zero;
        mgr.Start(new IndexSettings { DatabasePath = Db });
        WaitUntilSettled(mgr);
        return mgr;
    }

    /// <summary>The database as an earlier start left it: a file of one byte on each drive, last read whole at that time (0 = not known).</summary>
    void Saved(int drives, long wholeReadUtc)
    {
        using (Start([.. Enumerable.Range(0, drives).Select(_ => Volume(1))])) { }
        var index = new FileIndex();
        var roots = IndexDatabase.Load(Db, index)!;
        Assert.Equal(drives, roots.Count);
        Assert.All(roots, r => Assert.InRange(DateTime.UtcNow - DateTime.FromFileTimeUtc(r.WholeReadUtc), TimeSpan.Zero, TimeSpan.FromMinutes(1)));
        IndexDatabase.Save(Db, index,
        [
            .. roots.Select(r =>
            {
                var records = Enumerable.Repeat(-1L, index.Count).ToArray();
                for (int i = 0; i < r.Ids.Length; i++) records[r.Ids[i]] = r.Frns![i];
                return new DbRoot
                {
                    Path = r.Path, Kind = r.Kind, JournalId = r.JournalId, NextUsn = r.NextUsn, RulesStamp = r.RulesStamp, WholeReadUtc = wholeReadUtc,
                    RootId = r.RootId, IdToFrn = records,
                };
            }),
        ]);
    }

    static long DaysAgo(double days) => DateTime.UtcNow.AddDays(-days).ToFileTimeUtc();

    static long[] Sizes(IndexManager mgr) => [.. Enumerable.Range(0, mgr.Index.Count).Where(i => mgr.Index.IsAlive(i) && !mgr.Index.IsDirectory(i)).Select(mgr.Index.Size)];

    static void Look(IndexManager mgr)
    {
        mgr.CheckDrivesNow();
        Assert.True(mgr.WaitForBackgroundWork(10_000));
    }

    [Fact]
    public void After_an_update_from_a_version_that_lost_sizes_the_drives_are_read_once_more()
    {
        if (Letters.Length < 2) return;
        Saved(2, wholeReadUtc: 0);
        FakeVolume[] volumes = [Volume(5), Volume(6)];
        using (var mgr = Start(volumes))
        {
            Assert.Equal([5, 6], Sizes(mgr).Order());
            Assert.All(volumes, v => Assert.Equal(1, v.RecordReads));
            Assert.Equal(1, mgr.Saves); // at once: closed before the next look, it would all be to do again
            Assert.True(WaitFor(() => volumes.All(v => Volatile.Read(ref v.JournalReads) > 2)), "not followed after it");
        }
        Assert.All(IndexDatabase.Load(Db, new FileIndex())!, r => Assert.NotEqual(0, r.WholeReadUtc));

        volumes = [Volume(7), Volume(8)];
        using (var mgr = Start(volumes))
        {
            Look(mgr);
            Assert.Equal([5, 6], Sizes(mgr).Order());
            Assert.All(volumes, v => Assert.Equal(0, v.RecordReads));
        }
    }

    [Theory]
    [InlineData(29, false)]
    [InlineData(31, true)]
    [InlineData(-2, true)] // read in the future: the clock was wrong
    public void Once_a_month_the_drives_are_read_again_while_nobody_is_there(double daysAgo, bool due)
    {
        if (Letters.Length < 2) return;
        Saved(2, DaysAgo(daysAgo));
        int reading = 0, most = 0;
        FakeVolume[] volumes = [Volume(5), Volume(6)];
        foreach (var volume in volumes)
        {
            var records = volume.Records;
            volume.Records = ct =>
            {
                most = Math.Max(most, Interlocked.Increment(ref reading));
                Thread.Sleep(200);
                Interlocked.Decrement(ref reading);
                return records(ct);
            };
        }
        using var mgr = Start(volumes);
        var states = new ConcurrentQueue<IndexState>();
        mgr.StateChanged += () => states.Enqueue(mgr.State);
        Look(mgr);
        Assert.All(volumes, v => Assert.Equal(0, v.RecordReads)); // somebody is there

        mgr.IdleTime = () => TimeSpan.FromMinutes(6);
        for (int i = 0; i < 5; i++) Look(mgr);
        Assert.Equal(due ? [5, 6] : [1, 1], Sizes(mgr).Order());
        Assert.All(volumes, v => Assert.Equal(due ? 1 : 0, v.RecordReads)); // and not again
        Assert.Equal(due ? 1 : 0, most); // memory for one drive at a time
        Assert.DoesNotContain(states, s => s != IndexState.Ready); // nothing to be seen of it
        if (!due) return;
        var saved = IndexDatabase.Load(Db, new FileIndex())!;
        Assert.All(saved, r => Assert.InRange(DateTime.UtcNow - DateTime.FromFileTimeUtc(r.WholeReadUtc), TimeSpan.Zero, TimeSpan.FromMinutes(1)));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void When_that_reading_fails_everything_stays_as_it_was(bool atStart, bool withoutSizes)
    {
        if (Letters.Length < 1) return;
        Saved(1, atStart ? 0 : DaysAgo(40));
        var volume = Volume(5);
        if (withoutSizes) volume.Method = "USN"; // the names alone, which there are already
        else volume.Records = _ => throw new IOException("a bad sector");
        using var mgr = Start(volume);
        mgr.IdleTime = () => TimeSpan.FromMinutes(6);
        Look(mgr);
        Look(mgr);
        Assert.Equal(1, volume.RecordReads); // not over and over
        Assert.Equal([1], Sizes(mgr));
        var root = Assert.Single(mgr.GetRoots());
        Assert.Equal((RootStatus.Ready, null), (root.Status, root.Detail));
        int read = Volatile.Read(ref volume.JournalReads);
        Assert.True(WaitFor(() => Volatile.Read(ref volume.JournalReads) > read + 1), "not followed after it");
        // The next start tries again.
        mgr.End();
        Assert.InRange(Assert.Single(IndexDatabase.Load(Db, new FileIndex())!).WholeReadUtc, 0, DaysAgo(39));
    }

    [Fact]
    public void A_start_that_read_nothing_is_saved_later_so_that_catching_up_doesnt_wait_for_it()
    {
        if (Letters.Length < 1) return;
        Saved(1, DaysAgo(1));
        using (var mgr = Start(Volume(5)))
        {
            Look(mgr);
            Assert.Equal(0, mgr.Saves);
        }
        var soon = Manager(() => [new DriveEntry(Letters[0] + "\\", DriveKind.Fixed, "NTFS", "Test", true, null, null)]);
        using (soon)
        {
            soon.VolumeSource = _ => Volume(5);
            soon.SaveAfterStartMs = 0;
            soon.Start(new IndexSettings { DatabasePath = Db });
            WaitUntilSettled(soon);
            Look(soon);
            Assert.Equal(1, soon.Saves);
            Look(soon);
            Assert.Equal(1, soon.Saves);
        }
    }

    [Fact]
    public void The_app_s_end_saves_once()
    {
        if (Letters.Length < 1) return;
        Saved(1, DaysAgo(1));
        var volume = Volume(5);
        var mgr = Start(volume);
        mgr.End();
        Assert.Equal(1, mgr.Saves);
        Assert.True(volume.Disposed);
        mgr.Dispose();
        Assert.Equal(1, mgr.Saves);
        Assert.Equal([1], Sizes(mgr));

        // It couldn't be saved at first (a virus scanner has the file): tried again after closing.
        mgr = Start(Volume(5));
        using (var inTheWay = new FileStream(Db + ".tmp", FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            mgr.End();
            Assert.Equal(0, mgr.Saves);
            Assert.NotNull(mgr.LastError);
        }
        Assert.Single(IndexDatabase.Load(Db, new FileIndex())!); // the one before is still whole
    }
}
