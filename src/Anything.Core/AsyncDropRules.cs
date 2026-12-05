namespace Anything.Core;

/// <summary>Where the data handed to a drop target came from: decides whether its drop may run on the shell's thread.</summary>
public enum DropDataSource
{
    /// <summary>A drag from anywhere (Explorer, another program, another window of Rock Preview's).</summary>
    Drag,
    /// <summary>The clipboard, for a paste: its data stays served until the clipboard changes.</summary>
    Clipboard,
    /// <summary>Rock Preview's own data (its drag out, a WinForms data object made in this process).</summary>
    Own,
}

/// <summary>
/// What the shell's drop targets may be told and what a drop or paste did, without any window, so it can be tested.
/// The shell's drop target runs a whole copy or move inside Drop, on the window's thread, unless the data says it may
/// run on its own thread (IDataObjectAsyncCapability): Rock Preview then hands it data that says so.
/// </summary>
public static class AsyncDropRules
{
    /// <summary>The DROPEFFECT values.</summary>
    public const int None = 0, Copy = 1, Move = 2, Link = 4;

    /// <summary>The clipboard formats these rules look at, by name ("CF_HDROP" for the one with a number of its own).</summary>
    public const string ShellIdList = "Shell IDList Array", HDrop = "CF_HDROP", FileContents = "FileContents",
        FileGroupDescriptor = "FileGroupDescriptor", FileGroupDescriptorW = "FileGroupDescriptorW",
        PreferredDropEffect = "Preferred DropEffect", PerformedDropEffect = "Performed DropEffect";

    /// <summary>The format a delete-on-paste target writes into the source: Rock Preview never writes it (<see cref="EmptiesClipboardAfterPaste"/>).</summary>
    public const string PasteSucceeded = "Paste Succeeded";

    /// <summary>Whether the data offers files described only by a descriptor, served by the source while it is asked (Outlook's attachments, an archive's files).</summary>
    public static bool HasVirtualFiles(IReadOnlySet<string> formats)
        => Has(formats, FileContents) || Has(formats, FileGroupDescriptor) || Has(formats, FileGroupDescriptorW);

    /// <summary>Whether the data holds files a folder can take: real ones (the shell's item list, a file list) or virtual ones.</summary>
    public static bool HasFiles(IReadOnlySet<string> formats)
        => Has(formats, ShellIdList) || Has(formats, HDrop) || HasVirtualFiles(formats);

    /// <summary>
    /// Whether a drop of this data may run on the shell's own thread (the data object is then wrapped):
    /// the source asked for it itself (its GetAsyncMode said TRUE: it keeps serving until EndOperation);
    /// or it names its files by the shell's item list, which the shell's thread copies them by (every shell data object
    /// for files offers FileContents for them too, measured: Explorer's and Rock Preview's own, so that is no sign of
    /// virtual files there); or, serving no virtual files, it is Rock Preview's own, or a file list on the clipboard.
    /// Anything else stays as it was (synchronous): a source serving virtual files only (Outlook's attachments, a
    /// browser's download) or a dragged file list alone (an archive tool's temporary files) may stop once DoDragDrop returns.
    /// </summary>
    public static bool MayRunAsync(IReadOnlySet<string> formats, bool sourceAsksAsync, DropDataSource source)
    {
        if (sourceAsksAsync) return true;
        if (Has(formats, ShellIdList)) return true;
        if (HasVirtualFiles(formats)) return false; // only a source that promised to keep serving (above)
        if (source == DropDataSource.Own) return true;
        return source == DropDataSource.Clipboard && Has(formats, HDrop);
    }

    /// <summary>
    /// Whether a "Performed DropEffect" written into the wrapper means the operation has ended: only after the target
    /// started an async operation, and not when it comes on the UI thread inside one of Rock Preview's own Drop calls
    /// (there it can only be an early answer, the work still to come).
    /// </summary>
    public static bool IsCompletion(bool startedAsync, bool onUiThreadInsideOwnDrop) => startedAsync && !onUiThreadInsideOwnDrop;

