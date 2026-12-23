using System.Runtime.InteropServices;
using Anything.Core;
using Anything.Core.Indexing;
using static Anything.Tests.Indexing.DriveIndexingTestSupport;
using static Anything.Tests.Indexing.NtfsVolumeIndexerLifecycleTests;

namespace Anything.Tests.Indexing;

/// <summary>
/// An NTFS drive over a save and the next start: what still waited to be read when the index was saved isn't lost. And
/// compared with the drive's own table of files now and then, which puts right what the journal doesn't tell and what went
/// wrong before. A temp folder plays the drive, so sizes and dates are real.
/// </summary>
public sealed class NtfsCatchUpTests : IDisposable
{
    readonly string _dir = Directory.CreateTempSubdirectory("rp-ntfs-").FullName;
    string Drive => Path.Combine(_dir, "drive");
    string Db => Path.Combine(_dir, "test.db");
    string At(string relative) => Path.Combine(Drive, relative);

    const long Top = VolumeRecords.RootRecord;
    const UsnReason Made = UsnReason.FileCreate | UsnReason.DataExtend | UsnReason.Close, Written = UsnReason.DataExtend | UsnReason.Close;
    static readonly DateTime LongAgo = new(2020, 5, 17, 12, 0, 0, DateTimeKind.Utc);

    public NtfsCatchUpTests() => Directory.CreateDirectory(Drive);

    public void Dispose() => FolderCatchUpTests.Tidy(_dir);

    /// <summary>What a drive's file table has: the files and folders given, with these sizes and dates.</summary>
    internal static VolumeRecords Table(params (long Rec, long Parent, string Name, long Size, DateTime Written)[] files)
    {
        var table = new VolumeRecords();
        table.EnsureRoot();
        foreach (var (rec, parent, name, size, written) in files)
        {
            var r = new MftRecord
            {
                RecordNumber = rec, Flags = (ushort)(size < 0 ? 3 : 1), HasStandardInformation = true, HasData = size >= 0, DataSize = size,
                CreationTime = written.ToFileTimeUtc(), ModificationTime = written.ToFileTimeUtc(), Attributes = size < 0 ? 0 : FileAttributes.Archive,
            };
            r.FileNames.Add(new MftFileName(parent, 1, name, FileNameNamespace.Win32));
            table.Merge(r);
        }
        return table;
    }

    static int Id(FileIndex index, string path) =>
        Enumerable.Range(0, index.Count).FirstOrDefault(i => index.IsAlive(i) && string.Equals(index.GetFullPath(i), path, StringComparison.OrdinalIgnoreCase), -1);

    /// <summary>The number the file or folder really has in its drive's file table.</summary>
    internal static long Number(string path)
    {
        Assert.True(Native.TryGetMetadata(path, out long number, out _, out _, out _, out _, out _, out int error), $"{path}: {error}");
        return number;
    }

    static DateTime Modified(FileIndex index, string path) => DateTime.FromFileTimeUtc(index.Modified(Id(index, path)));

    /// <summary>Follows the journal until it was read to its end (once more, when it was before).</summary>
    static void ReadToTheEnd(FakeVolume volume)
    {
        int read = Volatile.Read(ref volume.JournalReads);
        Assert.True(WaitFor(() => { lock (volume.JournalStarts) return volume.JournalStarts.Skip(read).Count(s => s.Start >= volume.JournalEnd) > 1; }), "the journal wasn't read to its end");
    }

    void Save(NtfsVolumeIndexer root, FileIndex index, string? db = null)
    {
        lock (root.Sync)
        {
            var (id, usn) = root.JournalPosition;
            IndexDatabase.Save(db ?? Db, index,
            [
                new DbRoot
                {
                    Path = root.RootName, Kind = RootKind.Ntfs, JournalId = id, NextUsn = usn, WholeReadUtc = root.WholeReadUtc,
                    RootId = root.RootId, IdToFrn = root.BuildIdToFrn(index.Count),
                },
            ]);
        }
    }

    /// <summary>The next start: what was saved, followed on from there.</summary>
    NtfsVolumeIndexer Load(Host host, FakeVolume volume, string? drive = null, string? db = null)
    {
        var root = new NtfsVolumeIndexer(host, drive ?? Drive, volume);
        Assert.True(root.AttachLoaded(Assert.Single(IndexDatabase.Load(db ?? Db, host.Index)!)));
        return root;
    }

    // ---- saved while something waits ----

