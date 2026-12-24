using Anything.Core;
using Anything.Core.Phone;
using Anything.Core.Search;
using Anything.Interop;
using Anything.Explorer;

namespace Anything;

/// <summary>
/// Browsing: the real Windows Explorer view (ExplorerBrowser) merged with Rock Preview's instant search.
/// Empty search box + a folder open = Explorer; typing = instant results, inside the folders selected in the view
/// (or everywhere when none are); Thumbnails on a folder = every file under it, from the index, or from the disk when
/// the index doesn't have the folder (internally "ZAP"; see MainForm.Listing.cs).
/// </summary>
internal sealed partial class MainForm
{
    readonly ExplorerToolStrip _commands = new(ExplorerBarKind.Command) { BottomDivider = true }; // Explorer's command bar
    readonly ExplorerToolStrip _nav = new(ExplorerBarKind.Navigation); // back / forward / up / refresh
    readonly ToolStripButton _navBack = new(), _navForward = new(), _navUp = new(), _navRefresh = new();
    readonly TextBox _address = new();         // the address bar's edit mode
    BreadcrumbBar _breadcrumb = null!;
    readonly ExplorerDropDownButton _cmdNew = new("New"), _cmdSort = new("Sort"), _cmdView = new("View"),
                                    _cmdSearchOptions = new("Search options");
    readonly ExplorerSplitButton _cmdMore = new(null, "More commands"); // a gear: Settings; its arrow, the rest (Explorer's "See more")
    readonly ExplorerSplitPart _cmdClearKind = new(); // Search options' other half while a kind is chosen: every kind again
    (int Filter, int Dpi) _searchOptionsLook = (-1, 0); // what Search options' icon was drawn for
    readonly ToolStripButton _cmdCut = new(), _cmdCopy = new(), _cmdPaste = new(), _cmdRename = new(), _cmdShare = new(),
                             _cmdDelete = new(), _cmdCloseSearch = new("Close search"), _cmdPreview = new("Preview"), _cmdRShare = new("RShare");
    readonly ToolStripButton _cmdExtract = new("Extract all"); // shown for an archive, as in Explorer: Windows' own Extract all
    readonly ExplorerSplitButton _thumbsButton = new("Thumbnails", "Thumbnail options");
    readonly ToolStripMenuItem _zapThumbItem = new(), _zapListItem = new(), _zapDeepItem = new("Include subfolders"),
                               _zapEverydayItem = new("Everyday files only"), _zapEverydayChooseItem = new("Choose everyday files...");
    readonly ExplorerSplitButton _cmdEveryday = new("Everyday files", "Kinds of everyday files"); // shown with Thumbnails' files: hides code and system files; its arrow picks the kinds
    bool _keepEverydayMenu; // a kind was ticked: the menu stays open for the next
    readonly ToolStripSeparator _sepSearch = new();
    readonly SplitContainer _body = new();     // navigation pane | files + preview
    readonly Panel _navPanel = new();
    readonly List<(ToolStripItem Item, string? Svg, char Glyph)> _glyphItems = [];
    readonly DragPanel _addressGap = new() { Dock = DockStyle.Right };
    SearchField _searchField = null!;

    // Per tab (see MainForm.Tabs.cs): _browsing (a location is open in the Explorer view), _zapActive and _zapThumbs
    // ("every file in" and how it shows), _zapRoots, _zapLabel, _selScope (folders that were selected when the search
    // started) and _useSelScope (the search looks only inside them).
    static int s_lastThumbSize = 160; // the thumbnail size the Thumbnails button goes back to, in every window

    /// <summary>Windows 11 "Home" (falls back to This PC where it doesn't exist).</summary>
    const string HomeLocation = "shell:::{f874310e-b6b7-47dc-bc84-b9e6b38f5903}";
    const string ThisPcLocation = "::{20D04FE0-3AEA-1069-A2D8-08002B30309D}";

    // ---- layout ---------------------------------------------------------------------------------

