using System.Buffers.Binary;
using System.Text;
using Anything.Core.Indexing;
using Microsoft.Win32.SafeHandles;

namespace Anything.Core.Phone;

/// <summary>
/// A folder as a .zip, written while its files are read: no temporary file, nothing compressed, links not followed. A file
/// that can't be read is left out (<see cref="LeftOut"/>) and the rest goes on. A .zip written in one pass gives a file's
/// size only after the file, and many programs then can't find the end of one that is simply stored: so each file is in
/// DEFLATE's own uncompressed blocks, which say themselves where they end.
/// </summary>
internal sealed class PhoneZip(Func<ReadOnlyMemory<byte>, ValueTask> send)
{
    const int BlockHeader = 5, LongestBlock = 0xFFFF;
    const ushort Descriptor = 0x0008, Utf8Name = 0x0800; // flags: the sizes follow the data; the name's encoding

    sealed record Entry(byte[] Name, uint Time, long Offset, bool Folder, bool Long)
    {
        public uint Crc;
        public long Size, Packed;
    }

    readonly byte[] _buffer = new byte[128 * 1024];
    readonly List<Entry> _entries = [];
    int _used;
    long _sent;

    /// <summary>What isn't in the .zip: links, and what couldn't be read, by name.</summary>
    public List<string> LeftOut { get; } = [];

    /// <summary>
    /// From this size on a file, and from this far on its place in the .zip, takes the format's 64-bit fields. A little
    /// under 4 GB: the blocks' own headers add to a file's size. Tests make it small.
    /// </summary>
    internal long LongFrom { get; init; } = 0xF000_0000;

    long Position => _sent + _used;

    /// <summary>Sends the whole .zip: <paramref name="folder"/> under <paramref name="name"/>, with everything in it.</summary>
    public async Task WriteAsync(string folder, string name, CancellationToken stop)
    {
        var folders = new Stack<(string Path, string Name)>([(folder, name)]);
        while (folders.TryPop(out var next))
        {
            FileSystemInfo[] items = [];
            DateTime modified = default;
            try
            {
                var info = new DirectoryInfo(Native.LongPath(next.Path));
                items = info.GetFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false });
                modified = info.LastWriteTime;
            }
            catch (ArgumentOutOfRangeException) { } // a date that can't be: the folder goes without
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { LeftOut.Add(next.Name); }
            await AddFolderAsync(next.Name, modified);

