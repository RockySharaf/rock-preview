namespace Anything.Core;

/// <summary>Rules for dropping files on a folder that need no window, so they can be tested.</summary>
public static class DropRules
{
    /// <summary>Which mouse button and keys a drag is made with (winuser.h's MK_ values, as OLE passes them).</summary>
    public const int RightButton = 0x2, Shift = 0x4, Control = 0x8, Alt = 0x20;
    /// <summary>What a drop may do (ole2.h's DROPEFFECT_ values): copy, or any of the three. A view adds bits of its own (scrolling).</summary>
    public const int CopyEffect = 1, AnyEffect = 7;

    /// <summary>The effects a drop may have: copying only, unless a key (or the right button) asks for something else.</summary>
    public static int AllowedEffects(int keys, int effects) => Plain(keys) && (effects & CopyEffect) != 0 ? CopyEffect : effects;

    /// <summary>
    /// Whether a view of Windows' own that answers <paramref name="effect"/> would copy only because nothing else was
    /// offered: dropped without a key, files would be copied into the folder they are already in, where File Explorer
    /// (which moves within a drive) does nothing. With Ctrl held it copies them there too, and a right-button drag asks.
    /// </summary>
    public static bool CopiesUnasked(int keys, int effect) => Plain(keys) && (effect & AnyEffect) == CopyEffect;

    static bool Plain(int keys) => (keys & (Shift | Control | Alt | RightButton)) == 0;

    /// <summary>
    /// What a drop counts as held. The mouse button is already up when OLE reports the drop, so a right-button drag looks
    /// like a plain one by then, and its menu would offer nothing but copying: the button is taken from the drag's last
    /// move (<paramref name="lastKeys"/>). The keys are as they are at the drop.
    /// </summary>
    public static int KeysAtDrop(int keys, int lastKeys) => keys | (lastKeys & RightButton);

    /// <summary>
    /// Whether a drop of <paramref name="dragged"/> on <paramref name="folder"/> is refused (the folder isn't
    /// highlighted and the pointer shows "no"): it would only copy the files next to themselves
    /// (<see cref="OnlyIntoItsOwnFolder"/>), or put a folder inside itself (<see cref="IntoItself"/>).
    /// </summary>
    public static bool Refused(IReadOnlyList<string> dragged, string folder)
        => OnlyIntoItsOwnFolder(dragged, folder) || IntoItself(dragged, folder);

    /// <summary>
    /// Whether dropping <paramref name="dragged"/> on <paramref name="folder"/> would only put the files where they
    /// already are: every item is that folder itself or sits directly inside it. Rock Preview copies on a plain drop, so
    /// such a drop would make "name - Copy" duplicates, where File Explorer (which moves within a drive) does nothing.
    /// False when nothing was dragged as files (Outlook's mails) or when one item is anywhere else.
    /// </summary>
    public static bool OnlyIntoItsOwnFolder(IReadOnlyList<string> dragged, string folder)
    {
        if (dragged.Count == 0 || string.IsNullOrWhiteSpace(folder)) return false;
        string target = Trim(folder);
        foreach (string item in dragged)
        {
            string path = Trim(item);
            if (path.Length == 0) return false;
            if (Same(path, target)) continue;
            int slash = path.LastIndexOf('\\');
            if (slash <= 0 || !Same(path[..slash], target)) return false;
        }
        return true;
    }

    /// <summary>
    /// Whether one of <paramref name="dragged"/> is <paramref name="folder"/> itself or a folder it is inside: Windows
    /// can't copy or move a folder into itself, and says so only after the drop, with an error. A folder dropped on a
    /// folder further up (its parent's parent) is fine.
    /// </summary>
    public static bool IntoItself(IReadOnlyList<string> dragged, string folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return false;
        string target = Trim(folder);
        foreach (string item in dragged)
        {
            string path = Trim(item);
            if (path.Length == 0) continue;
            if (Same(path, target)) return true;
            if (target.Length > path.Length && target[path.Length] == '\\' && Same(target[..path.Length], path)) return true;
        }
        return false;
    }

    /// <summary>Case and trailing backslashes don't matter ("C:\" is "c:", "\\server\share\" is "\\server\share").</summary>
    static string Trim(string path) => path.Trim().Replace('/', '\\').TrimEnd('\\');

    static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
