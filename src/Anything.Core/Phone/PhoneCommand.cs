using System.Runtime.InteropServices;

namespace Anything.Core.Phone;

/// <summary>
/// "-rshare &lt;files&gt;", what File Explorer's Send to › RShare starts Rock Preview with, and "-rsharelist", which its
/// short menu uses (src/RShareMenu): kept apart from the windows so it can be tested.
/// </summary>
public static class PhoneCommand
{
    public const string Switch = "-rshare";

    /// <summary>The same with the files on the standard input (<see cref="PackList"/>): a command line has no room for a few hundred.</summary>
    public const string ListSwitch = "-rsharelist";

    /// <summary>No list is longer: one file more than RShare takes, each with the longest path Windows has.</summary>
    const int MaxListBytes = (PhoneServer.MaxOffers + 1) * 32768 * sizeof(char);

    /// <summary>How long the list may take to come. Whoever starts Rock Preview with one has it ready.</summary>
    static readonly TimeSpan ListWait = TimeSpan.FromSeconds(10);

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

    /// <summary>
    /// The command line with the files that "-rsharelist" announces put in its place, as "-rshare" has them; without one, as
    /// it is. <paramref name="input"/> opens the standard input, only then. With no list to read, RShare's window just opens.
    /// </summary>
    public static string[] WithList(string[] args, Func<Stream> input)
    {
        int at = Array.FindIndex(args, a => IsSwitch(a) && a.TrimStart('-', '/').Equals(ListSwitch[1..], StringComparison.OrdinalIgnoreCase));
        return at < 0 ? args : [.. args[..at], Switch, .. ReadList(input), .. args[(at + 1)..]];
    }

    /// <summary>The paths as they go over the standard input: their characters as they are, a zero between two.</summary>
    public static byte[] PackList(IReadOnlyList<string> paths) => MemoryMarshal.AsBytes(string.Join('\0', paths).AsSpan()).ToArray();

    static string[] ReadList(Func<Stream> input)
    {
        try
        {
            // On a thread of its own: an input that nobody ends (another program's, a console's) would hold up the start for good.
            var reading = Task.Run(() =>
            {
                using var from = input();
                using var list = new MemoryStream();
                var piece = new byte[65536];
                for (int n; list.Length <= MaxListBytes && (n = from.Read(piece)) > 0;) list.Write(piece, 0, n);
                return list.Length <= MaxListBytes ? list.ToArray() : [];
            });
            if (!reading.Wait(ListWait)) return [];
            string text = new(MemoryMarshal.Cast<byte, char>(reading.Result));
            // Whole paths only: anything else could be taken for a switch.
            return [.. text.Split('\0').Where(Path.IsPathFullyQualified)];
        }
        catch (Exception) { return []; }
    }

    /// <summary>Whether RShare takes it, by its path alone: no drive or network share as a whole.</summary>
    public static bool CanOffer(string path) => Path.IsPathFullyQualified(path) && NameOf(path).Length > 0;

    internal static string NameOf(string path) => Path.GetFileName(path.TrimEnd('\\', '/'));

    static bool IsSwitch(string arg) => arg.Length > 0 && arg[0] is '-' or '/';
}