            var inside = new List<(string, string)>();
            foreach (var item in items)
            {
                stop.ThrowIfCancellationRequested();
                string itemName = next.Name + "/" + item.Name;
                if (IsLink(item)) LeftOut.Add(itemName);
                else if (item is DirectoryInfo) inside.Add((Path.Combine(next.Path, item.Name), itemName));
                else await AddFileAsync(item.FullName, itemName, stop);
            }
            for (int i = inside.Count - 1; i >= 0; i--) folders.Push(inside[i]); // so that the first comes next
        }
        await EndAsync();
    }

    /// <summary>A link to somewhere else (a symbolic link, a junction). A file kept in the cloud also is a reparse point, but no link.</summary>
    static bool IsLink(FileSystemInfo item)
    {
        if ((item.Attributes & FileAttributes.ReparsePoint) == 0) return false;
        try { return item.LinkTarget is not null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; } // where it leads can't be told
    }

    internal async ValueTask AddFolderAsync(string name, DateTime modified)
    {
        var entry = new Entry(Encoding.UTF8.GetBytes(name + "/"), DosTime(modified), Position, Folder: true, Long: false);
        await WriteLocalHeaderAsync(entry);
        _entries.Add(entry);
    }

    async ValueTask AddFileAsync(string path, string name, CancellationToken stop)
    {
        SafeFileHandle file;
        long length;
        DateTime modified;
        try
        {
            file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous | FileOptions.SequentialScan);
            try
            {
                (length, modified) = (RandomAccess.GetLength(file), PhoneServer.Modified(file));
                // One kept in the cloud, or with its start locked, opens and then can't be read: found out while it can still be left out.
                if (length > 0) await RandomAccess.ReadAsync(file, new byte[1], 0, stop);
            }
            catch { file.Dispose(); throw; }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            LeftOut.Add(name);
            return;
        }
        using (file)
        {
            var entry = new Entry(Encoding.UTF8.GetBytes(name), DosTime(modified), Position, Folder: false, Long: length >= LongFrom);
            await WriteLocalHeaderAsync(entry);
            uint crc = uint.MaxValue;
            // Only as much as it was when opened: a log that grows as fast as it is read would never end. One cut short
            // meanwhile ends where it ends now. A read that fails from here on fails the whole .zip: its header is out.
            while (entry.Size < length)
            {
                if (_buffer.Length - _used < 4096) await FlushAsync();
                int room = (int)Math.Min(Math.Min(LongestBlock, _buffer.Length - _used - BlockHeader), length - entry.Size);
                int n = await RandomAccess.ReadAsync(file, _buffer.AsMemory(_used + BlockHeader, room), entry.Size, stop);
                if (n == 0) break;
                crc = Crc(crc, _buffer.AsSpan(_used + BlockHeader, n));
                WriteBlockHeader(n, last: false);
                _used += BlockHeader + n;
                entry.Size += n;
                entry.Packed += BlockHeader + n;
            }
            if (_buffer.Length - _used < 64) await FlushAsync();
            WriteBlockHeader(0, last: true);
            _used += BlockHeader;
            entry.Packed += BlockHeader;
            entry.Crc = ~crc;
            WriteDescriptor(entry);
            _entries.Add(entry);
        }
    }

    void WriteBlockHeader(int length, bool last)
    {
        _buffer[_used] = last ? (byte)1 : (byte)0; // and the type, 0: as it is
        BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(_used + 1), (ushort)length);
        BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(_used + 3), (ushort)~length);
    }

    void WriteDescriptor(Entry entry)
    {
        var to = new Fields(_buffer.AsSpan(_used));
        to.Add32(0x08074b50);
        to.Add32(entry.Crc);
        if (entry.Long) { to.Add64(entry.Packed); to.Add64(entry.Size); }
        else { to.Add32((uint)entry.Packed); to.Add32((uint)entry.Size); }
        _used += to.Length;
    }

    ValueTask WriteLocalHeaderAsync(Entry entry)
    {
        var bytes = new byte[30 + entry.Name.Length + 20];
        var to = new Fields(bytes);
        to.Add32(0x04034b50);
        AddCommon(ref to, entry);
        to.Add16((ushort)entry.Name.Length);
        to.Add16((ushort)(entry.Long ? 20 : 0));
        to.Add(entry.Name);
        if (entry.Long)
        {
            to.Add16(1);
            to.Add16(16);
            to.Add64(0);
            to.Add64(0);
        }
        return WriteAsync(bytes.AsMemory(0, to.Length));
    }

    /// <summary>The fields a file has in both its places: before its data, where its sizes aren't known yet, and in the list at the end.</summary>
    static void AddCommon(ref Fields to, Entry entry, bool atEnd = false, bool longFields = false)
    {
        to.Add16((ushort)(entry.Long || longFields ? 45 : 20)); // the format's version it takes to read
        to.Add16((ushort)(Utf8Name | (entry.Folder ? 0 : Descriptor)));
        to.Add16((ushort)(entry.Folder ? 0 : 8)); // stored, or DEFLATE
        to.Add32(entry.Time);
        to.Add32(atEnd ? entry.Crc : 0);
        to.Add32(entry.Long ? uint.MaxValue : atEnd ? (uint)entry.Packed : 0);
        to.Add32(entry.Long ? uint.MaxValue : atEnd ? (uint)entry.Size : 0);
    }

    /// <summary>The list of everything in the .zip, which most programs read first, and where it is.</summary>
    internal async ValueTask EndAsync()
    {
        long start = Position;
        foreach (var entry in _entries)
        {
            bool far = entry.Offset >= LongFrom;
            int extra = (entry.Long ? 16 : 0) + (far ? 8 : 0);
            var bytes = new byte[46 + entry.Name.Length + 4 + extra];
            var to = new Fields(bytes);
            to.Add32(0x02014b50);
            to.Add16((ushort)(entry.Long || far ? 45 : 20));
            AddCommon(ref to, entry, atEnd: true, longFields: far);
            to.Add16((ushort)entry.Name.Length);
            to.Add16((ushort)(extra > 0 ? extra + 4 : 0));
            to.Add16(0); // comment
            to.Add16(0); // disk
            to.Add16(0);
            to.Add32((uint)(entry.Folder ? FileAttributes.Directory : FileAttributes.Archive));
            to.Add32(far ? uint.MaxValue : (uint)entry.Offset);
            to.Add(entry.Name);
            if (extra > 0)
            {
                to.Add16(1);
                to.Add16((ushort)extra);
                if (entry.Long) { to.Add64(entry.Size); to.Add64(entry.Packed); }
                if (far) to.Add64(entry.Offset);
            }
            await WriteAsync(bytes.AsMemory(0, to.Length));
        }
        long end = Position;
        await WriteAsync(EndRecords(start, end));
        await FlushAsync();
    }

    byte[] EndRecords(long start, long end)
    {
        var bytes = new byte[56 + 20 + 22];
        var to = new Fields(bytes);
        bool big = _entries.Count >= ushort.MaxValue || end >= LongFrom;
        if (big)
        {
            to.Add32(0x06064b50);
            to.Add64(44); // what follows of this record
            to.Add16(45);
            to.Add16(45);
            to.Add32(0);
            to.Add32(0);
            to.Add64(_entries.Count);
            to.Add64(_entries.Count);
            to.Add64(end - start);
            to.Add64(start);
            to.Add32(0x07064b50); // where that record is
            to.Add32(0);
            to.Add64(end);
            to.Add32(1);
        }
        ushort count = big ? ushort.MaxValue : (ushort)_entries.Count;
        to.Add32(0x06054b50);
        to.Add32(0);
        to.Add16(count);
        to.Add16(count);
        to.Add32(big ? uint.MaxValue : (uint)(end - start));
        to.Add32(big ? uint.MaxValue : (uint)start);
        to.Add16(0);
        return bytes[..to.Length];
    }

    async ValueTask WriteAsync(ReadOnlyMemory<byte> data)
    {
        while (data.Length > 0)
        {
            if (_used == _buffer.Length) await FlushAsync();
            int n = Math.Min(data.Length, _buffer.Length - _used);
            data[..n].CopyTo(_buffer.AsMemory(_used));
            _used += n;
            data = data[n..];
        }
    }

    async ValueTask FlushAsync()
    {
        if (_used == 0) return;
        await send(_buffer.AsMemory(0, _used));
        _sent += _used;
        _used = 0;
    }

    /// <summary>The format's date and time: local, in steps of two seconds, from 1980 to 2107.</summary>
    static uint DosTime(DateTime time)
    {
        if (time.Year < 1980) time = new DateTime(1980, 1, 1);
        else if (time.Year > 2107) time = new DateTime(2107, 12, 31, 23, 59, 58);
        return (uint)((time.Year - 1980) << 25 | time.Month << 21 | time.Day << 16 | time.Hour << 11 | time.Minute << 5 | time.Second / 2);
    }

    static readonly uint[] CrcTable = [.. Enumerable.Range(0, 256).Select(n =>
    {
        uint c = (uint)n;
        for (int i = 0; i < 8; i++) c = (c & 1) != 0 ? c >> 1 ^ 0xEDB88320 : c >> 1;
        return c;
    })];

    static uint Crc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (byte b in data) crc = crc >> 8 ^ CrcTable[(byte)crc ^ b];
        return crc;
    }

    /// <summary>Little-endian fields, one after the other.</summary>
    ref struct Fields(Span<byte> to)
    {
        readonly Span<byte> _to = to;

        public int Length { get; private set; }

        public void Add(ReadOnlySpan<byte> value) { value.CopyTo(_to[Length..]); Length += value.Length; }
        public void Add16(ushort value) { BinaryPrimitives.WriteUInt16LittleEndian(_to[Length..], value); Length += 2; }
        public void Add32(uint value) { BinaryPrimitives.WriteUInt32LittleEndian(_to[Length..], value); Length += 4; }
        public void Add64(long value) { BinaryPrimitives.WriteInt64LittleEndian(_to[Length..], value); Length += 8; }
    }
}