    void BuildBrowseBar()
    {
        // Command bar, like Windows 11 File Explorer's: New | Cut Copy Paste Rename Share Delete | Sort View | Thumbnails |
        // Settings, whose arrow has Explorer's "See more" (...) commands.
        _commands.Dock = DockStyle.Top;
        _commands.BackColor = ExplorerTheme.Content;
        _commands.CanOverflow = true;

        // Icons are Explorer's own (the SVGs in this PC's File Explorer package); the glyph is the fallback.
        void Cmd(ToolStripItem b, string? svg, char glyph, string? text, string tip, Action? click)
        {
            _glyphItems.Add((b, svg, glyph));
            b.ToolTipText = tip;
            b.AutoToolTip = false;
            b.DisplayStyle = text is null ? ToolStripItemDisplayStyle.Image : ToolStripItemDisplayStyle.ImageAndText;
            if (text is not null) b.Text = text;
            b.ImageScaling = ToolStripItemImageScaling.None;
            if (click is not null) b.Click += (_, _) => click();
        }
        Cmd(_cmdNew, ExplorerIcons.NewItem, ExplorerTheme.GNew, "New", "Create a new item", null);
        Cmd(_cmdCut, ExplorerIcons.Cut, ExplorerTheme.GCut, null, "Cut (Ctrl+X)", () => CmdClipboard(cut: true));
        Cmd(_cmdCopy, ExplorerIcons.Copy, ExplorerTheme.GCopy, null, "Copy (Ctrl+C)", () => CmdClipboard(cut: false));
        Cmd(_cmdPaste, ExplorerIcons.Paste, ExplorerTheme.GPaste, null, "Paste (Ctrl+V)", CmdPaste);
        Cmd(_cmdRename, ExplorerIcons.Rename, ExplorerTheme.GRename, null, "Rename (F2)", CmdRename);
        Cmd(_cmdShare, ExplorerIcons.Share, ExplorerTheme.GShare, null, "Share", CmdShare);
        Cmd(_cmdDelete, ExplorerIcons.Delete, ExplorerTheme.GDelete, null, "Delete (Del)", CmdDelete);
        Cmd(_cmdSort, ExplorerIcons.Sort, ExplorerTheme.GSort, "Sort", "Sort the items", null);
        Cmd(_cmdView, ExplorerIcons.View, ExplorerTheme.GView, "View", "Change the view", null);
        Cmd(_cmdExtract, ExplorerIcons.ExtractAll, ExplorerTheme.GFolder, "Extract all", "Extract all the files in this archive", CmdExtractAll);
        _cmdExtract.Available = false; // until an archive is selected or open (UpdateCommandStates)
        Cmd(_cmdSearchOptions, ExplorerIcons.SearchOptions, ExplorerTheme.GFilter, "Search options", "Where and how to search", null);
        Cmd(_cmdCloseSearch, ExplorerIcons.CloseSearch, ExplorerTheme.GClose, "Close search", "Close search (Esc)", CloseSearch);
        Cmd(_thumbsButton, ExplorerIcons.IconsSmall, ExplorerTheme.GGrid, "Thumbnails", "", null);
        Cmd(_cmdEveryday, ExplorerIcons.AddressGallery, ExplorerTheme.GPhoto, "Everyday files", "", null);
        Cmd(_cmdMore, null, ExplorerTheme.GSettings, null, "Settings (Ctrl+,). More commands under the arrow", null);
        Cmd(_cmdPreview, ExplorerIcons.DetailsPane, ExplorerTheme.GPane, "Preview", "Show or hide the preview pane (Alt+P)", TogglePreview);
        Cmd(_cmdRShare, null, '\uE8EA', "RShare", "RShare: send files to your phone, or get files from it", OpenRShare);
        _cmdPreview.Alignment = _cmdRShare.Alignment = ToolStripItemAlignment.Right;
        _commands.AlwaysShown = _cmdRShare; // in a narrow window, half a screen wide, it was hidden in the "…" menu
        _cmdMore.AccessibleName = "Settings";
        _cmdMore.ButtonClick += (_, _) => _app.ShowSettings(this);

        // "New": Explorer's own New menu (Folder, Shortcut, Text Document...) for the open folder. It opens under the button,
        // so the button stays on the bar.
        _cmdNew.Overflow = ToolStripItemOverflow.Never;
        _cmdNew.DropDownItems.Add(new ToolStripMenuItem("(new)"));
        _cmdNew.DropDown.Opening += (_, e) => { e.Cancel = true; BeginInvoke(ShowNewMenu); };

        _cmdSort.DropDownOpening += (_, _) => BuildSortMenu();
        _cmdView.DropDownOpening += (_, _) => BuildViewMenu();
        _cmdSearchOptions.DropDownOpening += (_, _) => BuildSearchOptionsMenu();
        _cmdSort.DropDownItems.Add(new ToolStripMenuItem("(sort)")); // placeholders so the arrow shows
        _cmdView.DropDownItems.Add(new ToolStripMenuItem("(view)"));
        _cmdSearchOptions.DropDownItems.Add(new ToolStripMenuItem("(search)"));

        // While a kind of file is chosen, Search options shows it ("Video") and becomes a split button: its × goes back
        // to every kind (see SyncSearchOptionsButton). Its icon is drawn in ApplyChromeMetrics.
        _cmdClearKind.DisplayStyle = ToolStripItemDisplayStyle.Image;
        _cmdClearKind.ImageScaling = ToolStripItemImageScaling.None;
        _cmdClearKind.AutoToolTip = false;
        _cmdClearKind.AccessibleName = "Clear kind";
        _cmdClearKind.Available = false;
        _cmdClearKind.Click += (_, _) => SetFilter(0);

        // Thumbnails: whatever is on screen as thumbnails (see ToggleThumbnails); again = back. The arrow offers
        // every file under the folder as thumbnails or as a list, and whether subfolders count.
        void WarmThumbnails(object? sender, EventArgs e)
        {
            _thumbsButton.MouseEnter -= WarmThumbnails;
            ThumbHost.Warm();
        }
        _thumbsButton.MouseEnter += WarmThumbnails;
        _thumbsButton.ButtonClick += (_, _) => ToggleThumbnails();
        // Everyday files: the button turns it on and off; its arrow picks which kinds of file count.
        _cmdEveryday.ButtonClick += (_, _) => ToggleEverydayFiles();
        _cmdEveryday.DropDownItems.Add(new ToolStripMenuItem("(kinds)"));
        _cmdEveryday.DropDownOpening += (_, _) => BuildEverydayMenu();
        _cmdEveryday.DropDown.Closing += (_, e) =>
        {
            if (_keepEverydayMenu && e.CloseReason == ToolStripDropDownCloseReason.ItemClicked) e.Cancel = true;
            _keepEverydayMenu = false;
        };
        _zapThumbItem.Click += (_, _) => ToggleZap(thumbs: true);
        _zapListItem.Click += (_, _) => ToggleZap(thumbs: false);
        _zapDeepItem.Click += (_, _) => ToggleZapDepth();
        _zapEverydayItem.Click += (_, _) => ToggleEverydayFiles();
        _zapEverydayChooseItem.Click += (_, _) => _app.ShowSettings(this, "Thumbnails");
        _zapListItem.ShortcutKeyDisplayString = "Ctrl+Shift+Z";
        _thumbsButton.DropDownItems.AddRange([_zapThumbItem, _zapListItem, new ToolStripSeparator(), _zapDeepItem, _zapEverydayItem, _zapEverydayChooseItem]);
        _thumbsButton.DropDownOpening += (_, _) =>
        {
            string where = _zapActive ? _zapLabel : ZapTargets() is not { Count: > 0 } roots ? "this folder"
                : roots.Count > MaxScopeFolders ? "the selected folders" : ZapLabel(roots);
            where = where.Replace("&", "&&");
            _zapThumbItem.Text = $"Every file in {where} as thumbnails";
            _zapListItem.Text = $"Every file in {where} as a list";
            _zapThumbItem.Checked = _zapActive && _zapThumbs;
            _zapListItem.Checked = _zapActive && !_zapThumbs;
            _zapDeepItem.Checked = _app.Settings.ZapIncludeSubfolders;
            _zapEverydayItem.Checked = _app.Settings.EverydayFilesOnly;
            // Not twice side by side: while the Everyday files button shows, it is the one switch. In a folder, where it
            // doesn't, these set what every file in the folder will show.
            _zapEverydayItem.Available = _zapEverydayChooseItem.Available = !_cmdEveryday.Available;
        };

        _commands.Items.AddRange([_cmdNew, new ToolStripSeparator(), _cmdCut, _cmdCopy, _cmdPaste, _cmdRename, _cmdShare, _cmdDelete,
                                  new ToolStripSeparator(), _cmdSort, _cmdView, _cmdExtract, _sepSearch, _cmdSearchOptions, _cmdClearKind, _cmdCloseSearch,
                                  new ToolStripSeparator(), _thumbsButton, _cmdEveryday, new ToolStripSeparator(), _cmdMore, _cmdPreview, _cmdRShare]);

        _commands.KeyboardBack += ReturnFocus;

        // Navigation buttons left of the address bar.
        _nav.Dock = DockStyle.Left;
        _nav.AutoSize = true;
        _nav.CanOverflow = false;
        _nav.PassEmptySpaceToWindow = true; // the gaps drag the window, like the rest of the top row
        _nav.BackColor = ExplorerTheme.Chrome;
        Cmd(_navBack, null, ExplorerTheme.GBack, null, "Back (Alt+Left)", GoBack);
        Cmd(_navForward, null, ExplorerTheme.GForward, null, "Forward (Alt+Right)", GoForward);
        Cmd(_navUp, null, ExplorerTheme.GUp, null, "Up (Alt+Up)", NavigateUp);
        Cmd(_navRefresh, null, ExplorerTheme.GRefresh, null, "Refresh (F5)", RefreshResults);
        _nav.Items.AddRange([_navBack, _navForward, _navUp, _navRefresh]);

        // Address bar: breadcrumbs; click empty space (or Ctrl+L / Alt+D / F4) to type a path. Suggestions are the
        // folders on the disk and the addresses typed before.
        AddressAutoComplete.Attach(_address, TypedAddressList);
        _address.AccessibleName = "Address";
        _address.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.Handled = e.SuppressKeyPress = true;
                string target = _address.Text;
                _breadcrumb.EndEdit();
                if (OpenAddress(target)) FocusList();
            }
            else if (e.KeyCode == Keys.Escape)
            {
                e.Handled = e.SuppressKeyPress = true;
                // One that closed the suggestion list (ProcessCmdKey, OpenHistory) ends nothing else.
                if (!_escapeForSuggestions && !AddressAutoComplete.ClosingSuggestions) CancelAddressEdit();
            }
            else if (e.KeyData == (Keys.Alt | Keys.Down))
            {
                e.Handled = e.SuppressKeyPress = true;
                _breadcrumb.OpenHistory(); // the addresses typed before, as Explorer's Alt+Down
            }
        };
        _breadcrumb = new BreadcrumbBar(_address) { Dock = DockStyle.Fill, MenuRenderer = ToolStripManager.Renderer };
        _breadcrumb.NavigateRequested += location => OpenFolder(location);
        _breadcrumb.HistoryProvider = TypedAddressList;
        _breadcrumb.HistoryChosen += address =>
        {
            _breadcrumb.EndEdit();
            if (OpenAddress(address)) FocusList();
        };
        _breadcrumb.DeleteHistoryRequested += () =>
        {
            _app.Settings.TypedAddresses.Clear();
            _app.Settings.Save();
        };
        AcceptDropsOnAddress();

        // Navigation pane | files + preview.
        _navPanel.Dock = DockStyle.Fill;
        _navPanel.BackColor = ExplorerTheme.Content;
        _body.Dock = DockStyle.Fill;
        _body.FixedPanel = FixedPanel.Panel1;
        _body.BackColor = ExplorerTheme.Content;
        _body.Panel1.Controls.Add(_navPanel);
        _body.Paint += (_, e) => PaintSplitter(_body, e.Graphics);
        _body.SplitterMoved += (_, _) =>
        {
            if (_loaded && !_body.Panel1Collapsed)
                _app.Settings.NavPaneWidth = Math.Max(120, _body.SplitterDistance * 96 / Math.Max(96, DeviceDpi));
        };
    }

    /// <summary>A thin Explorer-style divider in the middle of a splitter (instead of the grey bar).</summary>
    static void PaintSplitter(SplitContainer split, Graphics g)
    {
        var r = split.SplitterRectangle;
        using (var bg = new SolidBrush(ExplorerTheme.Content)) g.FillRectangle(bg, r);
        using var pen = new Pen(ExplorerTheme.Divider);
        if (split.Orientation == Orientation.Vertical)
        {
            int x = r.Left + r.Width / 2;
            g.DrawLine(pen, x, r.Top, x, r.Bottom);
        }
        else
        {
            int y = r.Top + r.Height / 2;
            g.DrawLine(pen, r.Left, y, r.Right, y);
        }
    }

    /// <summary>
    /// Sizes the address row and command bar like Explorer's for the current DPI: 32px-high fields and buttons,
    /// 40px-wide icon buttons, 16px icons. Called once the form has scaled (OnLoad) and on DPI changes.
    /// </summary>
    void ApplyChromeMetrics()
    {
        int S(int v) => LogicalToDeviceUnits(v);
        int icon = S(16);
        foreach (var (item, svg, glyph) in _glyphItems)
        {
            var old = item.Image;
            item.Image = item.Owner == _nav ? ExplorerTheme.Glyph(glyph, icon, ExplorerTheme.Icon, 0.9f)
                       : ExplorerTheme.Icon16(svg, glyph, icon);
            old?.Dispose();
        }
        var oldClear = _cmdClearKind.Image;
        _cmdClearKind.Image = ExplorerTheme.Glyph(ExplorerTheme.GClose, icon, ExplorerTheme.Icon, 0.75f);
        oldClear?.Dispose();
        _searchOptionsLook = (-1, 0); // the loop gave it the plain icon
        SyncSearchOptionsButton();
        _commands.ImageScalingSize = _nav.ImageScalingSize = new Size(icon, icon);
        // Measured from Explorer at 125%: buttons 43 high in a 46 row, first button 6 from the edge, 8 between buttons.
        _commands.Padding = new Padding(S(2), S(1), S(6), S(2));
        _commands.LayoutExplorerItems(_uiFont);
        _nav.Padding = new Padding(S(11), 0, 0, 0);
        _nav.LayoutExplorerItems(_uiFont);
        for (int i = 0; i < _nav.Items.Count; i++) _nav.Items[i].Margin = new Padding(0, 0, i == _nav.Items.Count - 1 ? S(14) : S(16), 0);
        _searchBar.Padding = new Padding(0, S(8), S(11), S(8));
        _searchBar.Height = S(48);
        ApplyTitleRowMetrics();
        _addressGap.Width = S(8);
        LayoutAddressRow();
        _body.SplitterWidth = Math.Max(3, S(4));
        _split.SplitterWidth = Math.Max(3, S(4));
        ApplyStatusMetrics();
    }

    void LayoutAddressRow()
    {
        // Explorer's search box takes about a quarter of the row, within limits.
        int w = _searchBar.ClientSize.Width - _searchBar.Padding.Horizontal;
        _searchField.Width = Math.Clamp(w / 4, LogicalToDeviceUnits(180), LogicalToDeviceUnits(378));
    }

    void SetNavPaneWidth()
    {
        if (_body.Panel1Collapsed || _body.Width <= 0) return;
        int want = _app.Settings.NavPaneWidth * DeviceDpi / 96;
        try { _body.SplitterDistance = Math.Clamp(want, 80, Math.Max(80, _body.Width - 300)); } catch (InvalidOperationException) { }
    }

    void ApplyNavPaneVisibility()
    {
        bool show = _app.Settings.ExplorerNavPane;
        if (_body.Panel1Collapsed == !show) return;
        _body.Panel1Collapsed = !show;
        if (show) SetNavPaneWidth();
    }

    /// <summary>
    /// The search box's scope chip: "Everything" in blue, or where a search looks ("Downloads", "3 folders"), shown
    /// while typing too. Clicking it switches between that folder and everything (<see cref="SearchScope"/>).
    /// </summary>
    void UpdateSearchPlaceholder()
    {
        var scope = ScopeButton();
        _searchField.SetScope(scope.Text, scope.Everything, clickable: scope.Click != SearchScope.Click.None, scope.Tip);
        if (_search.TextLength == 0) _search.PlaceholderText = scope.Everything ? "Search everything" : $"Search {scope.Text}";
    }

    /// <summary>The scope chip as it is now: what it says and what clicking it does.</summary>
    SearchScope.Button ScopeButton()
    {
        var selected = ScopeSelection();
        string? folder = _browsing && _explorer.CurrentPath is { Length: > 0 } ? _explorer.CurrentDisplayName : null;
        return SearchScope.Describe(_tab.SearchEverywhere, selected.Count > 0 ? ZapLabel(selected) : null, folder, _zapActive ? _zapLabel : null);
    }

    /// <summary>
    /// The scope chip was clicked (<paramref name="chip"/>), or the empty list's link: from a folder (the open one, the
    /// selected ones, or every file in one) to everything, and from everything back to the folder. It always switches, so
    /// it asks <see cref="ScopeButton"/> afresh rather than trusting what the chip last showed.
    /// </summary>
    void ToggleSearchScope(bool chip)
    {
        var click = ScopeButton().Click;
        if (click == SearchScope.Click.None) return;
        if (chip) ScopeChipUsed();
        if (_zapActive)
        {
            // Everything leaves "every file in", keeping what's typed, and its thumbnails if the files showed as them.
            bool thumbs = _zapThumbs && _search.TextLength > 0 && !(_app.Settings.ThumbnailSize > 0);
            ExitZap(rerun: false);
            if (thumbs) SetViewMode(s_lastThumbSize);
        }
        SetScope(selection: false, openFolder: click == SearchScope.Click.ToFolder);
        _app.Tried(GettingStarted.Everything);
        if (_search.TextLength == 0 && ExplorerShown) _explorer.FocusView(); else _search.Focus();
    }

    /// <summary>The open folder a search looks inside: the tab's folder, unless Alt+X or the scope chip said everywhere.</summary>
    string? SearchFolder => _browsing && !_tab.SearchEverywhere && _explorer.CurrentPath is { Length: > 0 } folder ? folder : null;

    /// <summary>
    /// A search typed while folders are selected in the view looks only inside them ("Search images"); with none
    /// selected it looks in the open folder. Either way, unless the tab looks everywhere. The selection is taken when
    /// the first letter is typed, since the view is hidden while results show.
    /// </summary>
    void UpdateSearchScope()
    {
        if (_search.TextLength == 0)
        {
            _selScope = [];
            _useSelScope = false;
        }
        else if (_explorer.Visible && !_zapActive && _search.Focused)
        {
            _selScope = SelectedFolders();
            _useSelScope = _selScope.Count > 0 && !_tab.SearchEverywhere;
        }
    }

    /// <summary>
    /// The selected folders a search looks inside, or would with nothing typed yet (the selection in the view), whether
    /// or not the tab looks everywhere instead: the chip goes back to them from "Everything".
    /// </summary>
    List<string> ScopeSelection() => _search.TextLength == 0 ? (ExplorerShown ? SelectedFolders() : []) : _useSelScope ? _selScope : [];

    /// <summary>
    /// The folders selected in the Explorer view when only folders are, at most <see cref="MaxScopeFolders"/>; none when
    /// nothing, a file (a zip too) or more are selected, so a search after Ctrl+A is never limited to part of what was
    /// selected. The placeholder asks at every selection change, so the view's attributes decide, never the disk: on a
    /// slow network share each check was a round trip that froze the window while the selection grew.
    /// </summary>
    List<string> SelectedFolders()
    {
        // The folder Back, Forward or Up selected by itself (the one they came from) isn't chosen: the open folder is.
        if (!_browsing || _explorer.SelectionFromNavigation || _explorer.SelectedCount is 0 or > MaxScopeFolders) return [];
        return _explorer.GetSelectedFolders(MaxScopeFolders);
    }

    const int MaxScopeFolders = 64;

    /// <summary>Where a search looks, for the status bar ("images", "3 folders"); null = everywhere.</summary>
    string? ScopeLabel() => ScopeButton() is { Everything: false } scope ? scope.Text : null;

    /// <summary>
    /// Search options and the scope chip: inside the selected folders, inside the open folder, or everywhere (for this
    /// tab, until it opens another folder; the selection doesn't count then either).
    /// </summary>
    void SetScope(bool selection, bool openFolder)
    {
        _useSelScope = selection && _selScope.Count > 0;
        _tab.SearchEverywhere = !openFolder && !_useSelScope;
        UpdateSearchPlaceholder();
        RunSearch(SearchReason.NewQuery);
        QueueStatusUpdate();
    }

    // ---- command bar actions ------------------------------------------------------------------

    /// <summary>New folder (Ctrl+Shift+N, the New menu's fallback): the view's own, as Explorer makes it. Search results: nothing.</summary>
    void CmdNewFolder()
    {
        if (!ExplorerShown || !CommandBarRules.CanMakeFolderIn(_explorer.CurrentPath, _explorer.CurrentParsingName)) return;
        _explorer.CreateNewFolder(_explorer.CurrentPath);
    }

    /// <summary>Explorer's own "New" menu (Folder, Shortcut, Text Document...) under the New button; a library's too.</summary>
    void ShowNewMenu()
    {
        bool keyboard = _commands.GiveKeyboardBack(); // to the folder: what is made there is named in place
        if (!ExplorerShown || !CommandBarRules.CanMakeFolderIn(_explorer.CurrentPath, _explorer.CurrentParsingName)) return;
        string folder = _explorer.CurrentPath ?? _explorer.CurrentParsingName!;
        var b = _cmdNew.Bounds;
        var pt = _commands.PointToScreen(new Point(b.Left, b.Bottom));
        object? view = _explorer.GetShellViewObject();
        try
        {
            // The bar can't see this menu open (it isn't a WinForms drop-down), so it is told.
            bool shown = false;
            _commands.WhileMenuShows(() => shown = ShellContextMenu.ShowNewMenu(this, folder, view, pt, keyboard));
            if (!shown) CmdNewFolder();
        }
        finally
        {
            if (view != null) System.Runtime.InteropServices.Marshal.ReleaseComObject(view);
        }
    }

    /// <summary>
    /// Extract all: Windows' own wizard for the selected archive, or for the archive whose contents are open. The verb is
    /// the shell's "extract" (zip's Compressed Folder and, on newer Windows 11, the other archive folders).
    /// </summary>
    void CmdExtractAll()
    {
        if (!ExplorerShown || ExtractTarget() is not { } target) return;
        if (target.Selected && _explorer.InvokeVerbOnSelection("extract")) return;
        // Another archiver may own the file type, and its menu then has no "extract": say so rather than do nothing.
        if (!ShellContextMenu.InvokeVerb(this, [target.Path], "extract")) _statusRight.Text = "Windows can't extract this kind of file here";
    }

    /// <summary>
    /// The archive Extract all would work on: the one selected file when it is an archive, else the archive the view is
    /// inside. From names and the attributes the view already holds (no disk), as the command bar asks at every
    /// selection change: a real folder named like an archive ("site.zip", "backup.tar") is not one.
    /// </summary>
    (string Path, bool Selected)? ExtractTarget()
    {
        if (_explorer.SelectedCount == 1 && _explorer.SelectedPath is { } p && CommandBarRules.CanExtract(Path.GetFileName(p), HasArchiveFolders)
            && _explorer.SelectedItemIsFile())
            return (p, true);
        return _explorer.CurrentArchive is { } archive && CommandBarRules.CanExtract(Path.GetFileName(archive), HasArchiveFolders) ? (archive, false) : null;
    }

    /// <summary>Whether this Windows opens .7z, .rar, .tar and the like itself (Windows 11's archive folders), not only zips.</summary>
    static bool HasArchiveFolders => s_archiveFolders ??= HasArchiveFolderClass();
    static bool? s_archiveFolders;

    static bool HasArchiveFolderClass()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey("ArchiveFolder");
            return key != null;
        }
        catch (Exception e) when (e is System.Security.SecurityException or IOException or UnauthorizedAccessException) { return false; }
    }

    void CmdClipboard(bool cut)
    {
        if (ExplorerShown) { if (!_explorer.InvokeVerbOnSelection(cut ? "cut" : "copy")) _explorer.SendToView(cut ? "^x" : "^c"); }
        else CopyFiles(cut);
    }

    /// <summary>
    /// The command bar's and Edit menu's Paste: the clipboard's files copied or moved on the shell's own thread, as Ctrl+V
    /// in the view does. No keys are typed into the view (SendKeys waited, running other messages in the middle).
    /// </summary>
    void CmdPaste()
    {
        if (!ExplorerShown) return;
        _explorer.FocusView();
        _explorer.Paste();
    }

    void CmdRename()
    {
        if (ExplorerShown) _explorer.RenameSelection();
        else RenameFocused();
    }

    /// <summary>
    /// The command bar's Delete: in the folder view the view's own delete verb, which runs on the shell's thread (the
    /// preview lets go of the files first, see <see cref="OnTabDeletingSelection"/>); in the results a delete on a
    /// thread of its own (<see cref="DeletePaths"/>).
    /// </summary>
    void CmdDelete()
    {
        if (ExplorerShown) { if (!_explorer.DeleteSelection()) _explorer.SendToView("{DELETE}"); }
        else DeleteSelected(false);
    }

    /// <summary>The Windows share sheet for the selection (the "Windows.ModernShare" verb Explorer's Share button runs).</summary>
    void CmdShare()
    {
        if (ExplorerShown) _explorer.InvokeVerbOnSelection("Windows.ModernShare");
        else ShellContextMenu.InvokeVerb(this, SelectedPathsFor("Share", SelectionLimits.Share), "Windows.ModernShare");
    }

    /// <summary>RShare's window with the QR code, with what is selected on the phone's list; chosen again, the new selection is added.</summary>
    void OpenRShare()
    {
        const int max = PhoneServer.MaxOffers + 1; // one more than the list holds: it says then that there are too many, and takes none
        OpenRShare(_browsing ? _explorer.CurrentPath : null, ExplorerShown ? _explorer.GetSelectedPaths(max) : SelectedPaths(max));
    }

    /// <summary>
    /// RShare's window with files chosen elsewhere (File Explorer's Send to › RShare). What the phone sends is saved beside
    /// them: that is the folder the user had open there.
    /// </summary>
    internal void OpenRShare(IReadOnlyList<string> files) => OpenRShare(files.Count > 0 ? Path.GetDirectoryName(files[0]) : null, files);

    void OpenRShare(string? folder, IReadOnlyList<string> files)
    {
        if (Program.IsElevated()) // nothing may listen on the network with an administrator's rights
        {
            MessageBox.Show(this, PhoneServer.NotAsAdministrator, "RShare", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        PhoneTransferForm.Open(this, _commands.RectangleToScreen(_cmdRShare.Bounds), folder, files);
    }

    void CloseSearch()
    {
        if (_search.TextLength > 0) _search.Clear();
        if (ExplorerShown) _explorer.FocusView();
    }

    /// <summary>Search options (Explorer shows this button while searching): where to look, kind of file, matching.</summary>
    void BuildSearchOptionsMenu()
    {
        var items = _cmdSearchOptions.DropDownItems;
        items.Clear();
        if (_selScope.Count > 0)
            items.Add(new ToolStripMenuItem($"Search in {ZapLabel(_selScope).Replace("&", "&&")}", null, (_, _) => SetScope(selection: true, openFolder: true)) { Checked = _useSelScope });
        bool canScope = _browsing && _explorer.CurrentPath != null;
        string here = _explorer.CurrentDisplayName ?? "this folder";
        items.Add(new ToolStripMenuItem($"Search in {here.Replace("&", "&&")}", null, (_, _) => SetScope(selection: false, openFolder: true)) { Checked = !_useSelScope && SearchFolder != null, Enabled = canScope });
        items.Add(new ToolStripMenuItem("Search everywhere", null, (_, _) => SetScope(selection: false, openFolder: false)) { Checked = !_useSelScope && SearchFolder == null });
        items.Add(new ToolStripSeparator());
        var kind = new ToolStripMenuItem("Kind", MenuIcon("windows.searchfilterkind"));
        for (int i = 0; i < Filters.All.Length; i++)
        {
            int fi = i;
            kind.DropDownItems.Add(new ToolStripMenuItem(Filters.All[i].Name.Replace("&", "&&"), null, (_, _) => SetFilter(fi)) { Checked = i == _filterIndex });
        }
        items.Add(kind);
        items.Add(new ToolStripSeparator());
        items.Add(new ToolStripMenuItem("Match case", null, (_, _) => Toggle(() => _matchCase = !_matchCase)) { Checked = _matchCase, ShortcutKeyDisplayString = "Ctrl+I" });
        items.Add(new ToolStripMenuItem("Match whole word", null, (_, _) => Toggle(() => _wholeWord = !_wholeWord)) { Checked = _wholeWord, ShortcutKeyDisplayString = "Ctrl+B" });
        items.Add(new ToolStripMenuItem("Match path", null, (_, _) => Toggle(() => _matchPath = !_matchPath)) { Checked = _matchPath, ShortcutKeyDisplayString = "Ctrl+U" });
        items.Add(new ToolStripMenuItem("Match diacritics", null, (_, _) => Toggle(() => _diacritics = !_diacritics)) { Checked = _diacritics, ShortcutKeyDisplayString = "Ctrl+M" });
        items.Add(new ToolStripMenuItem("Regular expressions", null, (_, _) => Toggle(() => _regex = !_regex)) { Checked = _regex, ShortcutKeyDisplayString = "Ctrl+R" });
        items.Add(new ToolStripSeparator());
        items.Add(new ToolStripMenuItem("Search syntax", null, (_, _) => SearchSyntaxForm.ShowSyntax(this, _app.ActiveHotkey)));
    }

    /// <summary>
    /// Search options shows the tab's kind of file while one is chosen ("Video", with its icon), and its × (the split
    /// button's other half, shown by UpdateCommandStates) goes back to every kind; with none it is Explorer's
    /// "Search options". Called whenever the kind or the tab changes (SyncMenus).
    /// </summary>
    void SyncSearchOptionsButton()
    {
        if (_cmdSearchOptions.Owner is null) return; // the menus are built before the bar
        var kind = Filters.All[_filterIndex];
        bool any = _filterIndex > 0;
        // The kind changes with the tab too (Ctrl+Tab), also while the pointer rests on these (see StripToolTips.Set).
        StripToolTips.Set(_cmdSearchOptions, any ? $"Showing only {kind.Shown}. Where and how to search" : "Where and how to search");
        _cmdSearchOptions.AccessibleName = any ? $"Search options: {kind.Name}" : null;
        StripToolTips.Set(_cmdClearKind, any ? $"Show every kind of file, not only {kind.Shown}" : "");
        if (_searchOptionsLook != (_filterIndex, DeviceDpi))
        {
            _searchOptionsLook = (_filterIndex, DeviceDpi);
            int px = LogicalToDeviceUnits(16);
            var old = _cmdSearchOptions.Image;
            _cmdSearchOptions.Image = any ? ExplorerTheme.Glyph(kind.Glyph, px, ExplorerTheme.Icon)
                                          : ExplorerTheme.Icon16(ExplorerIcons.SearchOptions, ExplorerTheme.GFilter, px);
            old?.Dispose();
        }
        string text = any ? kind.Name : "Search options";
        if (_cmdSearchOptions.Text == text) return;
        _cmdSearchOptions.Text = text;
        _commands.LayoutExplorerItems(_uiFont); // its width follows its text
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool IsClipboardFormatAvailable(uint format);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] static extern uint RegisterClipboardFormat(string name);
    static uint s_cfIdList;

    /// <summary>Enables the command bar like Explorer: Cut/Copy/Share/Delete need a selection, Paste needs files on the clipboard.</summary>
    void UpdateCommandStates()
    {
        if (!IsHandleCreated) return;
        bool explorer = ExplorerShown;
        int sel = explorer ? _explorer.SelectedCount : _list.SelectedIndices.Count;
        _cmdCut.Enabled = _cmdCopy.Enabled = _cmdDelete.Enabled = _cmdShare.Enabled = sel > 0;
        _cmdRename.Enabled = sel > 0; // several results: the focused one, as F2 and the context menu's Rename do
        bool folderOpen = explorer && CommandBarRules.CanMakeFolderIn(_explorer.CurrentPath, _explorer.CurrentParsingName); // a library too
        _cmdNew.Enabled = folderOpen;
        _cmdPaste.Enabled = folderOpen && ClipboardHasPasteableFiles(); // kept current by the clipboard listener
        bool searching = _search.TextLength > 0;
        // Search options also shows while a kind of file narrows a list that isn't a search ("every file in"), so what
        // the list leaves out can be seen and undone. Available, not Visible (see below).
        bool options = searching || _filterIndex > 0 && !explorer;
        if (_cmdSearchOptions.Available != options) _sepSearch.Available = _cmdSearchOptions.Available = options;
        if (_cmdCloseSearch.Available != searching) _cmdCloseSearch.Available = searching;
        bool extract = explorer && ExtractTarget() != null;
        if (_cmdExtract.Available != extract) _cmdExtract.Available = extract;
        if (_cmdClearKind.Available != (options && _filterIndex > 0))
        {
            _cmdClearKind.Available = options && _filterIndex > 0;
            _commands.LayoutExplorerItems(_uiFont); // the halves touch while both show
        }
        bool thumbs = !explorer && ThumbnailMode;
        _thumbsButton.Enabled = !explorer || _explorer.CurrentPath != null || AtHome; // This PC, Network...: no folder of files; Home: its recent files
        _thumbsButton.Tag = thumbs; // drawn pressed while thumbnails are showing
        // Thumbnails and Everyday files change their tooltip when clicked, under the pointer (see StripToolTips.Set).
        StripToolTips.Set(_thumbsButton, explorer && AtHome ? "Thumbnails of the files you opened lately (Ctrl+Shift+X)"
            : explorer ? "Thumbnails of every file in this folder and its subfolders (Ctrl+Shift+X)"
            : thumbs ? (_zapActive ? "Back to the folder (Ctrl+Shift+X)" : "Back to the list (Ctrl+Shift+X)")
            : Filters.All[_filterIndex].Search == "folder:" ? "Show these folders as thumbnails (Ctrl+Shift+X)"
            : "Thumbnails of the files found and of every file in the folders found (Ctrl+Shift+X)");
        _thumbsButton.Invalidate();
        // Only where it applies: "every file in", and search results as thumbnails. Available, not Visible: Visible reads
        // false until the bar shows.
        bool everydayApplies = _zapActive || SearchInsideFolders;
        if (_cmdEveryday.Available != everydayApplies) _cmdEveryday.Available = everydayApplies;
        _cmdEveryday.Tag = _app.Settings.EverydayFilesOnly; // drawn pressed while on
        _cmdEveryday.Invalidate();
        StripToolTips.Set(_cmdEveryday, _app.Settings.EverydayFilesOnly
            ? "Showing only everyday files: pictures, videos, music, documents... Click to show every file (code, settings, system files...); the arrow picks the kinds"
            : "Showing every file. Click to show only everyday files: pictures, videos, music, documents...");
        _cmdPreview.Checked = _app.Settings.PreviewVisible;
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        _captionButtons.Active = _tabStrip.Active = true;
        UpdateCommandStates(); // the clipboard may have changed while we were in the background
    }

    /// <summary>
    /// Files dropped on a folder in the address bar go into that folder, as in File Explorer (how people move a file up
    /// a level); the segment lights up while the folder can take them. Not onto the folder they are already in (copying
    /// first, that would only make "name - Copy" duplicates), nor a folder into itself: <see cref="DropRules.Refused"/>.
    /// </summary>
    void AcceptDropsOnAddress()
    {
        ShellDragDrop.AcceptDrops(_breadcrumb, (screen, readDragged) => UnlessRefused(_breadcrumb.FolderAt(screen), readDragged),
        dropSpot: spot =>
        {
            if (spot is { } screen) _breadcrumb.ShowDropHighlight(screen);
            else _breadcrumb.ClearDropHighlight(); // the folder (or the rule) says no: no highlight
        },
        dragEnded: () =>
        {
            _breadcrumb.ClearDropHighlight();
            ForgetDropRule();
        });
    }

    protected override void WndProc(ref Message m)
    {
        Anything.Preview.Interop.InputTie.Hear(m);
        if (HandleTitleBarMessage(ref m)) return;
        if (HandleAppCommand(ref m)) return;
        if (MenuKey.Handle(ref m, _commands)) return;
        if (ShellContextMenu.HandleMenuMessage(ref m)) return; // Explorer's New menu fills its submenu on WM_INITMENUPOPUP
        if (HandleClipboardMessage(ref m)) return;
        base.WndProc(ref m);
    }

    /// <summary>An Explorer icon sized for menus (cached per name and DPI).</summary>
    Image? MenuIcon(string svg)
    {
        string key = svg + "@" + DeviceDpi;
        if (!_menuIcons.TryGetValue(key, out var img)) _menuIcons[key] = img = ExplorerIcons.Render(svg, LogicalToDeviceUnits(16), ExplorerTheme.Dark);
        return img;
    }

    readonly Dictionary<string, Image?> _menuIcons = [];

    /// <summary>
    /// Sort, as in File Explorer: the columns the folder shows (Recycle Bin's, a music folder's...), the one sorted on and
    /// its direction checked, and More... for the view's Choose details. The fixed four when the view can't list them.
    /// </summary>
    void BuildSortMenu()
    {
        _cmdSort.DropDownItems.Clear();
        if (ExplorerShown)
        {
            var sort = _explorer.GetSortColumn();
            var columns = _explorer.GetVisibleColumns(MaxSortColumns);
            if (columns.Count == 0)
                foreach (var (title, column) in new (string, ExplorerSortColumn)[]
                         { ("Name", ExplorerSortColumn.Name), ("Date modified", ExplorerSortColumn.DateModified), ("Type", ExplorerSortColumn.Type), ("Size", ExplorerSortColumn.Size) })
                    columns.Add((ExplorerHost.SortKeyOf(column), title));
            foreach (var (key, name) in columns)
            {
                var k = key;
                bool on = sort is { } s && s.Key.fmtid == k.fmtid && s.Key.pid == k.pid;
                _cmdSort.DropDownItems.Add(new ToolStripMenuItem(name.Replace("&", "&&"), null, (_, _) => _explorer.SortByColumn(k)) { Checked = on });
            }
            _cmdSort.DropDownItems.Add(new ToolStripSeparator());
            _cmdSort.DropDownItems.Add(new ToolStripMenuItem("Ascending", null, (_, _) => _explorer.SetSortDirection(descending: false)) { Checked = sort is { Descending: false } });
            _cmdSort.DropDownItems.Add(new ToolStripMenuItem("Descending", null, (_, _) => _explorer.SetSortDirection(descending: true)) { Checked = sort is { Descending: true } });
            _cmdSort.DropDownItems.Add(new ToolStripSeparator());
            _cmdSort.DropDownItems.Add(new ToolStripMenuItem("More...", null, (_, _) => _explorer.ChooseDetails()));
            return;
        }
        foreach (var key in Enum.GetValues<SortKey>())
        {
            var k = key;
            _cmdSort.DropDownItems.Add(new ToolStripMenuItem(Columns.SortTitle(k), null, (_, _) => SetSort(k, k == _sort ? _desc : false)) { Checked = k == _sort });
        }
        _cmdSort.DropDownItems.Add(new ToolStripSeparator());
        _cmdSort.DropDownItems.Add(new ToolStripMenuItem("Ascending", null, (_, _) => SetSort(_sort, false)) { Checked = !_desc });
        _cmdSort.DropDownItems.Add(new ToolStripMenuItem("Descending", null, (_, _) => SetSort(_sort, true)) { Checked = _desc });
    }

    /// <summary>Most columns the Sort menu lists (a folder can show dozens in Details).</summary>
    const int MaxSortColumns = 30;

    /// <summary>
    /// View: the folder's eight layouts with the one it is in checked and their keys (Ctrl+Shift+1 to 8, handled in
    /// ProcessCmdKey); while results show, their list and thumbnail sizes with theirs (the View menu's shortcuts).
    /// </summary>
    void BuildViewMenu()
    {
        _cmdView.DropDownItems.Clear();
        // Ticks in their own column, as Windows 11's menus show them: drawn where the icon is, the icon hid them.
        if (_cmdView.DropDown is ToolStripDropDownMenu viewMenu) viewMenu.ShowCheckMargin = true;
        if (ExplorerShown)
        {
            int current = _explorer.GetViewModeAndIconSize() is { } v ? CommandBarRules.LayoutIndex(v.Mode, v.IconSize) : -1;
            for (int i = 0; i < ExplorerLayoutNames.Length; i++)
            {
                int layout = i;
                _cmdView.DropDownItems.Add(new ToolStripMenuItem(ExplorerLayoutNames[i].Title, MenuIcon(ExplorerLayoutNames[i].Icon), (_, _) => SetExplorerLayout(layout))
                {
                    Checked = i == current,
                    ShortcutKeyDisplayString = CommandBarRules.LayoutShortcut(i),
                });
            }
        }
        else
        {
            int thumb = EffectiveThumbSize;
            foreach (var (title, size, digit) in new (string, int, int)[] { ("Extra large thumbnails", 256, 1), ("Large thumbnails", 160, 2), ("Medium thumbnails", 96, 3), ("Details", 0, 6) })
            {
                int sz = size;
                // A size zoomed between them (Ctrl+wheel) counts as Large, as the menu bar's View shows it (SyncMenus).
                bool on = thumb == sz || sz == 160 && thumb > 0 && thumb is not (256 or 96);
                _cmdView.DropDownItems.Add(new ToolStripMenuItem(title, null, (_, _) => ChooseViewMode(sz)) { Checked = on, ShortcutKeyDisplayString = $"Ctrl+Shift+{digit}" });
            }
        }
        _cmdView.DropDownItems.Add(new ToolStripSeparator());
        _cmdView.DropDownItems.Add(new ToolStripMenuItem("Navigation pane", MenuIcon(ExplorerIcons.NavPane), (_, _) => ToggleNavPane()) { Checked = _app.Settings.ExplorerNavPane });
        _cmdView.DropDownItems.Add(new ToolStripMenuItem("Preview pane", MenuIcon(ExplorerIcons.DetailsPane), (_, _) => TogglePreview()) { Checked = _app.Settings.PreviewVisible });
        _cmdView.DropDownItems.Add(new ToolStripSeparator());
        _cmdView.DropDownItems.Add(new ToolStripMenuItem("Hidden items", null, (_, _) => ToggleHiddenItems()) { Checked = ExplorerOptions.ShowHidden });
    }

    /// <summary>Explorer's layouts in View menu order (<see cref="CommandBarRules.Layouts"/> holds the mode and size of each).</summary>
    static readonly (string Title, string Icon)[] ExplorerLayoutNames =
    [
        ("Extra large icons", ExplorerIcons.IconsExtraLarge), ("Large icons", ExplorerIcons.IconsLarge), ("Medium icons", ExplorerIcons.IconsMedium),
        ("Small icons", ExplorerIcons.IconsSmall), ("List", ExplorerIcons.IconsList), ("Details", ExplorerIcons.IconsDetails),
        ("Tiles", ExplorerIcons.IconsTiles), ("Content", ExplorerIcons.IconsContent),
    ];

    /// <summary>One of Explorer's layouts for the folder view (View menu, Ctrl+Shift+1 to 8).</summary>
    void SetExplorerLayout(int index)
    {
        if (index < 0 || index >= CommandBarRules.Layouts.Count) return;
        var (mode, size) = CommandBarRules.Layouts[index];
        _explorer.SetViewMode(mode, size);
        QueueStatusUpdate(); // the status bar's Details / Large icons buttons
    }

    /// <summary>View › Hidden items: File Explorer's own setting, so both apps show the same; every tab's folder follows.</summary>
    void ToggleHiddenItems()
    {
        ExplorerOptions.ShowHidden = !ExplorerOptions.ShowHidden;
        foreach (var w in _app.Windows) w.OnHiddenFilesChanged();
    }

    /// <summary>Hidden items were turned on or off: each tab's folder view shows its files again.</summary>
    internal void OnHiddenFilesChanged()
    {
        foreach (var t in _tabs) if (t.Explorer.IsHandleCreated) t.Explorer.RefreshView();
    }

    void ToggleNavPane()
    {
        _app.Settings.ExplorerNavPane = !_app.Settings.ExplorerNavPane;
        ApplyNavPaneVisibility();
        SyncMenus();
    }

    // ---- what the left side shows ------------------------------------------------------------------

    /// <summary>The Explorer view is shown while browsing with an empty search box and no ZAP.</summary>
    bool ExplorerShown => _browsing && _search.TextLength == 0 && !_zapActive;

    void UpdateLeftView()
    {
        if (!IsHandleCreated) return;
        bool explorer = ExplorerShown;
        if (_explorer.Visible != explorer)
        {
            bool hadFocus = _list.Focused || _grid.Focused || _explorer.ContainsFocus;
            _explorer.Visible = explorer;
            if (explorer) _explorer.BringToFront();
            ApplyViewMode();
            if (hadFocus) { if (explorer) _explorer.FocusView(); else FocusList(); }
            if (!explorer && _tab.Stale) QueueStaleSearch();
        }
        if (explorer) { _list.Visible = false; _grid.Visible = false; }
        else if (_cutPathsStale) QueueClipboardRefresh(); // what is cut wasn't read while the folder view showed
        if (!explorer) _tab.ForwardSearch = null; // results showing are a newer page than the search Back closed
        _miOpenPath.Enabled = !explorer; // about results, and the folder view hides those
        UpdateExportCommands();
        UpdateNavButtons(explorer);
        UpdateSearchPlaceholder();
        UpdateCommandStates();
        UpdateTitle();
        QueuePreview();
        QueueStatusUpdate();
        // Every way in or out of the folder view comes here, also those that clear the search box without a search.
        DropListingResults();
        UpdateFolderBar();
    }

    /// <summary>
    /// Searches again for the active tab if its results went out of date while nobody could see them: the window was
    /// hidden, or the folder view was over them. Not while the folder view still shows: they stay marked until it goes.
    /// </summary>
    void SearchIfStale()
    {
        if (!_tab.Stale || !_loaded || ExplorerShown) return;
        var reason = _tab.StaleNewQuery ? SearchReason.NewQuery : SearchReason.IndexChanged;
        _tab.Stale = _tab.StaleNewQuery = false;
        RunSearch(reason);
    }

    bool _staleSearchQueued;

    /// <summary>
    /// The results show again after the folder view, out of date: searched again once this switch is done, unless what
    /// brought them up started a search of its own meanwhile (typed words, Back to a search), which is newer anyway.
    /// </summary>
    void QueueStaleSearch()
    {
        if (_staleSearchQueued) return;
        _staleSearchQueued = true;
        BeginInvoke(() =>
        {
            _staleSearchQueued = false;
            if (IsDisposed || !Visible) return; // the window searches when it shows (OnVisibleChanged)
            if (_searchPending && !ExplorerShown)
            {
                _pendingNewQuery |= _tab.StaleNewQuery;
                _tab.Stale = _tab.StaleNewQuery = false;
                return;
            }
            SearchIfStale();
        });
    }

    void UpdateNavButtons(bool explorer)
    {
        _navBack.Enabled = _browsing && (_explorer.CanGoBack || !explorer); // Back also leaves a search
        _navForward.Enabled = _browsing && (_explorer.CanGoForward || explorer && ForwardSearchHere);
        _navUp.Enabled = _browsing && _explorer.CanGoUp;
        UpdateNavToolTips(explorer);
    }

    /// <summary>The Back, Forward and Up tooltips name where they go, as File Explorer's do ("Back to Downloads").</summary>
    void UpdateNavToolTips(bool explorer)
    {
        // Back from results goes to the folder they were searched from; else to the place or search page in the history.
        string? back = SearchPageRules.BackTarget(!explorer && _browsing, _explorer.CurrentDisplayName, _explorer.BackName);
        // Through StripToolTips: after a click the pointer still rests on the button, and its tooltip would keep naming
        // the old place.
        StripToolTips.Set(_navBack, _navBack.Enabled && back is { Length: > 0 } ? $"Back to {back} (Alt+Left)" : "Back (Alt+Left)");
        string? forward = SearchPageRules.ForwardTarget(explorer && ForwardSearchHere ? _tab.ForwardSearch : null, _explorer.ForwardName);
        StripToolTips.Set(_navForward, _navForward.Enabled && forward is { Length: > 0 } ? $"Forward to {forward} (Alt+Right)" : "Forward (Alt+Right)");
        string? up = _explorer.ParentDisplayName;
        StripToolTips.Set(_navUp, _navUp.Enabled && up is { Length: > 0 } ? $"Up to {up} (Alt+Up)" : "Up (Alt+Up)");
    }

    void SyncAddress()
    {
        _address.Text = _browsing ? _explorer.CurrentEditingName ?? "" : "";
        _breadcrumb.EditText = _address.Text;
        _breadcrumb.SetLocation(_browsing ? _explorer.CurrentParsingName : null);
    }

    // ---- navigation ---------------------------------------------------------------------------

    /// <summary>
    /// Opens a folder (or "shell:"/virtual location) in the Explorer view; optionally selects an item in it. One on another
    /// computer that doesn't answer at once opens when it does, and the status bar says so meanwhile (ExplorerHost.Waiting.cs).
    /// </summary>
    public bool BrowseTo(string location, string? select = null, SearchPage? leavingPage = null)
    {
        if (string.IsNullOrWhiteSpace(location)) { GoHome(); return true; }
        _addressLookups.Drop(); // a typed name still being looked for no longer opens
        if (!_explorer.IsHandleCreated) _ = _explorer.Handle; // create the shell view even while hidden
        if (!_explorer.Navigate(location, select, leavingPage))
        {
            _statusRight.Text = _explorer.WaitingNote ?? $"Can't open \"{location.Trim()}\"";
            return false;
        }
        return true;
    }

    void OnExplorerNavigated(FolderTab tab)
    {
        // An opened folder is where searches look again (Alt+X's "everything" lasts until one is opened, the same one
        // too). A new tab's first folder doesn't count, so a window Alt+X opens still searches everything.
        if (tab.Navigated) tab.SearchEverywhere = false;
        tab.Navigated = true;
        // Another folder opened: like forward history, the search Back closed is gone. Back and Forward keep it, as they
        // keep forward history: it shows again on Forward once the view is back at the place it was closed in.
        if (!tab.Explorer.LastNavigationWasHistory) tab.ForwardSearch = null;
        // Back or Forward came to a folder with a search over it: the search shows again (below, once the folder is set up).
        var arrival = ArriveAtPage(tab);
        // Each folder gets a new view, with Windows' own drop target: copying is made its first choice too.
        BeginInvoke(() => { if (tab.Explorer.IsHandleCreated) ShellDragDrop.CopyFirstInside(tab.Explorer.Handle, folderNamed: tab.Explorer.FolderNamed); });
        if (tab != _tab)
        {
            // A tab in the background moved on by itself (its folder was deleted, say): only its name and icon change.
            tab.Browsing = true;
            _tabStrip.TabsChanged();
            return;
        }
        _addressLookups.Drop(); // another folder opened: a typed address still being looked for no longer opens
        // Words already in the box stay, looked for in this folder (below): a new window's first folder opens under the
        // search it was started with ("RockPreview.exe invoice"). A folder the user opens leaves the search first (OpenFolder).
        _browsing = true;
        if (_zapActive) ExitZap(rerun: false);
        _app.Settings.LastLocation = _explorer.CurrentParsingName ?? "";
        // As File Explorer does: a folder opened goes into Windows' recent items (Home, the taskbar's jump list).
        if (_explorer.CurrentPath is { Length: > 0 } opened && !_app.IsDemo)
        {
            AddToRecent(opened, _explorer.CurrentIdList);
            _app.QueueJumpList();
        }
        SyncAddress();
        SyncNavTree();
        UpdateLeftView();
        if (_search.TextLength > 0) RunSearch(SearchReason.NewQuery); // re-scope a typed search to the new folder
        else if (arrival is { } page) RestoreSearchPage(page); // last: after the resets above, and one search only
        QueueThumbnailsHint();
    }

    /// <summary>
    /// Leaves the search results (and "every file in") so the folder itself shows. File Explorer does the same when
    /// you open a folder from a search; otherwise the old search would keep running and look like the folder.
    /// </summary>
    void LeaveResults()
    {
        if (_zapActive) ExitZap(rerun: false);
        if (_search.TextLength > 0)
        {
            _suppress = true;
            _search.Clear();
            _suppress = false;
        }
    }

    /// <summary>
    /// What was typed in the address bar, as File Explorer takes it: a place opens (a path, "shell:" name, or a folder
    /// inside the open one); a web address opens in the browser; anything else runs as a command in the open folder
    /// ("cmd", "powershell", "wt", "notepad notes.txt"). False when it was none of them.
    /// </summary>
    bool OpenAddress(string text)
    {
        string typed = AddressCommand.Backslashes(text.Trim());
        _addressLookups.Drop(); // a display-name lookup still going answers too late now
        _explorer.StopWaiting(); // so does a computer asked for a folder before
        if (typed.Length == 0) { GoHome(); return true; }
        // What the bar itself shows for the open folder means that folder, so Enter on it keeps the folder open; the
        // Desktop's is just "Desktop", which would otherwise open a folder of that name inside the Desktop. With results
        // or "every file in" showing over it, they are left and the folder itself shows again, as Escape and the search
        // box's × leave them.
        if (_browsing && string.Equals(typed, _explorer.CurrentEditingName, StringComparison.Ordinal))
        {
            if (_zapActive) ExitZap(rerun: true); // also empties the search box and brings the folder view back
            else if (_search.TextLength > 0) _search.Clear();
            return true;
        }
        string? folder = _browsing ? _explorer.CurrentPath : null;
        if (AddressCommand.IsWebAddress(typed)) return StartAddress(new AddressCommand.Run(typed, "", folder), typed, quiet: false);
        string expanded = Environment.ExpandEnvironmentVariables(typed.Trim('"'));
        // A folder or file in the open folder, by its name ("Reference", "notes.txt"), before one of the same name on
        // the desktop (the shell takes a bare name as the desktop's).
        string? inside = folder != null && !Path.IsPathRooted(expanded) && expanded.IndexOfAny(Path.GetInvalidPathChars()) < 0 && !expanded.Contains(':')
            ? Path.Combine(folder, expanded) : null;
        if (!NetworkPlaces.MayKeepWaiting(inside ?? expanded)) return OpenTyped(LookFor(inside, expanded), inside, typed, expanded, folder);
        // On another computer: looked for off the window's thread, as it may not answer.
        var tab = _tab;
        return _explorer.WhenItAnswers(inside ?? expanded, () => ExplorerHost.Reaches(inside ?? expanded) ? new TypedName(LookFor(inside, expanded)) : null, (found, late) =>
        {
            if (!late) return OpenTyped(found.Names, inside, typed, expanded, folder);
            if (IsDisposed) return false;
            if (tab != _tab) // another tab shows now: it opens in the one it was typed in
                return found.Names is Typed.Folder or Typed.Place && tab.Explorer.Navigate(found.Names == Typed.Folder ? inside! : typed);
            bool opened = OpenTyped(found.Names, inside, typed, expanded, folder);
            if (opened && !_search.ContainsFocus) FocusList(); // as Enter does, unless the user went on to search
            return opened;
        }) ?? false; // not yet: it opens when it answers, or the status bar says that it doesn't
    }

    /// <summary>What a typed address names: a folder or a file inside the open folder, a place Windows knows, or none of these.</summary>
    enum Typed { Nothing, Folder, File, Place }
    sealed record TypedName(Typed Names);

    /// <summary>Looks for what was typed on the disk: <paramref name="inside"/> the open folder, else as a place of its own.</summary>
    static Typed LookFor(string? inside, string expanded)
        => inside != null && Directory.Exists(inside) ? Typed.Folder
            : inside != null && File.Exists(inside) ? Typed.File
            : ShellNative.CanParse(expanded) || ShellNative.CanParse(expanded + (expanded.Length == 2 && expanded[1] == ':' ? "\\" : "")) ? Typed.Place
            : Typed.Nothing;

    /// <summary>Opens or runs what was typed, now that it is known what it names.</summary>
    bool OpenTyped(Typed what, string? inside, string typed, string expanded, string? folder)
    {
        if (what == Typed.Folder) return RememberTyped(inside!, OpenFolder(inside!)); // the full path: the name means this folder only here
        if (what == Typed.File) return StartAddress(new AddressCommand.Run(inside!, "", folder), typed, quiet: false);
        if (what == Typed.Place) return RememberTyped(typed, OpenFolder(typed));
        // A program Windows finds by its name ("cmd", "notepad notes.txt", "code .") starts at once, as before.
        var run = AddressCommand.Parse(typed, folder);
        if (run is { } program && IsKnownProgram(program.File)) return StartAddress(program, typed, quiet: false);
        // The names folders show ("This PC\Downloads", "Documents"), which Windows can't parse as a path: opened here, as
        // File Explorer does, before handing the text to Windows (which would open a bare "Downloads" in a window of its own).
        // Only text that begins with such a name is looked for, off the window's thread; the rest is answered at once.
        if (AddressCommand.DisplayNameParts(expanded) is { } names && AddressCommand.WorthLookingFor(names, BreadcrumbBar.PlaceNames()))
        {
            OpenDisplayPath(names, run, typed);
            return false; // not yet: the lookup opens it, or says it can't
        }
        return StartOrSayCantFind(run, typed);
    }

    readonly AddressCommand.Lookups _addressLookups = new();

    /// <summary>The place a path of display names stands for, looked for on a thread of its own; opened when it answers,
    /// unless another address was typed or another folder opened meanwhile.</summary>
    async void OpenDisplayPath(IReadOnlyList<string> names, AddressCommand.Run? run, string typed)
    {
        try
        {
            int lookup = _addressLookups.Begin();
            var tab = _tab;
            string? place = await BreadcrumbBar.ResolveDisplayPathAsync(names);
            if (!_addressLookups.IsCurrent(lookup) || tab != _tab || IsDisposed) return;
            _addressLookups.Drop();
            bool opened = place != null ? RememberTyped(typed, OpenFolder(place)) : StartOrSayCantFind(run, typed);
            if (opened && !_search.ContainsFocus) FocusList(); // as Enter does, unless the user went on to search
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { }
    }

    bool StartOrSayCantFind(AddressCommand.Run? run, string typed)
    {
        if (run is { } other) return StartAddress(other, typed, quiet: false);
        SayCantFind(typed);
        return false;
    }

    /// <summary>A program Windows finds by its name: in its own folders or PATH (with PATHEXT's extensions), or registered
    /// under App Paths (as many installed programs are). PATH's folders on other computers are left to Windows, which
    /// looks there when it starts the program: one that doesn't answer would keep the window waiting for every name typed.</summary>
    static bool IsKnownProgram(string file)
    {
        if (file.Length == 0 || file.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        string? path = Environment.GetEnvironmentVariable("PATH");
        var folders = new List<string> { Environment.SystemDirectory, Environment.GetFolderPath(Environment.SpecialFolder.Windows) };
        if (path != null) folders.AddRange(path.Split(';').Select(Environment.ExpandEnvironmentVariables).Where(f => !NetworkPlaces.MayKeepWaiting(f)));
        if (AddressCommand.FindsProgram(file, folders, Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD")) return true;
        string key = @"Software\Microsoft\Windows\CurrentVersion\App Paths\" + (Path.HasExtension(file) ? file : file + ".exe");
        try
        {
            using var user = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(key);
            if (user != null) return true;
            using var machine = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(key);
            return machine != null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    void SayCantFind(string typed) => _statusRight.Text = $"Can't find \"{typed}\": it isn't a folder here or a program Windows knows.";

    /// <summary>A typed address that opened a place goes to the top of the typed addresses (the drop-down, the suggestions).</summary>
    bool RememberTyped(string address, bool opened)
    {
        if (opened && _app.Settings.TypedAddresses.Add(address)) _app.Settings.Save();
        return opened;
    }

    /// <summary>
    /// The typed addresses offered: Rock Preview's, then File Explorer's own (read, never written). Safe off the UI thread:
    /// the suggestions ask for them on a thread of their own.
    /// </summary>
    IReadOnlyList<string> TypedAddressList()
        // The demo (screenshots, presentations) shows its own list only, never the user's real File Explorer paths.
        => AddressHistory.Combine(_app.Settings.TypedAddresses.Items, _app.IsDemo ? [] : AddressAutoComplete.ExplorerTypedPaths());

    /// <summary>Starts what the address bar was given, as the Run box would (the shell finds "cmd" or "code").</summary>
    bool StartAddress(AddressCommand.Run run, string typed, bool quiet)
    {
        try
        {
            if (DesktopShell.Needed && DesktopShell.Open(run.File, run.Arguments, run.WorkingFolder)) { SyncAddress(); return true; }
            var psi = new System.Diagnostics.ProcessStartInfo(run.File) { UseShellExecute = true, Arguments = run.Arguments };
            if (run.WorkingFolder != null) psi.WorkingDirectory = run.WorkingFolder;
            System.Diagnostics.Process.Start(psi)?.Dispose();
            SyncAddress();
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            if (!quiet) SayCantFind(typed);
            SyncAddress();
            return false;
        }
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern void SHAddToRecentDocs(uint flags, string path);

    /// <summary>SHARDAPPIDINFOIDLIST (ShlObj_core.h): an item's ID list and the app it was opened in.</summary>
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct SHARDAPPIDINFOIDLIST
    {
        public IntPtr pidl;     // PCIDLIST_ABSOLUTE
        public IntPtr pszAppID; // PCWSTR
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll", EntryPoint = "SHAddToRecentDocs")]
    static extern void SHAddToRecentDocsWithAppId(uint flags, ref SHARDAPPIDINFOIDLIST info);

    const uint SHARD_APPIDINFOIDLIST = 5;
    /// <summary>File Explorer's AppUserModelID: what its Frequent folders and its jump list learn from.</summary>
    const string ExplorerAppId = "Microsoft.Windows.Explorer";

    static void AddToRecent(string path, byte[]? idList)
    {
        try { SHAddToRecentDocs(3 /* SHARD_PATHW */, path); } catch (Exception) { }
        // Also as opened in File Explorer: this process has Rock Preview's own AppUserModelID, so without it the folders
        // browsed here never reach Frequent folders on Explorer's Home and Quick access. Named by the ID list the view
        // already has, so nothing asks the disk (a share that doesn't answer can't hold up the window).
        if (idList is not { Length: > 0 }) return;
        IntPtr pidl = IntPtr.Zero, appId = IntPtr.Zero;
        try
        {
            pidl = System.Runtime.InteropServices.Marshal.AllocCoTaskMem(idList.Length);
            System.Runtime.InteropServices.Marshal.Copy(idList, 0, pidl, idList.Length);
            appId = System.Runtime.InteropServices.Marshal.StringToCoTaskMemUni(ExplorerAppId);
            var info = new SHARDAPPIDINFOIDLIST { pidl = pidl, pszAppID = appId };
            SHAddToRecentDocsWithAppId(SHARD_APPIDINFOIDLIST, ref info);
        }
        catch (Exception) { }
        finally
        {
            if (pidl != IntPtr.Zero) System.Runtime.InteropServices.Marshal.FreeCoTaskMem(pidl);
            if (appId != IntPtr.Zero) System.Runtime.InteropServices.Marshal.FreeCoTaskMem(appId);
        }
    }

    /// <summary>A folder the user chose to open (address bar, breadcrumb, results, menus, -path): shown as the folder.</summary>
    public bool OpenFolder(string location, string? select = null)
    {
        // The search left goes into Back with the folder it showed over (taken before the box empties).
        var page = CaptureSearchPage(opened: select ?? location);
        LeaveResults();
        return BrowseTo(location, select, page);
    }

    /// <summary>Back: a search (or "every file in") is a page above the folder, like in Explorer, so Back closes it first.</summary>
    void GoBack()
    {
        var move = SearchPageRules.Back(_browsing && !ExplorerShown, _explorer.PageOpening, _tab.PageClosedOpening);
        if (move == SearchPageRules.BackMove.LeaveResults)
        {
            if (_zapActive) ExitZap(rerun: true);
            else
            {
                // Kept before the box empties, so the Forward button already counts it when the folder shows: the whole
                // search (where it looked, its options), not only its words.
                if (_search.TextLength > 0 && CaptureSearchPage() is { } page)
                {
                    _tab.ForwardSearch = page;
                    _tab.ForwardSearchAt = (_explorer.CurrentParsingName, _explorer.BackCount);
                }
                CloseSearch();
            }
            if (ExplorerShown) _explorer.FocusView();
            return;
        }
        // Back again while the last Back is still opening a search page: the folder shows without it (OnExplorerNavigated).
        if (move == SearchPageRules.BackMove.CloseOpeningPage) { _tab.PageClosedOpening = _explorer.PageOpening; return; }
        _tab.PageClosedOpening = null; // a new step: a page closed while a step that failed was opening shows again next time
        _explorer.GoBack();
    }

    /// <summary>The search Back closed belongs here: the view is at the folder, and the place in the history, it was closed in.</summary>
    bool ForwardSearchHere => _tab.ForwardSearch != null && _tab.ForwardSearchAt == (_explorer.CurrentParsingName, _explorer.BackCount);

    /// <summary>Forward: after Back closed a search, the search comes back first (the page Back left), as in Explorer.</summary>
    void GoForward()
    {
        if (ExplorerShown && ForwardSearchHere && _tab.ForwardSearch is { } search)
        {
            _tab.ForwardSearch = null;
            RestoreSearchPage(search);
            FocusTabContent();
            return;
        }
        // Nowhere to go (Alt+Right with results showing and no Forward): the search stays rather than being emptied.
        if (!_explorer.CanGoForward) return;
        // A search showing goes into Back with its folder, so Back from where Forward goes shows it again.
        var page = CaptureSearchPage();
        LeaveResults();
        _tab.PageClosedOpening = null;
        _explorer.GoForward(page);
    }

    /// <summary>
    /// Opens the current location (or the selected result's folder) in a File Explorer window. explorer.exe with a
    /// location always opens File Explorer itself, even when Rock Preview replaces it.
    /// </summary>
    void OpenInFileExplorer()
    {
        if (!ExplorerShown && SelectedPaths(1) is [var path])
        {
            FileOps.OpenPath(this, [path]); // File Explorer with the item selected
            return;
        }
        string? location = _browsing ? _explorer.CurrentPath ?? _explorer.CurrentParsingName : null;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(DesktopShell.ExplorerPath, location is null ? "" : "\"" + location + "\"") { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Unable to open File Explorer.\n\n{ex.Message}", "Rock Preview", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    void NavigateUp()
    {
        if (!_browsing) return;
        var page = CaptureSearchPage(); // into Back with the folder: Back from the folder above shows the search again
        LeaveResults();
        _explorer.GoUp(page);
    }

    void GoHome()
    {
        if (!OpenFolder(HomeLocation)) BrowseTo(ThisPcLocation);
    }

    /// <summary>
    /// Opens where File Explorer opens its new windows and tabs (Folder Options' "Open File Explorer to"): Home, This PC,
    /// Downloads or OneDrive. Home when that place doesn't open (no OneDrive on this PC, say). A search showing is left,
    /// except as the window opens (<paramref name="opening"/>): it was started with those words.
    /// </summary>
    void GoToStartPlace(bool opening = false)
    {
        string? where = ExplorerStartPlace() switch
        {
            StartPlace.ThisPc => ThisPcLocation,
            StartPlace.Downloads => "shell:Downloads",
            StartPlace.OneDrive => "shell:OneDrive",
            _ => null,
        };
        if (where is not null)
        {
            var page = CaptureSearchPage();
            if (!opening) LeaveResults();
            if (!_explorer.IsHandleCreated) _ = _explorer.Handle; // create the shell view even while hidden
            if (_explorer.Navigate(where, leavingPage: page)) return; // not BrowseTo: a place that isn't there says nothing, Home just opens
        }
        if (!opening) GoHome();
        else if (!BrowseTo(HomeLocation)) BrowseTo(ThisPcLocation);
    }

    /// <summary>File Explorer's "Open File Explorer to", read each time (it can change while the app runs); Home when it can't be read.</summary>
    static StartPlace ExplorerStartPlace()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(StartPlaces.LaunchToKey);
            return StartPlaces.FromLaunchTo(key?.GetValue(StartPlaces.LaunchToValue));
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return StartPlace.Home;
        }
    }

    /// <summary>Before the window shows: open at this folder (null = where File Explorer opens) instead of the last folder.</summary>
    public void OpenAsExplorer(string? location)
    {
        _explorerStart = true;
        _explorerLocation = location;
    }

    /// <summary>Opens the last folder (or where File Explorer opens) when the window starts, like File Explorer.</summary>
    void OpenStartLocation() => OpenFirst(_explorerStart ? _explorerLocation : _app.Settings.LastLocation);

    /// <summary>A window's or a tab's first folder: this one, or where File Explorer opens when there is none or it doesn't open.</summary>
    void OpenFirst(string? location)
    {
        if (location is not { Length: > 0 }) GoToStartPlace(opening: true);
        else if (!BrowseTo(location)) _explorer.Meanwhile(() => GoToStartPlace(opening: true)); // the status bar goes on saying why
        ShowStartPlaceMeanwhile();
    }

    /// <summary>
    /// A window or tab whose first folder is on a computer that hasn't answered yet shows where File Explorer opens, rather
    /// than nothing: the folder still opens over it when it answers.
    /// </summary>
    void ShowStartPlaceMeanwhile()
    {
        if (_explorer.Waiting && !_explorer.HasLocation) _explorer.Meanwhile(() => GoToStartPlace(opening: true));
    }

    partial void SyncNavTreeCore(string location, byte[]? idList);

    /// <summary>Highlights the open folder in the navigation pane; <paramref name="idList"/>: see <see cref="NavigationTree.SelectFolder"/>.</summary>
    void SyncNavTree(byte[]? idList = null)
    {
        if (_explorer.CurrentParsingName is { } location) SyncNavTreeCore(location, idList);
    }

    void FocusAddress()
    {
        _breadcrumb.EditText = _browsing ? _explorer.CurrentEditingName ?? "" : "";
        _breadcrumb.BeginEdit();
    }

    /// <summary>After typing an address was given up (Escape): the keyboard goes back to where it was when the typing began.</summary>
    void ReturnFocusFromAddress() => ReturnFocus(_breadcrumb.FocusBeforeEdit);

    /// <summary>
    /// The keyboard goes back to the window that had it <paramref name="before"/> (the folder view, the navigation pane,
    /// the results, the search box), if it is still there and shown; otherwise to the files.
    /// </summary>
    void ReturnFocus(IntPtr before)
    {
        try
        {
            if (before != IntPtr.Zero && before != _address.Handle && IsWindow(before) && IsChild(Handle, before)
                && IsWindowVisible(before) && IsWindowEnabled(before))
            {
                if (_explorer.IsHandleCreated && (before == _explorer.Handle || IsChild(_explorer.Handle, before)))
                {
                    _explorer.FocusView();
                    return;
                }
                if (Control.FromHandle(before) is { } control)
                {
                    if (control.CanFocus && control.Focus()) return;
                }
                else if (SetFocus(before) != IntPtr.Zero || GetFocus() == before) return; // a window of Windows' own (the navigation pane's tree)
            }
        }
        catch (Exception) { } // then the files, below
        FocusList();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool IsWindow(IntPtr hwnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool IsChild(IntPtr parent, IntPtr hwnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr SetFocus(IntPtr hwnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetFocus();

    /// <summary>Folders open inside Rock Preview; files open with their default app.</summary>
    void OpenSelectedOrBrowse()
    {
        var paths = SelectedPathsFor("Open", SelectionLimits.Open);
        if (paths.Count == 1 && SelectedResultFolders(1).Count == 1)
        {
            OpenFolder(paths[0]);
            _app.RecordRuns(paths);
            return;
        }
        _app.RecordRuns(FileOps.Open(this, paths));
    }

    /// <summary>Shows the item in its folder, inside Rock Preview, selected.</summary>
    void BrowseToSelectedItemFolder()
    {
        var paths = SelectedPaths(1);
        if (paths.Count == 0) return;
        string p = paths[0].TrimEnd('\\');
        string? parent = Path.GetDirectoryName(p);
        if (parent == null) { OpenFolder(paths[0]); return; }
        OpenFolder(parent, select: p);
    }

    /// <summary>
    /// -select / File Explorer's /select,: the item's folder opens with the item selected and in view; an item that isn't
    /// there opens the nearest folder above it that is. Looked up off the UI thread: a share that doesn't answer can't
    /// freeze the window.
    /// </summary>
    public void ShowItem(string path)
    {
        Task.Run(() =>
        {
            ItemSelection.Target? target = null;
            try { target = ItemSelection.Resolve(path, p => File.Exists(p) || Directory.Exists(p)); }
            catch (Exception) { }
            _app.Post(() =>
            {
                if (IsDisposed) return;
                if (target is { } t) OpenFolder(t.Folder, t.Select);
                else OpenFolder(path); // a "shell:" name opens; anything else says it can't be opened
            });
        });
    }

    // ---- search scope -------------------------------------------------------------------------

    /// <summary>Extra filter ANDed with the query: the ZAP set, the selected folders, or the open folder when searching inside it.</summary>
    string? BrowseFilter()
    {
        if (_zapActive) return ZapFilter();
        if (_useSelScope && _selScope.Count > 0)
        {
            var scopes = _selScope.Select(f => Quote(WithSlash(IndexedName(f)))).ToList();
            return scopes.Count == 1 ? scopes[0] : "<" + string.Join(" | ", scopes) + ">";
        }
        if (SearchFolder is { } folder)
            return Quote(WithSlash(IndexedName(folder)));
        return null;
    }

    /// <summary>
    /// The folder as the index names it, which is how its files are found: a folder on a SUBST drive, on the second letter
    /// mapped to a share or behind a link is in the index under the folder it stands for.
    /// </summary>
    string IndexedName(string folder) => _app.CoverageOf(folder)?.IndexedAs ?? folder;

    static string WithSlash(string folder) => folder.EndsWith('\\') ? folder : folder + "\\";
    static string Quote(string s) => "\"" + s + "\"";

    // ---- Thumbnails and ZAP (every file under a folder) ------------------------------------------

    /// <summary>
    /// The Thumbnails button (Ctrl+Shift+X). On a folder: every file in it and its subfolders as thumbnails, and
    /// again = back to the folder. Anywhere else (search results, or those files): thumbnails on and off; search results
    /// as thumbnails bring in every file inside the folders found (<see cref="SearchInsideFolders"/>).
    /// </summary>
    void ToggleThumbnails()
    {
        ThumbnailsUsed();
        if (ExplorerShown) { ToggleZap(thumbs: true); return; }
        if (_zapActive)
        {
            if (!_zapThumbs) { ToggleZap(thumbs: true); return; }
            ExitZap(rerun: true);
            if (ExplorerShown) _explorer.FocusView();
            return;
        }
        bool on = !ThumbnailMode;
        SetViewMode(on ? s_lastThumbSize : 0);
        if (on) _app.Tried(GettingStarted.Thumbnails);
        FocusFiles(); // not FocusList: with nothing selected it would select the first file (and preview it)
    }

    /// <summary>
    /// The folders "every file in..." covers: the open folder, or the folders selected in the results (one more than
    /// <see cref="MaxScopeFolders"/> when there are too many).
    /// </summary>
    List<string> ZapTargets()
    {
        var roots = new List<string>();
        if (ExplorerShown || (_browsing && _explorer.CurrentPath != null && _search.TextLength == 0))
        {
            if (_explorer.CurrentPath is { } folder) roots.Add(folder);
            return roots;
        }
        foreach (var p in SelectedResultFolders(MaxScopeFolders + 1)) roots.Add(p.TrimEnd('\\').Length == 2 ? p : p.TrimEnd('\\'));
        if (roots.Count == 0 && _browsing && _explorer.CurrentPath is { } open) roots.Add(open);
        return roots;
    }

    static string ZapLabel(List<string> roots) =>
        roots.Count == 1 ? (Path.GetFileName(roots[0].TrimEnd('\\')) is { Length: > 0 } n ? n : roots[0]) : $"{roots.Count} folders";

    void ToggleZap(bool thumbs)
    {
        ThumbnailsUsed();
        if (_zapActive && _zapThumbs == thumbs) { ExitZap(rerun: true); return; }
        if (_zapActive)
        {
            _zapThumbs = thumbs;
            if (thumbs) _app.Tried(GettingStarted.Thumbnails);
            ApplyViewMode(); UpdateLeftView(); RunSearch(SearchReason.NewQuery);
            return;
        }

        // Home: the files opened lately, as Home lists them under Recent.
        bool recent = ExplorerShown && AtHome;
        var roots = recent ? [] : ZapTargets();
        if (roots.Count == 0 && !recent)
        {
            MessageBox.Show(this, "Open a folder, or select folders in the results, to see every file in it at once.",
                "Rock Preview", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (roots.Count > MaxScopeFolders)
        {
            MessageBox.Show(this, $"Every file can be shown for up to {MaxScopeFolders} folders at once. Select fewer folders.",
                "Rock Preview", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        _zapRoots = roots;
        _zapLabel = recent ? "Recent files" : ZapLabel(roots);
        // The files come in the order the folder showed them (newest first in Downloads, say), not the last search's.
        // A folder whose order can't be read (the view not ready, or a column of its own) shows by name, as Windows
        // does by default, rather than in the tab's last order. Home's recent files keep the tab's order (newest first).
        _sortBeforeZap = (_sort, _desc);
        _sortFromFolder = ExplorerShown ? _explorer.CurrentSort() : null;
        if (ExplorerShown && !recent) _sortFromFolder ??= (SortKey.Name, false);
        if (_sortFromFolder is { } folderSort)
        {
            (_sort, _desc) = folderSort;
            UpdateSortIndicator();
            SyncMenus();
        }
        _zapActive = true;
        _zapThumbs = thumbs;
        if (recent) ReadRecentFiles();
        else ChooseZapSource(roots); // the index, or the disk when the index doesn't have the folders
        if (thumbs) _app.Tried(GettingStarted.Thumbnails);
        _suppress = true;
        _search.Clear(); // the search box now filters inside the zapped files
        _suppress = false;
        // What the list holds now is from before: the folder's files kept up to date behind Windows' view, in the tab's
        // own order, or the search the folders were picked from. Shown, the view would open on those for a moment, and
        // FocusList would select the first of them, a file the user never saw, which the new results then carry along
        // (and the preview loads). Emptied, the view opens on "Looking for files in ...", its first pictures come in the
        // folder's order, and nothing is selected, as in File Explorer.
        ClearShownResults();
        ApplyViewMode();
        UpdateLeftView();
        RunSearch(SearchReason.NewQuery);
        FocusList();
    }

    void ExitZap(bool rerun)
    {
        if (!_zapActive) return;
        _zapActive = false;
        _zapThumbs = false;
        _zapRoots = [];
        ForgetRecentFiles(_tab);
        DisposeListing(_tab);
        _tab.ZapSearchRoots = [];
        _tab.FolderBarDismissedFor = null;
        ResetDiskCheck(_tab);
        // Back to the search's own order, unless it was changed while every file showed.
        if (_sortFromFolder is { } folderSort && (_sort, _desc) == folderSort && _sortBeforeZap is { } before)
        {
            (_sort, _desc) = before;
            UpdateSortIndicator();
            SyncMenus();
        }
        _sortFromFolder = _sortBeforeZap = null;
        if (rerun)
        {
            _suppress = true;
            _search.Clear();
            _suppress = false;
        }
        ApplyViewMode();
        UpdateLeftView(); // and the folder bar and the empty text
        if (rerun) RunSearch(SearchReason.NewQuery);
    }

    /// <summary>
    /// Everyday files' arrow: on or off, and which kinds count (ticking one keeps the menu open for the next), with
    /// extensions of one's own in Settings › Thumbnails.
    /// </summary>
    void BuildEverydayMenu()
    {
        var s = _app.Settings;
        var items = _cmdEveryday.DropDownItems;
        items.Clear();
        items.Add(new ToolStripMenuItem("Everyday files only", null, (_, _) => ToggleEverydayFiles()) { Checked = s.EverydayFilesOnly });
        items.Add(new ToolStripSeparator());
        items.Add(new ToolStripMenuItem("Everyday files are") { Enabled = false });
        var on = new HashSet<string>(s.Everyday.KindsOn, StringComparer.OrdinalIgnoreCase);
        foreach (var kind in EverydayFiles.Kinds)
        {
            var k = kind;
            var item = new ToolStripMenuItem($"{k.Name.Replace("&", "&&")}  ({k.Examples})") { Checked = on.Contains(k.Key) };
            item.Click += (_, _) =>
            {
                _keepEverydayMenu = true;
                item.Checked = !item.Checked;
                SetEverydayKind(k.Key, item.Checked);
            };
            items.Add(item);
        }
        if (s.EverydayAdded.Count > 0)
            items.Add(new ToolStripMenuItem("Also " + string.Join(", ", s.EverydayAdded.Take(8)) + (s.EverydayAdded.Count > 8 ? "..." : "")) { Enabled = false });
        items.Add(new ToolStripSeparator());
        items.Add(new ToolStripMenuItem("Add extensions...", null, (_, _) => _app.ShowSettings(this, "Thumbnails")));
        items.Add(new ToolStripMenuItem("Back to the usual", null, (_, _) =>
        {
            s.EverydayKindsOff = [];
            s.EverydayAdded = [];
            s.EverydayFilesOnly = true;
            s.Save();
            foreach (var w in _app.Windows) w.OnZapOptionsChanged();
        }));
    }

    /// <summary>A kind of everyday file ticked on or off: it counts from now on, in every window (and Everyday files is on).</summary>
    void SetEverydayKind(string key, bool on)
    {
        var s = _app.Settings;
        var off = s.EverydayKindsOff.Where(k => !k.Equals(key, StringComparison.OrdinalIgnoreCase)).ToList();
        if (!on) off.Add(key);
        s.EverydayKindsOff = off;
        s.EverydayFilesOnly = true;
        s.Save();
        foreach (var w in _app.Windows) w.OnZapOptionsChanged();
    }

    /// <summary>"Everyday files": Thumbnails' files leave out code, settings, program and system files, or show them again.</summary>
    void ToggleEverydayFiles()
    {
        _app.Settings.EverydayFilesOnly = !_app.Settings.EverydayFilesOnly;
        _app.Settings.Save();
        foreach (var w in _app.Windows) w.OnZapOptionsChanged();
    }

    void ToggleZapDepth()
    {
        _app.Settings.ZapIncludeSubfolders = !_app.Settings.ZapIncludeSubfolders;
        _app.Settings.Save();
        _app.Tried(GettingStarted.Subfolders);
        foreach (var w in _app.Windows) w.OnZapOptionsChanged();
    }

    /// <summary>Every file under the roots (files only), or only those directly inside them.</summary>
    /// <summary>The Explorer view shows Home.</summary>
    bool AtHome => _browsing && _explorer.CurrentPath == null
                   && (_explorer.CurrentParsingName?.Contains("f874310e-b6b7-47dc-bc84-b9e6b38f5903", StringComparison.OrdinalIgnoreCase) ?? false);

    /// <summary>
    /// "Every file in" Home: the files opened lately (Windows' Recent folder, a shortcut to each), newest first. Read off
    /// the window's thread, as there can be hundreds and some may point to a slow drive; the view says it is looking for
    /// them until they are known. A file on the network isn't asked after, since the wait can be long: the index, which
    /// shows only the files it has, answers for it.
    /// </summary>
    void ReadRecentFiles()
    {
        var tab = _tab;
        tab.ZapRecent = [];
        tab.ReadingRecent = true;
        int read = ++tab.RecentRead;
        Task.Run(() => RecentFiles.Read(Environment.GetFolderPath(Environment.SpecialFolder.Recent),
                lnk => Shortcuts.Read(lnk)?.Path, p => NetworkPlaces.IsOnNetwork(p) || File.Exists(p)))
            .ContinueWith(t =>
            {
                if (tab.RecentRead != read) return; // left meanwhile, or read again
                tab.ReadingRecent = false;
                tab.ZapRecent = t.IsCompletedSuccessfully ? t.Result : [];
                // In the window the tab is in by now (it can move to another).
                if (tab.Window is not { IsDisposed: false } window || !window._tabs.Contains(tab)) return;
                if (tab == window._tab && window.Visible) window.RunSearch(SearchReason.NewQuery);
                else tab.Stale = tab.StaleNewQuery = true;
            }, CancellationToken.None, TaskContinuationOptions.None, _ui);
    }

    /// <summary>The tab no longer shows Home's recent files: a read still under way is ignored.</summary>
    static void ForgetRecentFiles(FolderTab tab)
    {
        tab.RecentRead++;
        tab.ReadingRecent = false;
        tab.ZapRecent = null;
    }

    string ZapFilter()
    {
        // Home's recent files: each by its folder (as the index names it) and its name.
        if (_tab.ZapRecent is { } recent)
        {
            var files = recent.Select(p => Path.GetDirectoryName(p) is { } folder ? WithSlash(IndexedName(folder)) + Path.GetFileName(p) : p).ToList();
            return "file: " + RecentFiles.Filter(files) + (_app.Settings.EverydayFilesOnly ? " " + _app.Settings.Everyday.Filter : "");
        }
        bool deep = _app.Settings.ZapIncludeSubfolders;
        // The names the index (or the tab's listing) has the folders under: a SUBST drive's folder is under its target.
        var roots = _tab.ZapSearchRoots.Count > 0 ? _tab.ZapSearchRoots : _zapRoots;
        var terms = roots.Select(r =>
        {
            string folder = r.TrimEnd('\\');
            return deep ? Quote(WithSlash(r)) : "parent:" + Quote(folder.Length == 2 ? folder + "\\" : folder);
        }).ToList();
        string scope = terms.Count == 1 ? terms[0] : "<" + string.Join(" | ", terms) + ">";
        return "file: " + scope + (_app.Settings.EverydayFilesOnly ? " " + _app.Settings.Everyday.Filter : "");
    }

    string ZapStatus()
    {
        if (_tab.ZapRecent != null)
            return $"Recent files: {_ids.Length:N0}" + (_app.Settings.EverydayFilesOnly ? " (everyday files only)" : "");
        string where = _app.Settings.ZapIncludeSubfolders ? "including subfolders" : "this folder only";
        if (_app.Settings.EverydayFilesOnly) where += ", everyday files only";
        if (_listing != null) where += ", read from the disk";
        return $"Every file in {_zapLabel}: {_ids.Length:N0} ({where})";
    }
}
