using System.Runtime.InteropServices;
using Anything.Core;
using Anything.Interop;

namespace Anything;

/// <summary>
/// Virtual, owner-drawn, double-buffered details ListView using the shell's system image list.
/// Raises separate context-menu events for the column header and the item area, and forwards
/// menu messages to an open shell context menu.
/// </summary>
internal sealed class ResultListView : ListView
{
    const int LVS_SHAREIMAGELISTS = 0x0040;
    const int LVM_SETITEMSTATE = Native.LVM_FIRST + 43;
    const uint LVIF_STATE = 0x0008;
    const uint LVIS_SELECTED = 0x0002;
    const uint LVIS_FOCUSED = 0x0001;
    const int LVM_GETITEMSTATE = Native.LVM_FIRST + 44;

    [StructLayout(LayoutKind.Sequential)]
    struct LVITEM
    {
        public uint mask;
        public int iItem;
        public int iSubItem;
        public uint state;
        public uint stateMask;
        public IntPtr pszText;
        public int cchTextMax;
        public int iImage;
        public IntPtr lParam;
        public int iIndent;
        public int iGroupId;
        public uint cColumns;
        public IntPtr puColumns;
        public IntPtr piColFmt;
        public int iGroup;
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    static extern IntPtr SendMessageItem(IntPtr hWnd, int msg, IntPtr wParam, ref LVITEM lParam);

    /// <summary>Screen point of a right-click on the column header.</summary>
    public event Action<Point>? HeaderContextMenu;
    /// <summary>Screen point of a right-click in the item area; (-1,-1) when invoked from the keyboard.</summary>
    public event Action<Point>? ItemContextMenu;

    public ResultListView()
    {
        View = View.Details;
        VirtualMode = true;
        FullRowSelect = true;
        HideSelection = false;
        OwnerDraw = true;
        DoubleBuffered = true;
        AllowColumnReorder = true;
        MultiSelect = true;
        HeaderStyle = ColumnHeaderStyle.Clickable;
        BorderStyle = BorderStyle.None;
        LabelEdit = false;
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.Style |= LVS_SHAREIMAGELISTS; // the system image list must never be destroyed by us
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (_rowHeight > 0) ApplyRowHeight();
        else AttachSystemImageList();
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        _marquee = null;
        _rightDownInEmpty = false;
        _hot = -1;
        StopRenameClick();
        StopMarqueeScroll();
        _layer?.Dispose();
        _layer = null;
        base.OnHandleDestroyed(e);
        if (_rowList != IntPtr.Zero) { ImageList_Destroy(_rowList); _rowList = IntPtr.Zero; }
        if (_headerImages != IntPtr.Zero) { ImageList_Destroy(_headerImages); _headerImages = IntPtr.Zero; }
    }

    IntPtr _rowList;
    int _rowHeight;

    /// <summary>The rows' height in pixels (0: the list's own). Icons are drawn from the system image list either way.</summary>
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int RowHeight
    {
        get => _rowHeight;
        set
        {
            if (value == _rowHeight) return;
            _rowHeight = value;
            if (IsHandleCreated) ApplyRowHeight();
        }
    }

    /// <summary>
    /// A report view's rows are as tall as its small image list's images and a pixel: an empty list that tall sets them.
    /// </summary>
    void ApplyRowHeight()
    {
        IntPtr old = _rowList;
        _rowList = _rowHeight > 1 ? ImageList_Create(1, _rowHeight - 1, ILC_COLOR32, 1, 0) : IntPtr.Zero;
        if (_rowList != IntPtr.Zero) Native.SendMessage(Handle, Native.LVM_SETIMAGELIST, (IntPtr)Native.LVSIL_SMALL, _rowList);
        else AttachSystemImageList();
        if (old != IntPtr.Zero) ImageList_Destroy(old);
    }

    /// <summary>Whether Windows shows keyboard focus now (after Tab or arrow keys, not after a click), like Explorer's focus border.</summary>
    public bool FocusCuesShown => ShowFocusCues;

    const uint ILC_COLOR32 = 0x20;
    const int WM_MOUSEMOVE = 0x200, WM_LBUTTONDOWN = 0x201, WM_LBUTTONUP = 0x202, WM_LBUTTONDBLCLK = 0x203,
              WM_RBUTTONDOWN = 0x204, WM_RBUTTONUP = 0x205, WM_CAPTURECHANGED = 0x215, MK_SHIFT = 0x4, MK_CONTROL = 0x8;
    const int LVM_SCROLL = Native.LVM_FIRST + 20, LVM_GETTOPINDEX = Native.LVM_FIRST + 39,
              LVM_GETSELECTIONMARK = Native.LVM_FIRST + 66, LVM_SETSELECTIONMARK = Native.LVM_FIRST + 67;
    const int WM_HSCROLL = 0x114, WM_VSCROLL = 0x115, WM_MOUSEWHEEL = 0x20A, WM_MOUSEHWHEEL = 0x20E;
    const int HDM_SETIMAGELIST = 0x1200 + 8;
    const uint HDI_IMAGE = 0x0020;
    const int HDF_IMAGE = 0x0800;
    static Point PointOf(IntPtr lParam) => new(unchecked((short)(long)lParam), unchecked((short)((long)lParam >> 16)));
    [DllImport("comctl32.dll")] static extern IntPtr ImageList_Create(int cx, int cy, uint flags, int initial, int grow);
    [DllImport("comctl32.dll")] static extern bool ImageList_Destroy(IntPtr himl);
    [DllImport("comctl32.dll")] static extern int ImageList_Add(IntPtr himl, IntPtr image, IntPtr mask);
    [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER info, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("user32.dll")] static extern int GetScrollPos(IntPtr hwnd, int bar);

    public void AttachSystemImageList()
    {
        if (IsHandleCreated && ShellInfo.SmallImageList != IntPtr.Zero)
            Native.SendMessage(Handle, Native.LVM_SETIMAGELIST, (IntPtr)Native.LVSIL_SMALL, ShellInfo.SmallImageList);
    }

    public IntPtr HeaderHandle => IsHandleCreated ? Native.SendMessage(Handle, Native.LVM_GETHEADER, IntPtr.Zero, IntPtr.Zero) : IntPtr.Zero;

    /// <summary>Shows the native sort arrow on <paramref name="column"/> (or none when -1).</summary>
    public void SetSortIndicator(int column, bool descending)
    {
        IntPtr header = HeaderHandle;
        if (header == IntPtr.Zero) return;
        for (int i = 0; i < Columns.Count; i++)
        {
            var item = new Native.HDITEM { mask = Native.HDI_FORMAT };
            Native.SendMessage(header, Native.HDM_GETITEMW, (IntPtr)i, ref item);
            item.fmt &= ~(Native.HDF_SORTDOWN | Native.HDF_SORTUP);
            if (i == column) item.fmt |= descending ? Native.HDF_SORTDOWN : Native.HDF_SORTUP;
            Native.SendMessage(header, Native.HDM_SETITEMW, (IntPtr)i, ref item);
        }
    }

