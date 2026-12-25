using Anything.Core;
using Anything.Core.Phone;
using Anything.Interop;
using Anything.Preview.UI;

namespace Anything;

internal sealed partial class MainForm
{
    ToolStripMenuItem _miMatchCase = null!, _miWholeWord = null!, _miMatchPath = null!, _miDiacritics = null!, _miRegex = null!;
    ToolStripMenuItem _miFiltersBar = null!, _miStatusBar = null!, _miOnTop = null!, _miRunAsAdmin = null!, _miBookmarks = null!;
    ToolStripMenuItem _miPreview = null!;
    ToolStripMenuItem _miOpenPath = null!; // only while results show (UpdateLeftView)
    ToolStripMenuItem _miNavPane = null!, _miZap = null!, _miZapThumbs = null!, _miZapDeep = null!, _miEveryday = null!;
    readonly List<(ToolStripMenuItem Item, string Theme)> _miThemes = [];
    readonly List<(ToolStripMenuItem Item, int Size)> _miViewModes = [];
    ToolStripMenuItem _miAscending = null!, _miDescending = null!;
    readonly List<ToolStripMenuItem> _miFilterItems = [];
    readonly List<(ToolStripMenuItem Item, SortKey Key)> _miSortItems = [];
    int _bookmarkFixedItems;

    static ToolStripMenuItem Item(string text, Action onClick, Keys keys = Keys.None, string? display = null)
    {
        var mi = new ToolStripMenuItem(text);
        mi.Click += (_, _) => onClick();
        if (keys != Keys.None) mi.ShortcutKeys = keys;
        if (display is not null) mi.ShortcutKeyDisplayString = display;
        return mi;
    }

