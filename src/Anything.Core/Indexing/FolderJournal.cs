using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Anything.Core.Indexing;

/// <summary>A file's or folder's number on its volume: 64 bits on NTFS (High is 0), 128 on ReFS.</summary>
internal readonly record struct FileNumber(ulong Low, ulong High);

/// <summary>
/// One record of the change journal, as far as a folder scan needs it. The names are left out: Windows blanks them for a
/// program without administrator rights.
/// </summary>
internal readonly record struct JournalRecord(FileNumber File, FileNumber Folder, long Time, UsnReason Reason, FileAttributes Attributes);

/// <summary>
/// The change journal of the volume a folder is on, read without administrator rights. Windows tells any program which files
/// and folders changed, by number and without their names, which is enough for a folder scan to read again only the
/// folders that changed (<see cref="FolderIndexer.CatchUp"/>) rather than the whole drive.
/// </summary>
internal interface IFolderJournal : IDisposable
{
    /// <summary>The journal there is now, or false when the volume has none (FAT, exFAT, a share) or it can't be read.</summary>
    bool TryQuery(out UsnJournalInfo info);

    /// <summary>
    /// Adds the records from <paramref name="start"/> on, about a megabyte of them, to <paramref name="into"/>.
    /// <paramref name="next"/> is where to read on (the same as <paramref name="start"/> at the end). False when that part of
    /// the journal is gone or it can't be read.
    /// </summary>
    bool Read(ulong journalId, long start, List<JournalRecord> into, out long next);

    /// <summary>
    /// The path of a file or folder now, below the folder the journal was opened for ("" for that folder itself);
    /// <see cref="Place.Elsewhere"/> when it isn't below it. Safe on several threads at once.
    /// </summary>
    Place Locate(FileNumber number, out string path);

    /// <summary>Whether the folder the journal was opened for is <paramref name="number"/> or is somewhere below it.</summary>
    bool IsInside(FileNumber number);
}

/// <summary>What became of a file or folder a journal record is about.</summary>
internal enum Place
{
    /// <summary>It is below the folder asked for.</summary>
    Found,
    /// <summary>It is somewhere else on the volume.</summary>
    Elsewhere,
    /// <summary>It was deleted since.</summary>
    Gone,
    /// <summary>This account may not open it.</summary>
    Denied,
    /// <summary>The volume doesn't say (its file system doesn't open files by number).</summary>
    Unknown,
}

/// <summary><see cref="IFolderJournal"/> on a real volume.</summary>
internal sealed unsafe partial class FolderJournal : IFolderJournal
{
    /// <summary>What changes a listing (names, sizes, dates, attributes), or who may read a folder. Not the rest (streams, object ids...).</summary>
    const UsnReason Listed = UsnReason.DataOverwrite | UsnReason.DataExtend | UsnReason.DataTruncation | UsnReason.FileCreate
        | UsnReason.FileDelete | UsnReason.RenameOldName | UsnReason.RenameNewName | UsnReason.SecurityChange | UsnReason.BasicInfoChange
        | UsnReason.HardLinkChange | UsnReason.CompressionChange | UsnReason.EncryptionChange | UsnReason.ReparsePointChange;

    const uint FSCTL_READ_UNPRIVILEGED_USN_JOURNAL = 0x000903AB;
    const uint FILE_READ_ATTRIBUTES = 0x80;
    const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
    const uint VOLUME_NAME_DOS = 0, VOLUME_NAME_NONE = 4;
    const int BufferSize = 1 << 20;
    const int ERROR_INVALID_PARAMETER = 87;

    readonly SafeFileHandle _folder;
    /// <summary>
    /// The volume's root, which files are opened by number through. Any folder would do, but a packaged app (the Store
    /// version) sees AppData through a filter that opens nothing by number: ERROR_NOT_SUPPORTED, for every file.
    /// </summary>
    readonly SafeFileHandle _volume;
    /// <summary>The folder's path on its volume, without the drive ("\" for a drive's root).</summary>
    readonly string _path;
    byte* _buffer;

