using System.Runtime.InteropServices;
using System.Text;
using Anything.Core;
using Anything.Core.Phone;
using Anything.Interop;

namespace Anything.Explorer;

/// <summary>
/// What Rock Preview does itself of the menu the view shows for the items selected: RShare, "Open in new tab" for a folder
/// (ExplorerHost.NewTab.cs) and, while it runs as administrator, the commands that open a program (ExplorerHost.AsUser.cs).
/// The view builds and runs that menu itself, so our items are put in as it opens, and a choice of ours is caught on its
/// way to the menu (the view never hears of it).
/// </summary>
internal sealed partial class ExplorerHost
{
    /// <summary>RShare was chosen for the files and folders selected in the view.</summary>
    public event Action? RShareChosen;

    void RaiseRShare()
    {
        if (IsHandleCreated && !IsDisposed) BeginInvoke(() => { if (!IsDisposed) RShareChosen?.Invoke(); });
    }

    sealed partial class ViewMenuHook
    {
        const int WM_KEYDOWN = 0x0100, WM_CHAR = 0x0102, WM_MENUSELECT = 0x011F, WM_UNINITMENUPOPUP = 0x0125, WM_LBUTTONUP = 0x0202,
                  WM_RBUTTONUP = 0x0205, MN_GETHMENU = 0x01E1, MN_BUTTONUP = 0x01EF, VK_RETURN = 0x0D, WH_MSGFILTER = -1, MSGF_MENU = 2;
        const uint MF_BYCOMMAND = 0x0, MF_BYPOSITION = 0x400, MF_POPUP = 0x10;

        /// <summary>The view the hooked window belongs to.</summary>
        public ExplorerHost? Host;

        readonly Dictionary<uint, Action> _ours = []; // what we do of the open menu's commands, by their id
        readonly List<uint> _added = [];              // those of them that are items of our own
        IntPtr _menu, _filter;      // that menu; the hook watching its input
        uint _hot;                  // the command highlighted
        int _submenus;              // open now: a letter typed is theirs
        Action? _chosen;
        HookProc? _filterProc;      // kept alive while the hook is set

        delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

        /// <summary>
        /// A menu of the view opens. In that of the items selected, "Open with" moves up beside the default item, Open, our
        /// own items go in, and its input is watched until it closes.
        /// </summary>
        void OnMenuOpening(IntPtr menu)
        {
            EndItemsMenu(raise: false);
            if (Host is not { } host) return;
            try
            {
                int open = Native.GetMenuDefaultItem(menu, 1, Native.GMDI_USEDISABLED);
                if (open >= 0) // the background's menu and the column headers' have no default
                {
                    open = RemoveStoreRShare(menu, open);
                    int under = MenuOrder.MoveOpenWith(menu, open + 1) ? open + 2 : open + 1;
                    if (host.GetSelectedPaths(1) is [var first] && PhoneServer.CanOffer(first)) AddItem(menu, under, RShareName, host.RaiseRShare);
                    AddOpenInNewTab(menu, host);
                }
                CatchPrograms(menu, host);
                if (_ours.Count == 0) return;
                _filterProc ??= OnMenuInput;
                _filter = SetWindowsHookEx(WH_MSGFILTER, _filterProc, IntPtr.Zero, GetCurrentThreadId());
                if (_filter != IntPtr.Zero) _menu = menu;
            }
            finally
            {
                if (_menu == IntPtr.Zero) // a choice of ours couldn't be caught: ours aren't offered
                {
                    foreach (uint id in _added) DeleteMenu(menu, id, MF_BYCOMMAND);
                    EndItemsMenu(raise: false);
                }
            }
        }

        const string RShareName = "RShare";

        /// <summary>
        /// The Store's copy has RShare in Windows' own menu for files (src/RShareMenu), so the view brings it along: it is
        /// taken out here, where ours does the same without a second start of the program. Returns where the default item is then.
        /// </summary>
        static int RemoveStoreRShare(IntPtr menu, int open)
        {
            for (int i = GetMenuItemCount(menu) - 1; i >= 0; i--)
                if (i != open && TextAt(menu, i).Replace("&", "") == RShareName && DeleteMenu(menu, (uint)i, MF_BYPOSITION) && i < open) open--;
            return open;
        }

        void AddItem(IntPtr menu, int position, string text, Action run)
        {
            if (FreeId(menu) is not { } id || !InsertMenu(menu, (uint)position, MF_BYPOSITION, (UIntPtr)id, text)) return;
            _added.Add(id);
            _ours[id] = run;
        }

