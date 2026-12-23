using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Anything;

/// <summary>
/// The Windows 11 File Explorer look, taken from Explorer itself rather than guessed: sizes measured from a live
/// Explorer window (UI Automation), brush names read from its compiled XAML (FileExplorerExtensions resources:
/// NavigationBarControlBackground = LayerOnMicaBaseAltFillColorDefault, AddressBarBackground = ControlFillColorDefault,
/// item hover = SubtleFillColorSecondary...) resolved with the WinUI theme values (they reproduce Explorer's dark
/// pixels exactly: #2C2C2C row, #383838 boxes), and the navigation-pane colours from ExplorerFrame.dll (REA/Ghidra).
/// See docs/research/07-windows-explorer-breakdown.md.
/// </summary>
internal static class ExplorerTheme
{
    /// <summary>
    /// Dark or light for the whole run: every window's colours, the icons and Windows' own parts are set once, so what is
    /// drawn later has to go by the same answer, also when Windows changes its theme meanwhile. Program has called
    /// SetColorMode before anything asks.
    /// </summary>
    public static bool Dark { get; } = Application.IsDarkModeEnabled;

    /// <summary>Address row: LayerOnMicaBaseAltFillColorDefault over Mica.</summary>
    public static Color Chrome => Dark ? Color.FromArgb(0x2C, 0x2C, 0x2C) : Color.FromArgb(0xFB, 0xFB, 0xFB);
    /// <summary>Command bar (transparent in Explorer), navigation pane, files and preview: the items view background.</summary>
    public static Color Content => Dark ? Color.FromArgb(0x19, 0x19, 0x19) : Color.White;
    /// <summary>Status bar (DirectUI).</summary>
    public static Color StatusBack => Dark ? Color.FromArgb(0x1C, 0x1C, 0x1C) : Color.White;
    /// <summary>The 1px lines under the address row and the command bar.</summary>
    public static Color Divider => Dark ? Color.FromArgb(0x3A, 0x3A, 0x3A) : Color.FromArgb(0xEB, 0xEB, 0xEB);
    /// <summary>Command bar separators (DividerStrokeColorDefault, blended).</summary>
    public static Color Separator => Dark ? Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x0F, 0x00, 0x00, 0x00);
    /// <summary>Navigation pane group divider: ExplorerFrame.dll uses 0x383838 (dark) / 0xD6D6D6 (light).</summary>
    public static Color NavDivider => Dark ? Color.FromArgb(0x38, 0x38, 0x38) : Color.FromArgb(0xD6, 0xD6, 0xD6);
    /// <summary>TextFillColorPrimary / Secondary / Disabled.</summary>
    public static Color Text => Dark ? Color.White : Color.FromArgb(0x1B, 0x1B, 0x1B);
    public static Color SecondaryText => Dark ? Color.FromArgb(0xC5, 0xC5, 0xC5) : Color.FromArgb(0x61, 0x61, 0x61);
    public static Color DisabledText => Dark ? Color.FromArgb(0x6D, 0x6D, 0x6D) : Color.FromArgb(0xA3, 0xA3, 0xA3);
    /// <summary>Glyph icons (navigation buttons, chevrons).</summary>
    public static Color Icon => Text;
    /// <summary>SubtleFillColorSecondary / Tertiary: translucent overlays, so they work on any surface.</summary>
    public static Color Hover => Dark ? Color.FromArgb(0x0F, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x09, 0x00, 0x00, 0x00);
    public static Color Pressed => Dark ? Color.FromArgb(0x0A, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x06, 0x00, 0x00, 0x00);
    public static Color Checked => Dark ? Color.FromArgb(0x15, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x0F, 0x00, 0x00, 0x00);
    /// <summary>ControlFillColorDefault (address bar, search box); ControlFillColorInputActive while typing.</summary>
    public static Color FieldFill => Dark ? Color.FromArgb(0x38, 0x38, 0x38) : Color.White;
    public static Color FieldFillFocused => Dark ? Color.FromArgb(0x1F, 0x1F, 0x1F) : Color.White;
    /// <summary>Explorer's address and search boxes have no visible border (their border brush is the background).</summary>
    public static Color FieldBorder => FieldFill;
    public static Color FieldHoverBorder => FieldFill;
    public static Color MenuBack => Dark ? Color.FromArgb(0x2C, 0x2C, 0x2C) : Color.FromArgb(0xF9, 0xF9, 0xF9);
    public static Color MenuBorder => Dark ? Color.FromArgb(0x40, 0x40, 0x40) : Color.FromArgb(0xE0, 0xE0, 0xE0);
    public static Color MenuHover => Hover;

    /// <summary>Windows' default blue for text and marks, whatever the user's accent: "Everything" in the search box, the brand.</summary>
    public static Color Blue => Dark ? Color.FromArgb(0x4C, 0xC2, 0xFF) : Color.FromArgb(0x00, 0x67, 0xC0);

    /// <summary>
    /// Links on the main window's information bars in dark mode. The bars are SystemColors.Info, dark olive (80,80,60)
    /// in dark mode, where WinForms' default pure blue links can't be read; this light blue is over 4.5 to 1 on it.
    /// </summary>
    public static readonly Color DarkBarLink = Color.FromArgb(160, 200, 255);

    /// <summary>
    /// Gives every link on an information bar, now and added later, a colour that reads on the bar. Light mode keeps
    /// WinForms' own link colours. The theme is chosen once at start, so a bar never sees it change.
    /// </summary>
    public static void StyleBarLinks(Control bar) => StyleBarLinks(bar, Dark);

    internal static void StyleBarLinks(Control bar, bool dark)
    {
        if (!dark) return;
        foreach (Control c in bar.Controls) StyleBarLink(c);
        bar.ControlAdded += (_, e) => StyleBarLink(e.Control);
    }

    static void StyleBarLink(Control? c)
    {
        if (c is LinkLabel link) link.LinkColor = link.ActiveLinkColor = link.VisitedLinkColor = DarkBarLink;
    }

    /// <summary>Explorer's View › Compact view: its lists' rows closer together.</summary>
    public static bool CompactView
    {
        get
        {
            try
            {
                using var adv = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced");
                return adv?.GetValue("UseCompactMode") is int compact && compact != 0;
            }
            catch (Exception) { return false; }
        }
    }

    static Color? s_accentLight, s_accentDark;

    /// <summary>AccentFillColorDefault: the user's accent (SystemAccentColorDark1 in light, Light2 in dark).</summary>
    public static Color Accent
    {
        get
        {
            if (s_accentLight is null)
            {
                s_accentLight = Color.FromArgb(0x00, 0x5F, 0xB8);
                s_accentDark = Color.FromArgb(0x60, 0xCD, 0xFF);
                try
                {
                    using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent");
                    if (k?.GetValue("AccentPalette") is byte[] p && p.Length >= 32)
                    {
                        s_accentDark = Color.FromArgb(p[4], p[5], p[6]);    // Light2
                        s_accentLight = Color.FromArgb(p[16], p[17], p[18]); // Dark1
                    }
                }
                catch (Exception) { }
            }
            return Dark ? s_accentDark!.Value : s_accentLight.Value;
        }
    }

    // Glyphs from Segoe Fluent Icons (Windows 11) / Segoe MDL2 Assets (Windows 10).
    public const char GNew = '', GCut = '', GCopy = '', GPaste = '', GRename = '',
        GShare = '', GDelete = '', GSort = '', GView = '', GMore = '', GPane = '',
        GFilter = '', GClose = '', GZap = '', GGrid = '', GBack = '', GForward = '',
        GUp = '', GRefresh = '', GSearch = '', GChevronDown = '', GChevronRight = '',
        GCheck = '', GSelectAll = '', GSelectNone = '', GProperties = '', GSettings = '',
        GFolder = '', GNewFolder = '', GDetails = '', GPhoto = '';

    static string? s_uiFamily, s_iconFamily;

    /// <summary>"Segoe UI Variable Text" (Explorer's XAML ContentControlThemeFontFamily) or Segoe UI.</summary>
    public static string UiFamily => s_uiFamily ??= HasFamily("Segoe UI Variable Text") ? "Segoe UI Variable Text" : "Segoe UI";
    public static string IconFamily => s_iconFamily ??= HasFamily("Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";

    static bool HasFamily(string name)
    {
        try { using var f = new FontFamily(name); return true; }
        catch (ArgumentException) { return false; }
    }

    /// <summary>ControlContentThemeFontSize is 14px = 10.5pt.</summary>
    public static Font UiFont(float points = 10.5f, FontStyle style = FontStyle.Regular) => new(UiFamily, points, style);

    /// <summary>A glyph rendered into a <paramref name="px"/>-square bitmap.</summary>
    public static Bitmap Glyph(char glyph, int px, Color color, float scale = 1f)
    {
        // Drawn as an anti-aliased outline: GDI text (TextRenderer) can't blend into a transparent bitmap, which left
        // curved glyphs like Refresh jagged. The icon fonts' em square is the glyph box, so this centres it.
        var bmp = new Bitmap(px, px, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
        using var family = new FontFamily(IconFamily);
        float em = px * scale, offset = (px - em) / 2f;
        float ascent = em * family.GetCellAscent(FontStyle.Regular) / family.GetEmHeight(FontStyle.Regular);
        using var path = new System.Drawing.Drawing2D.GraphicsPath();
        path.AddString(glyph.ToString(), family, (int)FontStyle.Regular, em, new PointF(offset, offset - (ascent - em)), StringFormat.GenericTypographic);
        using var brush = new SolidBrush(color);
        g.FillPath(brush, path);
        return bmp;
    }

    /// <summary>Explorer's own SVG icon when this Windows has it, else the icon-font glyph.</summary>
    public static Bitmap Icon16(string? svg, char glyph, int px)
        => (svg is null ? null : ExplorerIcons.Render(svg, px, Dark)) ?? Glyph(glyph, px, Icon);

    /// <summary>Draws a glyph centred in <paramref name="bounds"/> (font size in pixels).</summary>
    public static void DrawGlyph(Graphics g, char glyph, Rectangle bounds, float pixelSize, Color color)
    {
        using var font = new Font(IconFamily, pixelSize, GraphicsUnit.Pixel);
        TextRenderer.DrawText(g, glyph.ToString(), font, bounds, color,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
    }

    public static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        if (d <= 0.5f) { path.AddRectangle(r); return path; }
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    /// <summary>A rectangle rounded on one side only (a half of a split button); square on the other.</summary>
    public static GraphicsPath RoundedRect(RectangleF r, float radius, bool left, bool right)
    {
        if (left && right) return RoundedRect(r, radius);
        var path = new GraphicsPath();
        float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        if (d <= 0.5f || !left && !right) { path.AddRectangle(r); return path; }
        if (left) path.AddArc(r.X, r.Y, d, d, 180, 90);
        else path.AddLine(r.X, r.Bottom, r.X, r.Y);
        if (right)
        {
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        }
        else path.AddLine(r.Right, r.Y, r.Right, r.Bottom);
        if (left) path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public static void FillRounded(Graphics g, Rectangle r, float radius, Color color, bool left = true, bool right = true)
    {
        if (r.Width <= 0 || r.Height <= 0) return;
        var old = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        // The square side reaches the edge, so the two halves of a split button meet it exactly.
        using var path = RoundedRect(new RectangleF(r.X, r.Y, r.Width - (right ? 0.5f : 0f), r.Height - 0.5f), radius, left, right);
        using var brush = new SolidBrush(color);
        g.FillPath(brush, path);
        g.SmoothingMode = old;
    }

    // ---- window frame ---------------------------------------------------------------------------

    const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20, DWMWA_WINDOW_CORNER_PREFERENCE = 33, DWMWA_SYSTEMBACKDROP_TYPE = 38,
              DWMWA_CAPTION_COLOR = 35, DWMWA_TEXT_COLOR = 36;
    const int DWMWCP_ROUND = 2, DWMSBT_MAINWINDOW = 2;

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    static void SetDwm(IntPtr hwnd, int attr, int value)
    {
        try { DwmSetWindowAttribute(hwnd, attr, ref value, sizeof(int)); } catch (Exception) { }
    }

    /// <summary>Explorer's tab strip: the Mica base colour (#202020 dark, #F3F3F3 light), even with accent title bars on.</summary>
    public static Color TitleBar => Dark ? Color.FromArgb(0x20, 0x20, 0x20) : Color.FromArgb(0xF3, 0xF3, 0xF3);

    /// <summary>
    /// The frame like File Explorer's: Explorer draws its own title area (the tab strip) in the Mica base colour,
    /// so it never takes the accent colour; a standard caption is given that colour (and Mica behind it).
    /// </summary>
    public static void ApplyFrame(Form form)
    {
        SetDwm(form.Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, Dark ? 1 : 0);
        SetDwm(form.Handle, DWMWA_SYSTEMBACKDROP_TYPE, DWMSBT_MAINWINDOW);
        SetDwm(form.Handle, DWMWA_CAPTION_COLOR, ColorTranslator.ToWin32(TitleBar));
        SetDwm(form.Handle, DWMWA_TEXT_COLOR, ColorTranslator.ToWin32(Text));
    }

    /// <summary>A borderless popup with Windows 11's rounded corners, border and shadow.</summary>
    public static void ApplyPopupFrame(Form form)
    {
        SetDwm(form.Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, Dark ? 1 : 0);
        SetDwm(form.Handle, DWMWA_WINDOW_CORNER_PREFERENCE, DWMWCP_ROUND);
    }

    // ---- menus --------------------------------------------------------------------------------

    static readonly HashSet<ToolStripDropDown> s_styled = [];

    /// <summary>
    /// Gives a drop-down (and, as they open, its submenus) Explorer's flyout look: rounded corners (OverlayCornerRadius),
    /// roomy rows, 14px text. Safe to call repeatedly; menus built while opening are styled as they open.
    /// </summary>
    public static void StyleDropDown(ToolStripDropDown dd)
    {
        if (!s_styled.Add(dd)) return;
        dd.Disposed += (_, _) => s_styled.Remove(dd);
        dd.HandleCreated += (_, _) => SetDwm(dd.Handle, DWMWA_WINDOW_CORNER_PREFERENCE, DWMWCP_ROUND);
        if (dd.IsHandleCreated) SetDwm(dd.Handle, DWMWA_WINDOW_CORNER_PREFERENCE, DWMWCP_ROUND);
        dd.Opening += (_, _) => PrepareItems(dd);
    }

    static Font? s_menuFont;

    static void PrepareItems(ToolStripDropDown dd)
    {
        int dpi = dd.DeviceDpi > 0 ? dd.DeviceDpi : 96;
        int S(int v) => v * dpi / 96;
        s_menuFont ??= UiFont(10.5f);
        // One layout pass for the whole menu: padding each row separately re-lays it out per row (seconds for 1000 rows).
        dd.SuspendLayout();
        try
        {
            if (!ReferenceEquals(dd.Font, s_menuFont)) dd.Font = s_menuFont;
            dd.Padding = new Padding(S(4), S(4), S(4), S(4));
            var row = new Padding(S(4), S(6), S(4), S(6));
            var sep = new Padding(0, S(2), 0, S(2));
            foreach (ToolStripItem item in dd.Items)
            {
                if (item is ToolStripSeparator) { if (item.Margin != sep) item.Margin = sep; continue; }
                if (item.Padding != row) item.Padding = row;
                if (item is ToolStripDropDownItem { HasDropDownItems: true } sub) StyleDropDown(sub.DropDown);
            }
        }
        finally { dd.ResumeLayout(); }
    }

    /// <summary>Styles every drop-down reachable from <paramref name="items"/> (menus that already exist).</summary>
    public static void StyleDropDowns(ToolStripItemCollection items)
    {
        foreach (ToolStripItem item in items)
        {
            if (item is not ToolStripDropDownItem ddi) continue;
            StyleDropDown(ddi.DropDown);
            StyleDropDowns(ddi.DropDownItems);
        }
    }
}

/// <summary>Which Explorer surface a ToolStrip is (the renderer lays out and paints its items accordingly).</summary>
internal enum ExplorerBarKind { Plain, Command, Navigation, Status }

/// <summary>A ToolStrip that knows which Explorer surface it is.</summary>
internal sealed class ExplorerToolStrip : ToolStrip
{
    public ExplorerToolStrip(ExplorerBarKind kind)
    {
        Kind = kind;
        GripStyle = ToolStripGripStyle.Hidden;
        RenderMode = ToolStripRenderMode.ManagerRenderMode;
        ShowItemToolTips = true;
        LayoutStyle = ToolStripLayoutStyle.HorizontalStackWithOverflow;
        if (kind != ExplorerBarKind.Command) return;
        OverflowButton.ToolTipText = "See more";
        OverflowButton.DropDown.Opening += (_, e) =>
        {
            e.Cancel = true;
            if (Environment.TickCount64 - _moreClosed > 100) BeginInvoke(ShowMore);
        };
    }

    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public ExplorerBarKind Kind { get; }

    /// <summary>
    /// The button that stays on the bar however narrow it is, never in its "…" menu: where there isn't room for every
    /// button, it shows its icon without its name.
    /// </summary>
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public ToolStripItem? AlwaysShown
    {
        get => _alwaysShown;
        set
        {
            _alwaysShown = value;
            if (value is not null) value.Overflow = ToolStripItemOverflow.Never;
        }
    }

    ToolStripItem? _alwaysShown;
    int _withName, _iconAlone; // its two widths (LayoutExplorerItems)

    protected override void OnLayout(LayoutEventArgs e)
    {
        if (_alwaysShown is { } button && _withName > 0)
        {
            int others = Items.Cast<ToolStripItem>().Where(i => i.Available && i != button).Sum(i => i.Width + i.Margin.Horizontal);
            bool named = others + _withName + button.Margin.Horizontal <= DisplayRectangle.Width;
            button.DisplayStyle = named ? ToolStripItemDisplayStyle.ImageAndText : ToolStripItemDisplayStyle.Image;
            button.Width = named ? _withName : _iconAlone;
        }
        base.OnLayout(e);
    }

    // ---- no tooltip over a button's menu ----
    // WinForms keeps a button's tooltip showing when a click opens the button's menu, and shows one after the click if
    // the pointer arrived just before it (the hover started then). Either way it lands on the menu's first item. So
    // while a menu of this bar is open its tooltips are off.

    bool _tipsOff;      // off for an open menu (switched on again only by us)
    bool _offOnRelease; // ...but still on until the click that opened the menu is over (see TipsOff)
    bool _buttonDown;   // a mouse button went down on the bar and hasn't come up yet
    int _otherMenus;    // menus shown for this bar's buttons by others (WhileMenuShows)

    protected override void OnItemAdded(ToolStripItemEventArgs e)
    {
        base.OnItemAdded(e);
        if (e.Item is ToolStripDropDownItem d) { d.DropDownOpened += MenuOpened; d.DropDownClosed += MenuClosed; }
    }

    protected override void OnItemRemoved(ToolStripItemEventArgs e)
    {
        base.OnItemRemoved(e);
        if (e.Item is ToolStripDropDownItem d) { d.DropDownOpened -= MenuOpened; d.DropDownClosed -= MenuClosed; }
    }

    /// <summary>For a menu that isn't a WinForms drop-down (Explorer's own New menu): no tooltips while it shows.</summary>
    public void WhileMenuShows(Action show)
    {
        _otherMenus++;
        TipsOff(waitForRelease: false); // not a drop-down of the bar: the bar's mouse leave doesn't close it
        try { show(); }
        finally
        {
            _otherMenus--;
            if (!MenuShowing) TipsOn();
        }
    }

    bool MenuShowing => _otherMenus > 0 || Items.OfType<ToolStripDropDownItem>().Append(OverflowButton).Any(d => d.HasDropDown && d.DropDown.Visible);

    void MenuOpened(object? sender, EventArgs e)
    {
        TipsOff(waitForRelease: true);
        if (sender is ToolStripDropDownItem { DropDown: { } menu })
        {
            menu.Closed -= MenuClosedBy; // once per menu
            menu.Closed += MenuClosedBy;
        }
    }

    void MenuClosed(object? sender, EventArgs e)
    {
        if (!MenuShowing) TipsOn(); // another of the bar's menus may have opened as this one closed
    }

    // Esc on one of the bar's menus: WinForms closes it but, when the mouse opened it (the bar hasn't the keyboard),
    // leaves the bar in menu mode with the menu's button selected (ToolStripDropDown.SelectPreviousToolStrip), and every key
    // goes on to the bar: F4 opened the menu again instead of going to the address bar. The bar's own Esc ends that and
    // gives the keyboard back to where it was, so it is sent once the menu has gone. Left and Right, which go on to the
    // next menu, leave one open. Only for Esc itself (down while its message closes the menu): for Alt and F10, which also
    // close a menu "by the keyboard", WinForms does it.
    void MenuClosedBy(object? sender, ToolStripDropDownClosedEventArgs e)
    {
        // A command chosen from a menu that the keyboard opened: the keyboard goes back first, as the command may need it.
        // (AppFocusChange is what the button's own menu gives when the command was in a menu that opened from it.)
        if (e.CloseReason is ToolStripDropDownCloseReason.ItemClicked or ToolStripDropDownCloseReason.AppFocusChange) { GiveKeyboardBack(); return; }
        if (Focused) return; // Esc on a menu that the keyboard opened: back to its button, as in Windows' own menus
        if (e.CloseReason != ToolStripDropDownCloseReason.Keyboard || !Interop.Native.IsKeyDown(Keys.Escape)
            || sender is not ToolStripDropDown { OwnerItem: { } item }) return;
        BeginInvoke(() =>
        {
            if (!IsDisposed && !MenuShowing && item.Selected && item.Owner == this) ProcessDialogKey(Keys.Escape);
        });
    }

    // ---- the "…" menu ----
    // WinForms' own puts the buttons themselves in a box, half of it empty and the icons without a name. This is a menu
    // as File Explorer's "See more": the commands the bar has no room for, by name and in the bar's order.

    /// <summary>Whether the "…" menu is open: its button is drawn pressed.</summary>
    public bool MoreOpen { get; private set; }

    long _moreClosed; // when a click closed it: one on its own button would open it again, being the same click

    void ShowMore()
    {
        if (MoreOpen || IsDisposed) return;
        bool keyboard = GiveKeyboardBack();
        var menu = new ContextMenuStrip { ImageScalingSize = ImageScalingSize, ShowImageMargin = true };
        var lent = new List<ToolStripMenuItem>(); // the rows with a button's own menu under them
        foreach (ToolStripItem item in Items)
        {
            if (!item.Available || item.Placement != ToolStripItemPlacement.Overflow) continue;
            if (item is ToolStripSeparator)
            {
                if (menu.Items.Count > 0 && menu.Items[^1] is not ToolStripSeparator) menu.Items.Add(new ToolStripSeparator());
                continue;
            }
            var (tip, keys) = Core.CommandBarRules.MenuRow(item.ToolTipText);
            string name = item is ExplorerSplitPart ? tip // the button beside it says what the × clears
                        : item.AccessibleName ?? (string.IsNullOrEmpty(item.Text) ? tip : item.Text);
            if (item is not ExplorerDropDownButton)
                menu.Items.Add(new ToolStripMenuItem(name.Replace("&", "&&"), item.Image, (_, _) => Click(item))
                {
                    Enabled = item.Enabled,
                    Checked = item is ToolStripButton { Checked: true } || item.Tag is true,
                    ShortcutKeyDisplayString = keys,
                });
            if (item is not IBarMenu button) continue;
            var row = new ToolStripMenuItem(button.MenuName ?? name.Replace("&", "&&"), button.MenuName is null ? item.Image : null) { Enabled = item.Enabled, DropDown = button.DropDown };
            row.DropDownOpening += (_, _) => button.FillMenu();
            menu.Items.Add(row);
            lent.Add(row);
        }
        if (menu.Items.Count > 0 && menu.Items[^1] is ToolStripSeparator last) menu.Items.Remove(last);
        if (menu.Items.Count == 0) { menu.Dispose(); return; }
        menu.ShowCheckMargin = menu.Items.OfType<ToolStripMenuItem>().Any(row => row.Checked);
        ExplorerTheme.StyleDropDown(menu);
        menu.Closing += (_, e) => { if (e.CloseReason == ToolStripDropDownCloseReason.AppClicked) _moreClosed = Environment.TickCount64; };
        menu.Closed += (_, _) =>
        {
            foreach (var row in lent) row.DropDown = null!; // the button's own again: not disposed of with the row
            SetMoreOpen(false);
            if (!MenuShowing) TipsOn();
            menu.BeginInvoke(menu.Dispose); // once the command chosen has run
        };
        SetMoreOpen(true);
        TipsOff(waitForRelease: true);
        menu.Show(this, new Point(OverflowButton.Bounds.Right, OverflowButton.Bounds.Bottom), ToolStripDropDownDirection.BelowLeft);
        if (keyboard) menu.Items[0].Select();

        static void Click(ToolStripItem item)
        {
            if (item is ToolStripSplitButton split) split.PerformButtonClick();
            else item.PerformClick();
        }
    }

    void SetMoreOpen(bool open)
    {
        MoreOpen = open;
        _otherMenus += open ? 1 : -1;
        OverflowButton.Invalidate();
    }

    // ---- from the keyboard ----
    // F10, or Alt by itself, moves the keyboard here (MenuKey). WinForms then goes along the bar with the arrows, Home, End
    // and Tab, opens a menu with Enter or Down, and gives the keyboard back on Esc. A command, though, it runs with the
    // keyboard still here (a rename in the folder needs it there), and after one from a menu it leaves it here for good.

    /// <summary>
    /// The keyboard goes back to this window (it had it before), which WinForms can't do: it is one of Windows' own (the
    /// folder view), or a box that went away as it was left (an address being typed).
    /// </summary>
    public event Action<IntPtr>? KeyboardBack;

    IntPtr _keyboardFrom; // the window that had the keyboard before it came here

    /// <summary>The keyboard goes to the bar's first button, or back to where it was when it is here already.</summary>
    public void SwitchKeyboard()
    {
        if (!GiveKeyboardBack()) Focus();
    }

    /// <summary>The keyboard goes back to where it was before it came here; false when it isn't here.</summary>
    public bool GiveKeyboardBack()
    {
        if (!Focused) return false;
        base.ProcessDialogKey(Keys.Escape);
        IntPtr now = GetFocus();
        if (now == IntPtr.Zero || now == Handle || !IsWindowVisible(now)) KeyboardBack?.Invoke(_keyboardFrom);
        return true;
    }

    protected override bool ProcessDialogKey(Keys keyData)
    {
        if (!Focused) return base.ProcessDialogKey(keyData);
        var item = SelectedItem;
        switch (keyData)
        {
            case Keys.Escape:
                return GiveKeyboardBack();
            case Keys.Enter or Keys.Space or Keys.Down or Keys.Up when item == OverflowButton:
                ShowMore();
                return true;
            case Keys.Enter or Keys.Space when item is ToolStripButton or ToolStripSplitButton:
                GiveKeyboardBack();
                if (item is ToolStripSplitButton { Enabled: true } split) split.PerformButtonClick();
                else item.PerformClick();
                return true;
            case Keys.Up or Keys.Down when item is not ToolStripDropDownItem:
                return true; // no menu to open; the window would move the keyboard on to its next field
        }
        return base.ProcessDialogKey(keyData);
    }

    ToolStripItem? SelectedItem => Items.Cast<ToolStripItem>().Append(OverflowButton).FirstOrDefault(i => i.Selected);

    // The keyboard is always on one of the buttons (coming back from another window too, which lets go of the one it was
    // on), and the outline round it comes and goes with the keyboard.
    protected override void OnGotFocus(EventArgs e)
    {
        base.OnGotFocus(e);
        if (SelectedItem is null) GetNextItem(null, ArrowDirection.Right)?.Select();
        Invalidate();
    }

    protected override void OnLostFocus(EventArgs e)
    {
        base.OnLostFocus(e);
        Invalidate();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetFocus();
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);

    void TipsOff(bool waitForRelease)
    {
        if (_tipsOff) return;
        _tipsOff = true;
        // The showing tooltip is closed by a mouse leave (StripToolTips.Close), and while the click that opened a menu is
        // still going on, a leave makes the bar take the button's release for a click elsewhere, which closes the menu.
        // So then it waits for the release; the tooltips stay on until then, so the leave also stops a hover under way.
        if (waitForRelease && _buttonDown) _offOnRelease = true;
        else SwitchOff();
    }

    void SwitchOff()
    {
        // Closed first: once ShowItemToolTips is off WinForms no longer closes the one showing. A tooltip from hovering
        // can only be showing with the pointer on the bar.
        if (IsHandleCreated && ClientRectangle.Contains(PointToClient(MousePosition))) StripToolTips.Close(this);
        ShowItemToolTips = false;
    }

    void TipsOn()
    {
        if (!_tipsOff) return;
        _tipsOff = _offOnRelease = false;
        ShowItemToolTips = true;
    }

    protected override void OnMouseDown(MouseEventArgs mea)
    {
        GiveKeyboardBack(); // the mouse takes over, and works as when the keyboard never came here
        _buttonDown = true;
        base.OnMouseDown(mea);
    }

    protected override void OnMouseUp(MouseEventArgs mea)
    {
        base.OnMouseUp(mea);
        Released();
    }

    void Released()
    {
        _buttonDown = false;
        if (!_offOnRelease) return;
        _offOnRelease = false;
        // Once the release has been handled.
        BeginInvoke(() => { if (_tipsOff && !IsDisposed) SwitchOff(); });
    }

    // Not relying on DropDownClosed alone: if it never came for a menu, the pointer coming back to the bar with no menu
    // open switches the tooltips on again, so they are never off for good.
    protected override void OnMouseEnter(EventArgs e)
    {
        if (_tipsOff && !MenuShowing) TipsOn();
        base.OnMouseEnter(e);
    }

    protected override void OnMouseMove(MouseEventArgs mea)
    {
        if (_buttonDown && mea.Button == MouseButtons.None) Released(); // released where the bar didn't see it (in a menu)
        if (_tipsOff && !MenuShowing) TipsOn();
        base.OnMouseMove(mea);
    }

    /// <summary>Space between the buttons belongs to the window's title area (it drags the window), not to the bar.</summary>
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool PassEmptySpaceToWindow { get; set; }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x7 /* WM_SETFOCUS */) _keyboardFrom = m.WParam;
        if (PassEmptySpaceToWindow && m.Msg == 0x84 /* WM_NCHITTEST */)
        {
            var p = PointToClient(new Point(unchecked((short)(long)m.LParam), unchecked((short)((long)m.LParam >> 16))));
            if (GetItemAt(p) == null) { m.Result = -1; /* HTTRANSPARENT */ return; }
        }
        base.WndProc(ref m);
    }

    /// <summary>Draw the 1px divider along the bottom (command bar).</summary>
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool BottomDivider { get; set; }

    /// <summary>
    /// Explorer's AppBarButton layout (measured): icon-only buttons 40 wide; with a label: 12 | icon 16 | 8 | text | 8,
    /// plus 16 for a drop-down chevron. Height 43 (command bar) or 32 (navigation buttons).
    /// </summary>
    public void LayoutExplorerItems(Font labelFont)
    {
        int S(int v) => LogicalToDeviceUnits(v);
        int height = Kind == ExplorerBarKind.Command ? S(43) : Kind == ExplorerBarKind.Status ? S(25) : S(32);
        OverflowButton.Padding = new Padding(S(12), 0, S(12), 0); // with WinForms' own 16: as wide as an icon-only button
        foreach (ToolStripItem item in Items)
        {
            item.AutoSize = false;
            if (item is ToolStripSeparator)
            {
                item.Size = new Size(S(2), height);
                item.Margin = Padding.Empty;
                continue;
            }
            item.Font = labelFont;
            bool iconOnly = item.DisplayStyle == ToolStripItemDisplayStyle.Image && item != _alwaysShown || string.IsNullOrEmpty(item.Text);
            int width;
            if (Kind == ExplorerBarKind.Navigation || Kind == ExplorerBarKind.Status) width = height;
            else if (item is ExplorerSplitPart) width = S(32);
            else if (iconOnly) width = S(40) + (item is ToolStripSplitButton sb ? sb.DropDownButtonWidth : 0); // the gear's arrow
            else
            {
                int text = TextRenderer.MeasureText(item.Text, labelFont, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
                width = S(12) + S(16) + S(8) + text + S(8) + (ExplorerRenderer.HasChevron(item) ? S(16) : 0);
            }
            if (item == _alwaysShown) (_withName, _iconAlone) = (width, S(40));
            item.Size = new Size(width, height);
            // The two halves of a split button touch (ExplorerSplitPart draws the gap between them).
            if (Kind == ExplorerBarKind.Command)
                item.Margin = new Padding(item is ExplorerSplitPart ? 0 : S(4), 0, NextIsPart(item) ? 0 : S(4), 0);
        }
    }

    bool NextIsPart(ToolStripItem item)
    {
        int i = Items.IndexOf(item);
        return i >= 0 && i + 1 < Items.Count && Items[i + 1] is ExplorerSplitPart { Available: true };
    }
}

/// <summary>A command bar button with a menu of its own, which the bar's "…" menu shows while the button is in there.</summary>
internal interface IBarMenu
{
    ToolStripDropDown DropDown { get; }

    /// <summary>What the "…" menu calls the button's menu; null: as the button, which does nothing else.</summary>
    string? MenuName { get; }

    /// <summary>Fills the menu as the button does when it opens it (DropDownOpening).</summary>
    void FillMenu();
}

/// <summary>A command bar button that opens a menu.</summary>
internal sealed class ExplorerDropDownButton(string text) : ToolStripDropDownButton(text), IBarMenu
{
    public string? MenuName => null;
    public void FillMenu() => OnDropDownShow(EventArgs.Empty);
}

/// <summary>A command bar button that does something, with an arrow that opens a menu.</summary>
internal sealed class ExplorerSplitButton(string? text, string menuName) : ToolStripSplitButton(text), IBarMenu
{
    public string? MenuName => menuName;
    public void FillMenu() => OnDropDownShow(EventArgs.Empty);
}

/// <summary>
/// The second half of a split button made of two items, joined to the item just before it on the bar: like Windows'
/// split buttons, one shape with a thin gap between the halves, each with its own click, tooltip and accessible name.
/// It shows only while there is something on for it to clear (Search options' kind of file, say), so the pair is
/// filled like a button that is on.
/// </summary>
internal sealed class ExplorerSplitPart : ToolStripButton
{
    /// <summary>Whether this half shows joined to the item before it: both on the bar itself, not in its overflow.</summary>
    public bool Joined => Available && Placement == ToolStripItemPlacement.Main && Owner is { } o
                          && o.Items.IndexOf(this) is var i && i > 0 && o.Items[i - 1].Placement == ToolStripItemPlacement.Main;

    /// <summary>The second half joined to <paramref name="item"/>, or null when it has none showing.</summary>
    public static ExplorerSplitPart? Of(ToolStripItem item)
    {
        if (item.Owner is not { } o) return null;
        int i = o.Items.IndexOf(item);
        return i >= 0 && i + 1 < o.Items.Count && o.Items[i + 1] is ExplorerSplitPart { Joined: true } part ? part : null;
    }
}

/// <summary>Draws ToolStrips (command bar, navigation buttons, status bar) and menus like Windows 11 File Explorer.</summary>
internal sealed class ExplorerRenderer : ToolStripRenderer
{
    static int S(ToolStripItem item, int v) => v * (BarOf(item)?.DeviceDpi ?? 96) / 96;

    /// <summary>The bar or menu an item belongs to; a bar's overflow button has no owner, only a parent.</summary>
    static ToolStrip? BarOf(ToolStripItem item) => item.Owner ?? item.GetCurrentParent();

    static ExplorerBarKind KindOf(ToolStripItem item) => BarOf(item) is ExplorerToolStrip ets ? ets.Kind : ExplorerBarKind.Plain;

    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ToolStripItem, System.Runtime.CompilerServices.StrongBox<float>> s_glow = new();

    /// <summary>An accent glow over a button, from 0 (none) to 1, to draw the eye to it (see MainForm.Hints.cs).</summary>
    public static void SetGlow(ToolStripItem item, float amount)
    {
        if (amount <= 0)
        {
            if (!s_glow.Remove(item)) return;
        }
        else s_glow.GetOrCreateValue(item).Value = Math.Min(1f, amount);
        item.Invalidate();
    }

    static void DrawGlow(Graphics g, ToolStripItem item, Rectangle r)
    {
        if (!s_glow.TryGetValue(item, out var glow) || item.Pressed || item.Selected) return;
        var accent = ExplorerTheme.Accent;
        ExplorerTheme.FillRounded(g, r, S(item, 4), Color.FromArgb((int)(glow.Value * 70), accent));
        DrawOutline(g, item, r, Color.FromArgb((int)(glow.Value * 255), accent));
    }

    static void DrawOutline(Graphics g, ToolStripItem item, Rectangle r, Color color)
    {
        var old = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float w = Math.Max(1f, S(item, 2) * 0.75f);
        using var path = ExplorerTheme.RoundedRect(new RectangleF(r.X + w / 2, r.Y + w / 2, r.Width - w - 0.5f, r.Height - w - 0.5f), S(item, 4));
        using var pen = new Pen(color, w);
        g.DrawPath(pen, path);
        g.SmoothingMode = old;
    }

    /// <summary>The button the keyboard is on is outlined, as in Windows 11: one the pointer is on is only filled.</summary>
    static void DrawKeyboardOutline(Graphics g, ToolStripItem item, Rectangle r)
    {
        if (item.Selected && !item.Pressed && BarOf(item) is ExplorerToolStrip { Focused: true }) DrawOutline(g, item, r, ExplorerTheme.Text);
    }

    public static bool HasChevron(ToolStripItem item) => item switch
    {
        ToolStripSplitButton => true,
        ToolStripDropDownButton dd => dd.ShowDropDownArrow,
        _ => false,
    };

    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
    {
        var color = e.ToolStrip is ToolStripDropDown ? ExplorerTheme.MenuBack : e.ToolStrip.BackColor;
        using var b = new SolidBrush(color);
        e.Graphics.FillRectangle(b, e.AffectedBounds);
    }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        var ts = e.ToolStrip;
        if (ts is ToolStripDropDown)
        {
            // Windows 11 rounds the window and draws its own border; on Windows 10 draw a thin one.
            if (Environment.OSVersion.Version.Build >= 22000) return;
            using var p = new Pen(ExplorerTheme.MenuBorder);
            e.Graphics.DrawRectangle(p, 0, 0, ts.Width - 1, ts.Height - 1);
            return;
        }
        if (ts is ExplorerToolStrip { BottomDivider: true })
        {
            using var p = new Pen(ExplorerTheme.Divider);
            e.Graphics.DrawLine(p, 0, ts.Height - 1, ts.Width, ts.Height - 1);
        }
    }

    protected override void OnRenderStatusStripSizingGrip(ToolStripRenderEventArgs e) { }

    /// <summary>The visible button shape: command bar buttons sit 4px inside their 43px slot; others fill it.</summary>
    static Rectangle BackRect(ToolStripItem item)
    {
        var r = new Rectangle(Point.Empty, item.Size);
        if (KindOf(item) == ExplorerBarKind.Command) r.Inflate(0, -S(item, 4));
        return r;
    }

    static void DrawItemBack(Graphics g, ToolStripItem item, bool isChecked)
    {
        // A split button made of two items: one shape, filled while it shows, each half lit on its own when hovered.
        bool second = item is ExplorerSplitPart { Joined: true }, first = !second && ExplorerSplitPart.Of(item) != null;
        Color? c = item.Pressed ? ExplorerTheme.Pressed
                 : item.Selected && item.Enabled ? ExplorerTheme.Hover
                 : isChecked || first || second ? ExplorerTheme.Checked : null;
        if (c is null) return;
        var r = BackRect(item);
        if (second)
        {
            int gap = Math.Max(1, S(item, 1));
            r = Rectangle.FromLTRB(r.Left + gap, r.Top, r.Right, r.Bottom);
        }
        ExplorerTheme.FillRounded(g, r, S(item, 4), c.Value, left: !second, right: !first);
        DrawKeyboardOutline(g, item, r);
    }

    protected override void OnRenderButtonBackground(ToolStripItemRenderEventArgs e)
        => DrawItemBack(e.Graphics, e.Item, e.Item is ToolStripButton { Checked: true });

    protected override void OnRenderDropDownButtonBackground(ToolStripItemRenderEventArgs e)
        => DrawItemBack(e.Graphics, e.Item, false);

    /// <summary>"…" at the end of a bar too narrow for all its buttons: WinForms leaves all of it to the renderer.</summary>
    protected override void OnRenderOverflowButtonBackground(ToolStripItemRenderEventArgs e)
    {
        DrawItemBack(e.Graphics, e.Item, BarOf(e.Item) is ExplorerToolStrip { MoreOpen: true });
        ExplorerTheme.DrawGlyph(e.Graphics, ExplorerTheme.GMore, new Rectangle(Point.Empty, e.Item.Size), S(e.Item, 16), ExplorerTheme.Text);
    }

    protected override void OnRenderSplitButtonBackground(ToolStripItemRenderEventArgs e)
    {
        var sb = (ToolStripSplitButton)e.Item;
        bool on = sb.Tag is true; // a split button used as a toggle sets Tag = true while on
        Color? c = sb.Pressed || sb.ButtonPressed || sb.DropDownButtonPressed ? ExplorerTheme.Pressed
                 : sb.Selected && sb.Enabled ? ExplorerTheme.Hover
                 : on ? ExplorerTheme.Checked : null;
        var r = BackRect(sb);
        if (c is not null) ExplorerTheme.FillRounded(e.Graphics, r, S(sb, 4), c.Value);
        DrawGlow(e.Graphics, sb, r);
        DrawKeyboardOutline(e.Graphics, sb, r);
        if (sb.Selected && sb.Enabled)
        {
            var arrow = sb.DropDownButtonBounds;
            using var p = new SolidBrush(ExplorerTheme.Separator);
            e.Graphics.FillRectangle(p, arrow.Left, r.Top + S(sb, 6), Math.Max(1, S(sb, 1)), r.Height - S(sb, 12));
        }
        DrawChevron(e.Graphics, sb.DropDownButtonBounds, sb, down: true);
    }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        var item = e.Item;
        if (item.Owner is not ToolStripDropDown)
        {
            DrawItemBack(e.Graphics, item, false);
            return;
        }
        if (!item.Selected || !item.Enabled) return;
        var r = new Rectangle(S(item, 2), 0, item.Width - S(item, 4), item.Height);
        ExplorerTheme.FillRounded(e.Graphics, r, S(item, 4), ExplorerTheme.MenuHover);
    }

    protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        var item = e.Item;
        using var b = new SolidBrush(e.Item.Owner is ToolStripDropDown ? ExplorerTheme.Divider : ExplorerTheme.Separator);
        int t = Math.Max(1, S(item, 1));
        if (e.Vertical)
        {
            int h = Math.Min(item.Height, S(item, 32));
            e.Graphics.FillRectangle(b, (item.Width - t) / 2, (item.Height - h) / 2, t, h);
        }
        else e.Graphics.FillRectangle(b, S(item, 4), item.Height / 2, item.Width - S(item, 8), t);
    }

    // ---- item contents: Explorer's own layout for ExplorerToolStrip items ----------------------

    static bool OwnLayout(ToolStripItem item) => KindOf(item) is ExplorerBarKind.Command or ExplorerBarKind.Navigation or ExplorerBarKind.Status
                                                 && item.Owner is not ToolStripDropDown;

    static Rectangle IconRect(ToolStripItem item)
    {
        int px = S(item, 16);
        bool iconOnly = item.DisplayStyle == ToolStripItemDisplayStyle.Image || string.IsNullOrEmpty(item.Text);
        int x = iconOnly || KindOf(item) != ExplorerBarKind.Command ? (item.Width - (item is ToolStripSplitButton sb ? sb.DropDownButtonWidth : 0) - px) / 2 : S(item, 12);
        return new Rectangle(x, (item.Height - px) / 2, px, px);
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        var item = e.Item;
        bool shortcut = item is ToolStripMenuItem mi && e.Text != mi.Text;
        var color = !item.Enabled ? ExplorerTheme.DisabledText : shortcut ? ExplorerTheme.SecondaryText
                  : item is ToolStripLabel { IsLink: true } ? e.TextColor : ExplorerTheme.Text;
        if (!OwnLayout(item) || KindOf(item) == ExplorerBarKind.Status && item is ToolStripStatusLabel)
        {
            e.TextColor = color;
            if (item.Owner is ToolStripDropDown) // centre menu text on the row (the padding otherwise lifts it above the icon)
                e.TextRectangle = new Rectangle(e.TextRectangle.X, 0, e.TextRectangle.Width, item.Height);
            base.OnRenderItemText(e);
            return;
        }
        int x = S(item, 12 + 16 + 8);
        var r = new Rectangle(x, 0, Math.Max(0, item.Width - x), item.Height);
        TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont, r, color,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
    }

    protected override void OnRenderItemImage(ToolStripItemImageRenderEventArgs e)
    {
        if (e.Image is null) return;
        var r = OwnLayout(e.Item) ? IconRect(e.Item) : e.ImageRectangle;
        if (e.Item.Enabled)
        {
            e.Graphics.DrawImage(e.Image, r);
            return;
        }
        using var attrs = new ImageAttributes();
        attrs.SetColorMatrix(new ColorMatrix { Matrix33 = 0.4f });
        e.Graphics.DrawImage(e.Image, r, 0, 0, e.Image.Width, e.Image.Height, GraphicsUnit.Pixel, attrs);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        var r = e.ImageRectangle;
        if (r.Width <= 0) return;
        // In a menu the tick sits on the middle of its row, as the text does (a check column's box starts higher).
        if (e.Item.Owner is ToolStripDropDown) r = new Rectangle(r.X, 0, r.Width, e.Item.Height);
        ExplorerTheme.DrawGlyph(e.Graphics, ExplorerTheme.GCheck, r, S(e.Item, 12), ExplorerTheme.Text);
    }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
    {
        if (e.Item is null) { base.OnRenderArrow(e); return; }
        var r = e.ArrowRectangle;
        if (OwnLayout(e.Item) && e.Item is ToolStripDropDownButton)
            r = new Rectangle(e.Item.Width - S(e.Item, 20), 0, S(e.Item, 12), e.Item.Height);
        DrawChevron(e.Graphics, r, e.Item, down: e.Direction == ArrowDirection.Down);
    }

    static void DrawChevron(Graphics g, Rectangle r, ToolStripItem item, bool down)
    {
        var color = item.Enabled ? ExplorerTheme.SecondaryText : ExplorerTheme.DisabledText;
        ExplorerTheme.DrawGlyph(g, down ? ExplorerTheme.GChevronDown : ExplorerTheme.GChevronRight, r, S(item, 8), color);
    }
}