    public void SetAllSelected(bool selected)
    {
        // Asked for first: after Shift and an arrow key the list counts its selected rows only when asked, and until it
        // has, "deselect every row" does nothing.
        _ = SelectedIndices.Count;
        var item = new LVITEM { mask = LVIF_STATE, stateMask = LVIS_SELECTED, state = selected ? LVIS_SELECTED : 0 };
        SendMessageItem(Handle, LVM_SETITEMSTATE, (IntPtr)(-1), ref item);
    }

    public void SetSelected(int index, bool selected)
    {
        var item = new LVITEM { mask = LVIF_STATE, stateMask = LVIS_SELECTED, state = selected ? LVIS_SELECTED : 0 };
        SendMessageItem(Handle, LVM_SETITEMSTATE, (IntPtr)index, ref item);
    }

    /// <summary>
    /// WinForms' ListView accessibility provider materializes a managed AccessibleObject per item; with millions of
    /// virtual rows any UI Automation client (screen reader, automation tool) walking the tree freezes the UI thread
    /// and exhausts memory. A plain ControlAccessibleObject defers to the native SysListView32 proxy, which serves
    /// owner-data items on demand.
    /// </summary>
    // CreateAccessibilityInstance is with the empty text below: a plain ControlAccessibleObject, plus the link while empty.

    /// <summary>O(1) selection test (SelectedIndices.Contains walks every selected item in virtual mode).</summary>
    public bool IsItemSelected(int index)
        => IsHandleCreated && ((uint)Native.SendMessage(Handle, LVM_GETITEMSTATE, (IntPtr)index, (IntPtr)LVIS_SELECTED) & LVIS_SELECTED) != 0;

    /// <summary>Moves the focus rectangle to <paramref name="index"/> (-1: to no row) without touching the selection.</summary>
    public void SetFocusedIndex(int index)
    {
        var item = new LVITEM { mask = LVIF_STATE, stateMask = LVIS_FOCUSED, state = index >= 0 ? LVIS_FOCUSED : 0 };
        SendMessageItem(Handle, LVM_SETITEMSTATE, (IntPtr)index, ref item);
    }

    // ---- many rows at once ---------------------------------------------------------------------------

    const int LVM_GETNEXTITEM = Native.LVM_FIRST + 12, LVNI_FOCUSED = 0x0001, LVNI_SELECTED = 0x0002;
    const int WM_REFLECT_NOTIFY = 0x204E, LVN_ITEMCHANGED = -101, LVN_ODSTATECHANGED = -115, LVN_KEYDOWN = -155, LVN_GETDISPINFOW = -177;
    const int VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12;

    [DllImport("user32.dll")] static extern bool GetKeyboardState(byte[] keys);
    [DllImport("user32.dll")] static extern bool SetKeyboardState(byte[] keys);

    /// <summary>Changing this many rows or more, the list isn't drawn or asked what each shows until all are done.</summary>
    const int ManyRows = 100;

    int _changing;                              // rows are being changed together: one notice at the end stands for them all
    bool _changingMany;                         // so many that the list isn't asked what each of them shows
    IReadOnlyList<RowRun>? _selectedRuns;       // the selected rows as last read or set, until the list says they changed

    int NextSelected(int after) => (int)Native.SendMessage(Handle, LVM_GETNEXTITEM, (IntPtr)after, (IntPtr)LVNI_SELECTED);
    int FocusedRow => (int)Native.SendMessage(Handle, LVM_GETNEXTITEM, (IntPtr)(-1), (IntPtr)LVNI_FOCUSED);

    /// <summary>The selected rows when they are one range (a Shift+click, Ctrl+A), found at once however long; null otherwise.</summary>
    public RowRun? SelectedRange()
    {
        int count = IsHandleCreated ? SelectedIndices.Count : 0;
        if (count == 0) return null;
        int first = NextSelected(-1);
        return NextSelected(first + count - 1) < 0 ? new RowRun(first, first + count - 1) : null; // no room for a gap
    }

    /// <summary>The selected rows, in order; a scattered selection is read row by row, once until it changes.</summary>
    public IReadOnlyList<RowRun> SelectedRuns()
    {
        if (!IsHandleCreated) return [];
        if (_selectedRuns is { } known && RowRuns.Count(known) == SelectedIndices.Count) return known; // the count: the list got shorter
        if (SelectedRange() is { } range) return _selectedRuns = [range];
        var runs = new List<RowRun>();
        int first = NextSelected(-1);
        for (int from = first, last = first, next; from >= 0; last = next)
        {
            next = NextSelected(last);
            if (next == last + 1) continue;
            runs.Add(new RowRun(from, last));
            from = next;
        }
        return _selectedRuns = runs;
    }

    /// <summary>
    /// Selects exactly these rows (in order, a gap between any two runs), leaving the focus and the scroll position as
    /// they are, and tells of it once. A row at a time a long range took seconds (WinForms raises an event for each, and
    /// asks for the row twice).
    /// </summary>
    public void SetSelection(IReadOnlyList<RowRun> runs)
    {
        if (!IsHandleCreated) return;
        var (atOnce, changes) = RowRuns.Plan(runs);
        bool many = changes >= ManyRows || atOnce is { Count: >= ManyRows };
        ChangeRows(many, () =>
        {
            if (atOnce is not { } range || !SelectAtOnce(range)) { SetAllSelected(false); atOnce = null; }
            foreach (var (row, selected) in RowRuns.Changes(runs, atOnce)) SetSelected(row, selected);
            _selectedRuns = runs;
        });
    }

    /// <summary>Changes rows together: the events the list raises for each wait for one at the end.</summary>
    void ChangeRows(bool many, Action change)
    {
        if (many) BeginUpdate();
        _changing++;
        _changingMany |= many;
        try { change(); }
        finally
        {
            if (--_changing == 0) _changingMany = false;
            if (many) EndUpdate();
        }
        if (_changing == 0) OnSelectedIndexChanged(EventArgs.Empty);
    }

    /// <summary>
    /// Selects exactly one range in one go. The list has a message for one row or for all of them, none for a range, but
    /// Shift and an arrow key select one however long it is: that key is given to the list itself, Shift down for it
    /// alone. False when the selection isn't exactly those rows afterwards (or the range is short: row by row is as quick).
    /// </summary>
    bool SelectAtOnce(RowRun range)
    {
        if (range.From == 0 && range.To == VirtualListSize - 1)
        {
            SetAllSelected(true);
            return true;
        }
        if (range.Count < ManyRows) return false;
        var keys = new byte[256];
        if (!GetKeyboardState(keys)) return false;
        var shiftOnly = (byte[])keys.Clone();
        (shiftOnly[VK_SHIFT], shiftOnly[VK_CONTROL], shiftOnly[VK_MENU]) = (0x80, 0, 0);
        int focus = FocusedRow, mark = SelectionMark, top = TopRow, x = HorizontalScroll();
        SetSelectionMark(range.From);
        SetFocusedIndex(range.To - 1);
        SetKeyboardState(shiftOnly);
        try
        {
            var down = Message.Create(Handle, WM_KEYDOWN, (IntPtr)Keys.Down, IntPtr.Zero);
            DefWndProc(ref down);
        }
        finally { SetKeyboardState(keys); }
        // The key took the focus, the row Shift extends from and the scroll position with it: all as they were.
        SetFocusedIndex(focus);
        SetSelectionMark(mark);
        ScrollToRow(top);
        if (HorizontalScroll() is var now && now != x) Native.SendMessage(Handle, LVM_SCROLL, (IntPtr)(x - now), IntPtr.Zero);
        return SelectedIndices.Count == range.Count && NextSelected(-1) == range.From && NextSelected(range.To) < 0;
    }