        /// <summary>A command id no item of the menu has, above the ranges the view gives its own (it never sees ours).</summary>
        static uint? FreeId(IntPtr menu)
        {
            uint id = 0xFFF0;
            while (id > 0xF000 && GetMenuState(menu, id, MF_BYCOMMAND) != uint.MaxValue) id--;
            return id > 0xF000 ? id : null;
        }

        internal static string TextAt(IntPtr menu, int position)
        {
            var text = new StringBuilder(260);
            return GetMenuString(menu, (uint)position, text, text.Capacity, MF_BYPOSITION) > 0 ? text.ToString() : "";
        }

        /// <summary>WM_MENUSELECT: the item highlighted, for Enter.</summary>
        void TrackItemsMenu(IntPtr wParam, IntPtr lParam)
        {
            if (_menu == IntPtr.Zero) return;
            uint w = (uint)((ulong)wParam & 0xFFFF_FFFF), item = w & 0xFFFF, flags = w >> 16;
            _hot = lParam == _menu && flags != 0xFFFF && (flags & MF_POPUP) == 0 ? item : 0;
        }

        /// <summary>
        /// The menu's input, before the menu acts on it: a click on a command of ours (where the button comes up, or sent by
        /// a screen reader), Enter while it is highlighted or its letter is taken here and the menu closed, so the view
        /// gets no command and runs nothing.
        /// </summary>
        IntPtr OnMenuInput(int code, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (code == MSGF_MENU && _menu != IntPtr.Zero && _chosen == null && lParam != IntPtr.Zero)
                {
                    var msg = Marshal.PtrToStructure<MSG>(lParam);
                    int value = (int)((ulong)msg.wParam & 0xFFFF);
                    int at = msg.message switch
                    {
                        WM_LBUTTONUP or WM_RBUTTONUP when ShowsMenu(WindowFromPoint(msg.pt)) => MenuItemFromPoint(IntPtr.Zero, _menu, msg.pt),
                        MN_BUTTONUP when ShowsMenu(msg.hwnd) => value,
                        WM_CHAR when _submenus == 0 => FileCommands.ByAccessKey([.. Enumerable.Range(0, GetMenuItemCount(_menu)).Select(i => TextAt(_menu, i))], (char)value),
                        _ => -1,
                    };
                    uint id = at >= 0 ? GetMenuItemID(_menu, at) : msg.message == WM_KEYDOWN && value == VK_RETURN ? _hot : 0;
                    if (_ours.TryGetValue(id, out _chosen))
                    {
                        EndMenu();
                        return 1; // the menu never sees it
                    }
                }
            }
            catch (Exception) { }
            return CallNextHookEx(_filter, code, wParam, lParam);
        }

        /// <summary>Whether a window is the menu's own: not a submenu lying over it, nor another program's window.</summary>
        bool ShowsMenu(IntPtr window)
            => Native.GetWindowThreadProcessId(window, out _) == GetCurrentThreadId() && SendMessage(window, MN_GETHMENU, IntPtr.Zero, IntPtr.Zero) == _menu;

        /// <summary>
        /// The menu closed: the hook goes, and a command of ours runs if one was chosen. Also called before the view's
        /// window is let go (released or swapped), so the hook never outlives this object.
        /// </summary>
        internal void EndItemsMenu(bool raise)
        {
            if (_filter != IntPtr.Zero) UnhookWindowsHookEx(_filter);
            _filter = _menu = IntPtr.Zero;
            var run = raise ? _chosen : null;
            _ours.Clear();
            _added.Clear();
            _hot = 0;
            _submenus = 0;
            _chosen = null;
            run?.Invoke();
        }

        [DllImport("user32.dll")] static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);
        [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hhk);
        [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] static extern bool EndMenu();
        [DllImport("user32.dll")] static extern int MenuItemFromPoint(IntPtr hWnd, IntPtr hMenu, POINT ptScreen);
        [DllImport("user32.dll")] static extern uint GetMenuItemID(IntPtr hMenu, int nPos);
        [DllImport("user32.dll")] static extern int GetMenuItemCount(IntPtr hMenu);
        [DllImport("user32.dll")] static extern uint GetMenuState(IntPtr hMenu, uint uId, uint uFlags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetMenuString(IntPtr hMenu, uint uIDItem, StringBuilder lpString, int cchMax, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool InsertMenu(IntPtr hMenu, uint uPosition, uint uFlags, UIntPtr uIDNewItem, string lpNewItem);
        [DllImport("user32.dll")] static extern bool DeleteMenu(IntPtr hMenu, uint uPosition, uint uFlags);
        [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(POINT pt);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
    }
}
