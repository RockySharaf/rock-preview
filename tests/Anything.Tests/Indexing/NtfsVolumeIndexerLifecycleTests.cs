using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Anything.Core;
using Anything.Core.Indexing;
using static Anything.Tests.Indexing.DriveIndexingTestSupport;

namespace Anything.Tests.Indexing;

/// <summary>
/// An NTFS root's scan and journal monitor against a fake volume: status after failures, scans the manager gave up
/// on, and releasing the drive for an eject (nothing may reopen it afterwards).
/// </summary>
public sealed class NtfsVolumeIndexerLifecycleTests
{
    internal sealed class Host : IIndexerHost
    {
        public int Rescans, Lost;
        /// <summary>Called each time a name is about to be looked up in the exclusions.</summary>
        public Action? FilterAsked;
        public FileIndex Index { get; } = new();
        public ExclusionFilter Filter { get { FilterAsked?.Invoke(); return ExclusionFilter.None; } }
        public void MarkChanged() { }
        public void RequestRescan(RootIndexer root, string reason) => Interlocked.Increment(ref Rescans);
        public void DriveLost(RootIndexer root) => Interlocked.Increment(ref Lost);
        public void ReportProgress(RootIndexer root, long objects) { }
    }

    internal sealed unsafe class FakeVolume(string kind = "local") : IVolumeSource
    {
        public Func<CancellationToken, VolumeRecords> Records = _ => Sample();
        /// <summary>How the records were read: "USN" when the file table couldn't be, and they have no sizes.</summary>
        public string Method = "MFT";
        public bool ThrowDisposedOnJournalRead;
        public int JournalReads, RecordReads;
        public volatile bool Disposed;
        /// <summary>Journal records the next read returns (then <see cref="PendingNextUsn"/>), and where reads started.</summary>
        public byte[]? PendingJournal;
        public long PendingNextUsn;
        /// <summary>Asked first at every read (its number): the records to return, null for the rest of this method.</summary>
        public Func<int, byte[]?>? Journal;
        public volatile int JournalError;
        /// <summary>Asked at every read (its number), when set: the error it gives, 0 for none.</summary>
        public Func<int, int>? JournalErrors;
        public volatile bool NoJournal;
        /// <summary>What the journal holds, when set: each read gets the records from its start on, however often it is read.</summary>
        public volatile (long Usn, byte[] Record)[]? Held;
        /// <summary>Where the journal ends, and how much of it Windows keeps.</summary>
        public long JournalEnd = 100, JournalSize = 1 << 20;
        /// <summary>The oldest record Windows still has.</summary>
        public long JournalStart;
        public readonly List<(ulong JournalId, long Start)> JournalStarts = [];

        public string Kind => kind;

        public bool TryQueryJournal(bool create, out UsnJournalInfo info)
        {
            info = NoJournal ? default : new UsnJournalInfo(7, JournalStart, Volatile.Read(ref JournalEnd), 0, long.MaxValue, (ulong)JournalSize, 1 << 16);
            return !NoJournal;
        }

        public VolumeRecords ReadRecords(long highUsn, CancellationToken ct, Action<int> progress, out string method)
        {
            Interlocked.Increment(ref RecordReads);
            method = Method;
            return Records(ct);
        }