    FolderJournal(SafeFileHandle folder, SafeFileHandle volume, string path)
    {
        _folder = folder;
        _volume = volume;
        _path = path;
    }

    /// <summary>
    /// Opens the journal for <paramref name="folder"/> ("C:\", "D:\Data"). Null when it can't be opened, and when the folder
    /// is reached through a link, a SUBST drive or a mapped drive: such a path can lead somewhere else from one day to the
    /// next, which no journal tells. The handle keeps the drive from being ejected, so it is kept only while reading.
    /// </summary>
    public static IFolderJournal? TryOpen(string folder)
    {
        using var quiet = Drives.QuietErrors(); // no "Insert a disk" box for an emptied card reader
        var h = OpenFolder(folder);
        if (!h.IsInvalid && FinalPath(h, VOLUME_NAME_DOS) is { } real && FinalPath(h, VOLUME_NAME_NONE) is { Length: > 0 } path
            && string.Equals(real.TrimEnd('\\'), Native.LongPath(folder).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            var volume = path != "\\" && FolderListing.VolumeOf(folder) is { } root ? OpenFolder(root) : h;
            return new FolderJournal(h, volume.IsInvalid ? h : volume, path);
        }
        h.Dispose();
        return null;
    }

    /// <summary>No access asked for: that is enough to read the journal, and an exclusive use of the folder isn't in the way.</summary>
    static SafeFileHandle OpenFolder(string folder) =>
        Native.CreateFile(Native.LongPath(folder), 0, Native.FILE_SHARE_ALL, 0, Native.OPEN_EXISTING, Native.FILE_FLAG_BACKUP_SEMANTICS, 0);

    public bool TryQuery(out UsnJournalInfo info) => UsnJournal.TryQuery(_folder, out info, out _);

    [StructLayout(LayoutKind.Sequential)]
    struct ReadUsnJournalDataV1
    {
        public long StartUsn;
        public uint ReasonMask;
        public uint ReturnOnlyOnClose;
        public ulong Timeout;
        public ulong BytesToWaitFor;
        public ulong UsnJournalId;
        public ushort MinMajorVersion;
        public ushort MaxMajorVersion;
    }

    public bool Read(ulong journalId, long start, List<JournalRecord> into, out long next)
    {
        next = start;
        if (_buffer == null) _buffer = (byte*)NativeMemory.Alloc(BufferSize);
        var rd = new ReadUsnJournalDataV1
        {
            StartUsn = start,
            ReasonMask = (uint)Listed,
            UsnJournalId = journalId,
            MinMajorVersion = 2,
            MaxMajorVersion = 3, // ReFS has only these; NTFS gives them too
        };
        if (!Native.DeviceIoControl(_folder, FSCTL_READ_UNPRIVILEGED_USN_JOURNAL, &rd, sizeof(ReadUsnJournalDataV1), _buffer, BufferSize, out int got, 0) || got < 8)
            return false;
        next = *(long*)_buffer;
        var rest = new ReadOnlySpan<byte>(_buffer + 8, got - 8);
        while (rest.Length > 0)
        {
            if (!TryParse(rest, out var record, out int length)) return false;
            if (record is { } r) into.Add(r);
            rest = rest[length..];
        }
        return true;
    }

    /// <summary>
    /// Reads the record at the start of <paramref name="buffer"/> (USN_RECORD_V2 or V3); null for a version that says nothing
    /// a scan needs. False when it isn't a record.
    /// </summary>
    internal static bool TryParse(ReadOnlySpan<byte> buffer, out JournalRecord? record, out int length)
    {
        record = null;
        length = 0;
        if (buffer.Length < 8) return false;
        long size = MemoryMarshal.Read<uint>(buffer);
        if (size < 8 || size > buffer.Length) return false;
        length = (int)size;
        int version = MemoryMarshal.Read<ushort>(buffer[4..]);
        if (version is not (2 or 3)) return true;
        bool wide = version == 3; // 128-bit numbers
        if (length < (wide ? 76 : 60)) return false;
        var file = new FileNumber(MemoryMarshal.Read<ulong>(buffer[8..]), wide ? MemoryMarshal.Read<ulong>(buffer[16..]) : 0);
        var folder = wide ? new FileNumber(MemoryMarshal.Read<ulong>(buffer[24..]), MemoryMarshal.Read<ulong>(buffer[32..]))
            : new FileNumber(MemoryMarshal.Read<ulong>(buffer[16..]), 0);
        var rest = buffer[(wide ? 40 : 24)..]; // from the USN on, the two are the same
        record = new JournalRecord(file, folder, MemoryMarshal.Read<long>(rest[8..]), (UsnReason)MemoryMarshal.Read<uint>(rest[16..]),
            (FileAttributes)MemoryMarshal.Read<uint>(rest[28..]));
        return true;
    }

    public Place Locate(FileNumber number, out string path)
    {
        path = "";
        using var h = Open(number);
        if (h.IsInvalid)
        {
            return Marshal.GetLastPInvokeError() switch
            {
                ERROR_INVALID_PARAMETER /* what a number no longer in use gives */ or Native.ERROR_FILE_NOT_FOUND or Native.ERROR_PATH_NOT_FOUND => Place.Gone,
                Native.ERROR_ACCESS_DENIED => Place.Denied,
                _ => Place.Unknown,
            };
        }
        if (FinalPath(h, VOLUME_NAME_NONE) is not { } full) return Place.Gone;
        if (Below(full, _path) is not { } below) return Place.Elsewhere;
        path = below;
        return Place.Found;
    }

    public bool IsInside(FileNumber number)
    {
        using var h = Open(number);
        return !h.IsInvalid && FinalPath(h, VOLUME_NAME_NONE) is { } full && Below(_path, full) != null;
    }

    SafeFileHandle Open(FileNumber number)
    {
        var id = new FileIdDescriptor { Size = (uint)sizeof(FileIdDescriptor), Type = number.High != 0 ? 2 : 0, Low = number.Low, High = number.High };
        return OpenFileById(_volume, &id, FILE_READ_ATTRIBUTES, Native.FILE_SHARE_ALL, 0, Native.FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT);
    }

    /// <summary><paramref name="path"/> as seen from <paramref name="folder"/> ("" when they are the same), or null when it isn't inside.</summary>
    internal static string? Below(string path, string folder)
    {
        folder = folder.TrimEnd('\\');
        if (!path.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) return null;
        if (path.Length <= folder.Length + 1) return path.Length == folder.Length || path[^1] == '\\' ? "" : null;
        return path[folder.Length] == '\\' ? path[(folder.Length + 1)..] : null;
    }

    static string? FinalPath(SafeFileHandle h, uint form)
    {
        const int Short = 512, Longest = 32768;
        char* quick = stackalloc char[Short];
        int n = GetFinalPathNameByHandle(h, quick, Short, form);
        if (n <= 0) return null;
        if (n < Short) return new string(quick, 0, n);
        var buffer = new char[Math.Min(n + 1, Longest)];
        fixed (char* p = buffer)
        {
            n = GetFinalPathNameByHandle(h, p, buffer.Length, form);
            return n > 0 && n < buffer.Length ? new string(p, 0, n) : null;
        }
    }

    public void Dispose()
    {
        _folder.Dispose();
        _volume.Dispose(); // the same one for a drive's root: that is no trouble
        if (_buffer != null) NativeMemory.Free(_buffer);
        _buffer = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct FileIdDescriptor
    {
        public uint Size;
        public int Type;
        public ulong Low, High;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeFileHandle OpenFileById(SafeFileHandle volumeHint, FileIdDescriptor* fileId, uint access, uint share, nint security, uint flags);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static partial int GetFinalPathNameByHandle(SafeFileHandle file, char* path, int length, uint flags);
}
