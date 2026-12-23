using System.Runtime.InteropServices;

namespace RShareMenu;

/// <summary>This library's own file.</summary>
internal static unsafe partial class Module
{
    /// <summary>The package's folder, where this library lies beside Rock Preview; the tests give their own.</summary>
    internal static string? Folder { get => field ??= FindFolder(); set; }

    /// <summary>
    /// Keeps the library in the process for good. DllCanUnloadNow tells Windows when nothing uses it, so that it ends the
    /// process; before that it lets go of the library, and code compiled by .NET can't be taken out of a running process.
    /// </summary>
    internal static void StayLoaded() => GetModuleHandleEx(GET_MODULE_HANDLE_EX_FLAG_PIN | GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, Address, out _);

    static string? FindFolder()
    {
        if (!GetModuleHandleEx(GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT | GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, Address, out nint module)) return null;
        var path = new char[32768];
        int length;
        fixed (char* p = path) length = GetModuleFileName(module, p, path.Length);
        return length > 0 && length < path.Length ? Path.GetDirectoryName(new string(path, 0, length)) : null;
    }

    static nint Address => (nint)(delegate* unmanaged<int>)&MenuCommand.CanUnloadNow;

    const uint GET_MODULE_HANDLE_EX_FLAG_PIN = 1, GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT = 2, GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS = 4;

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleExW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetModuleHandleEx(uint flags, nint address, out nint module);
    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleFileNameW")]
    private static partial int GetModuleFileName(nint module, char* path, int size);
}