    /// <summary>
    /// Scrolls until <paramref name="row"/> is the top one, or the last row shows. By a row at the edge of the view, not by
    /// so many pixels (as TopItem does): that goes no further than the scroll bar, which isn't up to date until the list is
    /// drawn again.
    /// </summary>
    public void ScrollToRow(int row)
    {
        if (!IsHandleCreated || VirtualListSize == 0) return;
        row = Math.Clamp(row, 0, VirtualListSize - 1);
        if (TopRow > row) EnsureVisible(row);
        else if (TopRow < row) EnsureVisible(Math.Min(row + Math.Max(1, RowsPerPage), VirtualListSize) - 1);
    }

    /// <summary>
    /// The list's notices about its rows, before WinForms sees them: true for those held back while rows are changed
    /// together. A selection that changed is read again when it is next asked for.
    /// </summary>
    bool HoldRowNotice(IntPtr notice)
    {
        int code = Marshal.PtrToStructure<NoticeHeader>(notice).Code;
        if (code == LVN_ODSTATECHANGED) _selectedRuns = null;
        else if (code == LVN_ITEMCHANGED)
        {
            var change = Marshal.PtrToStructure<RowChangeNotice>(notice);
            if (((change.NewState ^ change.OldState) & LVIS_SELECTED) != 0) _selectedRuns = null;
        }
        return _changing > 0 && (code is LVN_ITEMCHANGED or LVN_ODSTATECHANGED or LVN_KEYDOWN || (code == LVN_GETDISPINFOW && _changingMany));
    }

    /// <summary>Selects exactly the inclusive range <paramref name="from"/>..<paramref name="to"/>.</summary>
    public void SelectRange(int from, int to)
    {
        if (from > to) (from, to) = (to, from);
        (from, to) = (Math.Max(0, from), Math.Min(to, VirtualListSize - 1));
        SetSelection(from <= to ? [new RowRun(from, to)] : []);
    }

    /// <summary>Selects the rows that aren't selected, and none of those that are.</summary>
    public void InvertSelection() => SetSelection(RowRuns.Others(SelectedRuns(), VirtualListSize));

    public int[] GetSelectedIndices(int max = int.MaxValue)
    {
        int count = IsHandleCreated ? Math.Min(SelectedIndices.Count, max) : 0;
        if (count <= 0) return [];
        var rows = new int[count];
        int n = 0;
        if (max <= 1000 && _selectedRuns is null)
        {
            // The first few of what may be very many: no need to read them all.
            for (int row = NextSelected(-1); row >= 0 && n < count; row = NextSelected(row)) rows[n++] = row;
        }
        else
            foreach (var run in SelectedRuns())
                for (int row = run.From; row <= run.To && n < count; row++) rows[n++] = row;
        return n == count ? rows : rows[..n];
    }

    public int RowsPerPage => IsHandleCreated ? (int)Native.SendMessage(Handle, Native.LVM_GETCOUNTPERPAGE, IntPtr.Zero, IntPtr.Zero) : 0;

    string _emptyText = "";

    /// <summary>Gray text shown below the column headers while the list has no items, as Explorer does; empty for none.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public string EmptyText
    {
        get => _emptyText;
        set
        {
            if (value == _emptyText) return;
            _emptyText = value;
            if (VirtualListSize == 0) Invalidate();
        }
    }

    EmptyTextLink? _emptyLink;

    /// <summary>A link on its own line under <see cref="EmptyText"/> ("Search everything instead"); null for none.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public string? EmptyLink
    {
        get => _emptyLink?.Text;
        set
        {
            _emptyLink ??= new EmptyTextLink(this, () => EmptyLinkClicked?.Invoke());
            if (!_emptyLink.SetText(value)) return;
            if (VirtualListSize == 0) Invalidate();
        }
    }

    /// <summary>The link under the gray text was clicked, or Enter pressed while it shows.</summary>
    public event Action? EmptyLinkClicked;

    bool EmptyLinkShowing => _emptyLink is { Text: not null } && _emptyText.Length > 0 && VirtualListSize == 0;

    /// <summary>The gray text's box, under the column headers.</summary>
    Rectangle EmptyTextArea()
    {
        int top = 0;
        if (HeaderHandle is var header && header != IntPtr.Zero && GetWindowRect(header, out var hr)) top = hr.Bottom - hr.Top;
        int pad = LogicalToDeviceUnits(16);
        return new Rectangle(pad, top + LogicalToDeviceUnits(20), Math.Max(0, ClientSize.Width - 2 * pad), LogicalToDeviceUnits(80));
    }

    /// <summary>The link's box (client), or empty while it doesn't show.</summary>
    Rectangle EmptyLinkBounds() => EmptyLinkShowing ? _emptyLink!.Layout(EmptyTextArea(), _emptyText, Font) : Rectangle.Empty;

    protected override AccessibleObject CreateAccessibilityInstance() => new ListAccessible(this);

    /// <summary>The native list's own object, with the link as its only child while the list is empty and shows one.</summary>
    sealed class ListAccessible(ResultListView owner) : ControlAccessibleObject(owner)
    {
        public override int GetChildCount() => owner.EmptyLinkShowing ? 1 : base.GetChildCount();

        public override AccessibleObject? GetChild(int index) =>
            owner.EmptyLinkShowing ? index == 0 ? owner._emptyLink!.Accessible(this, owner.EmptyLinkBounds, owner._emptyText) : null : base.GetChild(index);
    }

    [DllImport("user32.dll")]
    static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    static extern bool GetUpdateRect(IntPtr hWnd, out RECT rect, bool erase);

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }

    /// <summary>
    /// Draws <see cref="EmptyText"/> over the part of the (empty) list just painted: the owner-drawn list draws nothing
    /// there itself, and drawing outside it would draw the text twice over.
    /// </summary>
    void DrawEmptyText(Rectangle painted)
    {
        var r = EmptyTextArea();
        using var g = CreateGraphics();
        g.SetClip(painted);
        TextRenderer.DrawText(g, _emptyText, Font, r, ExplorerTheme.SecondaryText,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
        if (EmptyLinkShowing) _emptyLink!.Paint(g, _emptyLink.Layout(r, _emptyText, Font), Font);
    }

    bool _linkDown; // the left button went down on the link: its release there follows it

    /// <summary>The pointer over the link or not: the hand and the underline follow.</summary>
    void TrackLinkHover(Point p)
    {
        var link = EmptyLinkBounds();
        bool hot = link.Contains(p);
        if (_emptyLink is null || !_emptyLink.SetHot(hot)) return;
        Invalidate(Rectangle.Inflate(link, 2, 2));
        if (!hot) return;
        var tme = new TRACKMOUSEEVENT { cbSize = Marshal.SizeOf<TRACKMOUSEEVENT>(), dwFlags = TME_LEAVE, hwndTrack = Handle };
        TrackMouseEvent(ref tme);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyData == Keys.Enter && EmptyLinkShowing)
        {
            e.Handled = e.SuppressKeyPress = true;
            EmptyLinkClicked?.Invoke();
            return;
        }
        base.OnKeyDown(e);
    }

