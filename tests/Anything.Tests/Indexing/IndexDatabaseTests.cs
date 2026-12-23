using System.IO.Compression;
using System.Text;
using Anything.Core;
using Anything.Core.Indexing;

namespace Anything.Tests.Indexing;

public sealed class IndexDatabaseTests : IDisposable
{
    readonly string _dir = Directory.CreateTempSubdirectory("anything-db-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    static string[] Paths(FileIndex index) =>
        Enumerable.Range(0, index.Count).Where(index.IsAlive).Select(index.GetFullPath).OrderBy(p => p, StringComparer.Ordinal).ToArray();

    [Fact]
    public void Save_then_load_round_trips_entries_metadata_and_journal_info()
    {
        var index = new FileIndex();
        int c = index.AddRoot("C:");
        int win = index.Add("Windows", c, FileAttributes.Directory, -1, 100, 50);
        int notepad = index.Add("notepad.exe", win, FileAttributes.Archive, 123_456, 200, 60);
        int dead = index.Add("gone.txt", win, FileAttributes.Archive, 1, 1, 1);
        index.Remove(dead);
        // A child created before its (re-parented) folder: forward parent reference in id order.
        int late = index.Add("late.txt", c, FileAttributes.Normal, 7, 3, 2);
        int folder = index.Add("Moved", c, FileAttributes.Directory, -1, 4, 4);
        index.Rename(late, "late.txt", folder);

        int d = index.AddRoot(@"D:\Data");
        index.Add("ünïcödé ✓.txt", d, FileAttributes.Hidden, 42, 5, 6);

        var idToFrn = new long[index.Count];
        Array.Fill(idToFrn, -1);
        idToFrn[c] = 5; idToFrn[win] = 100; idToFrn[notepad] = 101; idToFrn[late] = 102; idToFrn[folder] = 103;

        string db = Path.Combine(_dir, "sub", "Anything.db");
        IndexDatabase.Save(db, index,
        [
            new DbRoot { Path = "C:", Kind = RootKind.Ntfs, JournalId = 0xABCDEF, NextUsn = 987654321, RootId = c, IdToFrn = idToFrn },
            new DbRoot { Path = @"D:\Data", Kind = RootKind.Folder, RootId = d },
        ]);
        Assert.True(File.Exists(db));
        Assert.False(File.Exists(db + ".tmp"));

        var loadedIndex = new FileIndex();
        var roots = IndexDatabase.Load(db, loadedIndex);
        Assert.NotNull(roots);
        Assert.Equal(Paths(index), Paths(loadedIndex));
        Assert.Equal(index.LiveCount, loadedIndex.LiveCount);

        var ntfs = roots!.Single(r => r.Kind == RootKind.Ntfs);
        Assert.Equal("C:", ntfs.Path);
        Assert.Equal(0xABCDEFUL, ntfs.JournalId);
        Assert.Equal(987654321, ntfs.NextUsn);
        Assert.NotNull(ntfs.Frns);
        int loadedNotepad = ntfs.Ids[Array.IndexOf(ntfs.Frns!, 101L)];
        Assert.Equal("notepad.exe", loadedIndex.Name(loadedNotepad));
        Assert.Equal(123_456, loadedIndex.Size(loadedNotepad));
        Assert.Equal(200, loadedIndex.Modified(loadedNotepad));
        Assert.Equal(60, loadedIndex.Created(loadedNotepad));
        Assert.Equal(FileAttributes.Archive, loadedIndex.Attributes(loadedNotepad));
        Assert.Equal(@"C:\Moved\late.txt", loadedIndex.GetFullPath(ntfs.Ids[Array.IndexOf(ntfs.Frns!, 102L)]));

        var folderRoot = roots!.Single(r => r.Kind == RootKind.Folder);
        Assert.Null(folderRoot.Frns);
        Assert.Equal(@"D:\Data\", loadedIndex.GetFullPath(folderRoot.RootId));
    }

    [Fact]
    public void Corrupt_or_unknown_database_is_ignored()
    {
        string db = Path.Combine(_dir, "bad.db");
        var index = new FileIndex();
        Assert.Null(IndexDatabase.Load(db, index)); // missing

        File.WriteAllBytes(db, [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13]);
        Assert.Null(IndexDatabase.Load(db, index));

        var good = new FileIndex();
        int r = good.AddRoot(@"E:\x");
        good.Add("a", r, FileAttributes.Normal, 1, 1, 1);
        IndexDatabase.Save(db, good, [new DbRoot { Path = @"E:\x", Kind = RootKind.Folder, RootId = r }]);
        var bytes = File.ReadAllBytes(db);
        File.WriteAllBytes(db, bytes[..(bytes.Length / 2)]); // truncated
        Assert.Null(IndexDatabase.Load(db, index));
        Assert.Equal(0, index.Count);
    }

    /// <summary>Everything the database keeps of an entry, by its place in the index.</summary>
    static string[] Everything(FileIndex index, int first = 0) => Enumerable.Range(first, index.Count - first)
        .Select(i => $"{index.GetFullPath(i)}|{(index.Parent(i) < 0 ? -1 : index.Parent(i) - first)}|{index.Attributes(i)}|{index.Size(i)}|{index.Modified(i)}|{index.Created(i)}|{index.ChildCount(i)}|{index.IsAlive(i)}")
        .ToArray();

    /// <summary>An index with one folder root, its names made by <paramref name="name"/>, a new folder after every 50 entries.</summary>
    static FileIndex Sample(int entries, Func<int, string> name, out int root)
    {
        var index = new FileIndex();
        root = index.AddRoot(@"D:\Data");
        int folder = root;
        for (int i = 1; i < entries; i++)
        {
            bool dir = i % 50 == 0;
            int id = index.Add(name(i), folder, dir ? FileAttributes.Directory : FileAttributes.Archive, dir ? -1 : i * 1000L, 1000 + i, 2000 + i);
            if (dir) folder = i % 500 == 0 ? root : id;
        }
        return index;
    }

    string Saved(FileIndex index, int root, string name = "Anything.db")
    {
        string db = Path.Combine(_dir, name);
        IndexDatabase.Save(db, index, [new DbRoot { Path = @"D:\Data", Kind = RootKind.Folder, JournalId = 7, NextUsn = 8, RulesStamp = 9, RootId = root }]);
        return db;
    }

    // The file is unpacked in pieces of 1 MB: whatever lies across the end of one must come out whole.
    [Fact]
    public void Entries_across_the_pieces_of_a_large_file_are_read_whole()
    {
        var random = new Random(5);
        string alphabet = "abcXYZ0123 _-.éüß✓漢字" + char.ConvertFromUtf32(0x1F600);
        var runes = alphabet.EnumerateRunes().ToArray();
        string Name(int i)
        {
            var b = new StringBuilder(i.ToString());
            for (int n = random.Next(1, 120); n > 0; n--) b.Append(runes[random.Next(runes.Length)].ToString());
            return b.ToString();
        }
        var index = Sample(40_000, Name, out int root);
        string db = Saved(index, root);
        var loaded = new FileIndex();
        var got = Assert.Single(IndexDatabase.Load(db, loaded)!);
        Assert.Equal(Everything(index), Everything(loaded));
        Assert.Equal(Enumerable.Range(0, index.Count), got.Ids);
        Assert.Equal((7UL, 8L, 9UL), (got.JournalId, got.NextUsn, got.RulesStamp));
    }

    [Fact]
    public void Names_longer_than_the_room_kept_between_pieces_are_read_whole()
    {
        var index = Sample(45, i => i + new string((char)('a' + i % 26), 100_000), out int root);
        string db = Saved(index, root);
        var loaded = new FileIndex();
        Assert.Single(IndexDatabase.Load(db, loaded)!);
        Assert.Equal(Everything(index), Everything(loaded));
    }

    [Fact]
    public void Equal_names_are_one_string_after_loading()
    {
        var index = Sample(3_000, i => i % 2 == 0 ? "same.txt" : "f" + i, out int root);
        string db = Saved(index, root);
        var loaded = new FileIndex();
        Assert.NotNull(IndexDatabase.Load(db, loaded));
        Assert.Same(loaded.Name(2), loaded.Name(4));
        // And one added later shares it too.
        int later = loaded.Add(new string("same.txt".AsSpan()), 0, FileAttributes.Normal, 1, 1, 1);
        Assert.Same(loaded.Name(2), loaded.Name(later));
    }

    [Fact]
    public void Loading_into_an_index_with_entries_adds_after_them()
    {
        var index = Sample(2_000, i => "f" + i % 700, out int root);
        string db = Saved(index, root);
        var into = new FileIndex();
        int other = into.AddRoot("C:");
        int file = into.Add("f1", other, FileAttributes.Normal, 5, 6, 7);
        var got = Assert.Single(IndexDatabase.Load(db, into)!);
        Assert.Equal(2, got.RootId);
        Assert.Equal(Enumerable.Range(2, index.Count), got.Ids);
        Assert.Equal(Everything(index), Everything(into, first: 2));
        Assert.Equal((@"C:\f1", 5L), (into.GetFullPath(file), into.Size(file)));
        Assert.Equal(index.Count + 2, into.LiveCount);
        Assert.Same(into.Name(file), into.Name(got.Ids[1]));
    }

    [Fact]
    public void A_loaded_index_goes_on_taking_and_losing_entries()
    {
        var index = Sample(5_000, i => "f" + i, out int root);
        string db = Saved(index, root);
        var loaded = new FileIndex();
        Assert.NotNull(IndexDatabase.Load(db, loaded));
        for (int i = 0; i < 20_000; i++) loaded.Add("more" + i, i % 3 == 0 ? 0 : 50, FileAttributes.Normal, i, 1, 1);
        Assert.Equal(25_000, loaded.LiveCount);
        Assert.Equal(@"D:\Data\more0", loaded.GetFullPath(5_000));
        int before = loaded.ChildCount(0);
        loaded.Remove(5_000);
        Assert.Equal(before - 1, loaded.ChildCount(0));
        loaded.Compact();
        Assert.Equal(24_999, loaded.Count);
    }

    // Folder sizes are worked out from the files as they are loaded, never read from the file.
    [Fact]
    public void Folder_sizes_are_right_after_loading()
    {
        var index = Sample(3_000, i => "f" + i, out int root);
        string db = Saved(index, root);
        var loaded = new FileIndex();
        loaded.Configure(dateAccessed: false, folderSizes: true, recentChanges: false);
        Assert.NotNull(IndexDatabase.Load(db, loaded));
        index.Configure(dateAccessed: false, folderSizes: true, recentChanges: false);
        Assert.Equal(Enumerable.Range(1, 2_999).Where(i => i % 50 != 0).Sum(i => i * 1000L), loaded.Size(0));
        Assert.Equal(Everything(index), Everything(loaded));
    }

    /// <summary>A database written by hand: any version, any parents.</summary>
    string Written(int version, int[] parents, byte flags = 0, int? count = null, int end = 0x21444E45, byte[]? after = null)
    {
        string db = Path.Combine(_dir, $"v{version}-{parents.Length}-{count}-{end}.db");
        using var fs = File.Create(db);
        fs.Write("ANYTHGDB"u8);
        fs.Write(BitConverter.GetBytes(version));
        using var brotli = new BrotliStream(fs, CompressionLevel.Fastest);
        using var w = new BinaryWriter(brotli, Encoding.UTF8);
        w.Write(1);
        w.Write(@"D:\Data");
        w.Write((byte)RootKind.Folder);
        w.Write(3UL);
        w.Write(4L);
        if (version >= 2) w.Write(5UL);
        if (version >= 3) w.Write(flags);
        w.Write(count ?? parents.Length);
        for (int i = 0; i < parents.Length; i++)
        {
            w.Write(parents[i]);
            w.Write(i == 0 ? @"D:\Data" : "d" + i);
            w.Write((uint)FileAttributes.Directory);
            w.Write(-1L);
            w.Write(10L + i);
            w.Write(20L + i);
        }
        w.Write(end);
        if (after != null) w.Write(after);
        return db;
    }

    // NTFS takes half of a pair of characters (a broken emoji), which UTF-8 has nothing for. As a replacement character it
    // was a name no file has: found, but not opened, and after every start another entry until the drive was read again.
    [Fact]
    public void Names_with_half_an_emoji_come_back_as_they_were()
    {
        string[] names = ["\uD83D.txt", "a\uDE00", "\uDE00\uD83D both.txt", "\uD83D\uD83D\uDE00\uDE00", "x\uDFFF\uD800y", "plain.txt",
            "\uD83D\uDE00 whole.txt", "漢字é", "\uFFFD is a character too", new string('\uD800', 300) + "é"];
        var index = Sample(names.Length + 1, i => names[i - 1], out int root);
        var loaded = new FileIndex();
        Assert.NotNull(IndexDatabase.Load(Saved(index, root), loaded));
        Assert.Equal(names, Enumerable.Range(1, names.Length).Select(loaded.Name));
        Assert.Equal(Everything(index), Everything(loaded));
        // Saved again: the same to the last byte.
        byte[] once = File.ReadAllBytes(Path.Combine(_dir, "Anything.db"));
        Assert.Equal(once, File.ReadAllBytes(Saved(loaded, root, "again.db")));
    }

    [Fact]
    public void All_other_names_are_written_as_they_always_were()
    {
        // The versions before read the file with BinaryReader and stop at its end mark.
        string[] names = ["a", "é", "漢字.txt", "\uD83D\uDE00", new string('x', 127), new string('y', 128), new string('é', 9_000), " ", "a/b"];
        var index = Sample(names.Length + 1, i => names[i - 1], out int root);
        using var brotli = new BrotliStream(new MemoryStream(File.ReadAllBytes(Saved(index, root))[12..]), CompressionMode.Decompress);
        using var r = new BinaryReader(brotli, Encoding.UTF8);
        Assert.Equal(1, r.ReadInt32());
        Assert.Equal(@"D:\Data", r.ReadString());
        Assert.Equal((byte)RootKind.Folder, r.ReadByte());
        Assert.Equal((7UL, 8L, 9UL, 0), (r.ReadUInt64(), r.ReadInt64(), r.ReadUInt64(), r.ReadByte()));
        Assert.Equal(names.Length + 1, r.ReadInt32());
        for (int i = 0; i <= names.Length; i++)
        {
            Assert.Equal(i == 0 ? -1 : 0, r.ReadInt32());
            Assert.Equal(i == 0 ? @"D:\Data" : names[i - 1], r.ReadString());
            Assert.Equal((uint)index.Attributes(i), r.ReadUInt32());
            Assert.Equal((index.Size(i), index.Modified(i), index.Created(i)), (r.ReadInt64(), r.ReadInt64(), r.ReadInt64()));
        }
        Assert.Equal(0x21444E45, r.ReadInt32());
    }

    [Fact]
    public void When_each_root_was_last_read_whole_is_kept()
    {
        var index = new FileIndex();
        int c = index.AddRoot("C:"), d = index.AddRoot(@"D:\Data"), gone = index.AddRoot("X:");
        index.Add("a", c, FileAttributes.Normal, 1, 1, 1);
        index.Add("b", d, FileAttributes.Normal, 1, 1, 1);
        index.Remove(gone);
        string db = Path.Combine(_dir, "whole.db");
        IndexDatabase.Save(db, index,
        [
            new DbRoot { Path = "C:", Kind = RootKind.Folder, WholeReadUtc = 111, RootId = c },
            new DbRoot { Path = "X:", Kind = RootKind.Folder, WholeReadUtc = 333, RootId = gone },
            new DbRoot { Path = @"D:\Data", Kind = RootKind.Folder, WholeReadUtc = 222, RootId = d },
        ]);
        Assert.Equal([("C:", 111L), (@"D:\Data", 222L)], IndexDatabase.Load(db, new FileIndex())!.Select(r => (r.Path, r.WholeReadUtc)));
        // From a version that doesn't write it, or one that writes something else there.
        Assert.Equal(0, Assert.Single(IndexDatabase.Load(Written(3, [-1, 0]), new FileIndex())!).WholeReadUtc);
        Assert.Equal(0, Assert.Single(IndexDatabase.Load(Written(3, [-1, 0], after: [1, 2, 3, 4, 5]), new FileIndex())!).WholeReadUtc);
    }

    [Theory]
    [InlineData(1, 0UL)]
    [InlineData(2, 5UL)]
    [InlineData(3, 5UL)]
    public void Older_versions_are_still_read(int version, ulong stamp)
    {
        var index = new FileIndex();
        var root = Assert.Single(IndexDatabase.Load(Written(version, [-1, 0, 1, 2]), index)!);
        Assert.Equal((3UL, 4L, stamp), (root.JournalId, root.NextUsn, root.RulesStamp));
        Assert.Equal(@"D:\Data\d1\d2\d3", index.GetFullPath(3));
        Assert.Equal((13L, 23L), (index.Modified(3), index.Created(3)));
    }

    [Fact]
    public void Folders_listed_after_what_is_in_them_are_fine_but_a_ring_of_folders_is_not()
    {
        var index = new FileIndex();
        Assert.NotNull(IndexDatabase.Load(Written(3, [-1, 3, 1, 0]), index)); // 2 in 1, 1 in 3, 3 in the root
        Assert.Equal(@"D:\Data\d3\d1\d2", index.GetFullPath(2));

        var none = new FileIndex();
        foreach (int[] wrong in new int[][] { [-1, 2, 1], [-1, 0, 3, 4, 2], [-1, 1], [0, 0], [-1, 7], [-1, -1], [5] })
            Assert.Null(IndexDatabase.Load(Written(3, wrong), none));
        Assert.Null(IndexDatabase.Load(Written(4, [-1, 0]), none));            // a newer version
        Assert.Null(IndexDatabase.Load(Written(3, [-1, 0], flags: 2), none));  // a flag from a newer version
        Assert.Null(IndexDatabase.Load(Written(3, [-1, 0], end: 1), none));    // no end
        foreach (int count in new[] { 0, -5, 3, 1_000_000, int.MaxValue })     // not the number of entries there are
            Assert.Null(IndexDatabase.Load(Written(3, [-1, 0], count: count), none));
        Assert.Equal(0, none.Count);
    }

    // Whatever is wrong with the file, the start goes on with a scan: never an error, never half an index.
    [Fact]
    public void A_damaged_file_never_throws_and_never_leaves_anything_behind()
    {
        var sample = Sample(400, i => "file " + i + ".txt", out int root);
        string db = Saved(sample, root);
        var good = File.ReadAllBytes(db);
        var index = new FileIndex();
        foreach (int length in Enumerable.Range(0, good.Length).Where(i => i < 40 || i % 37 == 0 || i > good.Length - 8))
        {
            File.WriteAllBytes(db, good[..length]);
            if (IndexDatabase.Load(db, index) == null) { Assert.Equal(0, index.Count); continue; }
            // Only the packing's own last bytes are missing: everything was there.
            Assert.InRange(length, good.Length - 8, good.Length);
            Assert.Equal(Everything(sample), Everything(index));
            index = new FileIndex();
        }
        for (int at = 0; at < good.Length; at += at < 60 ? 1 : 23)
        {
            var bad = (byte[])good.Clone();
            bad[at] ^= (byte)(1 << at % 8);
            File.WriteAllBytes(db, bad);
            var got = IndexDatabase.Load(db, index); // null, or (nothing checks the values) an index that holds together
            if (got == null) { Assert.Equal(0, index.Count); continue; }
            Assert.Equal(index.Count, index.LiveCount);
            for (int i = 0; i < index.Count; i++) Assert.NotEmpty(index.GetFullPath(i));
            index = new FileIndex();
        }
    }

    [Fact]
    public void The_index_grows_in_smaller_steps_the_larger_it_is()
    {
        Assert.Equal(2_048, FileIndex.GrownFrom(1_024));
        Assert.Equal(1 << 20, FileIndex.GrownFrom(1 << 19));
        Assert.Equal(3 << 19, FileIndex.GrownFrom(1 << 20));
        Assert.Equal(9_000_000, FileIndex.GrownFrom(8_000_000));
        int length = 1_024, steps = 0;
        for (; length < 100_000_000; steps++) Assert.True(FileIndex.GrownFrom(length) > length + 100 && (length = FileIndex.GrownFrom(length)) > 0);
        Assert.InRange(steps, 20, 60);
    }
}
