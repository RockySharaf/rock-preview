namespace Anything.Core;

/// <summary>
/// How many selected files a command takes at once. A command never works on part of a selection: with more selected than
/// it takes it says so and does nothing, as working on the first of them would look as if it had done them all.
/// </summary>
public static class SelectionLimits
{
    /// <summary>Copy, cut, delete, drag: Windows gets the whole list of files in one piece.</summary>
    public const int Files = 100_000;
    /// <summary>
    /// A drag as the shell's own data, which looks up every file as the drag starts (a second or two for this many). A
    /// bigger one goes as plain file names, which folders take just as well.
    /// </summary>
    public const int ShellDrag = 20_000;
    /// <summary>Windows' own right-click menu, Properties and Print: every file is looked up while the window waits.</summary>
    public const int Menu = 2_000;
    /// <summary>Opening files, each in its own program (a question comes first above 16).</summary>
    public const int Open = 1_000;
    /// <summary>Windows' share window.</summary>
    public const int Share = 500;
    /// <summary>Showing each file in a File Explorer window of its own.</summary>
    public const int Windows = 16;
    /// <summary>Copying names and paths as text.</summary>
    public const int Names = 1_000_000;

    /// <summary>
    /// What to tell the user when <paramref name="command"/> ("Copy", "This menu") takes at most <paramref name="max"/>
    /// files and more are selected; null when it takes them all.
    /// </summary>
    public static string? TooMany(int selected, int max, string command) => selected <= max ? null
        : $"{selected:N0} files are selected. {command} works on up to {max:N0} at once.";
}