    [Theory]
    [InlineData("new")]
    [InlineData("written")]
    [InlineData("renamed")]
    [InlineData("linked")]
    public void A_size_still_to_be_read_when_the_index_is_saved_is_read_after_the_next_start(string what)
    {
        Write(At("report.docx"), "12345");
        long number = Number(At("report.docx"));
        var volume = new FakeVolume
        {
            Records = _ => what switch
            {
                "new" => Table(),
                "renamed" => Table((number, Top, "~WRD0004.tmp", 0, LongAgo)),
                _ => Table((number, Top, "report.docx", 0, LongAgo)),
            },
        };
        var first = new Host();
        using (var root = new NtfsVolumeIndexer(first, Drive, volume) { FlushEveryMs = Timeout.Infinite })
        {
            root.Scan(CancellationToken.None);
            volume.Held = what switch
            {
                "new" => [(100, UsnRecordBytes(number, Top, 100, "report.docx", Made))],
                "written" => [(100, UsnRecordBytes(number, Top, 100, "report.docx", Written))],
                // Linked while it was still being written to: one record says both.
                "linked" => [(100, UsnRecordBytes(number, Top, 100, "report.docx", Written | UsnReason.HardLinkChange))],
                _ =>
                [
                    (100, UsnRecordBytes(number, Top, 100, "~WRD0004.tmp", UsnReason.RenameOldName)),
                    (101, UsnRecordBytes(number, Top, 101, "report.docx", UsnReason.RenameNewName | UsnReason.Close)),
                ],
            };
            volume.JournalEnd = 102;
            root.StartMonitoring();
            ReadToTheEnd(volume);
            Assert.Equal(0, first.Index.Size(Id(first.Index, At("report.docx")))); // there, its size still to be read
            Save(root, first.Index);
        }

        var host = new Host();
        using var next = Load(host, new FakeVolume { Held = volume.Held, JournalEnd = volume.JournalEnd }); // the first one was closed
        next.StartMonitoring();
        Assert.True(WaitFor(() => host.Index.Size(Id(host.Index, At("report.docx"))) == 5, 3000), $"{host.Index.Size(Id(host.Index, At("report.docx")))} bytes");
        Assert.Equal(File.GetLastWriteTimeUtc(At("report.docx")), Modified(host.Index, At("report.docx")));
        // With nothing left to read, a start after that goes on from the end.
        Assert.True(WaitFor(() => { lock (next.Sync) return next.JournalPosition == (7UL, 102L); }), $"{next.JournalPosition}");
    }

    [Fact]
    public void A_file_that_is_gone_again_does_not_hold_the_saved_position_back_for_good()
    {
        var volume = new FakeVolume { Records = _ => Table() };
        var host = new Host();
        using var root = new NtfsVolumeIndexer(host, Drive, volume);
        root.Scan(CancellationToken.None);
        volume.Held = [(100, UsnRecordBytes(41, Top, 100, "gone.tmp", Made))];
        volume.JournalEnd = 101;
        root.StartMonitoring();
        Assert.True(WaitFor(() => { lock (root.Sync) return root.JournalPosition == (7UL, 101L); }), $"{root.JournalPosition}");
    }

    /// <summary>A folder whose changes are written down as Windows does in a drive's journal, with the numbers its files have.</summary>
    sealed class Journaled(string top, string elsewhere, int seed)
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool CreateHardLinkW(string link, string existing, nint security);

        public readonly List<(long Usn, byte[] Record)> Records = [];
        /// <summary>What was done, for the message when it goes wrong.</summary>
        public readonly List<string> Steps = [];
        readonly Random _random = new(seed);
        readonly List<string> _files = [], _folders = [top];
        long _usn = 100;
        int _named;

        public long End => _usn;

        /// <summary>A virus scanner has a new file open for a moment, and then nothing can be done to it or the folder it is in.</summary>
        static void Do(Action what) => FileRetry.Run(what, 100, () => Thread.Sleep(50));

        void Log(string path, long number, UsnReason reason, bool folder = false) =>
            Log(Path.GetFileName(path), Path.GetDirectoryName(path) is { } parent && parent != top ? Number(parent) : Top, number, reason, folder);

        void Log(string name, long parent, long number, UsnReason reason, bool folder)
        {
            Records.Add((_usn, UsnRecordBytes(number, parent, _usn, name, reason, folder ? FileAttributes.Directory : FileAttributes.Archive)));
            _usn++;
        }

        string Short(string path) => path.StartsWith(top + "\\") ? path[top.Length..] : "elsewhere" + path[elsewhere.Length..];
        T Any<T>(List<T> of) => of[_random.Next(of.Count)];
        string NewName(string prefix) => Path.Combine(Any(_folders), $"{prefix}{++_named}");

        public void Do(int steps)
        {
            for (int i = 0; i < steps; i++) Step(_files.Count == 0 ? 0 : _random.Next(18));
        }

