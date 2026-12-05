using Anything.Core;
using Anything.Interop;

namespace Anything;

/// <summary>
/// Deleting without freezing the window: from the results and the navigation pane on a thread of its own
/// (BackgroundDelete), in the folder view on the shell's (its delete verb). Meanwhile the preview opens none of the files
/// being deleted: a played or paused file stays open in it, and the shell would stop to report the file in use by Rock
/// Preview.
/// </summary>
internal sealed partial class MainForm
{
    /// <summary>The most selected items read for the folder view's delete: a bigger selection holds back its whole folder.</summary>
    const int FolderDeleteReadMax = 1000;

    /// <summary>Deletes started from this window that haven't ended (in the folder view: don't look over yet).</summary>
    readonly List<DeleteUnderWay> _deleting = [];
    readonly System.Windows.Forms.Timer _deleteWatch = new() { Interval = 500 };
    bool _deleteWatchHooked;

    /// <summary>One delete going on: what it works on, and the file the preview let go of or held back for it.</summary>
    sealed class DeleteUnderWay(TouchedPaths? paths, FolderTab? tab, ShellProcessReference.ShellVerbWatch? watch = null)
    {
        /// <summary>The paths being deleted; null: anything <see cref="Tab"/> shows (a big selection in a folder without a path).</summary>
        public readonly TouchedPaths? Paths = paths;
        /// <summary>The folder view's delete: its tab. Null for a results delete.</summary>
        public readonly FolderTab? Tab = tab;
        /// <summary>The folder view's delete: what tells when it looks over (the shell never says it has ended).</summary>
        public readonly ShellProcessReference.ShellVerbWatch? Watch = watch;
        /// <summary>The file the preview let go of, or held back, for it: shown again once it has ended, if still wanted.</summary>
        public string? Held;

        public bool Holds(string path, FolderTab current) => Paths?.Touches(path) ?? Tab == current;
    }

    void DeleteSelected(bool permanent) => DeletePaths(SelectedPaths(100_000), permanent);

    /// <summary>
    /// Deletes results (or a navigation pane folder) on a thread of its own (BackgroundDelete), so the window goes on
    /// meanwhile: the shell's question and progress are that thread's, owned by and modal to this window. The preview
    /// lets go of the file first, and shows it again once the delete has ended if it is still there (cancelled, failed,
    /// or skipped).
    /// </summary>
    void DeletePaths(IReadOnlyList<string> paths, bool permanent)
    {
        if (paths.Count == 0 || paths.Any(p => p.Length <= 3)) return; // never offer to delete a drive root
        // What a delete from here is still working on isn't asked for again: a held Delete key repeats, and the rows stay
        // until the index hears they have gone, so each repeat would start the same delete again.
        if (_deleting.Any(d => d.Tab is null))
        {
            paths = [.. paths.Where(p => !_deleting.Any(d => d.Tab is null && d.Paths!.Touches(p)))];
            if (paths.Count == 0) return;
        }
        var delete = new DeleteUnderWay(new TouchedPaths(paths), null);
        HoldPreviewFor(delete);
        _deleting.Add(delete);
        try { BackgroundDelete.Start(Handle, paths, permanent, result => OnDeleteEnded(delete, result)); }
        catch (Exception)
        {
            _deleting.Remove(delete);
            throw;
        }
    }

    /// <summary>On the UI thread once such a delete has ended: the preview it held back, and the boxes it needs.</summary>
    void OnDeleteEnded(DeleteUnderWay delete, DeleteResult result)
    {
        _deleting.Remove(delete);
        if (_app.Exiting) return; // a box after the app has gone would look like a crash
        if (!IsDisposed && FileOpRules.ShowPreviewAgain(result.Done, result.SkippedPaths, delete.Held, _preview.CurrentPath))
            QueuePreview();
        // Owned by a window still on screen: this one may have been closed meanwhile.
        FileOps.ReportDelete(!IsDisposed && Visible ? this : _app.Windows.FirstOrDefault(w => !w.IsDisposed && w.Visible), result);
    }

    /// <summary>
    /// The folder view deletes its selection on the shell's thread (the Delete key, the command bar): the preview, which
    /// shows a selected file, lets go of it first (a played or paused file stays open, and the shell reported it in use
    /// by Rock Preview) and opens none of the selection until the delete looks over (<paramref name="watch"/>, see
    /// <see cref="WatchFolderDeletes"/>); then it shows what is selected, if anything is still there (the delete was
    /// cancelled, or failed).
    /// </summary>
    void OnTabDeletingSelection(FolderTab tab, ShellProcessReference.ShellVerbWatch watch)
    {
        if (tab != _tab || !ExplorerShown) return;
        var selected = _explorer.GetSelectedPaths(FolderDeleteReadMax + 1);
        TouchedPaths? paths = selected.Count <= FolderDeleteReadMax ? new TouchedPaths(selected)
            : _explorer.CurrentPath is { Length: > 0 } folder ? new TouchedPaths([folder]) : null;
        var delete = new DeleteUnderWay(paths, tab, watch);
        HoldPreviewFor(delete);
        _deleting.Add(delete);
        if (!_deleteWatchHooked)
        {
            _deleteWatchHooked = true;
            _deleteWatch.Tick += (_, _) => WatchFolderDeletes();
        }
        _deleteWatch.Start();
    }

    /// <summary>Lets go of the previewed file when the delete takes it in, remembering it to show again if it is still there after.</summary>
    void HoldPreviewFor(DeleteUnderWay delete)
    {
        if (_preview.CurrentPath is not { } shown || !delete.Holds(shown, _tab)) return;
        ClearPreview();
        delete.Held = shown;
    }

    /// <summary>
    /// Whether a delete from this window is still working on <paramref name="path"/>: the preview doesn't open it
    /// meanwhile (the folder view's selection moves on to the next item being deleted as each one goes).
    /// </summary>
    bool HeldByDelete(string path)
    {
        foreach (var d in _deleting)
        {
            if (!d.Holds(path, _tab)) continue;
            d.Held = path;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Every half second while the folder view deletes: the shell's delete never says it has ended, so one that looks over
    /// (its watch: a few seconds after a window of the delete's went, or none came at all) stops holding the preview back,
    /// which then shows the selection again if it had let go of anything for it. A window that was open before the delete
    /// began (a Properties window, a message box) no longer keeps it looking under way.
    /// </summary>
    void WatchFolderDeletes()
    {
        bool watching = false;
        foreach (var d in _deleting.ToArray())
        {
            if (d.Tab is null) continue;
            if (d.Tab.Window == this && d.Watch is { Over: false })
            {
                watching = true;
                continue;
            }
            _deleting.Remove(d);
            if (d.Held != null && d.Tab == _tab && _preview.CurrentPath == null) QueuePreview();
        }
        if (!watching) _deleteWatch.Stop();
    }
}
