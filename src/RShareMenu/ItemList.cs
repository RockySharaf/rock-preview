using System.Runtime.InteropServices;

namespace RShareMenu;

/// <summary>The files and folders selected in File Explorer, as it hands them to a command (IShellItemArray).</summary>
internal static unsafe class ItemList
{
    const int SIGDN_FILESYSPATH = unchecked((int)0x80058000);
    // Where the functions used are in their tables: IUnknown's three come first.
    const int Release = 2, ArrayGetCount = 7, ArrayGetItemAt = 8, ItemGetDisplayName = 5;

    /// <summary>
    /// The full paths of the first <paramref name="max"/> items. One without a path (inside a .zip, on a camera) is left
    /// out. The list is the caller's: used during its call only, so no reference to it is kept.
    /// </summary>
    public static List<string> Paths(void* items, int max)
    {
        var paths = new List<string>();
        if (items == null) return paths;
        uint count;
        if (((delegate* unmanaged<void*, uint*, int>)Function(items, ArrayGetCount))(items, &count) < 0) return paths;
        for (uint i = 0; i < count && paths.Count < max; i++)
        {
            void* item;
            if (((delegate* unmanaged<void*, uint, void**, int>)Function(items, ArrayGetItemAt))(items, i, &item) < 0 || item == null) continue;
            try
            {
                char* name;
                if (((delegate* unmanaged<void*, int, char**, int>)Function(item, ItemGetDisplayName))(item, SIGDN_FILESYSPATH, &name) < 0 || name == null) continue;
                try { paths.Add(new string(name)); }
                finally { Marshal.FreeCoTaskMem((nint)name); }
            }
            finally { ((delegate* unmanaged<void*, uint>)Function(item, Release))(item); }
        }
        return paths;
    }

    static void* Function(void* o, int index) => (*(void***)o)[index];
}
