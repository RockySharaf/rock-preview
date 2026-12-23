namespace Anything.Core.Phone;

/// <summary>
/// "-rshare &lt;files&gt;", what File Explorer's Send to › RShare starts Rock Preview with: kept apart from the windows so
/// it can be tested.
/// </summary>
public static class PhoneCommand
{
    public const string Switch = "-rshare";

    /// <summary>
    /// Reads a -rshare switch at <paramref name="i"/> with the files and folders after it, up to the next switch (Windows
    /// passes whole paths, which never start like one). True when it was one: <paramref name="i"/> then points at the last
    /// argument used, and <paramref name="files"/> is empty when nothing came with it (RShare's window just opens). False
    /// leaves <paramref name="i"/> as it was.
    /// </summary>
    public static bool TryRead(IReadOnlyList<string> args, ref int i, out IReadOnlyList<string> files)
    {
        files = [];
        if (!IsSwitch(args[i]) || !args[i].TrimStart('-', '/').Equals(Switch[1..], StringComparison.OrdinalIgnoreCase)) return false;
        var found = new List<string>();
        while (i + 1 < args.Count && !IsSwitch(args[i + 1]))
        {
            string path = args[++i];
            // "D:\" arrives as D:" (the backslash before the closing quote escapes it).
            if (path.EndsWith('"')) path = path[..^1].TrimEnd() + "\\";
            if (path.Length > 0) found.Add(path);
        }
        files = found;
        return true;
    }

    static bool IsSwitch(string arg) => arg.Length > 0 && arg[0] is '-' or '/';
}
