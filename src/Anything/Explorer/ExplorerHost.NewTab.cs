using System.Runtime.InteropServices;
using Anything.Core;

namespace Anything.Explorer;

/// <summary>
/// "Open in new tab" at the top of a folder's menu in the view, as in File Explorer: the folder opens in a tab behind
/// the one showing (ExplorerHost.MenuItems.cs puts it in). The shell's own "Open in new tab", which would open File
/// Explorer, is taken out so the menu doesn't have it twice.
/// </summary>
internal sealed partial class ExplorerHost
{
    /// <summary>"Open in new tab" was chosen on a folder in the view. Argument: its parsing name.</summary>
    public event Action<string>? FolderOpenInNewTab;

    void RaiseOpenInNewTab(string location)
    {
        if (IsHandleCreated && !IsDisposed) BeginInvoke(() => { if (!IsDisposed) FolderOpenInNewTab?.Invoke(location); });
    }

    /// <summary>
    /// The parsing name a tab opens the selection at: one folder selected (a drive, a library, This PC too), not a file,
    /// a shortcut or a zip; otherwise null. From the attributes the view holds, so a folder on a slow share doesn't wait.
    /// </summary>
    string? SelectedTabLocation()
    {
        var fv = GetView<IFolderView2>(ShellNative.IID_IFolderView2);
        if (fv == null) return null;
        try
        {
            if (fv.GetSelection(false, out var items) != ShellNative.S_OK || items == null) return null;
            try
            {
                if (items.GetCount(out uint n) != ShellNative.S_OK || n != 1) return null;
                if (items.GetItemAt(0, out var item) != ShellNative.S_OK || item == null) return null;
                try
                {
                    if (item.GetAttributes(ShellSelection.SfgaoFolder | ShellSelection.SfgaoStream, out uint attrs) < 0 || !FolderTabs.CanOpenInTab(attrs)) return null;
                    return ShellNative.NameOf(item, SIGDN.DesktopAbsoluteParsing);
                }
                finally { Marshal.ReleaseComObject(item); }
            }
            finally { Marshal.ReleaseComObject(items); }
        }
        catch (COMException) { return null; }
        finally { Marshal.ReleaseComObject(fv); }
    }

    /// <summary>The words of the shell's own "Open in new tab" in this Windows' language (its verb's menu name), or null.</summary>
    static readonly Lazy<string?> ShellNewTabText = new(() =>
    {
        try
        {
            using var verb = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(@"Folder\shell\" + FolderTabs.ShellNewTabVerb);
            if (verb?.GetValue("MUIVerb") is not string source || source.Length == 0) return null;
            if (!source.StartsWith('@')) return source;
            var text = new System.Text.StringBuilder(260);
            return SHLoadIndirectString(source, text, (uint)text.Capacity, IntPtr.Zero) == ShellNative.S_OK ? text.ToString() : null;
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return null; }
    });

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    static extern int SHLoadIndirectString(string pszSource, System.Text.StringBuilder pszOutBuf, uint cchOutBuf, IntPtr ppvReserved);

    sealed partial class ViewMenuHook
    {
        const string NewTabText = "Open in new tab";

        /// <summary>For one selected folder: "Open in new tab" at the menu's top.</summary>
        void AddOpenInNewTab(IntPtr menu, ExplorerHost host)
        {
            if (host.SelectedTabLocation() is not { } location) return;
            RemoveShellNewTab(menu);
            AddItem(menu, 0, NewTabText, () => host.RaiseOpenInNewTab(location));
        }

        /// <summary>Takes out the shell's own "Open in new tab", if it put one in: it would open File Explorer, not a tab here.</summary>
        static void RemoveShellNewTab(IntPtr menu)
        {
            if (ShellNewTabText.Value is not { } shell) return;
            for (int i = GetMenuItemCount(menu) - 1; i >= 0; i--)
            {
                if (TextAt(menu, i) is not { Length: > 0 } text || !FolderTabs.SameMenuText(text, shell)) continue;
                DeleteMenu(menu, (uint)i, MF_BYPOSITION);
                return;
            }
        }
    }
}
