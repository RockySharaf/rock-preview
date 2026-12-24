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
    /// <summary>Deletes started from this window that haven't ended (in the folder view: haven't settled yet).</summary>
    readonly List<DeleteUnderWay> _deleting = [];
    readonly System.Windows.Forms.Timer _deleteWatch = new() { Interval = 500 };
    bool _deleteWatchHooked;
    /// <summary>
    /// Said in the status bar for a few seconds after the folder view refused a Delete (<see cref="OnTabDeleteWaiting"/>);
    /// null otherwise.
    /// </summary>
    string? _deleteWaitNote;
    readonly System.Windows.Forms.Timer _deleteWaitNoteTimer = new() { Interval = 5000 };
    bool _deleteWaitNoteHooked;

    /// <summary>
    /// The folder view refused a Delete because an earlier one from it, still running, holds what it would take (its items,
    /// their folder, or for a big selection in a library or search results anything): said in the status bar for five
    /// seconds, since a key that does nothing at all looks broken. No sound: a held Delete key repeats.
    /// </summary>
    void OnTabDeleteWaiting(FolderTab tab)
    {
        if (tab != _tab || IsDisposed) return;
        _deleteWaitNote = "Still deleting: Delete works here again once the earlier delete has finished";
        if (!_deleteWaitNoteHooked)
        {
            _deleteWaitNoteHooked = true;
            _deleteWaitNoteTimer.Tick += (_, _) =>
            {
                _deleteWaitNoteTimer.Stop();
                _deleteWaitNote = null;
                UpdateStatusRight();
            };
        }
        _deleteWaitNoteTimer.Stop();
        _deleteWaitNoteTimer.Start();
        UpdateStatusRight();
    }

    /// <summary>One delete going on: what it works on, and the file the preview let go of or held back for it.</summary>
    sealed class DeleteUnderWay(TouchedPaths paths, FolderTab? tab, ShellProcessReference.ShellVerbWatch? watch = null)
    {
        /// <summary>
        /// The paths being deleted (the folder view's: what its watch holds, the items, or for a big selection their folder,
        /// or in a library or search results everything).
        /// </summary>
        public readonly TouchedPaths Paths = paths;
        /// <summary>The folder view's delete: its tab. Null for a results delete.</summary>
        public readonly FolderTab? Tab = tab;
        /// <summary>The folder view's delete: what tells when it has settled (the shell never says it has ended).</summary>
        public readonly ShellProcessReference.ShellVerbWatch? Watch = watch;
        /// <summary>The file the preview let go of, or held back, for it: shown again once it has ended, if still wanted.</summary>
        public string? Held;

        /// <summary>
        /// Whether it holds <paramref name="path"/> back from the preview: one of its paths, or inside one; for a big
        /// selection in a library or search results (everything), anything while its own tab is the one shown.
        /// </summary>
        public bool Holds(string path, FolderTab current) => Paths.IsEverything ? Tab == current : Paths.Touches(path);
    }

    void DeleteSelected(bool permanent) => DeletePaths(SelectedPathsFor("Delete", SelectionLimits.Files), permanent);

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
            paths = [.. paths.Where(p => !_deleting.Any(d => d.Tab is null && d.Paths.Touches(p)))];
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
    /// by Rock Preview) and opens none of what the delete works on (<paramref name="watch"/>'s Holds: the items, or for a
    /// selection too big to read whole their folder, or in a library or search results anything in this tab) until it has
    /// settled (see <see cref="WatchFolderDeletes"/>); then it
    /// shows what is selected, if anything is still there (the delete was cancelled, or failed).
    /// </summary>
    void OnTabDeletingSelection(FolderTab tab, ShellProcessReference.ShellVerbWatch watch)
    {
        if (tab != _tab || !ExplorerShown) return;
        var delete = new DeleteUnderWay(watch.Holds, tab, watch);
        HoldPreviewFor(delete);
        _deleting.Add(delete);
        if (!_deleteWatchHooked)
        {
            _deleteWatchHooked = true;
            _deleteWatch.Tick += (_, _) => WatchFolderDeletes();
        }
        _deleteWatch.Start();
    }

    /// <summary>
    /// Lets go of the previewed file when the delete takes it in, remembering it to show again if it is still there after. Waits for
    /// other programs that are still putting away what the delete takes in, this file or one shown before.
    /// </summary>
    void HoldPreviewFor(DeleteUnderWay delete)
    {
        if (_preview.CurrentPath is { } shown && delete.Holds(shown, _tab))
        {
            ClearPreview();
            delete.Held = shown;
        }
        Anything.Preview.Interop.OutsideHandler.WaitUntilFree(path => delete.Holds(path, _tab));
    }

    /// <summary>
    /// Whether a delete from this window is still working on <paramref name="path"/>: the preview doesn't open it
    /// meanwhile (the folder view's selection moves on to the next item being deleted as each one goes).
    /// </summary>
    bool HeldByDelete(string path)
    {
        foreach (var d in _deleting)
        {
            if (d.Watch is { Settled: true } || !d.Holds(path, _tab)) continue;
            d.Held = path;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Every half second while the folder view deletes: the shell's delete never says it has ended, so one that has
    /// settled (its watch: the thread the shell started for it has ended; only where no such thread is seen, a few seconds
    /// after a window of the delete's went) stops holding the preview back, which then shows the selection again if it had
    /// let go of anything for it. A window that was open before the delete began (a Properties window, a message box), or
    /// the progress window kept open by another operation of the process (a long copy), no longer keeps it under way after
    /// it was cancelled; and a delete still running with no window yet, or past the window rule's 10 minutes, still holds.
    /// </summary>
    void WatchFolderDeletes()
    {
        bool watching = false;
        foreach (var d in _deleting.ToArray())
        {
            if (d.Tab is null) continue;
            if (d.Tab.Window == this && d.Watch is { Settled: false })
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