    void BuildMenu()
    {
        // File
        var file = new ToolStripMenuItem("&File");
        file.DropDownItems.AddRange(
        [
            Item("New &Tab", () => NewTab(), Keys.Control | Keys.T),
            Item("&New Window", () => _app.NewWindow(this), Keys.Control | Keys.N),
            new ToolStripSeparator(),
            Item("&Open", OpenAny, display: "Enter"),
            _miOpenPath = Item("Open &Path", OpenSelectedPath, display: "Ctrl+Enter"),
            Item("&Print", PrintAny, Keys.Control | Keys.P),
            new ToolStripSeparator(),
            _miExport = Item("&Export...", Export, Keys.Control | Keys.S),
            _miStopExport = Item("Cancel Expo&rt", StopExport),
            Item("RS&hare...", OpenRShare),
            new ToolStripSeparator(),
            Item("&Close Tab", () => CloseTab(_tab), Keys.Control | Keys.W),
            Item("Close &Window", Close, display: "Alt+F4"),
            Item("E&xit", () => { if (_app.Windows.ToArray().All(w => w.MayStopExport())) _app.ExitApp(); }, Keys.Control | Keys.Q),
        ]);

        // Edit
        var edit = new ToolStripMenuItem("&Edit");
        edit.DropDownItems.AddRange(
        [
            Item("&Undo", () => { if (_search.Focused) _search.Undo(); else UndoRedo(redo: false); }, display: "Ctrl+Z"),
            Item("&Redo", () => UndoRedo(redo: true), display: "Ctrl+Y"),
            new ToolStripSeparator(),
            // Files from the folder view or the results, whichever is showing, as Paste and Copy as path below.
            Item("Cu&t", () => { if (_search.Focused) _search.Cut(); else CmdClipboard(true); }, display: "Ctrl+X"),
            Item("&Copy", () => { if (_search.Focused) _search.Copy(); else CmdClipboard(false); }, display: "Ctrl+C"),
            // Text into the search box while it has the focus; otherwise files into the folder showing (there is none
            // to paste into under search results, where it stays the search box's).
            Item("&Paste", () => { if (!_search.Focused && ExplorerShown) CmdPaste(); else PasteIntoSearch(); }, display: "Ctrl+V"),
            new ToolStripSeparator(),
            Item("Copy a&s Path", CopyAsPath, Keys.Control | Keys.Shift | Keys.C),
            Item("Copy &Full Name to Clipboard", CopyFullName),
            Item("Copy Folder Pat&h to Clipboard", CopyPath),
            new ToolStripSeparator(),
            Item("Select &All", () => { if (_search.Focused) _search.SelectAll(); else SelectAllAny(); }, display: "Ctrl+A"),
            Item("&Invert Selection", InvertSelectionAny),
        ]);

        // View
        var view = new ToolStripMenuItem("&View");
        _miFiltersBar = Item("&Filters", () => { _app.Settings.FiltersVisible = !_app.Settings.FiltersVisible; ApplyBarsEverywhere(); });
        _miStatusBar = Item("Status &Bar", () => { _app.Settings.StatusBarVisible = !_app.Settings.StatusBarVisible; ApplyBarsEverywhere(); });
        var sortBy = new ToolStripMenuItem("S&ort by");
        foreach (var key in Enum.GetValues<SortKey>())
        {
            var k = key;
            var mi = Item("&" + Columns.SortTitle(k), () => SetSort(k, k == _sort ? _desc : false), Columns.SortShortcut(k));
            _miSortItems.Add((mi, k));
            sortBy.DropDownItems.Add(mi);
        }
        sortBy.DropDownItems.Add(new ToolStripSeparator());
        _miAscending = Item("&Ascending", () => SetSort(_sort, false));
        _miDescending = Item("&Descending", () => SetSort(_sort, true));
        sortBy.DropDownItems.AddRange([_miAscending, _miDescending]);
        var zoom = new ToolStripMenuItem("&Zoom");
        zoom.DropDownItems.AddRange(
        [
            Item("Zoom &In", () => Zoom(1), display: "Ctrl++"),
            Item("Zoom &Out", () => Zoom(-1), display: "Ctrl+-"),
            Item("&Reset", () => Zoom(0), display: "Ctrl+0"),
        ]);
        _miOnTop = Item("Always on &Top", () => { TopMost = !TopMost; _app.Settings.AlwaysOnTop = TopMost; SyncMenus(); });
        var theme = new ToolStripMenuItem("T&heme");
        _miThemes.Clear();
        foreach (var (title, value) in new[] { ("&Light", "light"), ("&Dark", "dark"), ("&Follow Windows", "system") })
        {
            string v = value;
            var mi = Item(title, () => SetTheme(v));
            _miThemes.Add((mi, v));
            theme.DropDownItems.Add(mi);
        }
        _miPreview = Item("&Preview", TogglePreview, Keys.Alt | Keys.P, "Alt+P");
        _miViewModes.Clear();
        foreach (var (title, size, key) in new (string, int, Keys)[]
        {
            ("E&xtra Large Thumbnails", 256, Keys.D1), ("&Large Thumbnails", 160, Keys.D2),
            ("&Medium Thumbnails", 96, Keys.D3), ("&Details", 0, Keys.D6),
        })
        {
            int s = size;
            _miViewModes.Add((Item(title, () => ChooseViewMode(s), Keys.Control | Keys.Shift | key), s));
        }
        // The results' thumbnail sizes and order: in folder view Ctrl+Shift+1..8 change the folder's layout instead (the
        // command bar's View and Sort menus), so these items, which would quietly change the hidden results, are not
        // offered there.
        var viewModesSeparator = new ToolStripSeparator();
        view.DropDownOpening += (_, _) =>
        {
            foreach (var (item, _) in _miViewModes) item.Available = !ExplorerShown;
            viewModesSeparator.Available = sortBy.Available = !ExplorerShown;
        };
        // Shown again once the menu closes, so their keys keep working when the results show.
        view.DropDownClosed += (_, _) =>
        {
            foreach (var (item, _) in _miViewModes) item.Available = true;
            viewModesSeparator.Available = sortBy.Available = true;
        };
        view.DropDownItems.AddRange(
        [
            .. _miViewModes.Select(v => (ToolStripItem)v.Item), viewModesSeparator,
            _miPreview, _miFiltersBar, _miStatusBar, theme, new ToolStripSeparator(),
            sortBy, zoom, new ToolStripSeparator(),
            Item("&Refresh", RefreshResults, Keys.F5), new ToolStripSeparator(),
            _miOnTop,
        ]);

        // Browse
        var browse = new ToolStripMenuItem("B&rowse");
        _miNavPane = Item("&Navigation Pane", ToggleNavPane);
        _miZapThumbs = Item("&Thumbnails", ToggleThumbnails, Keys.Control | Keys.Shift | Keys.X);
        _miZap = Item("Every File Here as a &List", () => ToggleZap(thumbs: false), Keys.Control | Keys.Shift | Keys.Z);
        _miZapDeep = Item("&Include Subfolders", ToggleZapDepth);
        _miEveryday = Item("&Everyday Files Only", ToggleEverydayFiles);
        browse.DropDownItems.AddRange(
        [
            Item("&Back", GoBack, Keys.Alt | Keys.Left, "Alt+Left"),
            Item("&Forward", GoForward, Keys.Alt | Keys.Right, "Alt+Right"),
            Item("&Up", NavigateUp, Keys.Alt | Keys.Up, "Alt+Up"),
            Item("&Home", GoHome, Keys.Alt | Keys.Home, "Alt+Home"),
            Item("&New Folder", CmdNewFolder, Keys.Control | Keys.Shift | Keys.N),
            Item("&Last Folder", () => OpenFolder(_app.Settings.LastLocation is { Length: > 0 } l ? l : ThisPcLocation)),
            Item("This &PC", () => OpenFolder(ThisPcLocation)),
            Item("&Address Bar", FocusAddress, Keys.Control | Keys.L, "Ctrl+L"),
            new ToolStripSeparator(),
            _miZapThumbs, _miZap, _miZapDeep, _miEveryday,
            new ToolStripSeparator(),
            _miNavPane,
        ]);

        // Search
        var search = new ToolStripMenuItem("&Search");
        _miMatchCase = Item("Match &Case", () => Toggle(() => _matchCase = !_matchCase), Keys.Control | Keys.I);
        _miWholeWord = Item("Match &Whole Word", () => Toggle(() => _wholeWord = !_wholeWord), Keys.Control | Keys.B);
        _miMatchPath = Item("Match &Path", () => Toggle(() => _matchPath = !_matchPath), Keys.Control | Keys.U);
        _miDiacritics = Item("Match &Diacritics", () => Toggle(() => _diacritics = !_diacritics), Keys.Control | Keys.M);
        _miRegex = Item("Enable &Regex", () => Toggle(() => _regex = !_regex), Keys.Control | Keys.R);
        search.DropDownItems.AddRange([_miMatchCase, _miWholeWord, _miMatchPath, _miDiacritics, _miRegex, new ToolStripSeparator()]);
        AddContentMenuItems(search);
        for (int i = 0; i < Filters.All.Length; i++)
        {
            int fi = i;
            var mi = Item(Filters.All[i].Name.Replace("&", "&&"), () => SetFilter(fi));
            _miFilterItems.Add(mi);
            search.DropDownItems.Add(mi);
        }

        // Bookmarks
        _miBookmarks = new ToolStripMenuItem("&Bookmarks");
        _miBookmarks.DropDownItems.AddRange(
        [
            Item("&Add to Bookmarks...", AddBookmark, Keys.Control | Keys.D),
            Item("&Organize Bookmarks...", OrganizeBookmarks, Keys.Control | Keys.Shift | Keys.B),
        ]);
        _bookmarkFixedItems = _miBookmarks.DropDownItems.Count;
        _miBookmarks.DropDownOpening += (_, _) => RebuildBookmarksMenu();
        RebuildBookmarksMenu();

        // Tools
        var tools = new ToolStripMenuItem("&Tools");
        _miRunAsAdmin = Item("Run as &Administrator...", _app.RestartElevated);
        tools.DropDownItems.AddRange(
        [
            Item("&Settings...", () => _app.ShowSettings(this), Keys.Control | Keys.Oemcomma, "Ctrl+,"),
            new ToolStripSeparator(),
            Item("Re&build Index", () =>
            {
                if (MessageBox.Show(this, "Discard the index and rescan everything now?", "Rebuild Index", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK)
                    _app.RebuildIndex();
            }),
            _miRunAsAdmin,
        ]);

        // Help
        var help = new ToolStripMenuItem("&Help");
        help.DropDownItems.AddRange(
        [
            Item("&Help", () => SearchSyntaxForm.ShowHelp(this, _app.ActiveHotkey), Keys.F1),
            new ToolStripSeparator(),
            Item("&Get Started", _app.ShowGetStarted),
            Item("Check for &Updates...", () => _app.ShowUpdates(this)),
            Item("&About Rock Preview...", ShowAbout),
        ]);

        // Explorer has no menu bar: its "See more" (...) menu holds the selection commands and Properties. Here that menu
        // is under the Settings gear's arrow, with Settings first, then the full menus underneath.
        var selectAll = Item("Select all", SelectAllAny, display: "Ctrl+A");
        var selectNone = Item("Select none", SelectNoneAny);
        var invert = Item("Invert selection", InvertSelectionAny);
        var properties = Item("Properties", PropertiesAny, display: "Alt+Enter");
        var settings = Item("Settings", () => _app.ShowSettings(this), display: "Ctrl+,");
        // The way to the real File Explorer (useful when Rock Preview replaces it): this location, in a File Explorer window.
        var inExplorer = Item("Open in File Explorer", OpenInFileExplorer);
        // Always available: the shell does nothing when there is nothing to undo or redo.
        // As Ctrl+Z: the typing in the search box while it has the focus, else the last file operation.
        var undo = Item("Undo", () => { if (_search.Focused) _search.Undo(); else UndoRedo(redo: false); }, display: "Ctrl+Z");
        var redo = Item("Redo", () => UndoRedo(redo: true), display: "Ctrl+Y");
        var copyAsPath = Item("Copy as path", CopyAsPath, display: "Ctrl+Shift+C");
        undo.Image = MenuIcon(ExplorerIcons.Undo);
        redo.Image = MenuIcon("windows.redo");
        copyAsPath.Image = MenuIcon(ExplorerIcons.CopyPath);
        selectAll.Image = MenuIcon(ExplorerIcons.SelectAll);
        selectNone.Image = MenuIcon(ExplorerIcons.SelectNone);
        invert.Image = MenuIcon(ExplorerIcons.InvertSelection);
        properties.Image = MenuIcon(ExplorerIcons.Properties);
        settings.Image = MenuIcon(ExplorerIcons.Options);
        settings.Font = new Font(settings.Font, FontStyle.Bold);
        inExplorer.Image = MenuIcon(ExplorerIcons.OpenNewWindow);
        _miFiltersBar.Visible = false; // the filter now lives in Search options
        _cmdMore.DropDownItems.AddRange([settings, new ToolStripSeparator(), undo, redo, new ToolStripSeparator(), selectAll, selectNone, invert, new ToolStripSeparator(),
                                         copyAsPath, properties, inExplorer, new ToolStripSeparator(),
                                         file, edit, view, browse, search, _miBookmarks, tools, help]);
        SyncMenus();
    }

    void RebuildBookmarksMenu()
    {
        var items = _miBookmarks.DropDownItems;
        while (items.Count > _bookmarkFixedItems) items.RemoveAt(items.Count - 1);
        var bookmarks = _app.Settings.Bookmarks;
        if (bookmarks.Count == 0) return;
        items.Add(new ToolStripSeparator());
        foreach (var b in bookmarks)
        {
            var bm = b;
            var mi = Item(b.Name.Replace("&", "&&"), () => ApplyBookmark(bm));
            mi.ToolTipText = b.Query;
            items.Add(mi);
        }
    }

    void SyncMenus()
    {
        if (_miMatchCase is null) return;
        _miMatchCase.Checked = _matchCase;
        _miWholeWord.Checked = _wholeWord;
        _miMatchPath.Checked = _matchPath;
        _miDiacritics.Checked = _diacritics;
        _miRegex.Checked = _regex;
        for (int i = 0; i < _miFilterItems.Count; i++) _miFilterItems[i].Checked = i == _filterIndex;
        SyncSearchOptionsButton();
        foreach (var (item, key) in _miSortItems) item.Checked = key == _sort;
        _miAscending.Checked = !_desc;
        _miDescending.Checked = _desc;
        _miFiltersBar.Checked = _app.Settings.FiltersVisible;
        _miStatusBar.Checked = _app.Settings.StatusBarVisible;
        _miOnTop.Checked = TopMost;
        _miPreview.Checked = _app.Settings.PreviewVisible;
        _miNavPane.Checked = _app.Settings.ExplorerNavPane;
        _miZap.Checked = _zapActive && !_zapThumbs;
        _miZapThumbs.Checked = !ExplorerShown && ThumbnailMode;
        _miZapDeep.Checked = _app.Settings.ZapIncludeSubfolders;
        _miEveryday.Checked = _app.Settings.EverydayFilesOnly;
        foreach (var (item, t) in _miThemes) item.Checked = t == _app.Settings.Theme;
        // In "every file in" the tick follows what it shows (its list is Details), not the search results' saved size.
        int thumb = _zapActive && !ExplorerShown ? EffectiveThumbSize : _app.Settings.ThumbnailSize;
        foreach (var (item, size) in _miViewModes) item.Checked = size == thumb || (size == 160 && thumb > 0 && !_miViewModes.Any(v => v.Size == thumb));
        if (_filter.Items.Count > _filterIndex && _filter.SelectedIndex != _filterIndex)
        {
            bool old = _suppress;
            _suppress = true;
            _filter.SelectedIndex = _filterIndex;
            _suppress = old;
        }
    }

    void SetTheme(string theme)
    {
        if (theme == _app.Settings.Theme) return;
        _app.Settings.Theme = theme;
        _app.Settings.Save();
        SyncMenus();
        string name = theme switch { "dark" => "dark", "system" => "Windows", _ => "light" };
        if (MessageBox.Show(this, $"Restart Rock Preview now to switch to the {name} theme?", "Theme",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
            _app.Restart();
    }

    /// <summary>
    /// A matching switch flipped (menu, Search options, the status bar's menu or its key): this tab takes it, and it is
    /// also the saved choice the next tab, window and start begin with. The other open tabs keep what they have.
    /// </summary>
    void Toggle(Action change)
    {
        var before = TabMatching();
        change();
        var after = TabMatching();
        foreach (var which in Enum.GetValues<MatchSwitch>())
            if (before[which] != after[which]) _app.Settings.RememberMatch(which, after[which]);
        SyncMenus();
        RunSearch(SearchReason.NewQuery);
        UpdateStatus();
    }

    /// <summary>The tab's matching switches now.</summary>
    MatchChoices TabMatching() => TabMatching(_tab);

    /// <summary>A tab's matching switches now.</summary>
    MatchChoices TabMatching(FolderTab t) => new(t.MatchCase, t.WholeWord, t.MatchPath, t.Diacritics, t.Regex, ContentTab(t).MatchContent);

    void SetFilter(int index)
    {
        if (index < 0 || index >= Filters.All.Length) return;
        _filterIndex = index;
        SyncMenus();
        RunSearch(SearchReason.NewQuery);
        UpdateStatus();
    }

    void ApplyBarsEverywhere()
    {
        foreach (var w in _app.Windows) w.ApplyUiSettings();
        _app.Settings.Save();
    }

    void Zoom(int delta)
    {
        var s = _app.Settings;
        s.Zoom = delta == 0 ? 0 : Math.Clamp(s.Zoom + delta, -6, 20);
        foreach (var w in _app.Windows) w.ApplyFont();
    }

    void RefreshResults()
    {
        if (ExplorerShown) { _explorer.RefreshView(); return; }
        _listing?.Rescan(); // "every file in" read from the disk: read it again
        ResetDiskCheck(_tab);
        _rows.Clear();
        _list.Invalidate();
        _grid.RefreshThumbs();
        RunSearch(SearchReason.Refresh);
    }

    // ---- keyboard -----------------------------------------------------------------------------

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        // File Explorer's layout keys for the folder view, Ctrl+Shift+1 to 8 (the view leaves them to its frame). While
        // results show they stay the View menu's thumbnail sizes.
        if (ExplorerShown && (keyData & Keys.Modifiers) == (Keys.Control | Keys.Shift)
            && CommandBarRules.LayoutForDigit((int)(keyData & Keys.KeyCode) - (int)Keys.D0) is var layout and >= 0)
        {
            SetExplorerLayout(layout);
            return true;
        }
        switch (keyData)
        {
            case Keys.Escape:
                if (_filter.DroppedDown) break;
                if (Control.FromHandle(msg.HWnd) is ToolStrip) break; // the command bar's: the keyboard goes back to where it was
                // While an address is typed, Escape is the address box's: it closes the suggestion list when that is
                // open (AutoComplete's own handling, so the key goes on to the box), else ends the typing. Never the window.
                if (_breadcrumb.Editing && _address.Focused)
                {
                    if (AddressAutoComplete.SuggestionsShown(_address))
                    {
                        _escapeForSuggestions = true;
                        BeginInvoke(() => _escapeForSuggestions = false); // after the key has been handed to the box
                        return false;
                    }
                    CancelAddressEdit();
                    return true;
                }
                HandleEscape();
                return true;
            case Keys.Alt | Keys.Enter:
                PropertiesAny();
                return true;
            case Keys.Alt | Keys.D:
            case Keys.F4:
                // F4 while typing an address drops the list and keeps what was typed, as in Explorer.
                if (keyData == Keys.F4 && _breadcrumb.Editing) { _breadcrumb.OpenHistory(); return true; }
                // Explorer's address bar keys (Ctrl+L is on the Browse menu). F4 only starts typing here: the list is a
                // menu that takes the keyboard, so dropping it as well would send the path typed next into the menu.
                // Alt+Down or the arrow drops it.
                FocusAddress();
                return true;
            case Keys.Control | Keys.E:
            case Keys.Control | Keys.F:
                FocusSearch(true);
                return true;
            case Keys.Control | Keys.Oemplus:
            case Keys.Control | Keys.Add:
                Zoom(1);
                return true;
            case Keys.Control | Keys.OemMinus:
            case Keys.Control | Keys.Subtract:
                Zoom(-1);
                return true;
            case Keys.Control | Keys.D0:
            case Keys.Control | Keys.NumPad0:
                Zoom(0);
                return true;
            case Keys.Control | Keys.Tab:
                SwitchTab(1);
                return true;
            case Keys.Control | Keys.Shift | Keys.Tab:
                SwitchTab(-1);
                return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    bool _escapeForSuggestions; // the Escape now on its way to the address box closes its suggestion list only

    /// <summary>Ends typing an address: the breadcrumb comes back and the keyboard goes back to where it was before.</summary>
    void CancelAddressEdit()
    {
        _breadcrumb.EndEdit();
        SyncAddress();
        ReturnFocusFromAddress();
    }

    void HandleEscape()
    {
        if (_zapActive && _search.TextLength == 0)
        {
            ExitZap(rerun: true);
            if (ExplorerShown) _explorer.FocusView();
        }
        else if (_search.TextLength > 0)
        {
            _search.Clear();
            FocusSearch(false);
        }
        else Close();
    }

    void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.KeyData)
        {
            case Keys.Down:
            case Keys.PageDown:
                FocusList();
                break;
            case Keys.Enter:
                RememberSearch();
                FocusList();
                break;
            case Keys.Control | Keys.Enter:
                FocusList();
                OpenSelectedPath();
                break;
            case Keys.Alt | Keys.Down:
                ShowSearchHistory(keyboard: true);
                break;
            case Keys.Control | Keys.Back:
                DeletePreviousWord();
                break;
            default:
                return;
        }
        e.Handled = true;
        e.SuppressKeyPress = true;
    }

    void DeletePreviousWord()
    {
        if (_search.SelectionLength > 0) { _search.SelectedText = ""; return; }
        var (text, caret) = RenameRules.DeletePreviousWord(_search.Text, _search.SelectionStart, 0);
        _search.Text = text;
        _search.SelectionStart = caret;
    }

    void FocusList()
    {
        if (!FocusFiles()) return;
        if (_ids.Length == 0) return;
        if (_list.SelectedIndices.Count == 0)
        {
            _list.SetSelected(0, true);
            _list.Items[0].Focused = true;
            _list.EnsureVisible(0);
        }
    }

    /// <summary>
    /// The keyboard to the files on show, their selection left as it is (switching between the list and Thumbnails
    /// selects nothing the user didn't). False for the folder view, which has its own.
    /// </summary>
    bool FocusFiles()
    {
        if (ExplorerShown) { _explorer.FocusView(); return false; }
        if (ThumbnailMode) _grid.Focus();
        else _list.Focus();
        return true;
    }

    void OnListKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.KeyData)
        {
            case Keys.Enter: OpenSelected(); break;
            case Keys.Control | Keys.Enter: OpenSelectedPath(); break;
            case Keys.Delete: DeleteSelected(false); break;
            case Keys.Shift | Keys.Delete: DeleteSelected(true); break;
            case Keys.F2: RenameFocused(); break;
            case Keys.Control | Keys.A: SelectAll(); break;
            case Keys.Control | Keys.C:
            case Keys.Control | Keys.Insert: CopyFiles(false); break;
            case Keys.Control | Keys.X: CopyFiles(true); break;
            case Keys.Control | Keys.Z: UndoRedo(redo: false); break;
            case Keys.Control | Keys.Y: UndoRedo(redo: true); break;
            case Keys.Control | Keys.V:
            case Keys.Shift | Keys.Insert: PasteIntoSearch(); break;
            case Keys.Back:
                _search.Focus();
                if (_search.TextLength > 0)
                {
                    _search.Text = _search.Text[..^1];
                    _search.SelectionStart = _search.TextLength;
                }
                break;
            case Keys.Up when FocusedIndex() <= 0 && _ids.Length > 0 && _list.SelectedIndices.Count <= 1:
                FocusSearch(true);
                break;
            default:
                return;
        }
        e.Handled = true;
        e.SuppressKeyPress = true;
    }

