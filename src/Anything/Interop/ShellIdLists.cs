using System.Runtime.InteropServices;

namespace Anything.Interop;

/// <summary>
/// Looks files up for the shell, which takes an ID list for each. By its whole path, a file costs a look on the disk at
/// every folder above it, and dragging 20,000 results kept the window waiting for half a minute. Here each folder is looked
/// up once and then asked for the names in it: a second or two.
/// </summary>
internal static class ShellIdLists
{
    const int Few = 16; // not worth opening the folders for

    /// <summary>The ID list of each path, in their order (free them with Marshal.FreeCoTaskMem), or null when one of them isn't there.</summary>
    public static List<IntPtr>? Of(IReadOnlyList<string> paths)
    {
        var lists = new List<IntPtr>(paths.Count);
        var folders = paths.Count > Few ? new Dictionary<string, Folder?>(StringComparer.Ordinal) : null;
        try
        {
            foreach (string path in paths)
            {
                IntPtr list = Find(path, folders);
                if (list == IntPtr.Zero)
                {
                    foreach (IntPtr found in lists) Marshal.FreeCoTaskMem(found);
                    return null;
                }
                lists.Add(list);
            }
            return lists;
        }
        finally
        {
            if (folders != null) foreach (var folder in folders.Values) folder?.Close();
        }
    }

    static IntPtr Find(string path, Dictionary<string, Folder?>? folders)
    {
        if (folders != null && Path.GetDirectoryName(path) is { Length: > 0 } above && Path.GetFileName(path) is { Length: > 0 } name
            && Open(above, folders)?.Find(name) is { } list && list != IntPtr.Zero) return list;
        // A drive or a share, a folder that won't say, or a file that isn't there.
        return Native.SHParseDisplayName(path, IntPtr.Zero, out list, 0, out _) == 0 ? list : IntPtr.Zero;
    }

    /// <summary>The folder, found through the one above it, and so on up; null for one that can't be opened.</summary>
    static Folder? Open(string path, Dictionary<string, Folder?> folders)
    {
        if (folders.TryGetValue(path, out var folder)) return folder;
        IntPtr list = Find(path, folders);
        return folders[path] = list == IntPtr.Zero ? null : Folder.Open(list);
    }

    sealed class Folder(IntPtr list, IShellFolder folder)
    {
        /// <summary>Takes over the ID list.</summary>
        public static Folder? Open(IntPtr list)
        {
            var iid = typeof(IShellFolder).GUID;
            if (SHBindToObject(IntPtr.Zero, list, IntPtr.Zero, ref iid, out var folder) == 0 && folder != null) return new(list, folder);
            Marshal.FreeCoTaskMem(list);
            return null;
        }

        public IntPtr Find(string name)
        {
            IntPtr child = IntPtr.Zero;
            try
            {
                uint attributes = 0;
                folder.ParseDisplayName(IntPtr.Zero, IntPtr.Zero, name, out _, out child, ref attributes);
                return ILCombine(list, child);
            }
            catch (Exception e) when (e is COMException or IOException or ArgumentException or UnauthorizedAccessException) { return IntPtr.Zero; }
            finally { Marshal.FreeCoTaskMem(child); }
        }

        public void Close()
        {
            Marshal.ReleaseComObject(folder);
            Marshal.FreeCoTaskMem(list);
        }
    }

    [DllImport("shell32.dll")] static extern int SHBindToObject(IntPtr folder, IntPtr pidl, IntPtr bindContext, ref Guid iid, out IShellFolder? found);
    [DllImport("shell32.dll")] static extern IntPtr ILCombine(IntPtr folder, IntPtr child);
}