    // ---- Explorer's empty space and selection rectangle -------------------------------------------

    int _rowMargin;

    /// <summary>
    /// The empty margin before each row's box (pixels), part of the first column as in Explorer: the leftmost column's
    /// title starts after it too.
    /// </summary>
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int RowMargin
    {
        get => _rowMargin;
        set
        {
            if (value == _rowMargin) return;
            _rowMargin = value;
            IndentHeader();
        }
    }

    /// <summary>The empty gap above and below each row's box (pixels).</summary>
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int RowGapTop { get; set; }

    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int RowGapBottom { get; set; }

    /// <summary>
    /// Whether <paramref name="p"/> (client) is outside every row's box, as in Explorer: the margin before the rows, the
    /// gaps between them, past the last column and below the last row. A press there selects with a rectangle.
    /// </summary>
    public bool IsEmptySpace(Point p)
    {
        if (!IsHandleCreated || p.Y < RowsTop) return false; // the column headers
        int index = IndexAtY(p.Y);
        if (index < 0 || index >= VirtualListSize) return true;
        int x = p.X + HorizontalScroll(), top = RowTop(index);
        return x < _rowMargin || x >= ColumnsWidth() || p.Y < top + RowGapTop || p.Y >= top + Pitch - RowGapBottom;
    }

    /// <summary>
    /// Whether a client point on a row is on what the row shows (its icon or a cell's text), set by whoever draws them.
    /// As in Explorer, a press anywhere else on a row that isn't selected draws a rectangle, as in empty space.
    /// </summary>
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Func<int, Point, bool>? IsOnRowContent { get; set; }

    /// <summary>
    /// Where a press draws a rectangle, as in Explorer: empty space (<paramref name="row"/> -1), or a row that isn't
    /// selected away from its icon and text (that row). A press on a selected row or on what a row shows is the list's.
    /// </summary>
    bool StartsMarquee(Point p, out int row)
    {
        row = -1;
        if (IsEmptySpace(p)) return true;
        if (!IsHandleCreated || p.Y < RowsTop || IsOnRowContent is not { } onContent) return false;
        int index = IndexAtY(p.Y);
        if (index < 0 || index >= VirtualListSize || IsItemSelected(index) || onContent(index, p)) return false;
        row = index;
        return true;
    }

    /// <summary>A rectangle being drawn: what it started from and what it covers now.</summary>
    sealed class Marquee
    {
        public Point Anchor;               // where it started, in the rows' own coordinates (it scrolls with them)
        public Point Pointer;              // the pointer now, client
        public int Keys;                   // MK_CONTROL and MK_SHIFT as they are now (they steer the rectangle)
        public int PressKeys;              // as the button went down: what a click (and the rectangle's start) does
        public int Row = -1;               // the row it was started on (-1: empty space)
        public bool Shown;                 // moved past the drag size: a rectangle, not a click
        public int First = -1, Last = -1;  // the rows it covers now
        public int ScrollRest;             // auto-scroll's pixels short of a whole row, kept for the next tick
    }

    Marquee? _marquee;
    MarqueeLayer? _layer;
    System.Windows.Forms.Timer? _marqueeScroll;

    /// <summary>Explorer's selection rectangle (measured from its own view): a #0078D7 border around #0066CC at a third.</summary>
    static readonly Color MarqueeBorder = Color.FromArgb(0x00, 0x78, 0xD7), MarqueeFill = Color.FromArgb(0x55, 0x00, 0x66, 0xCC);

    /// <summary>Explorer's auto-scroll (ExplorerFrame): every 83 ms by how far the pointer is past the edge, sideways in 100s.</summary>
    const int MarqueeScrollInterval = 83, MarqueeScrollSideways = 100;

    int Pitch => _rowHeight > 0 ? _rowHeight : VirtualListSize > 0 ? Math.Max(1, GetItemRect(TopRow).Height) : 1;
    int TopRow => (int)Native.SendMessage(Handle, LVM_GETTOPINDEX, IntPtr.Zero, IntPtr.Zero);

    /// <summary>The first row on show (0 before the list has a window).</summary>
    public int TopRowIndex => IsHandleCreated ? TopRow : 0;

    /// <summary>The list was scrolled: another row is at its top (told once it has painted).</summary>
    public event Action? TopRowChanged;

    int _lastTopRow = -1;
    int RowsTop => HeaderHandle is var header && header != IntPtr.Zero && GetWindowRect(header, out var hr) ? hr.Bottom - hr.Top : 0;
    int RowTop(int index) => RowsTop + (index - TopRow) * Pitch;
    int IndexAtY(int y) => (int)Math.Floor((double)(y - RowsTop) / Pitch) + TopRow;
    int HorizontalScroll() => GetScrollPos(Handle, 0 /* SB_HORZ */);
    int ColumnsWidth() { int w = 0; foreach (ColumnHeader c in Columns) w += c.Width; return w; }
    Point ToRows(Point client) => new(client.X + HorizontalScroll(), client.Y - RowsTop + TopRow * Pitch);
    Point ToClient(Point rows) => new(rows.X - HorizontalScroll(), rows.Y + RowsTop - TopRow * Pitch);
    Rectangle RowsArea => new(0, RowsTop, ClientSize.Width, Math.Max(0, ClientSize.Height - RowsTop));

    /// <summary>A press where a rectangle starts: nothing changes until the pointer moves past the drag size, as in Explorer.</summary>
    void BeginMarquee(Point p, int keys, int row)
    {
        _rightDownInEmpty = false;
        Focus();
        _marquee = new Marquee { Anchor = ToRows(p), Pointer = p, Keys = keys, PressKeys = keys, Row = row };
        Capture = true;
    }