    void OnListKeyPress(object? sender, KeyPressEventArgs e)
    {
        // Typing in the result list goes to the search box.
        if (char.IsControl(e.KeyChar)) return;
        _search.Focus();
        _search.SelectionStart = _search.TextLength;
        _search.SelectionLength = 0;
        _search.SelectedText = e.KeyChar.ToString();
        e.Handled = true;
    }

    // ---- item actions -------------------------------------------------------------------------

    /// <summary>
    /// The selected results' paths for a command that takes at most <paramref name="max"/> files at once: none, and a
    /// message saying so, when more are selected (<see cref="SelectionLimits"/>).
    /// </summary>
    List<string> SelectedPathsFor(string command, int max)
    {
        if (SelectionLimits.TooMany(_list.SelectedIndices.Count, max, command) is not { } message) return SelectedPaths(max);
        MessageBox.Show(this, message, "Rock Preview", MessageBoxButtons.OK, MessageBoxIcon.Information);
        return [];
    }

    /// <summary>The first <paramref name="max"/> of the selected results: a command that would leave the others out uses <see cref="SelectedPathsFor"/>.</summary>
    List<string> SelectedPaths(int max)
    {
        var list = new List<string>();
        if (!ResultsCurrent) return list; // ids were renumbered by a compaction; a refreshed search is on its way
        var index = _resultIndex!;
        foreach (int i in _list.GetSelectedIndices(max))
        {
            if (i >= _ids.Length) continue;
            try
            {
                int id = _ids[i];
                if (index.IsAlive(id)) list.Add(index.GetFullPath(id));
            }
            catch (IndexOutOfRangeException) { }
        }
        return ResultsStillCurrent ? list : []; // renumbered in between: these may be other files' paths
    }

