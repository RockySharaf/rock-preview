using Anything.Interop;

namespace Anything;

/// <summary>
/// Deletes from the results on a thread of their own: on the UI thread the shell's delete (and its 2 s of reading 2,000
/// paths) froze every window for as long as it ran. Each delete gets a dedicated STA thread, with the window's handle as
/// the shell's owner (its question stays modal to the window, as in Explorer), and its result is posted back to the UI
/// thread. Exit and automatic updates wait for it (ShellProcessReference.Hold).
/// </summary>
internal static class BackgroundDelete
{
    /// <summary>
    /// Starts deleting <paramref name="paths"/> (copied here, on the UI thread) and returns at once; <paramref name="done"/>
    /// is told on the UI thread once the delete has ended. <paramref name="owner"/> is the window's handle, read by the
    /// caller on the UI thread: the delete's thread never touches a window object.
    /// </summary>
    public static void Start(IntPtr owner, IReadOnlyList<string> paths, bool permanent, Action<DeleteResult> done)
    {
        var ui = SynchronizationContext.Current as WindowsFormsSynchronizationContext
            ?? throw new InvalidOperationException("BackgroundDelete.Start runs on the UI thread");
        string[] snapshot = [.. paths];
        var hold = ShellProcessReference.Hold();
        var thread = new Thread(() =>
        {
            DeleteResult result;
            try { result = FileOps.DeleteNow(owner, snapshot, permanent); }
            catch (Exception e) { result = new(false, ShellFileOperation.Outcome.Failed, e.HResult, []); } // nothing may escape a thread
            finally { hold.Dispose(); }
            try { ui.Post(_ => done(result), null); }
            catch (Exception) { } // the app is ending: nothing is left to tell
        })
        { IsBackground = false, Name = "Rock Preview delete" };
        thread.SetApartmentState(ApartmentState.STA);
        try { thread.Start(); }
        catch (Exception) { hold.Dispose(); throw; } // no thread (out of resources): nothing to wait for
    }
}
