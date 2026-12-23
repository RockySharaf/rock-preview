using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Unicode;

namespace Anything.Core.Indexing;

/// <summary>What the database stores about one root besides its entries.</summary>
public sealed class DbRoot
{
    public required string Path { get; init; }
    public RootKind Kind { get; init; }
    public ulong JournalId { get; init; }
    public long NextUsn { get; init; }
    /// <summary><see cref="ExclusionFilter.Stamp"/> of the rules the entries were built with (0 = unknown).</summary>
    public ulong RulesStamp { get; init; }
    /// <summary>Its entries carry dates accessed: saved too (version 3), when the index has them.</summary>
    public bool HasDateAccessed { get; init; }
    /// <summary>When everything in a scanned root was last read, rather than caught up with (FILETIME UTC); 0 = not known.</summary>
    public long WholeReadUtc { get; init; }
    public required int RootId { get; init; }
    /// <summary>Index id → NTFS record number (-1 if unknown). Only for NTFS roots.</summary>
    public long[]? IdToFrn { get; init; }
}

/// <summary>A root restored from the database into the index.</summary>
public sealed class LoadedRoot
{
    public required string Path { get; init; }
    public RootKind Kind { get; init; }
    public ulong JournalId { get; init; }
    public long NextUsn { get; init; }
    /// <summary>The stamp it was saved with; 0 for databases from before stamps (taken as current).</summary>
    public ulong RulesStamp { get; init; }
    /// <summary>Its entries were saved with dates accessed (version 3 and later).</summary>
    public bool HasDateAccessed { get; init; }
    /// <summary><see cref="DbRoot.WholeReadUtc"/>; 0 from a version that didn't keep it.</summary>
    public long WholeReadUtc { get; init; }
    public int RootId { get; init; }
    /// <summary>Index ids of the root's entries in saved order (entry 0 is the root).</summary>
    public required int[] Ids { get; init; }
    /// <summary>Record number per entry (parallel to <see cref="Ids"/>) for NTFS roots, else null.</summary>
    public long[]? Frns { get; init; }
}

/// <summary>
/// Binary database: 8-byte magic + int32 version, then a Brotli-compressed body with, per root, its path, kind,
/// journal id/next USN, (version 2) the stamp of its exclusion rules, (version 3) a flags byte, and its live entries
/// (parent index, name, attributes, size, modified, created[, accessed when flagged][, FRN]). Folder sizes aren't
/// saved: they are worked out from the files when loaded. After the end mark comes what later versions added, which the
/// ones before never read: when each root was last read as a whole. Written to a temp file and moved into place. Versions 1
/// and 2 load too.
/// </summary>
public static class IndexDatabase
{
    static ReadOnlySpan<byte> Magic => "ANYTHGDB"u8;
    public const int Version = 3;
    const byte FlagDateAccessed = 1;
    const int EndMarker = 0x21444E45; // "END!"
    const int WholeReadMarker = 0x44414552; // "READ"

