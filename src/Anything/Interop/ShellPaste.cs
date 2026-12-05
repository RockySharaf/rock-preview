using System.Runtime.InteropServices;
using Anything.Core;

namespace Anything;

/// <summary>
/// Paste as the folder view's own does it (the clipboard's files dropped on the folder's drop target, as if dragged
/// there), but the shell copies or moves on its own thread: the view's paste ran it on the window's thread, which froze
/// until it ended. Once a cut's files have been moved the clipboard is emptied while it still holds them, as the view's
/// paste did; the source is never told "Paste Succeeded" (AsyncDropRules.EmptiesClipboardAfterPaste). The clipboard is
/// read apart from the paste, so a test hands in its own data.
/// </summary>
internal static class ShellPaste
{
    /// <summary>
    /// How a paste went: not started (nothing pasteable, or the folder takes nothing), over, going on on the shell's
    /// thread, or refused as the same cut again while an earlier paste of it still moves its files (nothing for the
    /// view's own paste to do either).
    /// </summary>
    public enum Started { NotStarted, Finished, Running, AlreadyRunning }

    /// <summary>The clipboard a paste was read from: its sequence number then, how to read it now, and how to empty it.</summary>
    public sealed record ClipboardTie(uint Sequence, Func<uint> CurrentSequence, Action Empty);

    /// <summary>What a paste works from. Data is AddRef'd and released by whoever made the record.</summary>
    public sealed record PasteData(IntPtr Data, IReadOnlySet<string> Formats, int? PreferredEffect, DropDataSource Source, ClipboardTie? Clipboard)
    {
        IReadOnlyList<string>? _paths;

        /// <summary>
        /// The file-system paths the data names, at most <see cref="PathsReadMax"/> (none when one has no path: virtual
        /// files): read once, on the UI thread, while Data is still held (before the paste).
        /// </summary>
        public IReadOnlyList<string> Paths => _paths ??= ShellDragDrop.DraggedPaths(Data, PathsReadMax);
    }

    /// <summary>The most paths a paste reads from its data (to select what it brought, to see whether a cut moved anything).</summary>
    public const int PathsReadMax = 5000;

    /// <summary>How many of a cut's files are looked for where they were, to tell that the paste moved none of them.</summary>
    const int SourceLookMax = 32;

    /// <summary>Cuts being moved by a paste still going on the shell's thread: the clipboard's sequence number then, its wrapper, when it began. UI thread.</summary>
    static readonly List<(uint Sequence, WeakReference<AsyncDropData> Wrapper, long Started)> s_runningCuts = [];

    const uint CF_HDROP = 15;
    const int MK_LBUTTON = 0x1;
    static readonly Guid IID_IDropTarget = new("00000122-0000-0000-C000-000000000046");
    static readonly Guid IID_IShellFolder = new("000214E6-0000-0000-C000-000000000046");

    static readonly string[] s_registered =
    [
        AsyncDropRules.ShellIdList, AsyncDropRules.FileContents, AsyncDropRules.FileGroupDescriptor,
        AsyncDropRules.FileGroupDescriptorW, AsyncDropRules.PreferredDropEffect,
    ];

    /// <summary>
    /// The clipboard's files for a paste (UI thread), or null when it holds none (text, a picture: the view's own paste
    /// has those). Which formats it holds is read from Windows' clipboard, without asking its owner.
    /// </summary>
    public static PasteData? ReadClipboard()
    {
        uint before = GetClipboardSequenceNumber();
        var formats = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (IsClipboardFormatAvailable(CF_HDROP)) formats.Add(AsyncDropRules.HDrop);
        foreach (string name in s_registered)
        {
            uint cf = RegisterClipboardFormat(name);
            if (cf != 0 && IsClipboardFormatAvailable(cf)) formats.Add(name);
        }
        if (!AsyncDropRules.HasFiles(formats)) return null;
        if (OleGetClipboard(out IntPtr data) < 0 || data == IntPtr.Zero) return null;
        uint sequence = GetClipboardSequenceNumber();
        IReadOnlySet<string> held = formats;
        // It changed while it was being read: what the object itself offers decides (virtual files are never wrapped).
        if (sequence != before)
        {
            held = AsyncDropData.FormatsOf(data);
            if (!AsyncDropRules.HasFiles(held)) { Marshal.Release(data); return null; }
        }
        int? preferred = held.Contains(AsyncDropRules.PreferredDropEffect) ? PreferredEffectOnClipboard() ?? ShellDragDrop.GetDword(data, AsyncDropRules.PreferredDropEffect) : null;
        return new PasteData(data, held, preferred, DropDataSource.Clipboard,
            new ClipboardTie(sequence, GetClipboardSequenceNumber, () => OleSetClipboard(IntPtr.Zero)));
    }

