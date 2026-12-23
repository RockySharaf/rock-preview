using System.Runtime.InteropServices;
using Anything.Core.Indexing;

namespace Anything.Core.Phone;

/// <summary>Where the files from a phone are saved: the folder that is open, when files can be put in it, or Downloads.</summary>
public static partial class PhoneFolders
{
    /// <summary><paramref name="open"/> when it is a folder that takes new files, otherwise Downloads. Can take long for one on the network.</summary>
    public static string Choose(string? open) => open is not null && CanWrite(open) ? open : Downloads();

    /// <summary>
    /// Whether this user can put files in a folder. Asks Windows for that right on the folder, without making anything in
    /// it: so it is no for a folder that isn't there, a protected one and a disc that can't be written to.
    /// </summary>
    public static bool CanWrite(string folder)
    {
        if (!Path.IsPathFullyQualified(folder)) return false;
        using var handle = Native.CreateFile(Native.LongPath(folder), FILE_ADD_FILE, Native.FILE_SHARE_ALL, 0, Native.OPEN_EXISTING, Native.FILE_FLAG_BACKUP_SEMANTICS, 0);
        return !handle.IsInvalid && Directory.Exists(folder);
    }

    /// <summary>The user's Downloads folder, wherever they have moved it.</summary>
    public static string Downloads()
    {
        if (SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, 0, out nint path) == 0 && path != 0)
        {
            try { return Marshal.PtrToStringUni(path)!; }
            finally { Marshal.FreeCoTaskMem(path); }
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    const uint FILE_ADD_FILE = 0x0002;

    [LibraryImport("shell32.dll")]
    private static partial int SHGetKnownFolderPath(in Guid id, uint flags, nint token, out nint path);
}