    /// <summary>
    /// The folders among the selected results, <paramref name="max"/> at most: as the index has them, without asking the
    /// disk (one on a share that doesn't answer would freeze the window).
    /// </summary>
    List<string> SelectedResultFolders(int max)
    {
        var folders = new List<string>();
        if (!ResultsCurrent) return folders;
        var index = _resultIndex!;
        foreach (int row in _list.SelectedRuns().SelectMany(run => Enumerable.Range(run.From, run.Count)))
        {
            if (row >= _ids.Length || folders.Count == max) break;
            try
            {
                int id = _ids[row];
                if (index.IsAlive(id) && index.IsDirectory(id)) folders.Add(index.GetFullPath(id));
            }
            catch (IndexOutOfRangeException) { }
        }
        return ResultsStillCurrent ? folders : [];
    }

    void OpenSelected()
    {
        RememberSearch(); // a result opened: the search found what it was for
        OpenSelectedOrBrowse();
    }

    /// <summary>Everything's Set Run Count: how often the item counts as opened (0 forgets it).</summary>
    void SetRunCount(string path)
    {
        var history = _app.IndexManager.Index.RunHistory;
        string current = history.Get(path).Count.ToString(System.Globalization.CultureInfo.CurrentCulture);
        string? text = InputDialog.Show(this, "Set Run Count", $"How many times {Path.GetFileName(path.TrimEnd('\\'))} has been opened (0 forgets it):", current, current.Length);
        if (text is null) return;
        if (!int.TryParse(text.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.CurrentCulture, out int count) || count < 0)
        {
            MessageBox.Show(this, "Type a whole number, like 3.", "Set Run Count", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        history.Set(path, count, DateTime.UtcNow.ToFileTimeUtc());
    }
    void OpenSelectedPath()
    {
        if (ExplorerShown) return; // the results are hidden behind the folder view (Ctrl+Enter in the empty search box)
        RememberSearch();
        BrowseToSelectedItemFolder();
    }
    void ShowInWindowsExplorer() => FileOps.OpenPath(this, SelectedPathsFor("Show in Windows Explorer", SelectionLimits.Windows));

    /// <summary>Several files show in one sheet together, as in Explorer.</summary>
    void Properties()
    {
        var paths = SelectedPathsFor("Properties", SelectionLimits.Menu);
        if (paths.Count > 1 && ShellContextMenu.InvokeVerb(this, paths, "properties")) return;
        if (paths.Count <= 8) FileOps.Properties(this, paths); // a sheet each
        else _statusRight.Text = "Windows can't show the properties of these files together";
    }

    // "See more" and the menus' commands: act on the Explorer view when it is showing, otherwise on the results.
    void OpenAny() { if (ExplorerShown) _explorer.SendToView("{ENTER}"); else OpenSelected(); }

    void SelectAllAny() { if (ExplorerShown) _explorer.SendToView("^a"); else SelectAll(); }

    void SelectNoneAny()
    {
        if (ExplorerShown) { _explorer.SelectNone(); return; }
        _list.SetAllSelected(false);
        if (ThumbnailMode) _grid.Invalidate();
        QueueStatusUpdate();
        QueuePreview();
    }

    void InvertSelectionAny() { if (ExplorerShown) _explorer.InvertSelection(); else InvertSelection(); }

    void PropertiesAny()
    {
        if (!ExplorerShown) { Properties(); return; }
        if (_explorer.SelectedCount > 0) _explorer.InvokeVerbOnSelection("properties");
        else if (_explorer.CurrentPath is { } folder) FileOps.Properties(this, [folder]);
    }

    /// <summary>
    /// Ctrl+P: the selected files printed by their own programs, like the context menu's Print. A big selection asks
    /// first, since each file goes to the printer.
    /// </summary>
    void PrintAny()
    {
        const int Ask = 5;
        int count = ExplorerShown ? _explorer.SelectedCount : _list.SelectedIndices.Count;
        if (count == 0) { _statusRight.Text = "Select the files to print"; return; }
        if (!ExplorerShown && SelectionLimits.TooMany(count, SelectionLimits.Menu, "Print") is { } tooMany)
        {
            MessageBox.Show(this, tooMany, "Print", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (count > Ask && MessageBox.Show(this, $"Print {count:N0} files?", "Print", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
            return;
        bool ok = ExplorerShown ? _explorer.InvokeVerbOnSelection("print") : ShellContextMenu.InvokeVerb(this, SelectedPaths(SelectionLimits.Menu), "print");
        if (!ok) _statusRight.Text = count == 1 ? "This file can't be printed from here" : "These files can't be printed from here";
    }

    void CopyFullName()
    {
        var paths = PathsToCopy();
        if (paths.Count > 0) FileOps.SetClipboardText(string.Join("\r\n", paths));
    }

    void CopyPath()
    {
        var paths = PathsToCopy().Select(p => Path.GetDirectoryName(p.TrimEnd('\\')) ?? p);
        FileOps.SetClipboardText(string.Join("\r\n", paths));
    }

    /// <summary>The selected files whose names are copied as text: the folder view's while it shows, else the results'.</summary>
    List<string> PathsToCopy() => ExplorerShown ? _explorer.GetSelectedPaths(SelectionLimits.Names) : SelectedPathsFor("Copying names", SelectionLimits.Names);

    void CopyFiles(bool cut) => FileOps.SetClipboardFiles(SelectedPathsFor(cut ? "Cut" : "Copy", SelectionLimits.Files), cut);

    void PasteIntoSearch()
    {
        string? text = null;
        try { if (Clipboard.ContainsText()) text = Clipboard.GetText(); } catch { }
        if (string.IsNullOrEmpty(text)) return;
        text = text.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ');
        _search.Focus();
        _search.SelectedText = text;
    }

    void SelectAll()
    {
        if (_ids.Length == 0) return;
        _list.SetAllSelected(true);
        QueueStatusUpdate();
    }

    void InvertSelection()
    {
        if (_ids.Length == 0) return;
        _list.InvertSelection();
        QueueStatusUpdate();
    }

    /// <summary>
    /// Lets go of the previewed file before it (or a folder holding it) is renamed from the results: a played or paused
    /// media file stays open in the player, and the shell would report it as in use by Rock Preview. Another program
    /// may still be putting away one that was shown just before: that is waited for. True when it let go of a file:
    /// when the rename then doesn't happen (cancelled, or it failed), <see cref="QueuePreview"/> shows the selection
    /// again, as a selection change would. Deletes hold the preview back for as long as they run (MainForm.Delete.cs).
    /// </summary>
    bool ReleasePreviewOf(IEnumerable<string> paths)
    {
        bool shown = Anything.Core.FileOpRules.Touches(_preview.CurrentPath, paths);
        if (shown) ClearPreview();
        Anything.Preview.Interop.OutsideHandler.WaitUntilFree(path => Anything.Core.FileOpRules.Touches(path, paths));
        return shown;
    }

    void RenameFocused()
    {
        int i = FocusedIndex();
        if (i < 0 || !_list.IsItemSelected(i))
        {
            var sel = _list.GetSelectedIndices(1);
            i = sel.Length > 0 ? sel[0] : -1;
        }
        var row = RowAt(i);
        if (row is null || row.IsRoot || row.FullPath.Length == 0) return;
        // One item: renamed in place over its name, as in Explorer; several (or the name not on show): the dialog.
        if (_list.SelectedIndices.Count == 1 && StartInPlaceRename(i)) return;
        string name = row.Name;
        int selLen = Anything.Core.RenameRules.BaseNameLength(name, row.IsDir);
        // Several selected: the focused one is renamed (as the Rename button does), and the prompt says it is only that one.
        int selected = _list.SelectedIndices.Count;
        string prompt = selected > 1 ? $"New name for this one of the {selected:N0} selected items:" : "New name:";
        string? newName = InputDialog.Show(this, "Rename", prompt, name, selLen, fileName: true);
        if (newName is null || Anything.Core.RenameRules.Normalize(newName) is not { } typed || typed == name) return;
        bool released = ReleasePreviewOf([row.FullPath]);
        if (!FileOps.Rename(this, row.FullPath, typed, row.IsDir) && released) QueuePreview(); // cancelled or failed: shown again
    }

    // ---- context menus --------------------------------------------------------------------------

    void ShowItemMenu(Point screen)
    {
        if (screen.X == -1 && screen.Y == -1)
        {
            int fi = FocusedIndex();
            if (fi < 0) { var s = _list.GetSelectedIndices(1); fi = s.Length > 0 ? s[0] : -1; }
            if (fi >= 0)
            {
                var r = _list.GetItemRect(fi, ItemBoundsPortion.Label);
                screen = _list.PointToScreen(new Point(Math.Max(0, r.Left) + 16, r.Bottom));
            }
            else screen = _list.PointToScreen(new Point(16, 16));
        }
        else
        {
            // Empty space (a gap between rows, the margin) is the background, as in Explorer, not the row beside it.
            var client = _list.PointToClient(screen);
            if (_list.HitTest(client).Item is null || _list.IsEmptySpace(client)) { ShowBackgroundMenu(screen); return; }
        }
        ShowSelectionMenu(screen, _list);
    }

    /// <summary>Explorer context menu for the current selection (shared by the details list and the thumbnail grid).</summary>
    void ShowSelectionMenu(Point screen, IWin32Window owner)
    {
        var paths = SelectedPaths(SelectionLimits.Menu);
        if (paths.Count == 0) { ShowBackgroundMenu(screen); return; }
        // Windows' own menu would work on the first of a bigger selection only: Rock Preview's takes all of it.
        if (_list.SelectedIndices.Count > SelectionLimits.Menu)
        {
            ShowFallbackMenu(screen, $"Windows' own menu works on up to {SelectionLimits.Menu:N0} files at once");
            return;
        }

        // After Open: Open file location, then (moved up from the shell's items) Open with.
        var extras = new List<ExtraMenuItem>
        {
            new("Open file &location", OpenSelectedPath),
            new("Show in &Windows Explorer", ShowInWindowsExplorer),
            new("Copy &Full Name to Clipboard", CopyFullName),
            new("Copy Folder Pat&h to Clipboard", CopyPath),
        };
        var folders = paths.Count <= 20 ? SelectedResultFolders(20) : [];
        if (paths.Any(PhoneServer.CanOffer)) extras.Insert(1, new("RShare", OpenRShare));
        if (folders.Count > 0) extras.Insert(1, new("Open in new &tab", () => { foreach (var f in folders) NewTab(f); }));
        if (paths.Count == 1 && !_app.IsDemo && _app.Settings.RunHistoryEnabled) extras.Add(new("Set R&un Count...", () => SetRunCount(paths[0])));
        bool shown;
        // The shell's Delete and a folder's Paste ran their whole operation on this thread: Rock Preview runs them itself,
        // the delete on a thread of its own, the paste on the shell's.
        try
        {
            shown = ShellContextMenu.Show(owner, paths, screen, extras, RenameFocused,
                onDelete: permanent => DeletePaths(paths, permanent),
                onPaste: paths.Count == 1 ? () => ShellPaste.ClipboardInto(Handle, paths[0]) : null);
        }
        catch { shown = false; }
        if (!shown) ShowFallbackMenu(screen);
    }

    /// <summary>Rock Preview's own right-click menu, where Windows' can't show; <paramref name="note"/>, greyed at the top, says why.</summary>
    void ShowFallbackMenu(Point screen, string? note = null)
    {
        var m = new ContextMenuStrip();
        if (note is not null) m.Items.AddRange([new ToolStripMenuItem(note) { Enabled = false }, new ToolStripSeparator()]);
        var open = Item("&Open", OpenSelected);
        open.Font = new Font(open.Font, FontStyle.Bold);
        m.Items.AddRange(
        [
            open,
            Item("Open file &location", OpenSelectedPath),
            Item("RShare", OpenRShare),
            new ToolStripSeparator(),
            Item("Copy a&s Path", CopyAsPath),
            Item("Copy &Full Name to Clipboard", CopyFullName),
            Item("Copy Folder Pat&h to Clipboard", CopyPath),
            new ToolStripSeparator(),
            Item("Cu&t", () => CopyFiles(true)),
            Item("&Copy", () => CopyFiles(false)),
            new ToolStripSeparator(),
            Item("&Delete", () => DeleteSelected(false)),
            Item("Rena&me", RenameFocused),
            new ToolStripSeparator(),
            Item("P&roperties", Properties),
        ]);
        ShowTransient(m, screen);
    }

    void ShowBackgroundMenu(Point screen)
    {
        var m = new ContextMenuStrip();
        var sortBy = new ToolStripMenuItem("S&ort by");
        foreach (var key in Enum.GetValues<SortKey>())
        {
            var k = key;
            sortBy.DropDownItems.Add(new ToolStripMenuItem(Columns.SortTitle(k), null, (_, _) => SetSort(k, k == _sort ? _desc : false)) { Checked = k == _sort });
        }
        sortBy.DropDownItems.Add(new ToolStripSeparator());
        sortBy.DropDownItems.Add(new ToolStripMenuItem("&Ascending", null, (_, _) => SetSort(_sort, false)) { Checked = !_desc });
        sortBy.DropDownItems.Add(new ToolStripMenuItem("&Descending", null, (_, _) => SetSort(_sort, true)) { Checked = _desc });
        m.Items.AddRange([sortBy, new ToolStripSeparator(), Item("&Refresh", RefreshResults), Item("Select &All", SelectAll)]);
        ShowTransient(m, screen);
    }

    void ShowHeaderMenu(Point screen)
    {
        if (screen.X == -1 && screen.Y == -1) screen = _list.PointToScreen(Point.Empty);
        var m = new ContextMenuStrip();
        foreach (var c in Columns.All)
        {
            if (c.Key == "name" || !HeaderMenuShows(c)) continue;
            string key = c.Key;
            m.Items.Add(new ToolStripMenuItem(c.MenuTitle ?? c.Title, null, (_, _) => ToggleColumn(key)) { Checked = _cols[key].Visible });
        }
        ShowTransient(m, screen);
    }

    void ShowStatusMenu(Point screen)
    {
        var m = new ContextMenuStrip();
        m.Items.AddRange(
        [
            new ToolStripMenuItem("Match &Case", null, (_, _) => Toggle(() => _matchCase = !_matchCase)) { Checked = _matchCase },
            new ToolStripMenuItem("Match &Whole Word", null, (_, _) => Toggle(() => _wholeWord = !_wholeWord)) { Checked = _wholeWord },
            new ToolStripMenuItem("Match &Path", null, (_, _) => Toggle(() => _matchPath = !_matchPath)) { Checked = _matchPath },
            new ToolStripMenuItem("Match &Diacritics", null, (_, _) => Toggle(() => _diacritics = !_diacritics)) { Checked = _diacritics },
            new ToolStripMenuItem("Enable &Regex", null, (_, _) => Toggle(() => _regex = !_regex)) { Checked = _regex },
            new ToolStripSeparator(),
        ]);
        for (int i = 0; i < Filters.All.Length; i++)
        {
            int fi = i;
            m.Items.Add(new ToolStripMenuItem(Filters.All[i].Name, null, (_, _) => SetFilter(fi)) { Checked = i == _filterIndex });
        }
        ShowTransient(m, screen);
    }

    static void ShowTransient(ContextMenuStrip m, Point screen)
    {
        m.DisposeOnceClosed();
        m.Show(screen);
    }

    // ---- bookmarks / about --------------------------------------------------------------------

    void AddBookmark()
    {
        string def = _search.TextLength > 0 ? _search.Text : "New Bookmark";
        string? name = InputDialog.Show(this, "Add to Bookmarks", "Name:", def, def.Length);
        if (string.IsNullOrWhiteSpace(name)) return;
        _app.Settings.Bookmarks.Add(new Bookmark
        {
            Name = name.Trim(),
            Query = _search.Text,
            Filter = _filterIndex == 0 ? "" : Filters.All[_filterIndex].Name,
            Sort = _sort,
            Descending = _desc,
            MatchCase = _matchCase,
            MatchWholeWord = _wholeWord,
            MatchPath = _matchPath,
            MatchDiacritics = _diacritics,
            Regex = _regex,
            MatchContent = ContentTab().MatchContent,
        });
        _app.BookmarksChanged();
    }

    void OrganizeBookmarks()
    {
        using var f = new BookmarksForm(_app.Settings.Bookmarks);
        if (f.ShowDialog(this) != DialogResult.OK) return;
        _app.Settings.Bookmarks.Clear();
        _app.Settings.Bookmarks.AddRange(f.Result);
        _app.BookmarksChanged();
    }

    void ApplyBookmark(Bookmark b)
    {
        (_matchCase, _wholeWord, _matchPath, _diacritics, _regex) = (b.MatchCase, b.MatchWholeWord, b.MatchPath, b.MatchDiacritics, b.Regex);
        _filterIndex = Filters.IndexOf(b.Filter);
        ApplyBookmarkContent(b);
        _sort = b.Sort;
        _desc = b.Descending;
        _suppress = true;
        try { SetSearch(b.Query); }
        finally { _suppress = false; }
        SyncMenus();
        UpdateSortIndicator();
        RunSearch(SearchReason.NewQuery);
        UpdateStatus();
        FocusSearch(false);
    }

    void ShowAbout()
    {
        var v = typeof(MainForm).Assembly.GetName().Version;
        MessageBox.Show(this,
            $"Rock Preview {v?.ToString(3)}\n\nInstant file name search for Windows, in the spirit of voidtools Everything.\n\n" +
            $"Index: {_app.IndexManager.Index.LiveCount:N0} objects\n.NET {Environment.Version}" + (_app.IsDemo ? "\n\nRunning with the in-memory demo index." : ""),
            "About Rock Preview", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }
}
