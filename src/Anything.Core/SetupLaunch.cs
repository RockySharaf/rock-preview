namespace Anything.Core;

/// <summary>
/// When the program runs as its own setup, and which files beside it matter then. Decided by names alone, so it can be
/// tested, and so it can be asked before anything else runs (CleanFolder).
/// </summary>
public static class SetupLaunch
{
    /// <summary>Setup or uninstall instead of the app: by a switch, or by the file's own name ("RockPreview-Setup.exe").</summary>
    public static bool IsOne(IReadOnlyList<string> args, string exe)
    {
        if (HasSwitch(args, "install") || HasSwitch(args, "uninstall") || HasSwitch(args, "update")) return true;
        string name = Path.GetFileNameWithoutExtension(exe);
        return name.Contains("setup", StringComparison.OrdinalIgnoreCase) || name.Contains("install", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Setup that may as well run from another folder: it only copies itself to where it installs. Not an uninstall, which
    /// goes by the folder it runs in.
    /// </summary>
    public static bool CanMove(IReadOnlyList<string> args, string exe) => !HasSwitch(args, "uninstall") && IsOne(args, exe);

    /// <summary>A file that Windows or .NET may load into a program that runs beside it.</summary>
    public static bool IsLibrary(ReadOnlySpan<char> fileName)
    {
        int dot = fileName.LastIndexOf('.');
        if (dot < 0) return false;
        var type = fileName[(dot + 1)..];
        foreach (string library in Libraries)
            if (type.Equals(library, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    static readonly string[] Libraries = ["dll", "drv", "ocx", "cpl"];

    public static bool HasSwitch(IReadOnlyList<string> args, string name)
    {
        foreach (string a in args)
            if (a.Length > 1 && a[0] is '-' or '/' && a.TrimStart('-', '/').Equals(name, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}