    void TrackMarquee(Point p)
    {
        var marquee = _marquee!;
        marquee.Pointer = p;
        if (!marquee.Shown)
        {
            // ExplorerFrame starts it once the pointer is more than SM_CXDRAG or SM_CYDRAG away.
            var anchor = ToClient(marquee.Anchor);
            var drag = SystemInformation.DragSize;
            if (Math.Abs(p.X - anchor.X) <= drag.Width && Math.Abs(p.Y - anchor.Y) <= drag.Height) return;
            marquee.Shown = true;
            if (marquee.Row >= 0)
            {
                // From a row: that row is clicked first, then the rectangle adds to it (it covers it from the start).
                ClickRow(marquee.Row, marquee.PressKeys);
                marquee.First = marquee.Last = marquee.Row;
            }
            else if ((marquee.PressKeys & (MK_CONTROL | MK_SHIFT)) == 0)
            {
                SetAllSelected(false); // from empty space the selection goes, unless Ctrl or Shift keeps it
                SetSelectionMark(-1);
            }
        }

        // The rows whose boxes it touches: in the rows' coordinates, a row's box is [i*pitch + gap, (i+1)*pitch - gap).
        var now = ToRows(p);
        int x0 = Math.Min(now.X, marquee.Anchor.X), x1 = Math.Max(now.X, marquee.Anchor.X);
        int y0 = Math.Min(now.Y, marquee.Anchor.Y), y1 = Math.Max(now.Y, marquee.Anchor.Y);
        int pitch = Pitch, first = -1, last = -1;
        if (x1 >= _rowMargin && x0 < ColumnsWidth() && VirtualListSize > 0)
        {
            first = Math.Max(0, (int)Math.Floor((double)(y0 - pitch + RowGapBottom) / pitch) + 1);
            last = Math.Min(VirtualListSize - 1, (int)Math.Floor((double)(y1 - RowGapTop) / pitch));
            if (first > last) first = last = -1;
        }
        SelectCovered(marquee, first, last);
        ShowMarquee(marquee);

        bool scrolls = ScrollNeeded(marquee) != Point.Empty;
        if (scrolls && _marqueeScroll == null)
        {
            _marqueeScroll = new System.Windows.Forms.Timer { Interval = MarqueeScrollInterval };
            _marqueeScroll.Tick += (_, _) => ScrollMarquee();
            _marqueeScroll.Start();
        }
        else if (!scrolls) StopMarqueeScroll();
    }

    /// <summary>
    /// As ExplorerFrame does on every move: only the rows it now covers or no longer covers change, selected and
    /// deselected (with Ctrl down, both flipped).
    /// </summary>
    void SelectCovered(Marquee marquee, int first, int last)
    {
        int lo = marquee.First < 0 ? first : first < 0 ? marquee.First : Math.Min(first, marquee.First);
        int hi = marquee.Last < 0 ? last : last < 0 ? marquee.Last : Math.Max(last, marquee.Last);
        bool flip = (marquee.Keys & MK_CONTROL) != 0;
        int changes = marquee.First < 0 || first < 0 ? hi - lo + 1 : Math.Abs(first - marquee.First) + Math.Abs(last - marquee.Last);
        if (lo >= 0 && changes > 0) ChangeRows(changes >= ManyRows, () =>
        {
            for (int i = lo; i <= hi && i < VirtualListSize; i++)
            {
                bool covered = first >= 0 && i >= first && i <= last;
                bool was = marquee.First >= 0 && i >= marquee.First && i <= marquee.Last;
                if (covered == was) continue;
                SetSelected(i, flip ? !IsItemSelected(i) : covered);
            }
        });
        if (last >= 0)
        {
            // The focus goes with the pointer's end of it, as in Explorer; Shift+click and Shift+arrows extend from
            // the end it started at.
            bool down = marquee.Anchor.Y <= ToRows(marquee.Pointer).Y;
            SetFocusedIndex(down ? last : first);
            SetSelectionMark(down ? first : last);
        }
        marquee.First = first;
        marquee.Last = last;
    }

    /// <summary>What a click on a row does (the list's own, done here for a press it didn't get): Ctrl flips, Shift extends.</summary>
    void ClickRow(int index, int keys)
    {
        if (index < 0 || index >= VirtualListSize) return;
        bool ctrl = (keys & MK_CONTROL) != 0;
        if ((keys & MK_SHIFT) != 0)
        {
            int mark = SelectionMark;
            if (mark < 0 || mark >= VirtualListSize) mark = index;
            var range = new RowRun(Math.Min(mark, index), Math.Max(mark, index));
            SetSelection(ctrl ? RowRuns.Add(SelectedRuns(), range) : [range]);
            SetFocusedIndex(index);
            SetSelectionMark(mark);
            return;
        }
        if (!ctrl) SetAllSelected(false);
        SetSelected(index, !ctrl || !IsItemSelected(index));
        SetFocusedIndex(index);
        SetSelectionMark(index);
    }

    /// <summary>The row Shift+click and Shift+arrows extend from; -1 for none.</summary>
    int SelectionMark => (int)Native.SendMessage(Handle, LVM_GETSELECTIONMARK, IntPtr.Zero, IntPtr.Zero);
    void SetSelectionMark(int index) => Native.SendMessage(Handle, LVM_SETSELECTIONMARK, IntPtr.Zero, (IntPtr)index);

    /// <summary>The results are a different list now (a new search, a new order): a rectangle being drawn ends.</summary>
    public void CancelMarquee() => EndMarquee();

    /// <summary>
    /// The results are about to be refreshed while a rectangle is held: the rows it changed go back as they were, so
    /// the selection the refresh keeps is the one from before it; RowsReplaced then applies it again.
    /// </summary>
    public void RowsReplacing()
    {
        if (_marquee is not { Shown: true } marquee) return; // a press not yet a rectangle has changed nothing
        if (marquee.First < 0) return;
        bool flip = (marquee.Keys & MK_CONTROL) != 0;
        ChangeRows(marquee.Last - marquee.First >= ManyRows, () =>
        {
            for (int i = marquee.First; i <= marquee.Last && i < VirtualListSize; i++)
                SetSelected(i, flip && !IsItemSelected(i));
        });
    }

    /// <summary>
    /// The same results again, refreshed while a rectangle is held (files changed, a folder still loading): what it
    /// covers is selected again over the rows as they are now.
    /// </summary>
    public void RowsReplaced()
    {
        if (_marquee is not { } marquee) return;
        if (!marquee.Shown)
        {
            // Refreshed while pressed (results arrive as files change): the press is on the row in its place now, as a
            // press on the list itself would be; past the last row, it was pressed in empty space.
            if (marquee.Row >= VirtualListSize) marquee.Row = -1;
            return;
        }
        marquee.First = marquee.Last = -1;
        marquee.Row = -1;
        if ((marquee.PressKeys & (MK_CONTROL | MK_SHIFT)) == 0) SetAllSelected(false);
        TrackMarquee(marquee.Pointer);
    }

    /// <summary>
    /// How far past the rows' edges the pointer is, as ExplorerFrame measures it (from a pixel inside each edge): the
    /// rows scroll by that much each tick, so the further out, the faster.
    /// </summary>
    Point ScrollNeeded(Marquee marquee)
    {
        if (!marquee.Shown) return Point.Empty;
        var area = RowsArea;
        int x = marquee.Pointer.X - area.Left, y = marquee.Pointer.Y - area.Top;
        int dx = x < 1 ? x - 1 : x >= area.Width - 1 ? x - (area.Width - 1) + 1 : 0;
        int dy = y < 1 ? y - 1 : y >= area.Height - 1 ? y - (area.Height - 1) + 1 : 0;
        return new Point(dx, dy);
    }

