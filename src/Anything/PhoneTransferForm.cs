using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using Anything.Core;
using Anything.Core.Phone;
using Anything.Interop;

namespace Anything;

/// <summary>
/// RShare: a QR code that opens a page of this PC's on a phone, where files go both ways (<see cref="PhoneServer"/>).
/// One for the whole program and modeless, so browsing goes on beside it and files can be dragged onto it. This PC can be
/// reached only while it is open: closing it stops everything. It belongs to the window whose button opened it: the
/// hotkey hides and brings back both.
/// </summary>
internal sealed class PhoneTransferForm : Form
{
    const string Title = "RShare";
    const int LogicalWidth = 420, Pad = 20;
    const int QrSide = 220, QrModules = 33 + 2 * QrCode.QuietZone; // every address of ours takes a code of 33 modules

    static PhoneTransferForm? s_open;

    readonly PhoneServer _server = new(Environment.MachineName, PhoneFolders.Downloads());
    readonly System.Windows.Forms.Timer _lookTimer = new() { Interval = 250 }, _networkTimer = new() { Interval = 1000 };
    readonly ToolTip _tips = new();
    readonly QrBox _qr = new();
    readonly Label _how = Words("Scan with your phone's camera. The phone has to be on the same Wi-Fi as this PC.", ContentAlignment.TopCenter);
    readonly TextBox _address = new() { ReadOnly = true, BorderStyle = BorderStyle.None, TextAlign = HorizontalAlignment.Center, AccessibleName = "Address for the phone" };
    readonly ComboBox _networks = new() { DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Network" };
    readonly Label _state = Words("", ContentAlignment.TopCenter);
    readonly Label _public = Words("Windows has this network marked Public and may block the phone.", ContentAlignment.TopCenter);
    readonly LinkLabel _setPrivate = new() { Text = "If it's your own Wi-Fi, set it to Private in Windows Settings.", TextAlign = ContentAlignment.TopCenter, UseMnemonic = false };
    readonly Label _toPhone = Words("To the phone", ContentAlignment.MiddleLeft), _fromPhone = Words("From the phone", ContentAlignment.MiddleLeft);
    readonly FileList _offers = new("Drop files and folders here, or select them in Rock Preview and press RShare.") { AccessibleName = "To the phone", SelectionMode = SelectionMode.MultiExtended };
    readonly FileList _arrivals = new("Files the phone sends show up here.") { AccessibleName = "From the phone" };
    readonly PathLabel _savedIn = new();
    readonly Label _plain = Words("Files go straight between the phone and this PC over your own network, not over the internet. They aren't encrypted on the way, so use a network you trust.", ContentAlignment.TopLeft);
    readonly Button _add = Push("&Add files..."), _remove = Push("&Remove"), _change = Push("&Change..."), _show = Push("&Show in folder"),
                    _newCode = Push("&New code"), _close = Push("Close");

    Form? _window;           // the one it belongs to
    bool _hiddenWithWindow;
    readonly List<Font> _fonts = [];
    Font _text = SystemFonts.MessageBoxFont!, _bold = SystemFonts.MessageBoxFont!, _small = SystemFonts.MessageBoxFont!; // until the first MakeFonts
    int _fontDpi;
    PhoneView? _view;        // what shows now
    PhoneAddress? _on;       // the network the code is for
    string? _problem;        // why there is no code, when the server doesn't say so itself
    Task _starting = Task.CompletedTask; // the last start: they run one after another, so the last one asked for is the one that stays
    int _starts;             // how many so far: what an earlier one says is dropped
    bool _networksShown, _isPublic; // the lines that show only when they are needed
    PhoneAddress? _reached;         // the network a phone got through on
    bool _folderChosen, _stopped;
    IDisposable? _hold;

    static Label Words(string text, ContentAlignment align) => new() { Text = text, TextAlign = align, UseMnemonic = false, AutoEllipsis = true };

    static Button Push(string text) => new() { Text = text, UseVisualStyleBackColor = true };

    internal PhoneTransferForm()
    {
        Text = Title + " - Rock Preview";
        AutoScaleMode = AutoScaleMode.None; // everything is in pixels from DeviceDpi
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MinimizeBox = MaximizeBox = false;
        ShowIcon = ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = _address.BackColor = ExplorerTheme.TitleBar;
        ForeColor = ExplorerTheme.Text;
        _address.ForeColor = _how.ForeColor = _public.ForeColor = _plain.ForeColor = ExplorerTheme.SecondaryText;
        _setPrivate.LinkColor = _setPrivate.ActiveLinkColor = _setPrivate.VisitedLinkColor = ExplorerTheme.Blue;
        CancelButton = _close;

        Controls.AddRange([_qr, _how, _address, _networks, _state, _public, _setPrivate, _toPhone, _add, _remove, _offers,
                           _fromPhone, _show, _savedIn, _change, _arrivals, _plain, _newCode, _close]);
        ActiveControl = _add; // not the address, which would open marked
        _address.Enter += (_, _) => BeginInvoke(_address.SelectAll); // ready to copy
        _networks.SelectionChangeCommitted += (_, _) => Start(_networks.SelectedItem as PhoneAddress);
        _setPrivate.LinkClicked += (_, _) => AnythingApp.OpenWebPage("ms-settings:network-status"); // Windows Settings' network page
        _add.Click += (_, _) => AddFiles();
        _remove.Click += (_, _) => RemoveSelected();
        _offers.SelectedIndexChanged += (_, _) => _remove.Enabled = _offers.SelectedIndices.Count > 0;
        _offers.KeyDown += (_, e) => { if (e.KeyData == Keys.Delete) RemoveSelected(); };
        _change.Click += (_, _) => ChangeFolder();
        _show.Click += (_, _) => ShowArrival();
        _arrivals.MouseDoubleClick += (_, e) => { if (_arrivals.IndexFromPoint(e.Location) >= 0) ShowArrival(); };
        _arrivals.KeyDown += (_, e) => { if (e.KeyData == Keys.Enter) ShowArrival(); };
        _newCode.Click += (_, _) => NewCode();
        _close.Click += (_, _) => Close();
        _remove.Enabled = _show.Enabled = false;
        _how.Visible = _address.Visible = _networks.Visible = _state.Visible = _public.Visible = _setPrivate.Visible = false; // see Look and ShowLines
        SaveIn(_server.Folder);
        _lookTimer.Tick += (_, _) => Look();
        _networkTimer.Tick += (_, _) => { _networkTimer.Stop(); LookAtNetworks(); };
        NetworkChange.NetworkAddressChanged += NetworksChanged;
    }

    // ---- opening -----------------------------------------------------------------------------------------------

    /// <summary>
    /// Opens it for <paramref name="window"/>, or brings the open one there, and puts <paramref name="files"/> on the
    /// phone's list.
    /// </summary>
    /// <param name="under">The button that asked, on the screen: it opens under that.</param>
    /// <param name="folder">The folder open in the window, if any: a new one saves the phone's files there when it can.</param>
    public static void Open(Form window, Rectangle under, string? folder, IReadOnlyList<string> files)
    {
        if (s_open is not { IsDisposed: false } form)
        {
            s_open = form = new PhoneTransferForm();
            form.Attach(window);
            form.Location = Screen.FromControl(window).WorkingArea.Location; // made on that screen, at its scaling
            _ = form.Handle;
            form.PlaceUnder(under);
            form.SaveInOpenFolder(folder);
            form.Start(null);
        }
        else if (!ReferenceEquals(form._window, window))
        {
            form.Attach(window);
            form.PlaceUnder(under);
        }
        form.Offer(files);
        if (!form.Visible) form.Show(window);
        form.Activate();
    }

    /// <summary>
    /// Closes it when it belongs to <paramref name="window"/>, which was closed into the background (Run in background
    /// only hides it): for the user it is closed, so nothing may go on listening.
    /// </summary>
    internal static void CloseFor(Form window)
    {
        if (s_open is { IsDisposed: false } form && ReferenceEquals(form._window, window)) form.Close();
    }

    /// <summary>Whether <paramref name="hwnd"/> is this window, open for <paramref name="window"/> (the hotkey hides both).</summary>
    internal static bool IsOpenFor(Form window, IntPtr hwnd) =>
        s_open is { IsDisposed: false, Visible: true, IsHandleCreated: true } form && form.Handle == hwnd && ReferenceEquals(form._window, window);

    void Attach(Form window)
    {
        if (_window is { } old) old.VisibleChanged -= WindowVisibleChanged;
        _window = window;
        _hiddenWithWindow = false;
        Owner = window;
        window.VisibleChanged += WindowVisibleChanged;
    }

    // Windows doesn't hide an owned window with its owner: hidden by the hotkey, it would leave this one behind alone.
    // What goes on with the phone goes on, as it does while the window is minimized.
    void WindowVisibleChanged(object? sender, EventArgs e)
    {
        if (IsDisposed || _window is not { } window) return;
        if (!window.Visible && Visible)
        {
            _hiddenWithWindow = true;
            Hide();
        }
        else if (window.Visible && _hiddenWithWindow)
        {
            _hiddenWithWindow = false;
            Show();
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Its window closes while another stays open: it goes on with that one.
        if (e.CloseReason == CloseReason.FormOwnerClosing
            && Application.OpenForms.OfType<MainForm>().FirstOrDefault(w => w.Visible && !ReferenceEquals(w, _window)) is { } other) Attach(other);
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        StopAll();
        base.OnFormClosed(e); // a modeless form is disposed by WinForms once closed
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) StopAll(); // the program ends without closing it first
        base.Dispose(disposing);
        if (!disposing) return;
        _lookTimer.Dispose();
        _networkTimer.Dispose();
        _tips.Dispose();
        foreach (var font in _fonts) font.Dispose();
    }

    /// <summary>Stops listening and cuts what is on its way, off this thread: it can take a moment.</summary>
    void StopAll()
    {
        if (_stopped) return;
        _stopped = true;
        _lookTimer.Stop();
        _networkTimer.Stop();
        NetworkChange.NetworkAddressChanged -= NetworksChanged;
        if (_window is { } window) window.VisibleChanged -= WindowVisibleChanged;
        if (ReferenceEquals(s_open, this)) s_open = null;
        // The program doesn't end before that is done: a file that was half here is gone by then.
        var (server, hold) = (_server, _hold ?? ShellProcessReference.Hold());
        _hold = null;
        Task.Run(() =>
        {
            try { server.Dispose(); }
            finally { hold.Dispose(); }
        });
    }

    // ---- the network and the code ------------------------------------------------------------------------------

    /// <summary>Listens with a new code: on <paramref name="wanted"/> when this PC still has that address, otherwise on the likeliest.</summary>
    async void Start(PhoneAddress? wanted)
    {
        int start = ++_starts;
        var work = _starting.ContinueWith(_ => Listen(wanted), TaskScheduler.Default);
        _starting = work;
        var (found, on, problem, isPublic) = await work;
        if (_stopped || start != _starts) return;
        (_on, _problem) = (on, problem);
        FillNetworks(found);
        ShowLines(found.Count > 1, isPublic);
        Look();
        if (!_lookTimer.Enabled) _lookTimer.Start();
    }

    /// <summary>The slow part of <see cref="Start"/>, off this thread: the networks, the one it listens on or why it doesn't, and whether that one is public.</summary>
    (IReadOnlyList<PhoneAddress> Found, PhoneAddress? On, string? Problem, bool IsPublic) Listen(PhoneAddress? wanted)
    {
        var found = PhoneNetwork.Find();
        var on = found.FirstOrDefault(a => a == wanted) ?? found.FirstOrDefault();
        if (on is null)
        {
            _server.Stop();
            return (found, null, "No Wi-Fi or home network found. Connect this PC to the Wi-Fi your phone is on, and the code shows up here.", false);
        }
        // Windows answers in a moment: waited for, so that the window doesn't grow just after the code shows.
        var asked = Task.Run(() => PhoneNetwork.IsPublic(on.AdapterId));
        string? problem = _server.Start(on.Address);
        return (found, on, problem, asked.Wait(500) && asked.Result);
    }

    void NewCode()
    {
        if (_view?.Url is null) Start(_on); // stopped, or never started
        else _server.NewCode();
        Look();
    }

    void FillNetworks(IReadOnlyList<PhoneAddress> found)
    {
        if (!_networks.Items.Cast<PhoneAddress>().SequenceEqual(found))
        {
            _networks.Items.Clear();
            _networks.Items.AddRange([.. found]);
        }
        if (!Equals(_networks.SelectedItem, _on)) _networks.SelectedItem = _on;
    }

    /// <summary>The choice of a network shows only when there is one, and the lines about a public network only on one.</summary>
    void ShowLines(bool networks, bool isPublic)
    {
        bool same = networks == _networksShown && isPublic == _isPublic;
        _networks.Visible = _networksShown = networks;
        _isPublic = isPublic;
        ShowHint();
        if (!same) Relayout();
    }

    /// <summary>Once a phone has got through, Windows blocks nothing on this network. The lines leave their place empty: nothing may jump.</summary>
    void ShowHint() => _public.Visible = _setPrivate.Visible = _isPublic && _reached != _on;

    /// <summary>On a thread of Windows' own, several times in a row while a network comes or goes.</summary>
    void NetworksChanged(object? sender, EventArgs e)
    {
        try { BeginInvoke(() => { if (!_stopped) { _networkTimer.Stop(); _networkTimer.Start(); } }); }
        catch (InvalidOperationException) { } // it has just closed
    }

    async void LookAtNetworks()
    {
        var found = await Task.Run(PhoneNetwork.Find);
        if (_stopped) return;
        // The address has gone, or there is a network at last. One that stopped by itself stays stopped.
        if (_on is null || _view?.Url is not null && !found.Contains(_on)) Start(_on);
        else
        {
            FillNetworks(found);
            ShowLines(found.Count > 1, _isPublic);
        }
    }

    /// <summary>Back from Windows Settings, say, where the network was set to Private.</summary>
    protected override async void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        if (_on is not { } on) return;
        bool isPublic = await Task.Run(() => PhoneNetwork.IsPublic(on.AdapterId));
        if (!_stopped && on == _on) ShowLines(_networksShown, isPublic);
    }

