using System.Runtime.InteropServices;
using System.Text;
using Anything.Core;
using Anything.Interop;

namespace Anything.Explorer;

/// <summary>
/// While Rock Preview runs as administrator, the view's files open through the desktop's Explorer (<see
/// cref="DesktopShell"/>): the view itself would start their programs as administrator too. A double-click or Enter is
/// told by the view (its default command). Its menu it builds and runs by itself, so a command that opens a program is
/// caught on its way to the menu, as our own items are (ExplorerHost.MenuItems.cs).
/// </summary>
internal sealed partial class ExplorerHost
{
    /// <summary>
    /// The items selected, for Explorer to open. None when Rock Preview doesn't run as administrator, or when one of them
    /// isn't on disk (a file inside an archive, a phone's): the view opens those, as always.
    /// </summary>
    /// <param name="folders">They are all folders or archives, which open here.</param>
    List<string> SelectionForExplorer(out bool folders)
    {
        folders = false;
        if (!DesktopShell.Needed) return [];
        const int Most = 1000;
        var fv = GetView<IFolderView2>(ShellNative.IID_IFolderView2);
        if (fv == null) return [];
        try
        {
            if (fv.GetSelection(false, out var items) != ShellNative.S_OK || items == null) return [];
            try
            {
                if (items.GetCount(out uint n) != ShellNative.S_OK || n == 0 || n > Most) return [];
                if (items.GetAttributes(ShellNative.SIATTRIBFLAGS_AND, ShellSelection.SfgaoFolder, out uint all) < 0) return [];
                folders = (all & ShellSelection.SfgaoFolder) != 0;
                var paths = GetSelectedPaths(Most);
                return paths.Count == n ? paths : [];
            }
            finally { Marshal.ReleaseComObject(items); }
        }
        catch (COMException) { return []; }
        finally { Marshal.ReleaseComObject(fv); }
    }

    /// <summary>Has Explorer open the files selected; false when the view is to do it, as always.</summary>
    bool OpenSelectionInExplorer()
    {
        if (SelectionForExplorer(out bool folders) is not { Count: > 0 } files || folders) return false;
        OpenInExplorer(files, null);
        return true;
    }

    /// <summary>Has Explorer run a command of the files selected ("print"); false when it isn't one that opens a program.</summary>
    bool RunVerbInExplorer(string verb)
        => DesktopShell.Needed && SelectedPath is { } first && FileCommands.OpensProgram([first], verb)
           && SelectionForExplorer(out _) is { Count: > 0 } files && DesktopShell.OpenFiles(files, verb);

    void OpenInExplorer(List<string> files, string? verb)
    {
        if (!IsHandleCreated || IsDisposed) return;
        BeginInvoke(() => // not inside the view's own callback, nor its menu's
        {
            if (IsDisposed) return;
            if (verb == ViewMenuHook.OpenWithVerb) FileOps.OpenWith(this, files[0]);
            else FileOps.Open(this, files, verb);
        });
    }

    /// <summary>
    /// The commands in the menu of the items selected that open them in a program: the item's words and its verb. Read from a
    /// menu made for that and never shown, as the one the view shows doesn't tell its verbs.
    /// </summary>
    Dictionary<string, string> ProgramCommands(List<string> files, bool folders)
    {
        var commands = new Dictionary<string, string>();
        var view = GetView<IShellView>(ShellNative.IID_IShellView);
        if (view == null) return commands;
        IntPtr ptr = IntPtr.Zero, hmenu = IntPtr.Zero;
        object? obj = null;
        try
        {
            var iid = CommandsNative.IID_IContextMenu;
            if (view.GetItemObject(0x1 /* SVGIO_SELECTION */, ref iid, out ptr) != ShellNative.S_OK || ptr == IntPtr.Zero) return commands;
            obj = Marshal.GetObjectForIUnknown(ptr);
            if (obj is not IContextMenu menu) return commands;
            hmenu = Native.CreatePopupMenu();
            if (menu.QueryContextMenu(hmenu, 0, FirstMenuId, LastMenuId, Native.CMF_EXPLORE | Native.CMF_CANRENAME | Native.CMF_EXTENDEDVERBS) < 0) return commands;
            for (int i = CommandsNative.GetMenuItemCount(hmenu) - 1; i >= 0; i--)
            {
                uint id = CommandsNative.GetMenuItemID(hmenu, i);
                if (id < FirstMenuId || id > LastMenuId || MenuVerb(menu, id - FirstMenuId) is not { } verb) continue;
                if (folders && verb.Equals("open", StringComparison.OrdinalIgnoreCase)) continue;
                if (FileCommands.OpensProgram(files, verb)) commands[ViewMenuHook.TextAt(hmenu, i)] = verb;
            }
        }
        catch (Exception e) when (e is COMException or InvalidCastException or ArgumentException) { }
        finally
        {
            if (hmenu != IntPtr.Zero) Native.DestroyMenu(hmenu);
            if (obj != null) Marshal.ReleaseComObject(obj);
            if (ptr != IntPtr.Zero) Marshal.Release(ptr);
            Marshal.ReleaseComObject(view);
        }
        return commands;
    }

    sealed partial class ViewMenuHook
    {
        /// <summary>Stands for "Open with..." among the verbs: Windows' own list of programs.</summary>
        internal const string OpenWithVerb = "?";

        /// <summary>Of the view's menu for the items selected, the commands that open a program: Explorer runs them.</summary>
        void CatchPrograms(IntPtr menu, ExplorerHost host)
        {
            if (host.SelectionForExplorer(out bool folders) is not { Count: > 0 } files) return;
            var commands = host.ProgramCommands(files, folders);
            const uint Disabled = 0x3; // MF_GRAYED | MF_DISABLED
            for (int i = GetMenuItemCount(menu) - 1; i >= 0; i--)
                if (GetMenuItemID(menu, i) is > 0 and not uint.MaxValue and var id && commands.TryGetValue(TextAt(menu, i), out var verb)
                    && (GetMenuState(menu, (uint)i, MF_BYPOSITION) & Disabled) == 0) _ours[id] = () => host.OpenInExplorer(files, verb);
            // Windows' list of programs takes one file.
            if (FreeId(menu) is not { } own || !MenuOrder.ReplaceOpenWith(menu, own, remove: files.Count > 1) || files.Count > 1) return;
            _added.Add(own);
            _ours[own] = () => host.OpenInExplorer(files, OpenWithVerb);
        }
    }
}