    public static void Save(string path, FileIndex index, IReadOnlyList<DbRoot> roots)
    {
        string dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!;
        Directory.CreateDirectory(dir);
        string tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
        {
            fs.Write(Magic);
            fs.Write(BitConverter.GetBytes(Version));
            using (var brotli = new BrotliStream(fs, CompressionLevel.Fastest, leaveOpen: true))
            using (var buffered = new BufferedStream(brotli, 1 << 20))
            using (var w = new BinaryWriter(buffered, Encoding.UTF8, leaveOpen: true))
                Write(w, index, roots);
            // On the disk before it takes the last one's place: after a power cut it could be there with nothing in it.
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }

    static void Write(BinaryWriter w, FileIndex index, IReadOnlyList<DbRoot> roots)
    {
        index.Lock.EnterReadLock();
        try
        {
            int count = index.Count;
            // Root of every live entry (memoized walk up the parent chain).
            var rootOf = new int[count];
            Array.Fill(rootOf, -2);
            var chain = new List<int>();
            for (int id = 0; id < count; id++)
            {
                if (rootOf[id] != -2 || !index.IsAlive(id)) continue;
                chain.Clear();
                int cur = id, root = -1;
                while (true)
                {
                    if ((uint)cur >= (uint)count || !index.IsAlive(cur)) { root = -1; break; }
                    if (rootOf[cur] != -2) { root = rootOf[cur]; break; }
                    chain.Add(cur);
                    int p = index.Parent(cur);
                    if (p == FileIndex.NoParent) { root = cur; break; }
                    if (chain.Count > 4096) { root = -1; break; } // cycle guard
                    cur = p;
                }
                foreach (int c in chain) rootOf[c] = root;
            }

            var local = new int[count];
            var ids = new List<int>();
            byte[] bytes = new byte[1024];
            var valid = roots.Where(r => r.RootId >= 0 && r.RootId < count && index.IsAlive(r.RootId)).ToList();
            w.Write(valid.Count);
            foreach (var r in valid)
            {
                ids.Clear();
                ids.Add(r.RootId);
                for (int id = 0; id < count; id++)
                    if (id != r.RootId && rootOf[id] == r.RootId) ids.Add(id);
                for (int i = 0; i < ids.Count; i++) local[ids[i]] = i;

                w.Write(r.Path);
                w.Write((byte)r.Kind);
                w.Write(r.JournalId);
                w.Write(r.NextUsn);
                w.Write(r.RulesStamp);
                bool accessed = r.HasDateAccessed && index.HasDateAccessed;
                w.Write(accessed ? FlagDateAccessed : (byte)0);
                w.Write(ids.Count);
                bool frns = r.Kind == RootKind.Ntfs;
                for (int i = 0; i < ids.Count; i++)
                {
                    int id = ids[i];
                    int p = index.Parent(id);
                    w.Write(i == 0 ? -1 : local[p]);
                    WriteText(w, index.Name(id), ref bytes);
                    w.Write((uint)index.Attributes(id));
                    w.Write(index.IsDirectory(id) ? -1L : index.Size(id));
                    w.Write(index.Modified(id));
                    w.Write(index.Created(id));
                    if (accessed) w.Write(index.Accessed(id));
                    if (frns) w.Write(r.IdToFrn != null && id < r.IdToFrn.Length ? r.IdToFrn[id] : -1L);
                }
            }
            w.Write(EndMarker);
            w.Write(WholeReadMarker);
            foreach (var r in valid) w.Write(r.WholeReadUtc);
        }
        finally { index.Lock.ExitReadLock(); }
    }

    /// <summary>
    /// A name as BinaryWriter writes it: its length in bytes, 7 bits at a time, then the bytes in UTF-8. NTFS takes any
    /// characters, though, half of a pair too (a broken emoji), which UTF-8 has nothing for: written as the replacement
    /// character, the entry had a name that no file has. Such a half is written as the three bytes it would take and read back
    /// as it was. (The versions before read replacement characters, as they do from their own files.)
    /// </summary>
    static void WriteText(BinaryWriter w, string text, ref byte[] bytes)
    {
        if (bytes.Length < text.Length * 3) bytes = new byte[text.Length * 3];
        if (Utf8.FromUtf16(text, bytes, out _, out int n, replaceInvalidSequences: false) != OperationStatus.Done) n = FromHalves(text, bytes);
        w.Write7BitEncodedInt(n);
        w.Write(bytes, 0, n);
    }

    /// <summary>UTF-16 with halves of pairs in it to bytes (<see cref="WriteText"/>). Returns how many.</summary>
    static int FromHalves(ReadOnlySpan<char> text, Span<byte> bytes)
    {
        int n = 0;
        while (text.Length > 0)
        {
            int used = 1;
            if (Rune.DecodeFromUtf16(text, out var rune, out int whole) == OperationStatus.Done)
            {
                n += rune.EncodeToUtf8(bytes[n..]);
                used = whole;
            }
            else
            {
                int half = text[0];
                bytes[n++] = (byte)(0xE0 | half >> 12);
                bytes[n++] = (byte)(0x80 | half >> 6 & 0x3F);
                bytes[n++] = (byte)(0x80 | half & 0x3F);
            }
            text = text[used..];
        }
        return n;
    }

    /// <summary>The way back. Returns how many characters.</summary>
    static int ToHalves(ReadOnlySpan<byte> bytes, Span<char> text)
    {
        int n = 0;
        while (bytes.Length > 0)
        {
            if (bytes is [0xED, >= 0xA0 and <= 0xBF, >= 0x80 and <= 0xBF, ..])
            {
                text[n++] = (char)(0xD000 | (bytes[1] & 0x3F) << 6 | bytes[2] & 0x3F);
                bytes = bytes[3..];
                continue;
            }
            Rune.DecodeFromUtf8(bytes, out var rune, out int used); // the replacement character for anything else that is wrong
            n += rune.EncodeToUtf16(text[n..]);
            bytes = bytes[used..];
        }
        return n;
    }

    /// <summary>
    /// Loads the database into <paramref name="index"/>. Returns null (and leaves the index untouched) when the file
    /// is missing, has an unknown version or is corrupt.
    /// </summary>
    public static List<LoadedRoot>? Load(string path, FileIndex index)
    {
        if (!File.Exists(path)) return null;
        var entries = new FileIndex.Incoming(index.HasDateAccessed);
        var raw = new List<RawRoot>();
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
            Span<byte> header = stackalloc byte[12];
            fs.ReadExactly(header);
            int version = BitConverter.ToInt32(header[8..]);
            if (!header[..8].SequenceEqual(Magic) || version is < 1 or > Version) return null;
            using var brotli = new BrotliStream(fs, CompressionMode.Decompress);
            using var body = new Body(brotli, entries.Names);
            int rootCount = body.Int32();
            if (rootCount < 0 || rootCount > 1024) return null;
            // An entry takes 18 to 19 bytes of the file: room for all of them at once, rather than moved as each root comes.
            entries.Reserve((int)Math.Min(fs.Length / 18, 1 << 26));
            for (int ri = 0; ri < rootCount; ri++)
            {
                var root = new RawRoot
                {
                    Path = body.Text(),
                    Kind = (RootKind)body.Byte(),
                    JournalId = (ulong)body.Int64(),
                    NextUsn = body.Int64(),
                    RulesStamp = version >= 2 ? (ulong)body.Int64() : 0,
                };
                if (root.Kind is not (RootKind.Ntfs or RootKind.Folder)) return null;
                byte flags = version >= 3 ? body.Byte() : (byte)0;
                if ((flags & ~FlagDateAccessed) != 0) return null;
                root.Accessed = (flags & FlagDateAccessed) != 0;
                int n = body.Int32();
                // No entry is packed into less than a byte: more of them than that is a damaged number.
                if (n < 1 || n > 200_000_000 || n > Math.Max(1 << 20, fs.Length)) return null;
                (root.First, root.Count) = (entries.Count, n);
                entries.Reserve(entries.Count + n);
                if (root.Kind == RootKind.Ntfs) root.Frns = new long[n];
                if (!ReadEntries(body, entries, root)) return null;
                raw.Add(root);
            }
            if (body.Int32() != EndMarker) return null;
            if (body.Any() && body.Int32() == WholeReadMarker)
                foreach (var root in raw) root.WholeReadUtc = body.Int64();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null; // corrupt or unreadable: caller rescans
        }

        int first = index.Take(entries);
        return raw.ConvertAll(root =>
        {
            var ids = new int[root.Count];
            for (int i = 0; i < ids.Length; i++) ids[i] = first + root.First + i;
            return new LoadedRoot
            {
                Path = root.Path,
                Kind = root.Kind,
                JournalId = root.JournalId,
                NextUsn = root.NextUsn,
                RulesStamp = root.RulesStamp,
                // Only what the index keeps: dates loaded while date accessed isn't indexed are dropped.
                HasDateAccessed = root.Accessed && index.HasDateAccessed,
                WholeReadUtc = root.WholeReadUtc,
                RootId = ids[0],
                Ids = ids,
                Frns = root.Frns,
            };
        });
    }