    /// <summary>Past an edge while held: the rows scroll (a whole row at a time, the rest kept for the next tick) and it follows.</summary>
    void ScrollMarquee()
    {
        if (_marquee is not { } marquee) { StopMarqueeScroll(); return; }
        var need = ScrollNeeded(marquee);
        if (need == Point.Empty) { StopMarqueeScroll(); return; }
        int pitch = Pitch;
        marquee.ScrollRest += need.Y;
        int dy = marquee.ScrollRest / pitch * pitch;
        marquee.ScrollRest -= dy;
        // Sideways ExplorerFrame scrolls in steps of 100 pixels.
        int dx = need.X == 0 ? 0 : Math.Sign(need.X) * ((Math.Abs(need.X) + MarqueeScrollSideways - 1) / MarqueeScrollSideways * MarqueeScrollSideways);
        if (dx != 0 || dy != 0) Native.SendMessage(Handle, LVM_SCROLL, (IntPtr)dx, (IntPtr)dy);
        TrackMarquee(marquee.Pointer);
    }

    void StopMarqueeScroll()
    {
        _marqueeScroll?.Dispose();
        _marqueeScroll = null;
    }

    /// <summary>
    /// The button released: a press that never became a rectangle is a click, as in Explorer (on a row, that row is
    /// clicked; in empty space the selection goes, unless Ctrl or Shift was down). It goes by the keys held when it
    /// was pressed: Ctrl let go a moment before the button, with the pointer moving a pixel in between, made a
    /// Ctrl+click a plain click that dropped the rest of the selection.
    /// </summary>
    void ReleaseMarquee()
    {
        var marquee = _marquee;
        EndMarquee();
        if (marquee is null || marquee.Shown) return;
        if (marquee.Row >= 0) ClickRow(marquee.Row, marquee.PressKeys);
        else if ((marquee.PressKeys & (MK_CONTROL | MK_SHIFT)) == 0) { SetAllSelected(false); SetSelectionMark(-1); }
    }

    void EndMarquee()
    {
        var marquee = _marquee;
        if (marquee == null) return;
        _marquee = null; // before the capture goes: WM_CAPTURECHANGED comes back here
        StopMarqueeScroll();
        if (Capture) Capture = false;
        _layer?.Hide();
    }

    /// <summary>
    /// Shows it in its own layer above the rows, where they are now (its start scrolls with them), cut off at their
    /// edges; the rows themselves are never repainted for it.
    /// </summary>
    void ShowMarquee(Marquee marquee)
    {
        var a = ToClient(marquee.Anchor);
        var r = Rectangle.FromLTRB(Math.Min(a.X, marquee.Pointer.X), Math.Min(a.Y, marquee.Pointer.Y), Math.Max(a.X, marquee.Pointer.X) + 1, Math.Max(a.Y, marquee.Pointer.Y) + 1);
        (_layer ??= new MarqueeLayer(this)).Show(r, RowsArea, MarqueeBorder, MarqueeFill);
    }

    IntPtr _headerImages;
    int _headerImageWidth;

    /// <summary>
    /// The leftmost column's title starts after the rows' margin, as in Explorer: the header shows a blank image that
    /// wide before it (the dark header, drawn by the window, leaves the same room).
    /// </summary>
    public void IndentHeader()
    {
        IntPtr header = HeaderHandle;
        if (header == IntPtr.Zero || Columns.Count == 0) return;
        if (_rowMargin > 0 && (_headerImages == IntPtr.Zero || _headerImageWidth != _rowMargin))
        {
            if (_headerImages != IntPtr.Zero) ImageList_Destroy(_headerImages);
            // An image that draws nothing: every pixel black at an alpha of 1 in 255. (All zero, the list takes it as
            // having no alpha and draws a black dash; a masked one drew its mask colour.)
            _headerImages = ImageList_Create(_rowMargin, 1, ILC_COLOR32, 1, 0);
            var info = new BITMAPINFOHEADER { biSize = 40, biWidth = _rowMargin, biHeight = -1, biPlanes = 1, biBitCount = 32 };
            IntPtr hbm = CreateDIBSection(IntPtr.Zero, ref info, 0, out IntPtr bits, IntPtr.Zero, 0);
            if (hbm != IntPtr.Zero)
            {
                for (int i = 0; i < _rowMargin; i++) Marshal.WriteInt32(bits, i * 4, 0x01000000);
                ImageList_Add(_headerImages, hbm, IntPtr.Zero);
                DeleteObject(hbm);
            }
            _headerImageWidth = _rowMargin;
            Native.SendMessage(header, HDM_SETIMAGELIST, IntPtr.Zero, _headerImages);
        }
        int leftmost = Columns.Cast<ColumnHeader>().OrderBy(c => c.DisplayIndex).First().Index;
        for (int i = 0; i < Columns.Count; i++)
        {
            var item = new Native.HDITEM { mask = Native.HDI_FORMAT | HDI_IMAGE };
            Native.SendMessage(header, Native.HDM_GETITEMW, (IntPtr)i, ref item);
            bool indent = i == leftmost && _rowMargin > 0;
            int fmt = indent ? item.fmt | HDF_IMAGE : item.fmt & ~HDF_IMAGE;
            if (fmt == item.fmt && (!indent || item.iImage == 0)) continue;
            item.fmt = fmt;
            item.iImage = 0;
            Native.SendMessage(header, Native.HDM_SETITEMW, (IntPtr)i, ref item);
        }
    }

    bool _rightDownInEmpty;
    Point _rightDownAt;

    // ---- Explorer's hover highlight ----------------------------------------------------------------

    const int WM_MOUSELEAVE = 0x2A3, WM_KEYDOWN = 0x100, WM_MBUTTONDOWN = 0x207, MK_LBUTTON = 0x1, MK_RBUTTON = 0x2, MK_MBUTTON = 0x10;
    const int TME_LEAVE = 0x2;
    const int WM_SETCURSOR = 0x20, HTCLIENT = 1;

    [StructLayout(LayoutKind.Sequential)]
    struct TRACKMOUSEEVENT { public int cbSize; public int dwFlags; public IntPtr hwndTrack; public int dwHoverTime; }