    /// <summary>Whether the source's own StartOperation and EndOperation are called: only when it asked for async itself.</summary>
    public static bool ForwardsAsyncCalls(bool sourceCapable, bool sourceAsksAsync) => sourceCapable && sourceAsksAsync;

    /// <summary>
    /// The effect told back to the drag source after Drop: while the shell still copies on its own thread, a source that
    /// didn't ask for async is never told MOVE (it would delete the originals mid-copy); NONE is what an optimized move
    /// returns anyway (the target moved the files itself).
    /// </summary>
    public static int EffectForSource(int targetEffect, bool runningAsync, bool sourceAsksAsync)
        => runningAsync && !sourceAsksAsync && (targetEffect & Move) != 0 ? None : targetEffect;

    /// <summary>
    /// The one effect a paste asks for, from the clipboard's "Preferred DropEffect": move for a cut (MOVE without COPY),
    /// else copy (Explorer's and Rock Preview's Copy write COPY|LINK = 5), link only when that is all it offers, copy when absent.
    /// </summary>
    public static int PasteEffect(int? preferred)
    {
        if (preferred is not { } p || p == None) return Copy;
        if ((p & Move) != 0 && (p & Copy) == 0) return Move;
        if ((p & Copy) != 0) return Copy;
        if ((p & Link) != 0) return Link;
        return Copy;
    }

    /// <summary>
    /// Whether the clipboard is emptied once a paste has ended, as the folder view's own paste of a cut did: only after a
    /// cut the shell reported moved (MOVE), while the clipboard still holds that same data (its sequence number), and not
    /// when the files it names were all still where they were (<paramref name="sourceUntouched"/>: the move was cancelled
    /// before any went, or the cut was pasted into its own folder; the shell reports MOVE for those too).
    /// The source is never told "Paste Succeeded": the shell's drop target moves the files itself, and that format makes
    /// the shell's own data object delete every file it names that is still there, which sent the files a cancelled or
    /// skipped move had left (or a cut pasted into its own folder) to the Recycle Bin.
    /// </summary>
    public static bool EmptiesClipboardAfterPaste(int pasteEffect, int? performedEffect, uint? sequenceAtRead, uint? sequenceNow, bool sourceUntouched)
        => pasteEffect == Move && performedEffect == Move && !sourceUntouched && sequenceAtRead is { } a && sequenceNow == a;

    /// <summary>
    /// Whether a paste is the same cut again (the clipboard's sequence number unchanged) while an earlier paste of it is
    /// still moving its files on the shell's thread: refused, as a second Ctrl+V (or Edit › Paste) would start another
    /// move of the same files, which the shell then reports missing. A copy may be pasted again, as in Explorer.
    /// </summary>
    public static bool RepeatsARunningCut(int pasteEffect, uint? sequence, IEnumerable<uint> runningCuts)
        => pasteEffect == Move && sequence is { } s && runningCuts.Contains(s);

    /// <summary>
    /// Whether an earlier paste of a cut still counts as moving its files (<see cref="RepeatsARunningCut"/>): until the
    /// shell says it has ended. One the user cancelled (the "Interrupted Action" of a cut pasted into its own folder)
    /// never says so (measured), so it counts only while the shell's progress window shows, or for
    /// <see cref="CutQuietMs"/> after it began (the window comes about a second into a move): a later paste of that
    /// cut is not refused for good.
    /// </summary>
    public static bool CutStillMoving(bool ended, long sinceStartMs, bool progressWindowShown)
        => !ended && (progressWindowShown || sinceStartMs < CutQuietMs);

    /// <summary>How long a cut's paste counts as moving its files without the shell's progress window.</summary>
    public const int CutQuietMs = 5000;

    /// <summary>A format by name, case aside: registered clipboard format names are case-insensitive, whatever the set compares by.</summary>
    static bool Has(IReadOnlySet<string> formats, string name)
    {
        if (formats.Contains(name)) return true;
        foreach (string f in formats)
            if (string.Equals(f, name, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}