    /// <summary>The clipboard's "Preferred DropEffect" (MOVE after a cut), read as MainForm.ReadCutFiles reads it; null when it can't be opened.</summary>
    static int? PreferredEffectOnClipboard()
    {
        if (!OpenClipboard(IntPtr.Zero)) return null;
        try
        {
            IntPtr h = GetClipboardData(RegisterClipboardFormat(AsyncDropRules.PreferredDropEffect));
            IntPtr block = h == IntPtr.Zero ? IntPtr.Zero : GlobalLock(h);
            if (block == IntPtr.Zero) return null;
            try
            {
                var bytes = new byte[(int)Math.Min(8UL, (ulong)GlobalSize(h))];
                Marshal.Copy(block, bytes, 0, bytes.Length);
                return ClipboardRules.ReadDropEffect(bytes);
            }
            finally { GlobalUnlock(h); }
        }
        catch (Exception e) when (e is ExternalException or OverflowException or ArgumentException) { return null; }
        finally { CloseClipboard(); }
    }

    /// <summary>A paste of a data object already in hand (its own reference is taken), or null when it holds no files.</summary>
    public static PasteData? FromDataObject(IntPtr data, DropDataSource source, ClipboardTie? tie = null)
    {
        if (data == IntPtr.Zero) return null;
        var formats = AsyncDropData.FormatsOf(data);
        if (!AsyncDropRules.HasFiles(formats)) return null;
        int? preferred = ShellDragDrop.GetDword(data, AsyncDropRules.PreferredDropEffect);
        Marshal.AddRef(data);
        return new PasteData(data, formats, preferred, source, tie);
    }

    /// <summary>
    /// Pastes <paramref name="data"/> into the folder <paramref name="shellFolder"/> (an IShellFolder pointer) on the UI
    /// thread: dropped on the folder's own drop target (works for zip folders, libraries and other shell folders too),
    /// asking for the one effect its "Preferred DropEffect" names. <paramref name="done"/> is told on the UI thread once
    /// it has ended, with the effect the shell reported. A Drop that failed still counts as Finished: the shell told the user.
    /// </summary>
    public static Started Into(IntPtr owner, IntPtr shellFolder, PasteData data, Action<int?>? done = null)
    {
        if (shellFolder == IntPtr.Zero || data.Data == IntPtr.Zero) return Started.NotStarted;
        int effect = AsyncDropRules.PasteEffect(data.PreferredEffect);
        // The same cut again (a second Ctrl+V, Edit > Paste) while the first paste still moves its files: the clipboard is
        // emptied only once that move has ended, and another would move the same files again (the shell reports them missing).
        ForgetEndedCuts();
        if (AsyncDropRules.RepeatsARunningCut(effect, data.Clipboard?.Sequence, s_runningCuts.Select(c => c.Sequence))) return Started.AlreadyRunning;
        // A cut's paths are read now, while the data is held: afterwards they tell whether the paste moved any of them.
        if (effect == AsyncDropRules.Move) _ = data.Paths;
        IDropTargetNative? target = null;
        try
        {
            target = DropTargetOf(owner, shellFolder);
            if (target == null) return Started.NotStarted;
            // The clipboard's object isn't asked how it drops: its rule doesn't need it, and asking can wait on its owner.
            using var lease = AsyncDropData.Lease(data.Data, data.Source, inProcessTarget: true, data.Formats,
                sourceAsksAsync: data.Source == DropDataSource.Clipboard ? false : null);
            var pt = default(POINTL);
            int e = effect;
            int hr = target.DragEnter(lease.Data, MK_LBUTTON, pt, ref e);
            if (hr < 0) return Started.NotStarted;
            if (e == AsyncDropRules.None)
            {
                target.DragLeave();
                return Started.NotStarted;
            }
            e = effect;
            target.DragOver(MK_LBUTTON, pt, ref e);
            e = effect;
            bool running;
            lease.BeforeDrop();
            try { target.Drop(lease.Data, 0, pt, ref e); }
            finally { running = lease.AfterDrop(); }
            if (running && lease.Wrapper is { } wrapper)
            {
                if (effect == AsyncDropRules.Move && data.Clipboard is { } tie)
                    s_runningCuts.Add((tie.Sequence, new WeakReference<AsyncDropData>(wrapper), Environment.TickCount64));
                wrapper.WhenDone(performed =>
                {
                    s_runningCuts.RemoveAll(c => !c.Wrapper.TryGetTarget(out var w) || w == wrapper);
                    FollowUp(data, effect, performed);
                    done?.Invoke(performed);
                });
                return Started.Running;
            }
            int? reported = lease.Wrapper?.PerformedEffect ?? ShellDragDrop.GetDword(data.Data, AsyncDropRules.PerformedDropEffect);
            FollowUp(data, effect, reported);
            done?.Invoke(reported);
            return Started.Finished;
        }
        catch (Exception e) when (e is COMException or InvalidCastException or ArgumentException) { return Started.NotStarted; }
        finally { if (target != null && Marshal.IsComObject(target)) Marshal.ReleaseComObject(target); }
    }