    // ---- what shows --------------------------------------------------------------------------------------------

    void Look()
    {
        if (_stopped) return;
        var (before, now) = (_view, _server.View());
        _view = now;
        if (before is null || now.Url != before.Url)
        {
            _qr.Code = now.Url is null ? null : QrCode.Encode(now.Url);
            _address.Text = now.Url ?? "";
            _how.Visible = _address.Visible = _state.Visible = now.Url is not null;
            _qr.AccessibleName = now.Url is null ? null : "QR code with the address for the phone"; // without it, its text
        }
        _qr.Text = now.Url is null ? _problem ?? now.State : "";
        _state.Text = now.State;
        if (!ReferenceEquals(now.Offers, before?.Offers))
            _offers.Fill(now.Offers.Select(o => new FileRow(o.Id, o.Name, o.Gone ? "No longer there" : o.Sent ? "Sent" : o.IsFolder ? "Folder" : FileOps.FormatByteSize(o.Size))));
        if (!ReferenceEquals(now.Arrivals, before?.Arrivals))
            _arrivals.Fill(now.Arrivals.Select(a => new FileRow(a.Path, a.Name, FileOps.FormatByteSize(a.Size))));
        _remove.Enabled = _offers.SelectedIndices.Count > 0;
        _show.Enabled = _arrivals.Items.Count > 0;
        if (now.Connected && _reached != _on)
        {
            _reached = _on;
            ShowHint();
        }
        // While a phone uses it, an automatic update waits, as it does for a copy.
        if (now is { Url: not null, Connected: true }) _hold ??= ShellProcessReference.Hold();
        else
        {
            _hold?.Dispose();
            _hold = null;
        }
    }