    [DllImport("user32.dll")]
    static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT tme);

    int _hot = -1;
    int _hotTop = -1; // the top row when the hot row was found: scrolled by the keyboard, it's found again

    /// <summary>The row under the pointer, drawn with Explorer's hover highlight; -1 for none (not over a row, a button held, a menu open).</summary>
    public int HotIndex => _hot;

    /// <summary>The row whose box is under <paramref name="p"/> (client), or -1 (the headers, the margin, the gaps between rows).</summary>
    int HotAt(Point p) => IsHandleCreated && p.Y >= RowsTop && !IsEmptySpace(p) ? IndexAtY(p.Y) : -1;

    /// <summary>Moves the highlight, repainting only the row it leaves and the row it goes to.</summary>
    void SetHot(int index)
    {
        if (index == _hot) return;
        InvalidateRow(_hot);
        _hot = index;
        if (index < 0 || !IsHandleCreated) return;
        _hotTop = TopRow;
        InvalidateRow(index);
        // Told when the pointer leaves, also for the list's own child windows (the header, a rename box).
        var tme = new TRACKMOUSEEVENT { cbSize = Marshal.SizeOf<TRACKMOUSEEVENT>(), dwFlags = TME_LEAVE, hwndTrack = Handle };
        TrackMouseEvent(ref tme);
    }

    void InvalidateRow(int index)
    {
        if (index < 0 || index >= VirtualListSize || !IsHandleCreated) return;
        Invalidate(new Rectangle(0, RowTop(index), ClientSize.Width, Pitch));
    }

    /// <summary>The rows moved under a pointer that didn't (scrolled): the row under it now is the hot one.</summary>
    void RefreshHot()
    {
        if (!IsHandleCreated) return;
        var p = PointToClient(Cursor.Position);
        SetHot(_marquee == null && MouseButtons == MouseButtons.None && ClientRectangle.Contains(p) ? HotAt(p) : -1);
        _hotTop = TopRow;
    }

    protected override void OnItemDrag(ItemDragEventArgs e)
    {
        _dragged = true;
        StopRenameClick();
        SetHot(-1); // no highlight while files are dragged out
        base.OnItemDrag(e);
    }

    // ---- a slow second click renames, as in Explorer ------------------------------------------------

    /// <summary>
    /// A click on the name of the only selected row, in a list that already had the focus, with no double-click after it:
    /// the row and where it was clicked (client). Whoever handles it checks the click was on the name.
    /// </summary>
    public event Action<int, Point>? RenameClick;

    (int Index, Point At)? _renameClick;
    System.Windows.Forms.Timer? _renameTimer;
    bool _dragged;

    /// <summary>A press the list handles itself: it may be the first half of a slow click that renames.</summary>
    void PressRow(ref Message m)
    {
        StopRenameClick();
        var p = PointOf(m.LParam);
        int index = p.Y >= RowsTop ? IndexAtY(p.Y) : -1;
        bool candidate = ((int)(long)m.WParam & (MK_CONTROL | MK_SHIFT)) == 0 && Focused && index >= 0 && index < VirtualListSize
                         && IsItemSelected(index) && SelectedIndices.Count == 1;
        _dragged = false;
        base.WndProc(ref m); // the list may wait here for the release, or for a drag (which runs to its end here)
        if (!candidate || _dragged || !IsHandleCreated) return;
        _renameClick = (index, p);
        if ((MouseButtons & MouseButtons.Left) == 0) StartRenameTimer(); // released already, while the list waited
    }

    void StartRenameTimer()
    {
        if (_renameClick == null || _renameTimer != null) return;
        _renameTimer = new System.Windows.Forms.Timer { Interval = SystemInformation.DoubleClickTime };
        _renameTimer.Tick += (_, _) =>
        {
            var click = _renameClick;
            StopRenameClick();
            if (click is { } c && Focused && c.Index < VirtualListSize && IsItemSelected(c.Index) && SelectedIndices.Count == 1)
                RenameClick?.Invoke(c.Index, c.At);
        };
        _renameTimer.Start();
    }

    void StopRenameClick()
    {
        _renameClick = null;
        _renameTimer?.Dispose();
        _renameTimer = null;
    }

    /// <summary>The user scrolled the rows (wheel or scroll bar): a rename box over them ends.</summary>
    public event Action? Scrolling;

    /// <summary>
    /// While a rectangle is held, keys don't reach the window (Esc there would close the search or the window) or move
    /// the list under it: Esc ends the rectangle, the rest wait for the release.
    /// </summary>
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (_marquee == null) return base.ProcessCmdKey(ref msg, keyData);
        if ((keyData & Keys.KeyCode) == Keys.Escape) EndMarquee();
        return true;
    }

    protected override void OnColumnReordered(ColumnReorderedEventArgs e)
    {
        base.OnColumnReordered(e);
        if (!e.Cancel && IsHandleCreated) BeginInvoke(IndentHeader); // the order changes after this event
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_REFLECT_NOTIFY && HoldRowNotice(m.LParam)) return;
        if (ShellContextMenu.HandleMenuMessage(ref m)) return;
        if (_emptyLink is { Text: not null } && VirtualListSize == 0)
        {
            // The link under the gray text: a hand over it, followed on a release where it was pressed.
            switch (m.Msg)
            {
                case WM_MOUSEMOVE:
                    TrackLinkHover(PointOf(m.LParam));
                    break;
                case WM_MOUSELEAVE:
                    TrackLinkHover(new Point(-1, -1));
                    break;
                case WM_SETCURSOR when _emptyLink.Hot && ((int)(long)m.LParam & 0xFFFF) == HTCLIENT:
                    Cursor.Current = Cursors.Hand;
                    m.Result = 1;
                    return;
                case WM_LBUTTONDOWN or WM_LBUTTONDBLCLK when EmptyLinkBounds().Contains(PointOf(m.LParam)):
                    Focus();
                    _linkDown = true;
                    return;
                case WM_LBUTTONUP when _linkDown:
                    _linkDown = false;
                    if (EmptyLinkBounds().Contains(PointOf(m.LParam))) EmptyLinkClicked?.Invoke();
                    return;
                case WM_LBUTTONDOWN:
                    _linkDown = false;
                    break;
            }
        }
        switch (m.Msg)
        {
            case WM_MOUSEMOVE:
                // No highlight while a button is held (a rectangle, a press, a drag about to start), as in Explorer.
                SetHot(_marquee == null && ((int)(long)m.WParam & (MK_LBUTTON | MK_RBUTTON | MK_MBUTTON)) == 0 ? HotAt(PointOf(m.LParam)) : -1);
                break;
            case WM_MOUSELEAVE:
                SetHot(-1);
                break;
            case WM_LBUTTONDBLCLK or WM_RBUTTONDOWN or WM_MBUTTONDOWN or WM_KEYDOWN:
                StopRenameClick(); // a double-click opens, and keys or another button mean it wasn't a slow click
                break;
            case WM_MOUSEWHEEL or WM_VSCROLL or WM_HSCROLL when _marquee == null:
                StopRenameClick(); // the row clicked has moved from under the pointer
                Scrolling?.Invoke();
                base.WndProc(ref m);
                RefreshHot();
                return;
        }
        switch (m.Msg)
        {
            case WM_LBUTTONDOWN when _marquee == null && StartsMarquee(PointOf(m.LParam), out int pressedRow):
                StopRenameClick();
                BeginMarquee(PointOf(m.LParam), (int)(long)m.WParam & (MK_CONTROL | MK_SHIFT), pressedRow);
                return;
            case WM_LBUTTONDOWN when _marquee == null:
                PressRow(ref m);
                return;
            case WM_LBUTTONUP when _marquee == null && _renameClick != null:
                base.WndProc(ref m);
                StartRenameTimer();
                return;
            case WM_LBUTTONDBLCLK when _marquee == null && IsEmptySpace(PointOf(m.LParam)):
                return; // nothing there to open (not the row beside the gap)
            case WM_RBUTTONDOWN when _marquee == null && IsEmptySpace(PointOf(m.LParam)):
                // As in Explorer: the selection goes (not with Ctrl) and the release shows the background menu.
                Focus();
                if (((long)m.WParam & MK_CONTROL) == 0) { SetAllSelected(false); SetSelectionMark(-1); }
                _rightDownInEmpty = true;
                _rightDownAt = PointOf(m.LParam);
                Capture = true; // its release comes back here, wherever it is (as the list's own press does)
                return;
            case WM_RBUTTONUP when _rightDownInEmpty:
                _rightDownInEmpty = false;
                Capture = false;
                ItemContextMenu?.Invoke(PointToScreen(_rightDownAt)); // where it was pressed, off the rows: the background menu
                return;
            case WM_CAPTURECHANGED when _rightDownInEmpty:
                _rightDownInEmpty = false; // the mouse went elsewhere first: no menu for that press
                break;
            case WM_MOUSEWHEEL or WM_MOUSEHWHEEL or WM_VSCROLL or WM_HSCROLL when _marquee is { Shown: true } held:
                // The rows scroll under it: it follows its start, and covers the rows under it now.
                base.WndProc(ref m);
                TrackMarquee(held.Pointer);
                return;
            case WM_MOUSEMOVE when _marquee is { } moved: // the list has the mouse until the release, wherever it is
                moved.Keys = (int)(long)m.WParam & (MK_CONTROL | MK_SHIFT); // Ctrl down or up changes what it does next
                TrackMarquee(PointOf(m.LParam));
                return;
            case WM_LBUTTONUP when _marquee != null:
                ReleaseMarquee();
                return;
            case WM_CAPTURECHANGED when _marquee != null:
                EndMarquee();
                break;
        }
        if (m.Msg == Native.WM_CONTEXTMENU)
        {
            long lp = m.LParam.ToInt64();
            Point pt = lp == -1 ? new Point(-1, -1) : new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF));
            SetHot(-1); // no highlight while the menu is open
            StopRenameClick();
            if (m.WParam == HeaderHandle && HeaderHandle != IntPtr.Zero) HeaderContextMenu?.Invoke(pt);
            else ItemContextMenu?.Invoke(pt);
            return;
        }
        if (m.Msg == 0x000F /* WM_PAINT */ && TopRowChanged != null && IsHandleCreated && TopRow is var top && top != _lastTopRow)
        {
            _lastTopRow = top;
            BeginInvoke(() => TopRowChanged?.Invoke()); // after this paint: what it does may change the columns
        }
        if (m.Msg == 0x000F /* WM_PAINT */ && _hot >= 0 && IsHandleCreated && TopRow != _hotTop)
            BeginInvoke(RefreshHot); // scrolled by the keyboard under a pointer that stayed put
        if (m.Msg == 0x000F /* WM_PAINT */ && _emptyText.Length > 0 && VirtualListSize == 0 && GetUpdateRect(Handle, out var dirty, false))
        {
            base.WndProc(ref m);
            DrawEmptyText(Rectangle.FromLTRB(dirty.Left, dirty.Top, dirty.Right, dirty.Bottom));
            return;
        }
        base.WndProc(ref m);
    }

    protected override void OnGotFocus(EventArgs e)
    {
        base.OnGotFocus(e);
        Invalidate();
    }

    protected override void OnLostFocus(EventArgs e)
    {
        base.OnLostFocus(e);
        StopRenameClick();
        Invalidate();
    }
}