    /// <summary>Lets go of the cuts whose paste has ended, or looks over without saying so (AsyncDropRules.CutStillMoving).</summary>
    static void ForgetEndedCuts()
    {
        if (s_runningCuts.Count == 0) return;
        long now = Environment.TickCount64;
        bool? progress = null; // looked at only when it matters
        s_runningCuts.RemoveAll(c =>
        {
            if (!c.Wrapper.TryGetTarget(out var w) || w.Finished) return true;
            if (now - c.Started < AsyncDropRules.CutQuietMs) return false;
            progress ??= Anything.Interop.ShellProcessReference.ProgressWindowShown();
            return !AsyncDropRules.CutStillMoving(w.Finished, now - c.Started, progress.Value);
        });
    }

    /// <summary>The folder's own drop target (IShellFolder.CreateViewObject, what the view's paste drops on), or null.</summary>
    static IDropTargetNative? DropTargetOf(IntPtr owner, IntPtr shellFolder)
    {
        object? obj = null;
        IntPtr ptr = IntPtr.Zero;
        try
        {
            obj = Marshal.GetObjectForIUnknown(shellFolder);
            if (obj is not Anything.Interop.IShellFolder folder) return null;
            var iid = IID_IDropTarget;
            folder.CreateViewObject(owner, ref iid, out ptr);
            return ptr == IntPtr.Zero ? null : Marshal.GetObjectForIUnknown(ptr) as IDropTargetNative;
        }
        catch (Exception e) when (e is COMException or InvalidCastException or ArgumentException) { return null; }
        finally
        {
            if (ptr != IntPtr.Zero) Marshal.Release(ptr);
            if (obj != null && Marshal.IsComObject(obj)) Marshal.ReleaseComObject(obj);
        }
    }

    /// <summary>
    /// After a paste has ended (UI): the clipboard is emptied once a cut's files have been moved, while it still holds
    /// that same data and unless every file looked at is still where it was (the user cancelled before any went, or
    /// pasted the cut into its own folder: the shell reports MOVE for those too). Nothing is written into the source:
    /// "Paste Succeeded" made the shell's own data object recycle every file it named that was still there.
    /// </summary>
    static void FollowUp(PasteData data, int effect, int? performed)
    {
        if (data.Clipboard is not { } tie) return;
        bool untouched = effect == AsyncDropRules.Move && performed == AsyncDropRules.Move && SourceUntouched(data.Paths);
        if (!AsyncDropRules.EmptiesClipboardAfterPaste(effect, performed, tie.Sequence, tie.CurrentSequence(), untouched)) return;
        try { tie.Empty(); }
        catch (Exception) { } // another program has it open: the clipboard stays as it is
    }

    /// <summary>Whether the first of a cut's files are all still where they were: then the paste moved none. False when they aren't known.</summary>
    static bool SourceUntouched(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return false;
        for (int i = 0; i < paths.Count && i < SourceLookMax; i++)
            if (!Path.Exists(paths[i])) return false;
        return true;
    }

    /// <summary>The clipboard's files into the folder at <paramref name="folderPath"/> (a folder result's menu); false when nothing was pasted.</summary>
    public static bool ClipboardInto(IntPtr owner, string folderPath)
    {
        if (string.IsNullOrEmpty(folderPath) || ReadClipboard() is not { } data) return false;
        IntPtr pidl = IntPtr.Zero, folder = IntPtr.Zero;
        try
        {
            if (SHParseDisplayName(folderPath, IntPtr.Zero, out pidl, 0, out _) != 0 || pidl == IntPtr.Zero) return false;
            var iid = IID_IShellFolder;
            if (SHBindToObject(IntPtr.Zero, pidl, IntPtr.Zero, ref iid, out folder) != 0 || folder == IntPtr.Zero) return false;
            return Into(owner, folder, data) != Started.NotStarted;
        }
        finally
        {
            if (folder != IntPtr.Zero) Marshal.Release(folder);
            if (pidl != IntPtr.Zero) Marshal.FreeCoTaskMem(pidl);
            Marshal.Release(data.Data);
        }
    }

    [DllImport("ole32.dll")] static extern int OleGetClipboard(out IntPtr data);
    [DllImport("ole32.dll")] static extern int OleSetClipboard(IntPtr data);
    [DllImport("user32.dll")] static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterClipboardFormat(string format);
    [DllImport("user32.dll", SetLastError = true)] static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll", SetLastError = true)] static extern bool CloseClipboard();
    [DllImport("user32.dll")] static extern IntPtr GetClipboardData(uint format);
    [DllImport("kernel32.dll")] static extern IntPtr GlobalLock(IntPtr global);
    [DllImport("kernel32.dll")] static extern bool GlobalUnlock(IntPtr global);
    [DllImport("kernel32.dll")] static extern UIntPtr GlobalSize(IntPtr global);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHParseDisplayName(string name, IntPtr bindingContext, out IntPtr pidl, uint sfgaoIn, out uint sfgaoOut);
    [DllImport("shell32.dll")]
    static extern int SHBindToObject(IntPtr psf, IntPtr pidl, IntPtr pbc, ref Guid riid, out IntPtr ppv);
}