    // ---- files -------------------------------------------------------------------------------------------------

    async void Offer(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;
        string? refused = await Task.Run(() => _server.Offer(paths));
        if (_stopped) return;
        Look();
        if (refused is not null) MessageBox.Show(this, refused, Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    void AddFiles()
    {
        using var dialog = new OpenFileDialog { Title = "Files for the phone", Multiselect = true, RestoreDirectory = true };
        if (dialog.ShowDialog(this) == DialogResult.OK) Offer(dialog.FileNames);
    }

    void RemoveSelected()
    {
        _server.Withdraw([.. _offers.SelectedItems.Cast<FileRow>().Select(r => r.Key)]);
        Look();
    }

    async void SaveInOpenFolder(string? open)
    {
        string folder = await Task.Run(() => PhoneFolders.Choose(open));
        if (!_stopped && !_folderChosen) SaveIn(folder);
    }

    void SaveIn(string folder)
    {
        _server.Folder = folder;
        _savedIn.Text = "Files are saved in " + folder;
        _tips.SetToolTip(_savedIn, folder);
    }

    async void ChangeFolder()
    {
        string folder;
        using (var dialog = new FolderBrowserDialog { Description = "Save the phone's files in", UseDescriptionForTitle = true, InitialDirectory = _server.Folder })
        {
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            folder = dialog.SelectedPath;
        }
        _folderChosen = true;
        bool can = await Task.Run(() => PhoneFolders.CanWrite(folder));
        if (_stopped) return;
        if (can) SaveIn(folder);
        else MessageBox.Show(this, $"Files can't be saved in {folder}. Choose another folder.", Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    /// <summary>The file chosen in the list, or the last one that came, selected in its folder in Rock Preview.</summary>
    void ShowArrival()
    {
        if (_arrivals.Items.Count == 0 || _window is not MainForm window) return;
        window.ShowItem(((FileRow)(_arrivals.SelectedItem ?? _arrivals.Items[0])).Key);
        window.Activate();
    }

    // ---- size and place ----------------------------------------------------------------------------------------

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ExplorerTheme.ApplyFrame(this);
        RegisterDragDrop(Handle, new CopyFirstDropTarget(Handle, _ => this, _ => new DroppedFiles(Offer), dragImage: true, owned: false));
        MakeHandles(this);
        Relayout();
    }

    /// <summary>
    /// Makes every control's own window, the hidden ones' too, before they get their fonts: on a screen with another
    /// scaling than the PC's first, WinForms scales the font a control already has once more when its window is made.
    /// </summary>
    static void MakeHandles(Control parent)
    {
        foreach (Control child in parent.Controls)
        {
            _ = child.Handle;
            MakeHandles(child);
        }
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        RevokeDragDrop(Handle);
        base.OnHandleDestroyed(e);
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        Relayout();
    }

    /// <summary>
    /// One column, for this screen's scaling and what shows now. On a screen too low for all of it the lists get shorter
    /// and the code smaller; when that isn't enough it scrolls.
    /// </summary>
    void Relayout()
    {
        if (!IsHandleCreated) return;
        int S(int v) => LogicalToDeviceUnits(v);
        if (AutoScroll) AutoScrollPosition = Point.Empty; // everything is placed from the top
        SuspendLayout();
        MakeFonts();
        AutoScroll = false;
        var area = Screen.FromHandle(Handle).WorkingArea;
        int room = area.Height - SizeFromClientSize(Size.Empty).Height, height = 0; // without the title bar and the borders
        int module = Math.Max(1, (S(QrSide) + QrModules / 2) / QrModules);
        foreach (var (px, offers, arrivals) in new[] { (module, 4, 3), (module, 3, 2), (S(4), 2, 2) })
        {
            height = Arrange(px, offers, arrivals);
            if (height <= room) break;
        }
        AutoScroll = height > room;
        ClientSize = new Size(S(LogicalWidth) + (AutoScroll ? SystemInformation.GetVerticalScrollBarWidthForDpi(DeviceDpi) : 0), Math.Min(height, room));
        ResumeLayout();
        KeepOnScreen(Bounds, area);
    }

    /// <summary>
    /// For this screen's scaling. None is disposed before the window is: a control given a font that looks like the one
    /// it has keeps the old one, and back on an earlier screen it goes back to the one it had there.
    /// </summary>
    void MakeFonts()
    {
        if (_fontDpi == DeviceDpi) return;
        _fontDpi = DeviceDpi;
        Font Make(int size, FontStyle style)
        {
            var font = new Font(ExplorerTheme.UiFamily, LogicalToDeviceUnits(size), style, GraphicsUnit.Pixel);
            _fonts.Add(font);
            return font;
        }
        Font = _text = Make(13, FontStyle.Regular);
        _state.Font = _toPhone.Font = _fromPhone.Font = _bold = Make(13, FontStyle.Bold);
        _address.Font = _public.Font = _setPrivate.Font = _plain.Font = _small = Make(12, FontStyle.Regular);
    }

    /// <summary>Puts everything in its place and returns the height that takes.</summary>
    int Arrange(int module, int offers, int arrivals)
    {
        int S(int v) => LogicalToDeviceUnits(v);
        int left = S(Pad), width = S(LogicalWidth) - 2 * left, y = S(14);

        void Put(Control control, int height, int after)
        {
            control.SetBounds(left, y, width, height);
            y += height + S(after);
        }

        // A line with its buttons at the right end.
        void Row(Control line, int after, params Button[] buttons)
        {
            int right = left + width, height = S(28);
            foreach (var button in buttons.Reverse())
            {
                button.Size = new Size(TextRenderer.MeasureText(button.Text, _text).Width + S(20), height);
                button.Location = new Point(right - button.Width, y);
                right = button.Left - S(8);
            }
            line.SetBounds(left, y, right - left, height);
            y += height + S(after);
        }

        int Tall(Label label) => label.GetPreferredSize(new Size(width, 0)).Height;

        int side = module * QrModules;
        _qr.SetBounds(left, y, width, side);
        y += side + S(8);
        Put(_how, Tall(_how), 6);
        Put(_address, _address.PreferredHeight, 8);
        if (_networksShown)
        {
            _networks.SetBounds(left + (width - S(260)) / 2, y, S(260), _networks.PreferredHeight);
            y += _networks.Height + S(8);
        }
        Put(_state, 2 * _bold.Height, _isPublic ? 2 : 0); // two lines: most states take one, and nothing may jump
        if (_isPublic)
        {
            Put(_public, Tall(_public), 2);
            Put(_setPrivate, Tall(_setPrivate), 10);
        }
        _offers.ItemHeight = _arrivals.ItemHeight = S(22);
        Row(_toPhone, 6, _add, _remove);
        int edge = _offers.Height - _offers.ClientSize.Height; // with it, whole rows show and no scroll bar comes too early
        Put(_offers, offers * S(22) + edge, 12);
        Row(_fromPhone, 4, _show);
        Row(_savedIn, 6, _change);
        Put(_arrivals, arrivals * S(22) + edge, 12);
        Put(_plain, Tall(_plain), 14);
        _newCode.Size = _close.Size = new Size(S(96), S(32));
        _close.Location = new Point(left + width - _close.Width, y);
        _newCode.Location = new Point(_close.Left - S(8) - _newCode.Width, y);
        return y + _close.Height + S(16);
    }

    static HelpWindowPlacement.Box Box(Rectangle r) => new(r.X, r.Y, r.Width, r.Height);

    /// <summary>Under the button, lined up with its right end, as Help is with the search box: the files at the left stay free to drag.</summary>
    void PlaceUnder(Rectangle button)
    {
        var area = Screen.FromControl(_window!).WorkingArea;
        var at = HelpWindowPlacement.Place(Box(_window!.Bounds), Box(button), Box(area), (Width, Height), (Width, Height), LogicalToDeviceUnits(8));
        KeepOnScreen(new Rectangle(at.X, at.Y, Width, Height), area);
    }

    void KeepOnScreen(Rectangle bounds, Rectangle area)
    {
        var at = HelpWindowPlacement.Clamp(Box(bounds), Box(area));
        Location = new Point(at.X, at.Y);
    }

    // ---- its parts ---------------------------------------------------------------------------------------------

    /// <summary>The QR code, black on white in both themes and with the empty edge phones look for; without one, <see cref="Control.Text"/> says why.</summary>
    sealed class QrBox : Control
    {
        QrCode? _code;

        public QrBox()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            TabStop = false;
            AccessibleRole = AccessibleRole.Graphic;
        }

        [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public QrCode? Code { get => _code; set { _code = value; Invalidate(); } }

        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            if (_code is not { } code)
            {
                const TextFormatFlags wrapped = TextFormatFlags.WordBreak | TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPrefix;
                int height = TextRenderer.MeasureText(g, Text, Font, new Size(Width, 0), wrapped).Height;
                TextRenderer.DrawText(g, Text, Font, new Rectangle(0, (Height - height) / 2, Width, height), ForeColor, wrapped);
                return;
            }
            int modules = code.Size + 2 * QrCode.QuietZone, px = Math.Max(1, Math.Min(Width, Height) / modules);
            int x = (Width - modules * px) / 2, y = (Height - modules * px) / 2;
            g.FillRectangle(Brushes.White, x, y, modules * px, modules * px);
            for (int row = 0; row < code.Size; row++)
                for (int column = 0; column < code.Size; column++)
                    if (code[row, column]) g.FillRectangle(Brushes.Black, x + (column + QrCode.QuietZone) * px, y + (row + QrCode.QuietZone) * px, px, px);
        }
    }

    /// <summary>One line that ends in a path, shortened in its middle when it is too long, so that the folder's own name stays.</summary>
    sealed class PathLabel : Label
    {
        protected override void OnPaint(PaintEventArgs e) => TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, ForeColor,
            TextFormatFlags.PathEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
    }

    /// <summary>A file in one of the lists: its name, and at the right its size or what became of it.</summary>
    sealed record FileRow(string Key, string Name, string Note)
    {
        public override string ToString() => $"{Name}, {Note}"; // what a screen reader says
    }

    /// <summary>A plain list of files; while it is empty, a line that says what comes here.</summary>
    sealed class FileList : ListBox
    {
        readonly Label _hint;

        public FileList(string hint)
        {
            DrawMode = DrawMode.OwnerDrawFixed;
            IntegralHeight = false;
            if (ExplorerTheme.Dark) BorderStyle = BorderStyle.FixedSingle; // the other one is nearly white there
            BackColor = ExplorerTheme.Content;
            ForeColor = ExplorerTheme.Text;
            _hint = new Label { Text = hint, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, ForeColor = ExplorerTheme.SecondaryText, BackColor = BackColor };
            Controls.Add(_hint);
        }

        /// <summary>Shows these files; those that were selected stay so.</summary>
        public void Fill(IEnumerable<FileRow> files)
        {
            var selected = SelectedItems.Cast<FileRow>().Select(r => r.Key).ToHashSet();
            int top = TopIndex;
            BeginUpdate();
            Items.Clear();
            Items.AddRange([.. files]);
            for (int i = 0; i < Items.Count; i++)
                if (selected.Contains(((FileRow)Items[i]).Key)) SetSelected(i, true);
            if (Items.Count > 0) TopIndex = Math.Min(top, Items.Count - 1);
            EndUpdate();
            _hint.Visible = Items.Count == 0;
        }

        protected override void OnDrawItem(DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= Items.Count) return;
            var file = (FileRow)Items[e.Index];
            bool selected = (e.State & DrawItemState.Selected) != 0;
            var selectedText = ExplorerTheme.Dark ? Color.White : SystemColors.HighlightText; // black in WinForms' dark mode
            using (var back = new SolidBrush(selected ? SystemColors.Highlight : BackColor)) e.Graphics.FillRectangle(back, e.Bounds);
            const TextFormatFlags line = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix;
            int note = TextRenderer.MeasureText(e.Graphics, file.Note, Font, Size.Empty, line).Width;
            var (name, end) = (e.Bounds, e.Bounds);
            name.Width -= note;
            (end.X, end.Width) = (name.Right, note);
            TextRenderer.DrawText(e.Graphics, file.Name, Font, name, selected ? selectedText : ForeColor, line | TextFormatFlags.EndEllipsis);
            TextRenderer.DrawText(e.Graphics, file.Note, Font, end, selected ? selectedText : ExplorerTheme.SecondaryText, line);
            e.DrawFocusRectangle();
        }
    }

    /// <summary>Takes files and folders dropped anywhere on the window, only ever as copies: nothing is moved to the phone.</summary>
    [ComVisible(true)]
    sealed class DroppedFiles(Action<IReadOnlyList<string>> take) : IDropTargetNative
    {
        IReadOnlyList<string> _paths = [];

        public int DragEnter(IntPtr data, int keys, POINTL pt, ref int effect)
        {
            _paths = ShellDragDrop.DraggedPaths(data, PhoneServer.MaxOffers + 1);
            return DragOver(keys, pt, ref effect);
        }

        public int DragOver(int keys, POINTL pt, ref int effect)
        {
            effect &= _paths.Count > 0 ? ShellDragDrop.DROPEFFECT_COPY : ShellDragDrop.DROPEFFECT_NONE;
            return 0;
        }

        public int DragLeave() => 0;

        public int Drop(IntPtr data, int keys, POINTL pt, ref int effect)
        {
            DragOver(keys, pt, ref effect);
            if (effect != ShellDragDrop.DROPEFFECT_NONE) take(_paths);
            return 0;
        }
    }

    [DllImport("ole32.dll")] static extern int RegisterDragDrop(IntPtr hwnd, IDropTargetNative target);
    [DllImport("ole32.dll")] static extern int RevokeDragDrop(IntPtr hwnd);
}