    /// <summary>Reads one root's entries into their places. False when they make no sense.</summary>
    static bool ReadEntries(Body body, FileIndex.Incoming into, RawRoot root)
    {
        int first = root.First, n = root.Count;
        int fields = 4 + 3 * 8 + (root.Accessed ? 8 : 0) + (root.Frns != null ? 8 : 0);
        bool forward = false;
        for (int i = 0; i < n; i++)
        {
            int p = body.Int32();
            if (i == 0 ? p != -1 : (p < 0 || p >= n || p == i)) return false;
            forward |= p > i;
            string name = body.Text();
            var f = body.Take(fields);
            var attributes = (FileAttributes)BinaryPrimitives.ReadUInt32LittleEndian(f);
            into.Set(first + i, name, i == 0 ? FileIndex.NoParent : first + p, attributes, BinaryPrimitives.ReadInt64LittleEndian(f[4..]),
                BinaryPrimitives.ReadInt64LittleEndian(f[12..]), BinaryPrimitives.ReadInt64LittleEndian(f[20..]),
                root.Accessed ? BinaryPrimitives.ReadInt64LittleEndian(f[28..]) : 0);
            if (root.Frns != null) root.Frns[i] = BinaryPrimitives.ReadInt64LittleEndian(f[^8..]);
        }
        into.Count = first + n;
        return !forward || ParentsAreAcyclic(into.Parents.AsSpan(first, n), first);
    }

    /// <summary>True when every entry's parent chain reaches entry 0 (no cycles from forward references).</summary>
    static bool ParentsAreAcyclic(ReadOnlySpan<int> parents, int first)
    {
        var state = new byte[parents.Length]; // 0 unknown, 1 on current path, 2 reaches root
        state[0] = 2;
        var path = new List<int>();
        for (int i = 1; i < parents.Length; i++)
        {
            if (state[i] == 2) continue;
            path.Clear();
            int cur = i;
            while (state[cur] == 0) { state[cur] = 1; path.Add(cur); cur = parents[cur] - first; }
            if (state[cur] == 1) return false;
            foreach (int x in path) state[x] = 2;
        }
        return true;
    }