        void Step(int kind)
        {
            switch (kind)
            {
                case 0 or 1 or 2: Create(NewName("f")); break;
                case 3: Write(Any(_files)); break;
                case 4 or 5: Rename(Any(_files), NewName("r")); break;
                case 6: // twice in a row, by a name nobody sees for long
                    string file = Any(_files), between = NewName("b");
                    Rename(file, between);
                    Rename(between, NewName("r"));
                    break;
                case 7: Replace(Any(_files)); break;
                case 8: Delete(Any(_files)); break;
                case 9 or 10: Link(Any(_files), NewName("l")); break;
                case 11: MakeFolder(NewName("d")); break;
                case 12 when _folders.Count > 1: Move(_folders[_random.Next(1, _folders.Count)], NewName("m")); break;
                case 13 when _folders.Count > 3: DeleteFolder(_folders[_random.Next(1, _folders.Count)]); break;
                // To a folder on the drive that isn't indexed, and back.
                case 14 when _folders.Count > 1: Move(_folders[_random.Next(1, _folders.Count)], Path.Combine(elsewhere, $"o{++_named}")); break;
                case 15: Rename(Any(_files), Path.Combine(elsewhere, $"o{++_named}")); break;
                case 16 or 17 when Directory.EnumerateFileSystemEntries(elsewhere).ToList() is { Count: > 0 } there:
                    string back = Any(there);
                    if (Directory.Exists(back)) Move(back, NewName("i")); else Rename(back, NewName("i"));
                    break;
            }
        }

        public void Create(string path)
        {
            Steps.Add("create " + path[top.Length..]);
            int size = _random.Next(4) == 0 ? 0 : _random.Next(1, 5000);
            Do(() => File.WriteAllBytes(path, new byte[size]));
            long number = Number(path);
            var reason = UsnReason.FileCreate;
            Log(path, number, reason);
            if (size > 0) Log(path, number, reason |= UsnReason.DataExtend);
            Log(path, number, reason | UsnReason.Close);
            _files.Add(path);
        }

        void Write(string path)
        {
            Steps.Add("write " + path[top.Length..]);
            var bytes = new byte[_random.Next(1, 5000)];
            Do(() => File.WriteAllBytes(path, bytes));
            Log(path, Number(path), UsnReason.DataTruncation);
            Log(path, Number(path), UsnReason.DataTruncation | UsnReason.DataExtend);
            Log(path, Number(path), UsnReason.DataTruncation | UsnReason.DataExtend | UsnReason.Close);
        }

        public void Rename(string from, string to)
        {
            Steps.Add($"rename {Short(from)} to {Short(to)}");
            long number = Number(from);
            Log(from, number, UsnReason.RenameOldName);
            Do(() => File.Move(from, to));
            Log(to, number, UsnReason.RenameNewName);
            Log(to, number, UsnReason.RenameNewName | UsnReason.Close);
            Look();
        }

        /// <summary>What there is now in the folder that is indexed.</summary>
        void Look()
        {
            _files.Clear();
            _files.AddRange(Directory.EnumerateFiles(top, "*", SearchOption.AllDirectories));
            _folders.Clear();
            _folders.Add(top);
            _folders.AddRange(Directory.EnumerateDirectories(top, "*", SearchOption.AllDirectories));
        }

        /// <summary>As programs save: written under another name, then put in the file's place.</summary>
        void Replace(string path)
        {
            string temp = NewName("t");
            Create(temp);
            Gone(path);
            Rename(temp, path);
        }

        public void Delete(string path)
        {
            Steps.Add("delete " + path[top.Length..]);
            Gone(path);
        }

        void Gone(string path)
        {
            long number = Number(path);
            bool last = _files.Concat(Directory.EnumerateFiles(elsewhere, "*", SearchOption.AllDirectories)).Count(f => Number(f) == number) == 1;
            if (!last) Log(path, number, UsnReason.HardLinkChange);
            Log(path, number, (last ? UsnReason.FileDelete : UsnReason.HardLinkChange) | UsnReason.Close);
            Do(() => File.Delete(path));
            _files.Remove(path);
        }

        public void Link(string path, string link)
        {
            Steps.Add($"link {link[top.Length..]} to {path[top.Length..]}");
            Assert.True(CreateHardLinkW(link, path, 0));
            Log(link, Number(path), UsnReason.HardLinkChange);
            Log(link, Number(path), UsnReason.HardLinkChange | UsnReason.Close);
            _files.Add(link);
        }

        public void MakeFolder(string path)
        {
            Steps.Add("folder " + path[top.Length..]);
            Directory.CreateDirectory(path);
            Log(path, Number(path), UsnReason.FileCreate, folder: true);
            Log(path, Number(path), UsnReason.FileCreate | UsnReason.Close, folder: true);
            _folders.Add(path);
        }

