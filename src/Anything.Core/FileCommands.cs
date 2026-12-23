using System.Runtime.InteropServices;

namespace Anything.Core;

/// <summary>
/// Which commands of the shell's menu open a file in a program. While Rock Preview runs as administrator those go to the
/// desktop's Explorer, so the program gets the user's normal rights; the shell's own work on the file (Copy, Delete,
/// Properties) stays here, with the rights the window has.
/// </summary>
public static partial class FileCommands
{
    /// <summary>
    /// Whether <paramref name="verb"/> is Open, or another command Windows keeps a program for with the type of
    /// <paramref name="paths"/>: Edit, Print, "Run with PowerShell", an editor's own. The first file stands for them all.
    /// Not "Run as administrator" and "Run as different user", where the user says whose rights it gets.
    /// </summary>
    public static bool OpensProgram(IReadOnlyList<string> paths, string? verb)
    {
        if (paths.Count == 0 || string.IsNullOrEmpty(verb) || verb.StartsWith("runas", StringComparison.OrdinalIgnoreCase)) return false;
        string? file = paths.Take(100).FirstOrDefault(p => !Directory.Exists(p));
        if (file != null && verb.Equals("open", StringComparison.OrdinalIgnoreCase)) return true; // a shortcut's isn't kept with its type
        string type = file is null ? "Directory" : Path.GetExtension(file);
        if (type.Length < 2) type = "*";
        const int Command = 1, DropTarget = 17, DelegateExecute = 18; // ASSOCSTR: the three ways a type's command names its program
        return Has(Command) || Has(DelegateExecute) || Has(DropTarget);

        bool Has(int what)
        {
            uint length = 0;
            return AssocQueryString(0, what, type, verb, null, ref length) is 0 or 1; // S_FALSE: it is there, this long
        }
    }

    /// <summary>
    /// The menu item a typed letter chooses, as Windows' menus have it (measured): the only one with that access key
    /// ("&amp;Open"), or, when none has it, the only one without an access key that begins with the letter. -1 for none
    /// and for several, where the letter only moves between them.
    /// </summary>
    public static int ByAccessKey(IReadOnlyList<string> texts, char typed)
    {
        foreach (bool marked in new[] { true, false })
        {
            var found = Enumerable.Range(0, texts.Count).Where(i => Key(texts[i], out bool m) == char.ToUpperInvariant(typed) && m == marked).Take(2).ToList();
            if (found.Count > 0) return found.Count == 1 ? found[0] : -1;
        }
        return -1;

        static char Key(string text, out bool marked)
        {
            int at = text.Replace("&&", "\0\0").IndexOf('&');
            marked = at >= 0;
            at = marked ? at + 1 : 0;
            return at < text.Length ? char.ToUpperInvariant(text[at]) : '\0';
        }
    }

    [DllImport("shlwapi.dll", EntryPoint = "AssocQueryStringW", CharSet = CharSet.Unicode)]
    static extern int AssocQueryString(int flags, int what, string type, string verb, char[]? text, ref uint length);
}
