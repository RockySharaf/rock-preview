namespace Anything.Core;

/// <summary>Rules around the file operations started from the results that need no window, so they can be tested.</summary>
public static class FileOpRules
{
    /// <summary>
    /// Whether a rename, delete or move of <paramref name="targets"/> takes in <paramref name="shown"/> (the file the
    /// preview pane has open): it is one of them, or inside a folder that is. The preview is let go first then, or the
    /// shell reports the file as in use by Rock Preview. Case and a trailing backslash don't matter.
    /// </summary>
    public static bool Touches(string? shown, IEnumerable<string> targets)
    {
        if (string.IsNullOrEmpty(shown)) return false;
        string file = shown.TrimEnd('\\');
        foreach (var t in targets)
        {
            if (string.IsNullOrEmpty(t)) continue;
            string target = t.TrimEnd('\\');
            if (target.Length == 0) continue;
            if (file.Equals(target, StringComparison.OrdinalIgnoreCase)) return true;
            if (file.Length > target.Length && file[target.Length] == '\\'
                && file.StartsWith(target, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>
    /// Whether a path the shell couldn't turn into an item (<paramref name="error"/>, the HRESULT) has simply gone: it
    /// was "not found" and really isn't there. A delete leaves such a path out quietly; any other failure (a share that
    /// is down, a path that still <paramref name="exists"/>) left the item where it was, and the user is told.
    /// </summary>
    public static bool IsGone(int error, bool exists)
        => !exists && error is unchecked((int)0x80070002) or unchecked((int)0x80070003); // ERROR_FILE_NOT_FOUND, ERROR_PATH_NOT_FOUND

    /// <summary>
    /// Whether a delete that has ended shows again the preview it let go of (or held back while it ran): only when that
    /// file may still be there (the delete was cancelled or failed, or it skipped the file or a folder holding it) and
    /// nothing has been previewed since.
    /// </summary>
    public static bool ShowPreviewAgain(bool done, IReadOnlyCollection<string> skipped, string? released, string? shownNow)
        => released != null && shownNow == null && (!done || Touches(released, skipped));

    /// <summary>
    /// Whether the folder view's delete, which the shell runs on its own thread and never says it has finished, can be
    /// taken as over (the preview it held back may show again, exit stops waiting for it): a window of the shell's (its
    /// question, its progress) was seen and none has shown for <see cref="GoneQuietMs"/> (the progress window comes about
    /// a second after the question goes: measured 0.9 s), or none came at all within <see cref="ComebackQuietMs"/> (a quick
    /// recycle with its question turned off). <paramref name="sinceShellWindowMs"/>: since one was last seen.
    /// </summary>
    public static bool DeleteLooksOver(bool shellWindowSeen, bool shellWindowNow, long elapsedMs, long sinceShellWindowMs)
        => !shellWindowNow && (shellWindowSeen ? sinceShellWindowMs >= GoneQuietMs : elapsedMs >= ComebackQuietMs);

    /// <summary>How long the folder view's delete is waited for when the shell shows no window for it.</summary>
    public const int ComebackQuietMs = 10_000;

    /// <summary>How long after the shell's last window for it the folder view's delete is taken as over.</summary>
    public const int GoneQuietMs = 3_000;

    /// <summary>
    /// Whether a window of the shell's counts as the folder view's delete's own, when telling whether that delete is
    /// still going on: one already open when the delete started (a Properties window, a message box) is someone else's,
    /// and kept the delete looking under way for as long as it stayed open (up to 10 minutes); the progress window still
    /// counts, as every file operation of the process shares it (a long copy's progress may carry the delete's too).
    /// </summary>
    public static bool CountsForDelete(bool openBeforeDelete, bool isProgressWindow) => !openBeforeDelete || isProgressWindow;

    /// <summary>
    /// Whether a delete of <paramref name="selected"/> would repeat one still under way (each holding the paths it works
    /// on): the folder view's delete runs on the shell's thread and its items go only gradually, so a second Delete
    /// pressed meanwhile would start a second delete of the same items, and the shell would report every item the other
    /// took first as not found. Refused while any selected item is still being deleted.
    /// </summary>
    public static bool RepeatsADelete(IReadOnlyList<string> selected, IReadOnlyCollection<TouchedPaths> underWay)
    {
        if (underWay.Count == 0) return false;
        foreach (string path in selected)
            foreach (var d in underWay)
                if (d.Touches(path)) return true;
        return false;
    }

    /// <summary>
    /// Whether a navigation pane item is a plain folder Rock Preview may delete itself, off the window's thread (the
    /// tree's own delete ran on it): a file-system folder the shell itself offers to delete (SFGAO_CANDELETE; not a zip or
    /// another file shown as a folder, not a shortcut), shown under its real parent folder or drive (not a Quick access
    /// pin, nor a library's or This PC's own folders, whose Delete may mean something else), and not a root: a drive, a
    /// server or a share on it (which has no Delete of its own). Anything else is left to the tree.
    /// </summary>
    public static bool IsPlainTreeFolder(uint attributes, string? fileSysPath, string? parsingName, string? parentParsingName)
    {
        const uint Folder = 0x20000000, FileSystem = 0x40000000, Stream = 0x00400000, Link = 0x00010000, CanDelete = 0x00000020; // SFGAO_*
        const uint Needed = Folder | FileSystem | CanDelete;
        if ((attributes & Needed) != Needed || (attributes & (Stream | Link)) != 0) return false;
        if (string.IsNullOrEmpty(fileSysPath) || string.IsNullOrEmpty(parsingName)) return false;
        string path = fileSysPath.TrimEnd('\\');
        if (path.Length <= 2) return false; // a drive root ("C:")
        if (IsNetworkRoot(path)) return false;
        if (!path.Equals(parsingName.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return false;
        return IsFileSystemPath(parentParsingName);
    }

    /// <summary>A server or a share on it (@"\\server", @"\\server\share", WSL's @"\\wsl.localhost\Ubuntu"), not a folder inside one.</summary>
    static bool IsNetworkRoot(string path)
        => path.StartsWith(@"\\", StringComparison.Ordinal) && path[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries).Length <= 2;

    /// <summary>A drive path ("C:\...") or a network one ("\\server\share..."): not a shell location ("::{...}", "shell:...").</summary>
    static bool IsFileSystemPath(string? path)
        => !string.IsNullOrEmpty(path)
           && ((path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':' && (path.Length == 2 || path[2] == '\\'))
               || (path.Length > 2 && path.StartsWith(@"\\", StringComparison.Ordinal) && path[2] != '?' && path[2] != '.'));
}

/// <summary>
/// Paths a delete is working on, asked whether a file is one of them or inside one, as <see cref="FileOpRules.Touches"/>
/// does but at once for a selection of 100,000 (the preview asks at every selection change while a delete goes on).
/// Case and a trailing backslash don't matter.
/// </summary>
public sealed class TouchedPaths
{
    readonly HashSet<string> _paths = new(StringComparer.OrdinalIgnoreCase);

    public TouchedPaths(IEnumerable<string> paths)
    {
        foreach (string p in paths)
        {
            if (string.IsNullOrEmpty(p)) continue;
            string target = p.TrimEnd('\\');
            if (target.Length > 0) _paths.Add(target);
        }
    }

    /// <summary>How many paths it holds.</summary>
    public int Count => _paths.Count;

    /// <summary>Whether <paramref name="path"/> is one of the paths, or inside a folder that is.</summary>
    public bool Touches(string? path)
    {
        if (string.IsNullOrEmpty(path) || _paths.Count == 0) return false;
        string p = path.TrimEnd('\\');
        while (p.Length > 0)
        {
            if (_paths.Contains(p)) return true;
            int cut = p.LastIndexOf('\\');
            if (cut <= 0) return false;
            p = p[..cut];
        }
        return false;
    }
}