        public int ReadJournal(ulong journalId, long start, byte* buffer, int size)
        {
            // A scan looks for where to follow the journal from: from its end, where records come by the number of the read.
            if (size == 4096 && Held == null) return -87;
            if (size == 4096 && start % 4096 != 0) throw new ArgumentException($"{start} is not the start of a page");
            int read = Interlocked.Increment(ref JournalReads);
            if (ThrowDisposedOnJournalRead || Disposed) throw new ObjectDisposedException("volume");
            if (size > 4096) lock (JournalStarts) JournalStarts.Add((journalId, start));
            if ((JournalErrors?.Invoke(read) ?? JournalError) is var error and not 0) return -error;
            if (Held is { } held)
            {
                int used = 8;
                long next = Math.Max(start, Volatile.Read(ref JournalEnd));
                foreach (var (usn, record) in held.Where(r => r.Usn >= start))
                {
                    if (used + record.Length > size) { next = usn; break; }
                    record.CopyTo(new Span<byte>(buffer + used, size - used));
                    used += record.Length;
                }
                *(long*)buffer = next;
                return used;
            }
            var pending = Journal?.Invoke(read) ?? Interlocked.Exchange(ref PendingJournal, null);
            if (pending != null)
            {
                *(long*)buffer = Journal != null ? start + 1 : PendingNextUsn;
                pending.CopyTo(new Span<byte>(buffer + 8, size - 8));
                return 8 + pending.Length;
            }
            *(long*)buffer = start; // nothing new
            return 8;
        }

        public void Dispose() => Disposed = true;
    }

    static VolumeRecords Sample()
    {
        var r = new VolumeRecords();
        r.EnsureRoot();
        r.SetFromUsn(16, VolumeRecords.RootRecord, "a.txt", FileAttributes.Archive);
        return r;
    }

