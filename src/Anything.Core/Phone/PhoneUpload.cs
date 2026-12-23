using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Anything.Core.Indexing;
using Microsoft.Win32.SafeHandles;

namespace Anything.Core.Phone;

/// <summary>
/// A file on its way from the phone. It is written under a hidden temporary name in the folder it is for, and gets its own
/// name only once all of it has come, without ever replacing another file. Until then Windows itself deletes it as soon as
/// it is closed, however that comes about: nothing half-sent stays behind, not even when Rock Preview is ended meanwhile.
/// </summary>
internal sealed partial class PhoneUpload : IDisposable
{
    readonly string _folder, _temporary;
    readonly SafeFileHandle _file;
    long _length;

    PhoneUpload(string folder, string temporary, SafeFileHandle file) => (_folder, _temporary, _file) = (folder, temporary, file);

    /// <summary>The longest name that fits in <paramref name="folder"/> for programs that can't go past 260 characters, room for " (2)" left.</summary>
    public static int LongestName(string folder) => Math.Clamp(259 - folder.Length - 1 - 7, 40, PhoneNames.MaxLength);

    /// <summary>
    /// Starts a file of <paramref name="length"/> bytes, which are set aside at once. Throws an IOException (its HResult
    /// Windows' error) or UnauthorizedAccessException when the folder, or the disk, can't take it.
    /// </summary>
    public static unsafe PhoneUpload Create(string folder, long length)
    {
        string temporary = Native.LongPath(Path.Combine(folder, "~phone-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)) + ".part"));
        var file = Native.CreateFile(temporary, GENERIC_WRITE | DELETE, 0, 0, CREATE_NEW, FILE_ATTRIBUTE_HIDDEN | FILE_FLAG_OVERLAPPED | FILE_FLAG_SEQUENTIAL_SCAN, 0);
        if (file.IsInvalid) throw Failure(Marshal.GetLastPInvokeError());
        try
        {
            DeleteWhenClosed(file, true);
            if (length > 0 && !SetFileInformationByHandle(file, FileAllocationInfo, &length, sizeof(long)))
            {
                int error = Marshal.GetLastPInvokeError();
                if (error is ERROR_DISK_FULL or ERROR_FILE_TOO_LARGE) throw Failure(error); // others: a disk that can't set space aside
            }
            return new PhoneUpload(folder, temporary, file);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    /// <summary>Whether a file couldn't be saved because the disk (or its file system) can't hold it.</summary>
    public static bool IsNoRoom(Exception e) => (e.HResult & 0xFFFF) is ERROR_DISK_FULL or ERROR_HANDLE_DISK_FULL or ERROR_FILE_TOO_LARGE;

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken stop)
    {
        await RandomAccess.WriteAsync(_file, data, _length, stop);
        _length += data.Length;
    }

    /// <summary>
    /// Everything has come: marks the file as one from elsewhere, as browsers do with a download, gives it the date it had
    /// on the phone and then its name: <paramref name="name"/>, or "name (2)" and so on when that is taken. Returns its path.
    /// </summary>
    public string Save(string name, DateTime? modifiedUtc)
    {
        DeleteWhenClosed(_file, false);
        _file.Dispose();
        try
        {
            MarkFromElsewhere(_temporary);
            if (modifiedUtc is { } date)
                try { File.SetLastWriteTimeUtc(_temporary, date); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException) { } // it keeps today's
            File.SetAttributes(_temporary, File.GetAttributes(_temporary) & ~FileAttributes.Hidden | FileAttributes.Archive);
            for (int copy = 1; ; copy++)
            {
                string path = Path.Combine(_folder, PhoneNames.Numbered(name, copy));
                try
                {
                    File.Move(_temporary, Native.LongPath(path), overwrite: false);
                    return path;
                }
                catch (IOException e) when ((e.HResult & 0xFFFF) is ERROR_FILE_EXISTS or ERROR_ALREADY_EXISTS && copy < 10_000) { } // taken
            }
        }
        catch
        {
            try { File.Delete(_temporary); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>
    /// Closes the file; one that wasn't saved is gone with that. Where the disk couldn't be told beforehand to delete it
    /// (<see cref="DeleteWhenClosed"/>), it is deleted here.
    /// </summary>
    public void Dispose()
    {
        if (_file.IsClosed) return;
        _file.Dispose();
        try { File.Delete(_temporary); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Windows' mark for a file from the internet (a second stream beside its data): it warns before such a program runs,
    /// and Office opens such a document protected. A disk that can't hold it (FAT, exFAT) goes without.
    /// </summary>
    static void MarkFromElsewhere(string path)
    {
        try
        {
            using var mark = new FileStream(path + ":Zone.Identifier", FileMode.CreateNew, FileAccess.Write);
            mark.Write("[ZoneTransfer]\r\nZoneId=3\r\n"u8);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { }
    }

    /// <summary>Whether Windows deletes the file once this handle, the only one, is closed.</summary>
    static unsafe void DeleteWhenClosed(SafeFileHandle file, bool delete)
    {
        byte value = delete ? (byte)1 : (byte)0;
        if (!SetFileInformationByHandle(file, FileDispositionInfo, &value, 1) && !delete) throw Failure(Marshal.GetLastPInvokeError());
    }

    static Exception Failure(int error)
    {
        string message = new Win32Exception(error).Message;
        return error == Native.ERROR_ACCESS_DENIED ? new UnauthorizedAccessException(message) : new IOException(message, unchecked((int)0x80070000) | error);
    }

    const uint GENERIC_WRITE = 0x40000000, DELETE = 0x00010000, CREATE_NEW = 1;
    const uint FILE_ATTRIBUTE_HIDDEN = 0x2, FILE_FLAG_OVERLAPPED = 0x40000000, FILE_FLAG_SEQUENTIAL_SCAN = 0x08000000;
    const int FileDispositionInfo = 4, FileAllocationInfo = 5;
    const int ERROR_HANDLE_DISK_FULL = 39, ERROR_FILE_EXISTS = 80, ERROR_DISK_FULL = 112, ERROR_ALREADY_EXISTS = 183, ERROR_FILE_TOO_LARGE = 223;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetFileInformationByHandle(SafeFileHandle file, int kind, void* information, int size);
}
