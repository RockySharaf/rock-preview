using System.Runtime.InteropServices;

namespace Anything.Core;

/// <summary>The Microsoft Store package this process runs in, if any.</summary>
public static unsafe class StorePackageName
{
    /// <summary>The package's family name (Partner Center's Package Family Name), or null outside a package.</summary>
    public static string? Family { get; } = Read();

    static string? Read()
    {
        try
        {
            int length = 0;
            // APPMODEL_ERROR_NO_PACKAGE (15700) outside a package; with a package, the length it needs (its ending zero too).
            if (GetCurrentPackageFamilyName(&length, null) != ERROR_INSUFFICIENT_BUFFER || length < 2) return null;
            var name = new char[length];
            fixed (char* p = name) return GetCurrentPackageFamilyName(&length, p) == 0 ? new string(p) : null;
        }
        catch (Exception) { return null; }
    }

    const int ERROR_INSUFFICIENT_BUFFER = 122;

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int GetCurrentPackageFamilyName(int* length, char* name);
}