    [Fact]
    public void Failed_scan_puts_the_status_back_and_says_why()
    {
        var host = new Host();
        var volume = new FakeVolume { Records = _ => throw new IOException("the drive stopped answering") };
        using var root = new NtfsVolumeIndexer(host, "T:", volume);

        Assert.Throws<IOException>(() => root.Scan(CancellationToken.None));
        Assert.Equal(RootStatus.Waiting, root.Status); // nothing in the index yet
        Assert.Equal("the drive stopped answering", root.Detail);

        volume.Records = _ => Sample();
        root.Scan(CancellationToken.None);
        Assert.Equal(RootStatus.Ready, root.Status);
        Assert.Null(root.Detail);

        volume.Records = _ => throw new IOException("again");
        Assert.Throws<IOException>(() => root.Scan(CancellationToken.None));
        Assert.Equal(RootStatus.Ready, root.Status); // the previous scan is still searchable
        Assert.Equal("again", root.Detail);
        Assert.Equal([@"T:\", @"T:\a.txt"], Paths(host.Index));
    }

    [Fact]
    public void Scan_finishing_after_the_index_was_cleared_writes_nothing()
    {
        var host = new Host();
        // The manager stopped waiting for this scan and reloaded the index meanwhile.
        var volume = new FakeVolume { Records = _ => { var r = Sample(); host.Index.Clear(); return r; } };
        using var root = new NtfsVolumeIndexer(host, "T:", volume);

        Assert.ThrowsAny<OperationCanceledException>(() => root.Scan(CancellationToken.None));
        Assert.Equal(0, host.Index.LiveCount);
        Assert.Equal(-1, root.RootId);
        Assert.Equal(RootStatus.Waiting, root.Status);
        Assert.Null(root.Detail); // abandoned, not failed
    }

    [Fact]
    public void Build_adds_nothing_when_abandoned_under_the_index_lock()
    {
        var index = new FileIndex();
        var (rootId, _, count) = Sample().BuildInto(index, "T:", ExclusionFilter.None, null, abandoned: () => true);
        Assert.Equal(-1, rootId);
        Assert.Equal(0, count);
        Assert.Equal(0, index.LiveCount);
    }

    [Theory]
    [InlineData("local")]
    [InlineData("service")]
    public void Release_closes_the_volume_and_monitoring_never_starts_again(string kind)
    {
        var host = new Host();
        var volume = new FakeVolume(kind);
        using var root = new NtfsVolumeIndexer(host, "T:", volume);
        root.Scan(CancellationToken.None);
        root.StartMonitoring();
        Assert.True(WaitFor(() => Volatile.Read(ref volume.JournalReads) >= 2), "the monitor never polled the journal");

        var sw = Stopwatch.StartNew();
        root.Release();
        Assert.True(sw.ElapsedMilliseconds < 1000, $"release took {sw.ElapsedMilliseconds} ms");
        Assert.True(volume.Disposed);
        Assert.True(root.Released);

        // The manager finishing a scan (or a rescan request) after the eject released the drive.
        int reads = Volatile.Read(ref volume.JournalReads);
        root.StartMonitoring();
        Thread.Sleep(700);
        Assert.Equal(reads, Volatile.Read(ref volume.JournalReads));
        Assert.Throws<InvalidOperationException>(() => root.Scan(CancellationToken.None));
    }

    [Fact]
    public void Revived_after_a_failed_eject_resumes_the_journal_where_it_stopped()
    {
        var host = new Host();
        var first = new FakeVolume("service");
        using var root = new NtfsVolumeIndexer(host, "T:", first);
        root.Scan(CancellationToken.None); // journal 7, from USN 100
        root.StartMonitoring();
        Assert.True(WaitFor(() => Volatile.Read(ref first.JournalReads) >= 1));

        // Not released: nothing to revive, and the spare source isn't kept.
        var spare = new FakeVolume("service");
        Assert.True(root.Revive(spare));
        Assert.True(spare.Disposed);
        Assert.False(first.Disposed);

        root.Release();
        root.EjectFailed = true;
        root.ReleasedAtTicks = Environment.TickCount64;
        var lifetime = root.Lifetime;
        lifetime.Cancel(); // as the manager does for the eject
        Assert.True(first.Disposed);
        Assert.False(root.Revive(null));
        Assert.True(root.Released);

        // Windows said the eject failed: a new connection, and a file made meanwhile waiting in the journal.
        var second = new FakeVolume("service") { PendingJournal = UsnRecordBytes(30, VolumeRecords.RootRecord, 100, "b.txt", UsnReason.FileCreate | UsnReason.Close), PendingNextUsn = 180 };
        Assert.True(root.Revive(second));
        Assert.False(root.Released);
        Assert.False(root.EjectFailed);
        Assert.Equal(0, root.ReleasedAtTicks);
        Assert.NotSame(lifetime, root.Lifetime);
        Assert.False(root.Lifetime.IsCancellationRequested);

        root.StartMonitoring();
        Assert.True(WaitFor(() => Paths(host.Index).Contains(@"T:\b.txt")), "the journal record was never applied");
        lock (second.JournalStarts) Assert.Equal((7UL, 100L), second.JournalStarts[0]);
        Assert.True(WaitFor(() => { lock (root.Sync) return root.JournalPosition == (7UL, 180L); }));
        Assert.Equal(0, second.RecordReads); // no rescan
        Assert.Equal([@"T:\", @"T:\a.txt", @"T:\b.txt"], Paths(host.Index));
        Assert.False(second.Disposed);

        root.StopMonitoring();
    }

    [Fact]
    public void Released_before_its_first_scan_is_not_revived_and_the_source_stays_the_callers()
    {
        var root = new NtfsVolumeIndexer(new Host(), "T:", new FakeVolume());
        root.Release();
        var source = new FakeVolume();
        Assert.False(root.Revive(source));
        Assert.False(source.Disposed);
        Assert.True(root.Released);
        root.Dispose();
        Assert.False(source.Disposed);
    }

    [Fact]
    public void A_journal_lost_right_after_a_scan_brings_a_rescan_later_not_none()
    {
        var host = new Host();
        var volume = new FakeVolume { JournalError = Native.ERROR_JOURNAL_ENTRY_DELETED };
        using var root = new NtfsVolumeIndexer(host, "T:", volume);

        long Minutes()
        {
            // As the manager does: scan, then forget the last retry, then follow the journal.
            root.Scan(CancellationToken.None);
            Assert.Null(root.Detail);
            root.RetryAtTicks = 0;
            long from = Environment.TickCount64;
            root.StartMonitoring();
            Assert.True(WaitFor(() => root.RetryAtTicks != 0), "the drive would never be read again");
            Assert.NotNull(root.Detail); // Settings says why new files don't show
            return (long)Math.Round((root.RetryAtTicks - from) / 60_000.0);
        }

        // Later and later: a drive that changes faster than its journal holds isn't scanned without end.
        Assert.Equal([1, 2, 4, 8, 16, 32, 60, 60], Enumerable.Range(0, 8).Select(_ => Minutes()));
        Assert.Equal(0, host.Rescans);

        volume.JournalError = 0;
        root.Scan(CancellationToken.None);
        root.RetryAtTicks = 0;
        volume.PendingNextUsn = 180;
        volume.PendingJournal = UsnRecordBytes(30, VolumeRecords.RootRecord, 100, "b.txt", UsnReason.FileCreate | UsnReason.Close);
        root.StartMonitoring();
        Assert.True(WaitFor(() => Paths(host.Index).Contains(@"T:\b.txt")), "the journal isn't followed again");
        Assert.Equal(0, root.RetryAtTicks);
        Assert.Null(root.Detail);
    }

    [Fact]
    public void A_drive_without_a_journal_at_its_scan_is_read_again()
    {
        var host = new Host();
        var volume = new FakeVolume { NoJournal = true };
        using var root = new NtfsVolumeIndexer(host, "T:", volume);
        root.Scan(CancellationToken.None);
        root.StartMonitoring();
        Assert.InRange(root.RetryAtTicks - Environment.TickCount64, 30_000, 60_000);
        Assert.NotNull(root.Detail);
        Assert.Equal(RootStatus.Ready, root.Status); // what the scan found is searchable
    }

    [Fact]
    public void A_journal_lost_after_it_was_followed_for_a_while_brings_a_rescan_at_once()
    {
        var host = new Host();
        int id = host.Index.AddRoot("T:");
        using var root = new NtfsVolumeIndexer(host, "T:", new FakeVolume { JournalError = Native.ERROR_JOURNAL_ENTRY_DELETED });
        Assert.True(root.AttachLoaded(new LoadedRoot { RootId = id, Path = "T:", Kind = RootKind.Ntfs, Ids = [id], Frns = [VolumeRecords.RootRecord], JournalId = 7, NextUsn = 100 }));
        root.StartMonitoring();
        Assert.True(WaitFor(() => Volatile.Read(ref host.Rescans) == 1));
        Assert.Equal(0, root.RetryAtTicks);
    }

    // ERROR_DEVICE_NOT_CONNECTED, ERROR_GEN_FAILURE, ERROR_FILE_INVALID, ERROR_NO_SUCH_DEVICE
    [Theory]
    [InlineData(1167)]
    [InlineData(31)]
    [InlineData(1006)]
    [InlineData(433)]
    public void A_drive_that_stopped_answering_is_given_back_to_be_opened_anew(int error)
    {
        var host = new Host();
        var volume = new FakeVolume { JournalErrors = read => read > 2 ? error : 0 };
        using var root = new NtfsVolumeIndexer(host, "T:", volume) { ReadAgainMs = 1 };
        root.Scan(CancellationToken.None);
        root.StartMonitoring();
        Assert.True(WaitFor(() => Volatile.Read(ref host.Lost) == 1), "nobody was told, and its new files would never show");
        Thread.Sleep(100);
        Assert.Equal((1, 6, 0), (host.Lost, volume.JournalReads, host.Rescans)); // told once, and not asked any more
        Assert.Equal(RootStatus.Ready, root.Status); // what is known of it stays searchable until then
    }

    [Theory]
    [InlineData(1167, false)] // it answers again before the fourth try
    [InlineData(109, true)]   // the service stopped: every read asks for it again
    public void A_drive_that_is_only_away_for_a_moment_is_followed_on(int error, bool always)
    {
        var host = new Host();
        var volume = new FakeVolume { JournalErrors = read => always ? read < 40 ? error : 0 : read % 4 != 0 && read < 40 ? error : 0 };
        using var root = new NtfsVolumeIndexer(host, "T:", volume) { ReadAgainMs = 1 };
        root.Scan(CancellationToken.None);
        root.StartMonitoring();
        Assert.True(WaitFor(() => Volatile.Read(ref volume.JournalReads) > 41));
        Assert.Equal((0, 0), (host.Lost, host.Rescans));
    }

    [Fact]
    public void A_scan_that_fails_every_time_is_tried_less_and_less_often()
    {
        var volume = new FakeVolume { Records = _ => throw new InvalidDataException("invalid link count") };
        using var root = new NtfsVolumeIndexer(new Host(), "T:", volume);
        var minutes = new List<long>();
        for (int i = 0; i < 8; i++)
        {
            Assert.Throws<InvalidDataException>(() => root.Scan(CancellationToken.None));
            long from = Environment.TickCount64;
            root.RetryAtTicks = from + 120_000; // the manager's
            root.StartMonitoring();
            minutes.Add((long)Math.Round((root.RetryAtTicks - from) / 60_000.0));
        }
        Assert.Equal([2, 2, 4, 8, 16, 32, 60, 60], minutes);
    }

    [Fact]
    public void A_folder_that_left_the_index_and_came_back_takes_new_and_renamed_files_again()
    {
        const long Gone = 900; // a folder that isn't indexed, like the Recycle Bin
        string dir = Directory.CreateTempSubdirectory("rp-back-").FullName;
        try
        {
            Write(Path.Combine(dir, "Proj", "src", "a.txt"));
            long proj = NtfsCatchUpTests.Number(Path.Combine(dir, "Proj"));
            var host = new Host();
            var volume = new FakeVolume { Records = _ => { var r = new VolumeRecords(); r.EnsureRoot(); return r; } };
            using var root = new NtfsVolumeIndexer(host, dir, volume);
            root.Scan(CancellationToken.None);
            const FileAttributes Folder = FileAttributes.Directory;
            byte[] Move(long from, string old, long to, string name) =>
            [
                .. UsnRecordBytes(proj, from, 100, old, UsnReason.RenameOldName, Folder),
                .. UsnRecordBytes(proj, to, 101, name, UsnReason.RenameNewName | UsnReason.Close, Folder),
            ];
            long src = -1, a = -1;
            volume.Journal = read =>
            {
                switch (read)
                {
                    case 1: return Move(Gone, "$R1", VolumeRecords.RootRecord, "Proj");
                    case 2:
                        // The records Windows really gave what is in the folder, as the first return read them.
                        var records = root.BuildIdToFrn(host.Index.Count)!;
                        for (int id = 0; id < host.Index.Count; id++)
                            if (host.Index.Name(id) == "src") src = records[id];
                            else if (host.Index.Name(id) == "a.txt") a = records[id];
                        return Move(VolumeRecords.RootRecord, "Proj", Gone, "$R1");
                    case 3: return Move(Gone, "$R1", VolumeRecords.RootRecord, "Proj");
                    case 4:
                        return
                        [
                            .. UsnRecordBytes(1L << 24, src, 104, "new.txt", UsnReason.FileCreate | UsnReason.Close),
                            .. UsnRecordBytes(a, src, 105, "a.txt", UsnReason.RenameOldName),
                            .. UsnRecordBytes(a, src, 106, "b.txt", UsnReason.RenameNewName | UsnReason.Close),
                        ];
                    default: return null;
                }
            };
            root.StartMonitoring();
            Assert.True(WaitFor(() => Volatile.Read(ref volume.JournalReads) > 5));
            Assert.Equal(Expected(dir, "Proj", @"Proj\src", @"Proj\src\b.txt", @"Proj\src\new.txt"), Paths(host.Index));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void An_eject_doesnt_wait_for_a_big_folder_that_was_moved_in_and_the_folder_is_added_whole_later()
    {
        string dir = Directory.CreateTempSubdirectory("rp-stop-").FullName;
        try
        {
            var files = Enumerable.Range(10, 40).Select(i => $@"Moved\{i}.txt").ToArray();
            foreach (string f in files) Write(Path.Combine(dir, f));
            long moved = NtfsCatchUpTests.Number(Path.Combine(dir, "Moved"));
            var movedOut = UsnRecordBytes(moved, 900, 140, "$R1", UsnReason.RenameOldName, FileAttributes.Directory);
            var movedIn = UsnRecordBytes(moved, VolumeRecords.RootRecord, 150, "Moved", UsnReason.RenameNewName | UsnReason.Close, FileAttributes.Directory);
            var host = new Host();
            var volume = new FakeVolume
            {
                Records = _ => { var r = new VolumeRecords(); r.EnsureRoot(); return r; },
                Journal = read => read == 1 ? [.. movedOut, .. movedIn] : null,
            };
            using var root = new NtfsVolumeIndexer(host, dir, volume);
            root.Scan(CancellationToken.None);
            int asked = 0;
            Thread? stop = null;
            host.FilterAsked = () =>
            {
                if (++asked != 5) return;
                stop = new Thread(root.StopMonitoring); // Windows asks for the drive while the folder is being added
                stop.Start();
                Thread.Sleep(500);
            };
            root.StartMonitoring();
            Assert.True(WaitFor(() => Volatile.Read(ref stop) != null));
            Assert.True(stop!.Join(10_000));
            Assert.Equal(5, asked);
            Assert.Equal(Expected(dir), Paths(host.Index)); // nothing rather than a part of it
            Assert.Equal((7UL, 150L), root.JournalPosition);

            // The eject didn't happen: the journal is read on from the record it stopped at.
            host.FilterAsked = null;
            byte[]? rest = movedIn;
            volume.Journal = _ => Interlocked.Exchange(ref rest, null);
            root.StartMonitoring();
            Assert.True(WaitFor(() => host.Index.LiveCount == files.Length + 2), $"{host.Index.LiveCount} entries");
            Assert.Equal(Expected(dir, ["Moved", .. files]), Paths(host.Index));
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>
    /// Sizes are read by path a moment after a change, while the journal may still have to tell of a rename (Word saves
    /// under a temporary name; catching up at startup can take a while).
    /// </summary>
    [Theory]
    [InlineData(false)] // the file itself
    [InlineData(true)] // the folder it is in
    public void A_file_written_just_before_a_rename_gets_its_size(bool folder)
    {
        string dir = Directory.CreateTempSubdirectory("rp-size-").FullName;
        try
        {
            string now = folder ? @"New name\x.txt" : "report.docx";
            Write(Path.Combine(dir, now), "12345");
            var host = new Host();
            var volume = new FakeVolume
            {
                Records = _ =>
                {
                    var r = new VolumeRecords();
                    r.EnsureRoot();
                    if (folder) r.SetFromUsn(40, VolumeRecords.RootRecord, "Old name", FileAttributes.Directory);
                    return r;
                },
                Journal = read =>
                {
                    if (read == 1)
                        return folder ? UsnRecordBytes(41, 40, 100, "x.txt", UsnReason.FileCreate | UsnReason.Close)
                            : UsnRecordBytes(41, VolumeRecords.RootRecord, 100, "~WRD0004.tmp", UsnReason.FileCreate | UsnReason.Close);
                    if (read != 2) return null;
                    Thread.Sleep(900); // the size is looked for under the old name meanwhile
                    return folder
                        ?
                        [
                            .. UsnRecordBytes(40, VolumeRecords.RootRecord, 101, "Old name", UsnReason.RenameOldName, FileAttributes.Directory),
                            .. UsnRecordBytes(40, VolumeRecords.RootRecord, 102, "New name", UsnReason.RenameNewName | UsnReason.Close, FileAttributes.Directory),
                        ]
                        :
                        [
                            .. UsnRecordBytes(41, VolumeRecords.RootRecord, 101, "~WRD0004.tmp", UsnReason.RenameOldName),
                            .. UsnRecordBytes(41, VolumeRecords.RootRecord, 102, "report.docx", UsnReason.RenameNewName | UsnReason.Close),
                        ];
                },
            };
            using var root = new NtfsVolumeIndexer(host, dir, volume);
            root.Scan(CancellationToken.None);
            root.StartMonitoring();
            int Id() => Enumerable.Range(0, host.Index.Count).FirstOrDefault(i => host.Index.IsAlive(i) && host.Index.GetFullPath(i).EndsWith(@"\" + now), -1);
            Assert.True(WaitFor(() => Id() >= 0), "the rename was never applied");
            Assert.True(WaitFor(() => host.Index.Size(Id()) == 5), $"{host.Index.Size(Id())} bytes");
        }
        finally { Directory.Delete(dir, true); }
    }

    internal static byte[] UsnRecordBytes(long record, long parent, long usn, string name, UsnReason reason, FileAttributes attributes = FileAttributes.Archive,
        long time = 0)
    {
        int len = (0x3C + name.Length * 2 + 7) & ~7;
        var b = new byte[len];
        BitConverter.GetBytes(len).CopyTo(b, 0);
        BitConverter.GetBytes((ushort)2).CopyTo(b, 4);
        BitConverter.GetBytes((ulong)record | 1UL << 48).CopyTo(b, 8);
        BitConverter.GetBytes((ulong)parent | 1UL << 48).CopyTo(b, 16);
        BitConverter.GetBytes(usn).CopyTo(b, 24);
        BitConverter.GetBytes(time).CopyTo(b, 32);
        BitConverter.GetBytes((uint)reason).CopyTo(b, 40);
        BitConverter.GetBytes((uint)attributes).CopyTo(b, 52);
        BitConverter.GetBytes((ushort)(name.Length * 2)).CopyTo(b, 56);
        BitConverter.GetBytes((ushort)0x3C).CopyTo(b, 58);
        System.Text.Encoding.Unicode.GetBytes(name).CopyTo(b, 0x3C);
        return b;
    }

    [Fact]
    public void Monitor_ends_quietly_when_the_volume_is_closed_under_it()
    {
        var host = new Host();
        var volume = new FakeVolume();
        using var root = new NtfsVolumeIndexer(host, "T:", volume);
        root.Scan(CancellationToken.None);
        volume.ThrowDisposedOnJournalRead = true;
        // Uncaught, this would take the whole process down (it is a plain thread).
        root.StartMonitoring();
        Assert.True(WaitFor(() => Volatile.Read(ref volume.JournalReads) >= 1));
        Thread.Sleep(600);
        Assert.Equal(1, Volatile.Read(ref volume.JournalReads));
        var sw = Stopwatch.StartNew();
        root.StopMonitoring();
        Assert.True(sw.ElapsedMilliseconds < 1000);
    }

    [Fact]
    public unsafe void Disposed_service_source_fails_at_once_and_never_reconnects()
    {
        // Built unconnected, for a drive the service would refuse anyway: nothing here may reach the service.
        var source = (ServiceVolumeSource)Activator.CreateInstance(typeof(ServiceVolumeSource),
            BindingFlags.Instance | BindingFlags.NonPublic, null, ["1:"], null)!;
        source.Dispose();

        var sw = Stopwatch.StartNew();
        Assert.False(source.TryQueryJournal(create: false, out _)); // a reconnect attempt would wait up to 2 s
        Assert.Throws<ObjectDisposedException>(() => source.ReadRecords(0, CancellationToken.None, _ => { }, out _));
        Assert.Throws<ObjectDisposedException>(() => ReadJournal(source));
        Assert.True(sw.ElapsedMilliseconds < 500, $"took {sw.ElapsedMilliseconds} ms");
        source.Dispose(); // twice is fine
    }

    static unsafe int ReadJournal(IVolumeSource source)
    {
        byte* buffer = (byte*)NativeMemory.Alloc(4096);
        try { return source.ReadJournal(0, 0, buffer, 4096); }
        finally { NativeMemory.Free(buffer); }
    }
}