    sealed class RawRoot
    {
        public string Path = "";
        public RootKind Kind;
        public ulong JournalId;
        public long NextUsn;
        public ulong RulesStamp;
        public long WholeReadUtc;
        public bool Accessed;
        public int First, Count;
        public long[]? Frns;
    }

    /// <summary>
    /// The body of the file, unpacked on a thread of its own a few pieces ahead of the reading, which takes about as long.
    /// Names that were read before are given back as the same string, without making another first.
    /// </summary>
    sealed class Body : IDisposable
    {
        const int Piece = 1 << 20;
        /// <summary>Room before each piece for what was left of the last one: more than anything read at once but a very long name.</summary>
        const int Before = 1 << 12;

        readonly BlockingCollection<(byte[] Bytes, int Length)> _ready = new(3);
        readonly ConcurrentQueue<byte[]> _used = new();
        readonly CancellationTokenSource _stop = new();
        readonly Task _unpacking;
        readonly HashSet<string> _names;
        readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> _known;
        ExceptionDispatchInfo? _failure;
        char[] _chars = new char[512];
        byte[] _bytes = [];
        int _at, _end;

        public Body(Stream packed, HashSet<string> names)
        {
            _names = names;
            _known = names.GetAlternateLookup<ReadOnlySpan<char>>();
            _unpacking = Task.Factory.StartNew(() => Unpack(packed), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        void Unpack(Stream packed)
        {
            try
            {
                while (true)
                {
                    if (!_used.TryDequeue(out var bytes)) bytes = new byte[Before + Piece];
                    int n = packed.ReadAtLeast(bytes.AsSpan(Before, Piece), Piece, throwOnEndOfStream: false);
                    if (n > 0) _ready.Add((bytes, n), _stop.Token);
                    if (n < Piece) break;
                }
            }
            catch (Exception ex) { _failure = ExceptionDispatchInfo.Capture(ex); }
            finally { _ready.CompleteAdding(); }
        }

        /// <summary>The next <paramref name="n"/> bytes, there until the next reading.</summary>
        public ReadOnlySpan<byte> Take(int n)
        {
            while (_end - _at < n)
                if (!Next()) throw new EndOfStreamException();
            int at = _at;
            _at += n;
            return _bytes.AsSpan(at, n);
        }

        /// <summary>Whether there is anything left.</summary>
        public bool Any()
        {
            while (_end == _at)
                if (!Next()) return false;
            return true;
        }

        /// <summary>The next piece, after what is left of the last one. False when that was all.</summary>
        bool Next()
        {
            if (!_ready.TryTake(out var next, Timeout.Infinite))
            {
                _failure?.Throw();
                return false;
            }
            var left = _bytes.AsSpan(_at, _end - _at);
            byte[] had = _bytes;
            if (left.Length <= Before)
            {
                left.CopyTo(next.Bytes.AsSpan(Before - left.Length));
                (_bytes, _at, _end) = (next.Bytes, Before - left.Length, Before + next.Length);
            }
            else
            {
                var both = new byte[left.Length + next.Length];
                left.CopyTo(both);
                next.Bytes.AsSpan(Before, next.Length).CopyTo(both.AsSpan(left.Length));
                (_bytes, _at, _end) = (both, 0, both.Length);
                _used.Enqueue(next.Bytes);
            }
            if (had.Length == Before + Piece) _used.Enqueue(had);
            return true;
        }

        public byte Byte() => Take(1)[0];
        public int Int32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        public long Int64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));

        /// <summary>A string as BinaryWriter writes it: its length in bytes, 7 bits at a time, and those bytes.</summary>
        public string Text()
        {
            int length = 0;
            for (int shift = 0; ; shift += 7)
            {
                byte b = Byte();
                length |= (b & 0x7F) << shift;
                if ((b & 0x80) == 0) break;
                if (shift >= 14) throw new InvalidDataException(); // 2 MB: no name or path is that long
            }
            if (_chars.Length < length) _chars = new char[Math.Max(length, _chars.Length * 2)]; // never more characters than bytes
            var bytes = Take(length);
            if (Utf8.ToUtf16(bytes, _chars, out _, out int n, replaceInvalidSequences: false) != OperationStatus.Done) n = ToHalves(bytes, _chars);
            var text = _chars.AsSpan(0, n);
            if (_known.TryGetValue(text, out string? known)) return known;
            string made = new(text);
            _names.Add(made);
            return made;
        }

        public void Dispose()
        {
            _stop.Cancel();
            _unpacking.Wait(); // it never throws, and stops within a piece: the file is closed after this
            _ready.Dispose();
            _stop.Dispose();
        }
    }
}