/// <summary>
/// A link on its own line under an empty list's or grid's gray text ("Search everything instead"): drawn in the accent
/// colour, underlined under the pointer, and a Link to screen readers, named by its text.
/// </summary>
internal sealed class EmptyTextLink(Control owner, Action click)
{
    readonly Control _owner = owner;
    readonly Action _click = click;
    const TextFormatFlags Flags = TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
    const TextFormatFlags TextFlags = TextFormatFlags.HorizontalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix;

    public string? Text { get; private set; }

    /// <summary>The pointer is over it.</summary>
    public bool Hot { get; private set; }

    LinkAccessible? _accessible;

    /// <summary>False when it already said that.</summary>
    public bool SetText(string? text)
    {
        if (text == Text) return false;
        Text = text;
        if (text is null) Hot = false;
        return true;
    }

    /// <summary>False when it already was.</summary>
    public bool SetHot(bool hot)
    {
        if (hot == Hot) return false;
        Hot = hot;
        return true;
    }

    /// <summary>Its box, centred under <paramref name="grey"/> as it wraps in <paramref name="area"/>.</summary>
    public Rectangle Layout(Rectangle area, string grey, Font font)
    {
        if (Text is null || area.Width <= 0) return Rectangle.Empty;
        int textHeight = Math.Min(area.Height, TextRenderer.MeasureText(grey, font, new Size(area.Width, int.MaxValue), TextFlags).Height);
        var size = TextRenderer.MeasureText(Text, font, Size.Empty, Flags);
        int width = Math.Min(size.Width, area.Width);
        return new Rectangle(area.X + (area.Width - width) / 2, area.Y + textHeight + _owner.LogicalToDeviceUnits(6), width, size.Height);
    }

    public void Paint(Graphics g, Rectangle bounds, Font font)
    {
        if (Text is null || bounds.IsEmpty) return;
        if (Hot)
        {
            using var underlined = new Font(font, font.Style | FontStyle.Underline);
            TextRenderer.DrawText(g, Text, underlined, bounds, ExplorerTheme.Accent, Flags | TextFormatFlags.EndEllipsis);
        }
        else TextRenderer.DrawText(g, Text, font, bounds, ExplorerTheme.Accent, Flags | TextFormatFlags.EndEllipsis);
    }

    /// <summary>Its object for screen readers: a Link named by its text, the gray text as its description.</summary>
    public AccessibleObject Accessible(AccessibleObject parent, Func<Rectangle> bounds, string grey)
    {
        _accessible ??= new LinkAccessible(this);
        (_accessible.ParentObject, _accessible.BoundsOf, _accessible.Grey) = (parent, bounds, grey);
        return _accessible;
    }

    sealed class LinkAccessible(EmptyTextLink link) : AccessibleObject
    {
        public AccessibleObject? ParentObject;
        public Func<Rectangle> BoundsOf = () => Rectangle.Empty;
        public string Grey = "";

        public override string? Name { get => link.Text; set { } }
        public override string? Description => Grey;
        public override AccessibleRole Role => AccessibleRole.Link;
        public override AccessibleStates State => AccessibleStates.Focusable | AccessibleStates.Linked | (link.Hot ? AccessibleStates.HotTracked : 0);
        public override string DefaultAction => "Click";
        public override AccessibleObject? Parent => ParentObject;
        public override Rectangle Bounds => link._owner.IsHandleCreated && BoundsOf() is { IsEmpty: false } r ? link._owner.RectangleToScreen(r) : Rectangle.Empty;
        public override void DoDefaultAction() => link._click();
    }
}