        public void Move(string from, string to)
        {
            if ((to + "\\").StartsWith(from + "\\")) return; // into itself
            Steps.Add($"move {Short(from)} to {Short(to)}");
            long number = Number(from);
            Log(from, number, UsnReason.RenameOldName, folder: true);
            Do(() => Directory.Move(from, to));
            Log(to, number, UsnReason.RenameNewName, folder: true);
            Log(to, number, UsnReason.RenameNewName | UsnReason.Close, folder: true);
            Look();
        }

        public void DeleteFolder(string path)
        {
            Steps.Add("delete all of " + path[top.Length..]);
            foreach (string file in _files.Where(f => f.StartsWith(path + "\\")).ToArray()) Gone(file);
            foreach (string folder in _folders.Where(f => f == path || f.StartsWith(path + "\\")).OrderByDescending(f => f.Length).ToArray())
            {
                Log(folder, Number(folder), UsnReason.FileDelete | UsnReason.Close, folder: true);
                Do(() => Directory.Delete(folder));
                _folders.Remove(folder);
            }
        }
    }

    /// <summary>Path, size and date of everything, as the disk has it and as the index has it.</summary>
    static string[] OnDisk(string drive) =>
    [
        // Each asked itself: a folder's list is behind with the dates of folders, and with a file's other names.
        .. Directory.EnumerateFileSystemEntries(drive, "*", SearchOption.AllDirectories)
            .Select(p => Native.TryGetMetadata(p, out _, out long size, out long written, out _) ? $"{p} {size} {written}" : "can't read " + p).Order(StringComparer.Ordinal),
    ];

    static string[] InIndex(NtfsVolumeIndexer root, FileIndex index) =>
    [
        .. Enumerable.Range(0, index.Count).Where(i => i != root.RootId && index.IsAlive(i))
            .Select(i => $"{index.GetFullPath(i)} {(index.IsDirectory(i) ? -1 : index.Size(i))} {index.Modified(i)}").Order(StringComparer.Ordinal),
    ];

    [Theory]
    [InlineData("a link in a folder renamed since")]
    [InlineData("a link that is gone again")]
    [InlineData("one of two names deleted")]
    [InlineData("a link renamed since")]
    [InlineData("a folder moved in, then on")]
    [InlineData("a new file linked into a folder that moved in before")]
    [InlineData("a file moved out and back under another name")]
    public void Followed_long_after_everything_has_the_names_it_has_now(string what)
    {
        // The journal says that something happened to a name, not whether it was made or deleted, and nothing of what is in
        // a folder that moves in: the disk is looked at for that, which is far ahead of the journal at a start.
        string elsewhere = Directory.CreateDirectory(Path.Combine(_dir, "not indexed")).FullName;
        string Out(string name) => Path.Combine(elsewhere, name);
        var changes = new Journaled(Drive, elsewhere, 1);
        changes.MakeFolder(At("d"));
        changes.Create(At("f"));
        changes.Create(At(@"d\g"));
        switch (what)
        {
            case "a link in a folder renamed since":
                changes.Link(At("f"), At(@"d\l"));
                changes.Move(At("d"), At("e"));
                break;
            case "a link that is gone again":
                changes.Link(At("f"), At(@"d\l"));
                changes.Delete(At(@"d\l"));
                break;
            case "one of two names deleted":
                changes.Link(At("f"), At(@"d\l"));
                changes.Delete(At("f"));
                break;
            case "a link renamed since":
                changes.Link(At("f"), At(@"d\l"));
                changes.Rename(At(@"d\l"), At("m"));
                changes.Rename(At("m"), At(@"d\n"));
                break;
            case "a folder moved in, then on":
                changes.Move(At("d"), Out("d"));
                changes.Move(Out("d"), At("e"));
                changes.Move(At("e"), At("h"));
                break;
            case "a new file linked into a folder that moved in before":
                changes.Move(At("d"), Out("d"));
                changes.Move(Out("d"), At("e"));
                changes.Create(At("new"));
                changes.Link(At("new"), At(@"e\l"));
                break;
            case "a file moved out and back under another name":
                changes.Link(At("f"), At(@"d\l"));
                changes.Rename(At("f"), Out("f"));
                changes.Rename(Out("f"), At(@"d\back"));
                break;
        }
        var host = new Host();
        var volume = new FakeVolume { Records = _ => Table() };
        using var root = new NtfsVolumeIndexer(host, Drive, volume);
        root.Scan(CancellationToken.None);
        volume.Held = [.. changes.Records];
        volume.JournalEnd = changes.End;
        root.StartMonitoring();
        Assert.True(WaitFor(() => { lock (root.Sync) return root.JournalPosition == (7UL, changes.End); }), "not read to the end");
        string[] has;
        lock (root.Sync) has = InIndex(root, host.Index);
        Assert.Equal(OnDisk(Drive), has);
    }

    [Theory]
    [InlineData("deleted", 0)] // empty by then: nothing to look for
    [InlineData("moved out", 1)]
    public void Many_folders_that_go_at_once_take_one_look_through_the_index_at_most(string what, int looks)
    {
        // In each a file of its own and one linked from elsewhere, as package managers do: of the link, the journal says only
        // that something happened to it. An index of millions takes a while to go through, and it did for each folder.
        string elsewhere = Directory.CreateDirectory(Path.Combine(_dir, "not indexed")).FullName;
        var changes = new Journaled(Drive, elsewhere, 1);
        changes.Create(At("store"));
        for (int i = 0; i < 20; i++)
        {
            changes.MakeFolder(At("d" + i));
            changes.Create(At($@"d{i}\own"));
            changes.Link(At("store"), At($@"d{i}\linked"));
        }
        var host = new Host();
        var volume = new FakeVolume { Records = _ => Table() };
        using var root = new NtfsVolumeIndexer(host, Drive, volume);
        root.Scan(CancellationToken.None);
        void Follow()
        {
            volume.Held = [.. changes.Records];
            volume.JournalEnd = changes.End;
            Assert.True(WaitFor(() => { lock (root.Sync) return root.JournalPosition == (7UL, changes.End); }), "not read to the end");
            string[] has;
            lock (root.Sync) has = InIndex(root, host.Index);
            Assert.Equal(OnDisk(Drive), has);
        }
        root.StartMonitoring();
        Follow();
        Assert.Equal(62, host.Index.Count - host.Index.DeadCount);

        for (int i = 0; i < 20; i++)
            if (what == "deleted") changes.DeleteFolder(At("d" + i)); else changes.Move(At("d" + i), Path.Combine(elsewhere, "d" + i));
        Follow();
        Assert.Equal(2, host.Index.Count - host.Index.DeadCount);
        Assert.Equal(looks, host.Index.TreePasses);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Sizes_are_read_when_the_journal_was_followed_to_its_end_or_if_that_takes_long(bool takesLong)
    {
        // While it is still behind, reading them would hold it up, and most often for files that change again further on.
        Write(At("report.docx"), "12345");
        long number = Number(At("report.docx"));
        using var goOn = new ManualResetEventSlim();
        var volume = new FakeVolume
        {
            Records = _ => Table(),
            // More than one read of it.
            Held = [.. Enumerable.Range(100, 1000).Select(usn => ((long)usn, UsnRecordBytes(number, Top, usn, "report.docx", Made)))],
            JournalEnd = 1100,
        };
        var host = new Host();
        using var root = new NtfsVolumeIndexer(host, Drive, volume) { FlushEveryMs = 20, FlushBehindMs = takesLong ? 100 : 60_000 };
        root.Scan(CancellationToken.None);
        int first = volume.JournalReads + 1;
        volume.JournalErrors = read => { if (read > first) goOn.Wait(); return 0; };
        root.StartMonitoring();
        long Size() => host.Index.Size(Id(host.Index, At("report.docx")));
        Assert.True(WaitFor(() => Id(host.Index, At("report.docx")) >= 0));
        if (takesLong) Assert.True(WaitFor(() => Size() == 5), "not read while it is behind");
        else
        {
            Thread.Sleep(300);
            Assert.Equal(0, Size());
        }
        goOn.Set();
        Assert.True(WaitFor(() => { lock (root.Sync) return root.JournalPosition == (7UL, 1100L); }), "not read to the end");
        Assert.Equal(5, Size());
    }

    [Fact]
    public void What_changed_shortly_before_a_drive_is_read_is_right_though_its_file_table_does_not_have_it_yet()
    {
        string elsewhere = Directory.CreateDirectory(Path.Combine(_dir, "not indexed")).FullName;
        var changes = new Journaled(Drive, elsewhere, 1);
        changes.MakeFolder(At("d"));
        changes.Create(At("grown"));
        changes.Create(At("gone"));
        changes.Create(At("old name"));
        long d = Number(At("d")), grown = Number(At("grown")), gone = Number(At("gone")), renamed = Number(At("old name"));
        changes.Delete(At("gone"));
        changes.Rename(At("old name"), At(@"d\new name"));
        changes.Create(At(@"d\new"));
        changes.Move(At("d"), At("e"));
        // As the disk still has it: from before all but the first of that.
        var volume = new FakeVolume
        {
            Records = _ => Table((d, Top, "d", -1, LongAgo), (grown, Top, "grown", 0, LongAgo), (gone, Top, "gone", 5, LongAgo), (renamed, Top, "old name", 0, LongAgo)),
            Held = [.. changes.Records],
            JournalEnd = changes.End,
        };
        var host = new Host();
        using var root = new NtfsVolumeIndexer(host, Drive, volume);
        root.Scan(CancellationToken.None);
        root.StartMonitoring();
        Assert.True(WaitFor(() => { lock (root.Sync) return root.JournalPosition == (7UL, changes.End); }), "not read to the end");
        string[] has;
        lock (root.Sync) has = InIndex(root, host.Index);
        Assert.Equal(OnDisk(Drive), has);
    }

    /// <summary>All that is on the drive now as its file table would have it: per number the names, the size and the date.</summary>
    static Dictionary<long, (List<(long Parent, string Name)> Names, long Size, DateTime Written)> Snapshot(string drive, string elsewhere)
    {
        var table = new Dictionary<long, (List<(long, string)> Names, long, DateTime)>();
        foreach (string path in new[] { drive, elsewhere }.SelectMany(d => Directory.EnumerateFileSystemEntries(d, "*", SearchOption.AllDirectories)))
        {
            Assert.True(Native.TryGetMetadata(path, out long number, out _, out long size, out long written, out _, out _, out int error), $"{path}: {error}");
            if (!table.TryGetValue(number, out var has)) table[number] = has = ([], size, DateTime.FromFileTimeUtc(written));
            has.Names.Add((Path.GetDirectoryName(path) is { } parent && parent != drive ? Number(parent) : Top, Path.GetFileName(path)));
        }
        return table;
    }

    [Fact]
    public void Read_while_part_of_the_file_table_is_behind_everything_is_right_once_the_journal_was_followed()
    {
        // Windows writes the table bit by bit: of some files it has what is so now, of others what was a while ago.
        var wrong = new System.Collections.Concurrent.ConcurrentQueue<string>();
        Parallel.For(0, 40, new ParallelOptions { MaxDegreeOfParallelism = 8 }, seed =>
        {
            string drive = Directory.CreateDirectory(Path.Combine(_dir, "read" + seed)).FullName, elsewhere = Directory.CreateDirectory(Path.Combine(_dir, "out " + seed)).FullName;
            var changes = new Journaled(drive, elsewhere, seed);
            var random = new Random(seed);
            changes.Do(15);
            var before = Snapshot(drive, elsewhere);
            int from = random.Next(0, changes.Records.Count + 1);
            changes.Do(25);
            var now = Snapshot(drive, elsewhere);
            var expected = OnDisk(drive);

            var table = Table();
            var behind = new List<long>();
            foreach (long rec in before.Keys.Union(now.Keys).Order())
            {
                bool old = random.Next(2) == 0;
                if (old) behind.Add(rec);
                if (!(old ? before : now).TryGetValue(rec, out var file)) continue;
                var r = new MftRecord
                {
                    RecordNumber = rec, Flags = (ushort)(file.Size < 0 ? 3 : 1), HasStandardInformation = true, HasData = file.Size >= 0, DataSize = file.Size,
                    CreationTime = file.Written.ToFileTimeUtc(), ModificationTime = file.Written.ToFileTimeUtc(), Attributes = file.Size < 0 ? 0 : FileAttributes.Archive,
                };
                foreach (var (parent, name) in file.Names) r.FileNames.Add(new MftFileName(parent, 1, name, FileNameNamespace.Win32));
                table.Merge(r);
            }

            var host = new Host();
            using var root = new NtfsVolumeIndexer(host, drive, new FakeVolume { Records = _ => table, Held = [.. changes.Records.Skip(from)], JournalEnd = changes.End });
            root.Scan(CancellationToken.None);
            root.StartMonitoring();
            bool read = WaitFor(() => { lock (root.Sync) return root.JournalPosition == (7UL, changes.End); });
            string[] has;
            lock (root.Sync) has = InIndex(root, host.Index);
            if (read && has.SequenceEqual(expected)) return;
            wrong.Enqueue($"{seed}, behind with {string.Join(", ", behind)}, followed from {from} of {changes.Records.Count} records{(read ? "" : ", not read to the end")}:\n    "
                + string.Join("\n    ", expected.Except(has).Select(e => "disk:  " + e[drive.Length..]).Concat(has.Except(expected).Select(e => "index: " + e[drive.Length..])))
                + "\n  after " + string.Join("; ", changes.Steps));
        });
        Assert.True(wrong.IsEmpty, $"{wrong.Count} of 40\n" + string.Join("\n", wrong.Take(3)));
    }

    [Theory]
    [InlineData(1, 0, 0, 300, 600)] // a page a second: from five to ten minutes back
    [InlineData(100, 0, 0, 16, 16)] // quiet: the first look, 64 KB back, is far enough
    [InlineData(0.01, 0, 0, 2625, 2625)] // too many changes for that, and Windows drops the oldest: seven eighths of what it has
    [InlineData(0.01, 2900, 0, 100, 100)] // new, and nothing is dropped yet: all of it
    [InlineData(0.01, 0, 1000, 1625, 1625)] // as many while the drive was read, and the oldest are gone by then
    [InlineData(0.01, 0, 2900, 0, 0)] // so many that hardly more is left than what came since
    public void The_journal_is_followed_from_some_minutes_before_the_drive_was_read(double secondsPerPage, int firstPage, int meanwhile, int atLeast, int atMost)
    {
        const int Pages = 3000, Page = 4096;
        var now = DateTime.UtcNow;
        FakeVolume volume = null!;
        volume = new FakeVolume
        {
            Records = _ =>
            {
                volume.JournalStart += (long)meanwhile * Page;
                volume.JournalEnd += (long)meanwhile * Page;
                return Table();
            },
            Held =
            [
                .. Enumerable.Range(firstPage, Pages - firstPage).Select(i => ((long)i * Page,
                    UsnRecordBytes(41, 900, (long)i * Page, "somewhere else.txt", Written, time: now.AddSeconds((i - Pages) * secondsPerPage).ToFileTimeUtc()))),
            ],
            JournalStart = (long)firstPage * Page,
            JournalEnd = (long)Pages * Page,
            JournalSize = 8 << 20,
        };
        using var root = new NtfsVolumeIndexer(new Host(), Drive, volume);
        root.Scan(CancellationToken.None);
        root.StartMonitoring();
        Assert.True(WaitFor(() => { lock (volume.JournalStarts) return volume.JournalStarts.Count > 0; }));
        long from;
        lock (volume.JournalStarts) from = volume.JournalStarts[0].Start;
        Assert.Equal(0, from % Page);
        Assert.InRange(Pages - from / Page, atLeast, atMost);
    }

    [Fact]
    public void A_folder_renamed_while_the_one_it_is_in_is_listed_still_brings_what_is_in_it()
    {
        string elsewhere = Directory.CreateDirectory(Path.Combine(_dir, "not indexed")).FullName;
        var changes = new Journaled(Drive, elsewhere, 1);
        changes.MakeFolder(At("d"));
        changes.MakeFolder(At(@"d\a"));
        changes.Create(At(@"d\a\x"));
        changes.Move(At("d"), Path.Combine(elsewhere, "d"));
        changes.Move(Path.Combine(elsewhere, "d"), At("e"));
        var host = new Host();
        var volume = new FakeVolume { Records = _ => Table() };
        using var root = new NtfsVolumeIndexer(host, Drive, volume);
        root.Scan(CancellationToken.None);
        volume.Held = [.. changes.Records];
        volume.JournalEnd = changes.End;
        bool renamed = false;
        root.FolderListedForTest = path =>
        {
            if (renamed || path != At("e")) return;
            renamed = true;
            changes.Move(At(@"e\a"), At(@"e\b"));
            volume.Held = [.. changes.Records];
            Volatile.Write(ref volume.JournalEnd, changes.End);
        };
        root.StartMonitoring();
        Assert.True(WaitFor(() => { lock (root.Sync) return root.JournalPosition == (7UL, changes.End); }), "not read to the end");
        Assert.True(renamed);
        string[] has;
        lock (root.Sync) has = InIndex(root, host.Index);
        Assert.Equal(OnDisk(Drive), has);
        Assert.Contains(has, h => h.Contains(@"e\b\x"));
    }

    [Fact]
    public void A_folder_that_moved_in_and_is_a_link_by_now_is_not_followed()
    {
        string elsewhere = Directory.CreateDirectory(Path.Combine(_dir, "not indexed")).FullName;
        File.WriteAllText(Path.Combine(elsewhere, "x.txt"), "x");
        FolderCatchUpTests.Junction(At("e"), elsewhere);
        long number = Number(At("e"));
        var host = new Host();
        var volume = new FakeVolume { Records = _ => Table() };
        using var root = new NtfsVolumeIndexer(host, Drive, volume);
        root.Scan(CancellationToken.None);
        volume.Held =
        [
            (100, UsnRecordBytes(number, 900, 100, "d", UsnReason.RenameOldName, FileAttributes.Directory)),
            (101, UsnRecordBytes(number, Top, 101, "e", UsnReason.RenameNewName | UsnReason.Close, FileAttributes.Directory)),
        ];
        volume.JournalEnd = 102;
        root.StartMonitoring();
        Assert.True(WaitFor(() => { lock (root.Sync) return root.JournalPosition == (7UL, 102L); }), $"{root.JournalPosition}");
        Assert.Equal(DriveIndexingTestSupport.Expected(Drive, "e"), DriveIndexingTestSupport.Paths(host.Index));
        root.StopMonitoring();
        Directory.Delete(At("e")); // for the clean-up
    }

    [Fact]
    public void Saved_at_any_moment_the_index_is_right_after_the_next_start()
    {
        // All that a drive goes through, saved while the last of it still waits to be read, and followed on from there: what
        // was followed before the save is followed again from where the first of it waited.
        var wrong = new System.Collections.Concurrent.ConcurrentQueue<string>();
        int readWhole = 0;
        Parallel.For(0, 40, new ParallelOptions { MaxDegreeOfParallelism = 8 }, seed =>
        {
            string drive = Directory.CreateDirectory(Path.Combine(_dir, "drive" + seed)).FullName, db = Path.Combine(_dir, seed + ".db");
            var changes = new Journaled(drive, Directory.CreateDirectory(Path.Combine(_dir, "not indexed " + seed)).FullName, seed);
            changes.Do(30);
            var expected = OnDisk(drive);
            int cut = new Random(seed).Next(1, changes.Records.Count + 1);

            var first = new Host();
            var volume = new FakeVolume { Records = _ => Table(), Held = [.. changes.Records.Take(cut)] };
            using (var root = new NtfsVolumeIndexer(first, drive, volume) { FlushEveryMs = Timeout.Infinite })
            {
                root.Scan(CancellationToken.None);
                volume.JournalEnd = 100 + cut;
                root.StartMonitoring();
                ReadToTheEnd(volume);
                Save(root, first.Index, db);
                if (root.JournalPosition == default)
                {
                    // A folder came in and what is in it isn't there yet: the next start reads the whole drive.
                    Interlocked.Increment(ref readWhole);
                    return;
                }
            }

            var host = new Host();
            using var next = Load(host, new FakeVolume { Held = [.. changes.Records], JournalEnd = changes.End }, drive, db);
            next.StartMonitoring();
            bool read = WaitFor(() => { lock (next.Sync) return next.JournalPosition == (7UL, changes.End); });
            string[] has;
            lock (next.Sync) has = InIndex(next, host.Index);
            if (read && has.SequenceEqual(expected)) return;
            wrong.Enqueue($"{seed}, saved after {cut} of {changes.Records.Count} records{(read ? "" : ", not read to the end")}:\n    "
                + string.Join("\n    ", expected.Except(has).Select(e => "disk:  " + e[drive.Length..]).Concat(has.Except(expected).Select(e => "index: " + e[drive.Length..])))
                + "\n  after " + string.Join("; ", changes.Steps));
        });
        Assert.True(wrong.IsEmpty, $"{wrong.Count} of 40\n" + string.Join("\n", wrong.Take(3)));
        Assert.InRange(readWhole, 0, 20);
    }

    // ---- folders ----

    [Theory]
    [InlineData("made")]
    [InlineData("deleted")]
    [InlineData("renamed")]
    [InlineData("moved")]
    [InlineData("linked")]
    public void A_folder_s_date_follows_what_is_put_into_it_and_taken_out(string what)
    {
        // Windows has no record for the folder itself, which gets a new date all the same.
        Directory.CreateDirectory(At("letters"));
        Directory.CreateDirectory(At("other"));
        if (what is not "deleted" and not "moved") Write(At(@"letters\new.txt"));
        if (what == "moved") Write(At(@"other\new.txt"));
        var volume = new FakeVolume
        {
            Records = _ => what is "made" or "linked"
                ? Table((40, Top, "letters", -1, LongAgo), (42, Top, "other", -1, LongAgo))
                : Table((40, Top, "letters", -1, LongAgo), (42, Top, "other", -1, LongAgo), (41, 40, "old.txt", 1, LongAgo)),
        };
        var host = new Host();
        using var root = new NtfsVolumeIndexer(host, Drive, volume);
        root.Scan(CancellationToken.None);
        Assert.Equal(LongAgo, Modified(host.Index, At("letters")));
        volume.Held = what switch
        {
            "made" => [(100, UsnRecordBytes(41, 40, 100, "new.txt", Made))],
            "deleted" => [(100, UsnRecordBytes(41, 40, 100, "old.txt", UsnReason.FileDelete | UsnReason.Close))],
            "linked" => [(100, UsnRecordBytes(41, 40, 100, "new.txt", UsnReason.HardLinkChange | UsnReason.Close))],
            _ =>
            [
                (100, UsnRecordBytes(41, 40, 100, "old.txt", UsnReason.RenameOldName)),
                (101, UsnRecordBytes(41, what == "moved" ? 42 : 40, 101, "new.txt", UsnReason.RenameNewName | UsnReason.Close)),
            ],
        };
        volume.JournalEnd = 102;
        root.StartMonitoring();
        foreach (string folder in what == "moved" ? new[] { "letters", "other" } : ["letters"])
            Assert.True(WaitFor(() => Modified(host.Index, At(folder)) == Directory.GetLastWriteTimeUtc(At(folder))), $"{folder}: {Modified(host.Index, At(folder))}");
        if (what != "moved") Assert.Equal(LongAgo, Modified(host.Index, At("other")));
    }
}
