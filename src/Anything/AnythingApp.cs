using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Anything.Core;
using Anything.Core.Indexing;
using Anything.Demo;
using Anything.Interop;

namespace Anything;

/// <summary>
/// Process-wide state: the shared index and search engine, settings, the search windows, the tray icon,
/// the global hotkey and the hidden message window that receives forwarded command lines.
/// </summary>
internal sealed partial class AnythingApp : ApplicationContext
{
    readonly List<MainForm> _windows = [];
    readonly SynchronizationContext _sync;
    readonly MessageWindow _messageWindow;
    MainForm? _lastActive;
    NotifyIcon? _tray;
    NotifyIcon? _notifier; // stands in for the tray icon (turned off) while a notification shows
    FileIndex? _subscribedIndex;
    SettingsForm? _settings;
    GetStartedForm? _welcome;
    UsbPromptForm? _usbPrompt;
    readonly AutoPlayBlocker _autoPlay = new();
    IReadOnlyList<DriveEntry>? _drivesSeen; // the last listing, to tell a USB drive just plugged in
    System.Windows.Forms.Timer? _updateTimer;
    Task<Version?>? _updateCheck;
    Version? _updateNoticeHidden;
    int _changePending, _statePending, _drivesSeq;
    bool _exiting;
    /// <summary>
    /// Windows closed the app (how a Store update closes it, through the Restart Manager, and a sign-out): the Store
    /// copy's restart after an update stays registered. Any other exit is the user's, and takes it back.
    /// </summary>
    bool _closedByWindows;

    public AppSettings Settings { get; }
    public IIndexManager IndexManager { get; }
    public ISearchEngine SearchEngine { get; }
    public bool IsDemo { get; }
    public Icon AppIcon { get; }
    public string? HotkeyError { get; private set; }
    public bool Exiting => _exiting;
    public IReadOnlyList<MainForm> Windows => _windows;
    /// <summary>
    /// The drives Windows had when they were last listed (at startup, when index settings change, and when a fresh look
    /// at a folder's drive found the list old); empty until then.
    /// </summary>
    public IReadOnlyList<DriveEntry> KnownDrives { get; private set; } = [];
    /// <summary>Drives that Folders › Leave these folders out leaves out whole and that would be searched otherwise (the windows' bar).</summary>
    public IReadOnlyList<string> LeftOutDrives { get; private set; } = [];

    public static AnythingApp? Create(CommandLine cmd)
    {
        // Run as administrator, the user's mapped network drives aren't in this session: connect them again while the
        // index loads (see AwaitReconnectedDrives).
        Task<IReadOnlyList<string>>? reconnect = !cmd.Demo && Program.IsElevated() ? Task.Run(Drives.ReconnectHiddenMappings) : null;
        IIndexManager index;
        ISearchEngine engine;
        try
        {
            if (cmd.Demo)
            {
                index = new DemoIndexManager();
                engine = new DemoContentEngine(new DemoSearchEngine());
            }
            else
            {
                // The Store's copy says only that it scans folders: its helper is opt-in, and its own bar offers it.
                index = Services.CreateIndexManager(canTurnOnInstantIndexing: !StorePackage.IsInstalled);
                engine = Services.CreateSearchEngine();
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Rock Preview could not start its indexing services.\n\n{ex.Message}\n\nRun with --demo to try the interface with a sample index.",
                "Rock Preview", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return null;
        }
        return new AnythingApp(cmd, index, engine, reconnect);
    }

    /// <summary>
    /// Run as administrator: gives the user's network drives being connected again (<see cref="Drives.ReconnectHiddenMappings"/>)
    /// a few seconds before the index plans, so it has them under their letters as before, not as shares to scan again.
    /// One whose server takes longer comes in later: the index sees its letter then, and This PC and the navigation pane
    /// are told it was added.
    /// </summary>
    static void AwaitReconnectedDrives(Task<IReadOnlyList<string>>? reconnect)
    {
        if (reconnect is null) return;
        try { reconnect.Wait(TimeSpan.FromSeconds(3)); } catch (AggregateException) { }
        reconnect.ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully) return;
            foreach (string root in t.Result) SHChangeNotify(0x00000100 /* SHCNE_DRIVEADD */, 0x0005 /* SHCNF_PATHW */, root, IntPtr.Zero);
        }, TaskScheduler.Default);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern void SHChangeNotify(int wEventId, uint uFlags, string dwItem1, IntPtr dwItem2);

    AnythingApp(CommandLine cmd, IIndexManager index, ISearchEngine engine, Task<IReadOnlyList<string>>? reconnect = null)
    {
        _sync = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        IsDemo = cmd.Demo;
        IndexManager = index;
        SearchEngine = engine;
        Settings = AppSettings.Load(AppSettings.DefaultPath(cmd.Demo));
        if (!cmd.Demo && !StorePackage.IsInstalled) ExplorerReplacement.RepairIfMissing(Environment.ProcessPath); // folders must never point at a deleted copy
        AppIcon = LoadIcon();

        ShellInfo.Initialize();
        ShellInfo.IconsResolved += () => Post(() => { foreach (var w in _windows) w.OnIconsResolved(); });
        DiskDates.Resolved += () => Post(() => { foreach (var w in _windows) w.OnDatesResolved(); });

        _messageWindow = new MessageWindow(this, Program.MessageWindowTitle + (cmd.Demo ? ".Demo" : ""));

        IndexManager.StateChanged += OnStateChangedBackground;
        SubscribeIndex();
        if (!cmd.Demo) LoadRunHistory();
        AwaitReconnectedDrives(reconnect);
        HoldPlanningForHelper(cmd); // the Store copy's helper, switched on: its answer decides how the drives are read
        try { IndexManager.Start(Settings.Index); }
        catch (Exception ex)
        {
            MessageBox.Show($"Indexing could not be started.\n\n{ex.Message}", "Rock Preview", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        SubscribeIndex();
        // A card put in, a drive unlocked or a SUBST made: the folder bar's reasons follow the drives the index sees.
        IndexManager.DrivesChanged += () => Post(RefreshDrives);

        UpdateTray();
        RegisterHotkey();
        StartContent();
        StartThumbnails();
        HandleCommandLine(cmd, initial: true);
        NoteVersionRun();
        StartUpdateChecks();
        StartNightlyUpdates();
        CheckServiceVersion();
        RefreshDrives();
        _autoPlay.Set(Settings.UsbPrompt && !IsDemo);
        QueueJumpList();
        KeepSendTo();
    }

    /// <summary>
    /// RShare in File Explorer's Send to menu (<see cref="SendToMenu"/>): the installed copy puts it there, once per user.
    /// Not one that runs as administrator, where RShare doesn't work, nor while it isn't known whether it was done before.
    /// </summary>
    void KeepSendTo()
    {
        if (StorePackage.IsInstalled || InstalledCopy is null || Program.IsElevated() || Settings.LoadProblem is not null
            || Environment.ProcessPath is not { } exe) return;
        bool made = Settings.SendToMade;
        Task.Run(() =>
        {
            try { SendToMenu.KeepUp(exe, made); }
            catch (Exception) { return; } // tried again at the next start
            if (!made) Post(() => { Settings.SendToMade = true; Settings.Save(); });
        });
    }

    // ---- the taskbar button's jump list ---------------------------------------------------------

    System.Windows.Forms.Timer? _jumpListTimer;
    bool _jumpListBusy;

    /// <summary>
    /// A folder was opened (or Rock Preview started): a few seconds later the taskbar button's jump list shows the
    /// folders and files opened lately, newest at the bottom.
    /// </summary>
    public void QueueJumpList()
    {
        if (IsDemo || _exiting) return;
        if (_jumpListTimer == null)
        {
            _jumpListTimer = new System.Windows.Forms.Timer { Interval = 3000 };
            _jumpListTimer.Tick += (_, _) => { _jumpListTimer.Stop(); _ = UpdateJumpListAsync(); };
        }
        _jumpListTimer.Stop();
        _jumpListTimer.Start();
    }

    async Task UpdateJumpListAsync()
    {
        if (_jumpListBusy || _exiting || StorePackage.LaunchPath is not { } exe) return;
        _jumpListBusy = true;
        try
        {
            string recentFolder = Environment.GetFolderPath(Environment.SpecialFolder.Recent);
            var recent = await Task.Run(() => RecentFiles.Read(recentFolder, lnk => Shortcuts.Read(lnk)?.Path,
                p => File.Exists(p) || Directory.Exists(p), Shortcuts.JumpListItems));
            if (!_exiting) Shortcuts.UpdateJumpList(recent, exe);
        }
        catch (Exception) { }
        finally { _jumpListBusy = false; }
    }

    /// <summary>
    /// The installed service's release when it is older than this one (an update that couldn't replace it, or one from
    /// before updates did): the windows' info bar offers to update it. Null when it is current or not installed.
    /// </summary>
    public Version? OutdatedService { get; private set; }

    /// <summary>Looks at the installed service (off the UI thread: the service manager can be slow to answer).</summary>
    void CheckServiceVersion()
    {
        if (IsDemo || StorePackage.IsInstalled) return; // the Store's copy never installs the service (a service left by Setup still serves it)
        Task.Run(() =>
        {
            Version? old = null;
            try { if (IndexService.NeedsUpdate()) old = IndexService.InstalledProgramVersion() ?? new Version(0, 0); }
            catch (Exception) { }
            Post(() =>
            {
                OutdatedService = old;
                foreach (var w in _windows) w.OnIndexStateChanged();
            });
        });
    }

    static Icon LoadIcon()
    {
        try
        {
            using var s = typeof(AnythingApp).Assembly.GetManifestResourceStream("RockPreview.ico");
            if (s is not null) return new Icon(s);
        }
        catch { }
        return (Icon)SystemIcons.Application.Clone();
    }

    public string Title => IsDemo ? "Rock Preview (Demo)" : "Rock Preview";

    /// <summary>The global hotkey registered right now ("Alt+X"), or null when none is set or it's taken.</summary>
    public string? ActiveHotkey { get; private set; }

    /// <summary>The name followed by the key that opens it from anywhere: "Rock Preview (Alt+X)".</summary>
    public string TitleWithHotkey => ActiveHotkey is not { } h ? Title : IsDemo ? $"Rock Preview (Demo, {h})" : $"Rock Preview ({h})";

    public void Post(Action a) => _sync.Post(_ => { try { a(); } catch (ObjectDisposedException) { } }, null);

    // ---- run history ----------------------------------------------------------------------------

    /// <summary>"Run History.csv" beside the settings, as Everything keeps it beside Everything.ini.</summary>
    public static string RunHistoryPath => Path.Combine(Path.GetDirectoryName(AppSettings.DefaultPath(false))!, "Run History.csv");

    /// <summary>Everything's own run history, which <see cref="ImportEverythingRunHistory"/> brings in.</summary>
    public static string EverythingRunHistoryPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Everything", "Run History.csv");

    void LoadRunHistory()
    {
        var history = IndexManager.Index.RunHistory;
        history.Load(RunHistoryPath);
        history.Changed += OnRunHistoryChanged;
    }

    void OnRunHistoryChanged()
    {
        // Saved at once (a small file); the windows search again to show the new counts.
        try { IndexManager.Index.RunHistory.Save(RunHistoryPath); } catch (Exception) { }
        OnIndexChangedBackground();
    }

    /// <summary>Counts a run of each path opened from the results (Run Count, Date Run), unless run history is off.</summary>
    public void RecordRuns(IEnumerable<string> paths)
    {
        if (IsDemo || !Settings.RunHistoryEnabled) return;
        long now = DateTime.UtcNow.ToFileTimeUtc();
        foreach (var p in paths) IndexManager.Index.RunHistory.Increment(p, now);
    }

    /// <summary>Adds Everything's run history to ours (higher count and later date win). Returns how many files changed, -1 when there is none.</summary>
    public int ImportEverythingRunHistory()
    {
        if (IsDemo || !File.Exists(EverythingRunHistoryPath)) return -1;
        return IndexManager.Index.RunHistory.Import(EverythingRunHistoryPath);
    }

    // ---- index events -------------------------------------------------------------------------

    void SubscribeIndex()
    {
        var idx = IndexManager.Index;
        if (ReferenceEquals(idx, _subscribedIndex)) return;
        if (_subscribedIndex is not null) _subscribedIndex.Changed -= OnIndexChangedBackground;
        _subscribedIndex = idx;
        if (idx is not null) idx.Changed += OnIndexChangedBackground;
    }

    void OnIndexChangedBackground()
    {
        if (Interlocked.Exchange(ref _changePending, 1) != 0) return;
        Post(() =>
        {
            Volatile.Write(ref _changePending, 0);
            foreach (var w in _windows.ToArray()) w.OnIndexChanged();
            EstimateThumbnails(); // only when indexing is complete and the index has changed much
        });
    }

    void OnStateChangedBackground()
    {
        if (Interlocked.Exchange(ref _statePending, 1) != 0) return;
        Post(() =>
        {
            Volatile.Write(ref _statePending, 0);
            SubscribeIndex();
            foreach (var w in _windows.ToArray()) w.OnIndexStateChanged();
            EstimateThumbnails();
        });
    }

    // ---- command line / windows ----------------------------------------------------------------

    public void HandleCommandLine(CommandLine cmd, bool initial)
    {
        if (_exiting) return;
        if (cmd.Exit) { ExitApp(); return; }
        if (StartsInTray(cmd))
        {
            if (initial) return; // start hidden in the tray
        }
        if (cmd.Explorer)
        {
            // Started in place of File Explorer (Win+E, opening a folder or drive): a new tab there in the window used
            // last, like Explorer's "open folders in a new tab", or (Settings › General) a new window, like Explorer's.
            if (Settings.OpenFoldersInTabs && RecentWindow() is { } recent)
            {
                recent.NewTab(cmd.Path);
                ShowWindow(recent);
                return;
            }
            // Placed from a window on screen; with none (all closed into the background), on the monitor it was opened on.
            var ew = CreateWindow(RecentWindow());
            ew.OpenAsExplorer(cmd.Path);
            ShowWindow(ew);
            return;
        }
        MainForm w = cmd.NewWindow && _windows.Count > 0 && !initial
            ? CreateWindow(RecentWindow())
            : _lastActive ?? _windows.LastOrDefault() ?? CreateWindow(null);
        if (cmd.Path is null && cmd.Select is null) FreshIfClosed(w);
        if (cmd.Search is not null) w.SetSearch(cmd.Search);
        ShowWindow(w);
        if (cmd.Select is not null) w.ShowItem(cmd.Select); // -select / explorer's /select,: the folder with the item selected
        else if (cmd.Path is not null && cmd.Search is not null) w.BrowseTo(cmd.Path); // the words are looked for in it
        else if (cmd.Path is not null) w.OpenFolder(cmd.Path); // the folder itself: a search left in the window closes
        if (cmd.RShare is not null) w.OpenRShare(cmd.RShare); // File Explorer's Send to › RShare
    }

    /// <summary>Started with Windows (-startup) with nothing to show: the first start stays in the tray, with no window.</summary>
    static bool StartsInTray(CommandLine cmd) =>
        cmd.Startup && cmd.Search is null && cmd.Path is null && cmd.Select is null && cmd.RShare is null && !cmd.NewWindow && !cmd.Explorer;

    /// <summary>
    /// A window whose last tab was closed (nothing left open in it) comes back as a new one opens: one tab where File
    /// Explorer opens ("Open File Explorer to"). Closed with its own ×, or hidden by the hotkey, it comes back as it was.
    /// </summary>
    static void FreshIfClosed(MainForm w)
    {
        if (!w.ClosedToBackground) return;
        w.ClosedToBackground = false;
        w.StartAfresh();
    }

    /// <summary>The window used last among those on screen (a window closed into the background doesn't count).</summary>
    MainForm? RecentWindow() => _lastActive is { Visible: true, IsDisposed: false } w ? w : _windows.LastOrDefault(x => x.Visible);

    /// <summary>A window was made already in this run: the next one isn't the app starting (it opens on the monitor it was opened on).</summary>
    public bool MadeAWindow { get; private set; }

    /// <summary>A new window, like <paramref name="source"/>; with <paramref name="tab"/>, for that tab from <paramref name="source"/> (not shown yet).</summary>
    public MainForm CreateWindow(MainForm? source, MainForm.FolderTab? tab = null)
    {
        var w = new MainForm(this, source, tab);
        MadeAWindow = true;
        _windows.Add(w);
        w.Activated += (_, _) => _lastActive = w;
        w.FormClosed += (_, _) =>
        {
            _windows.Remove(w);
            if (_lastActive == w) _lastActive = _windows.LastOrDefault();
            if (_windows.Count == 0 && !_exiting && !Settings.RunInBackground) ExitApp();
        };
        _lastActive ??= w;
        return w;
    }

    /// <summary>A new window (Ctrl+N), on the folder of <paramref name="source"/>'s active tab, as Explorer's Ctrl+N.</summary>
    public void NewWindow(MainForm? source)
    {
        if (source is { IsDisposed: false }) source.OpenInNewWindow();
        else ShowWindow(CreateWindow(null));
    }

    public void ShowWindow(MainForm w)
    {
        if (!w.Visible) w.Show();
        // SW_RESTORE, not WindowState = Normal: a window minimized from maximized comes back maximized, as Explorer's do.
        if (Native.IsIconic(w.Handle)) Native.ShowWindow(w.Handle, Native.SW_RESTORE);
        w.Activate();
        BringToFront(w.Handle);
        w.FocusSearch(selectAll: true);
        _lastActive = w;
        ShowWelcomeOnce();
        if (!_toldUnread) Post(TellUnreadOnce);
        if (!_helperTried) Post(StartIndexHelperOnce); // the Store copy's helper, once the window is up
    }

    bool _toldUnread;

    /// <summary>
    /// The settings or the run history couldn't be read (<see cref="SafeTextFile"/>): said once, over the first window, as
    /// their file is left as it is and nothing changed in this run is kept in it.
    /// </summary>
    void TellUnreadOnce()
    {
        if (_toldUnread || _exiting || _lastActive is not { IsDisposed: false } owner) return;
        _toldUnread = true;
        string? settings = Settings.LoadProblem, history = IsDemo ? null : IndexManager.Index.RunHistory.LoadProblem;
        if ((settings ?? history) is not { } problem) return;
        string what = settings is null ? "run history" : history is null ? "settings" : "settings and run history";
        var again = new TaskDialogButton("Start again");
        var page = new TaskDialogPage
        {
            Caption = Title,
            Heading = $"Your {what} couldn't be read",
            Text = problem + "\n\nThey are left as they are on the disk, so nothing you change in them now is kept. If another program was only " +
                   "using them for a moment, starting Rock Preview again brings them back.",
            Icon = TaskDialogIcon.Warning,
            DefaultButton = again,
        };
        page.Buttons.Add(again);
        page.Buttons.Add(new TaskDialogButton("Continue"));
        if (TaskDialog.ShowDialog(owner, page) == again) Restart();
    }

    /// <summary>
    /// Puts a window in front. Windows can refuse when the request came from the background (a second launch, Win+E):
    /// then, for that call only, the app shares input with the window in front, which lets it take the foreground.
    /// </summary>
    static void BringToFront(IntPtr hwnd)
    {
        if (Native.SetForegroundWindow(hwnd) || Native.GetForegroundWindow() == hwnd) return;
        IntPtr fg = Native.GetForegroundWindow();
        // Sharing input with a window that isn't responding would hang this app's windows until it answers.
        if (fg == IntPtr.Zero || Native.IsHungAppWindow(fg)) return;
        uint front = Native.GetWindowThreadProcessId(fg, out _), self = Native.GetCurrentThreadId();
        if (front == 0 || front == self || !Native.AttachThreadInput(self, front, true)) return;
        try { Native.SetForegroundWindow(hwnd); }
        finally { Native.AttachThreadInput(self, front, false); }
    }

    /// <summary>The last window, in front with its search box focused; <paramref name="everything"/> (Alt+X) = ready to search everything.</summary>
    public void ShowSearchWindow(bool everything = false)
    {
        var w = _lastActive ?? _windows.LastOrDefault() ?? CreateWindow(null);
        FreshIfClosed(w);
        if (everything) w.SearchEverything();
        ShowWindow(w);
    }

    /// <summary>Called from MainForm.FormClosing. Decides between closing, hiding to the background and exiting.</summary>
    public void OnWindowClosing(MainForm w, FormClosingEventArgs e)
    {
        w.SaveStateTo(Settings);
        if (_exiting || w.ForceClose) return;
        if (e.CloseReason is CloseReason.WindowsShutDown or CloseReason.TaskManagerClosing)
        {
            if (e.CloseReason == CloseReason.WindowsShutDown) _closedByWindows = true;
            e.Cancel = true;
            Post(ExitApp);
            return;
        }
        Settings.Save();
        bool othersVisible = _windows.Any(x => x != w && x.Visible);
        if (othersVisible) return; // just close this one
        e.Cancel = true;
        if (Settings.RunInBackground)
        {
            // Closed, though only hidden: its Help window (F1) closes with it rather than coming back when it is shown.
            SearchSyntaxForm.CloseFor(w);
            PhoneTransferForm.CloseFor(w); // and nothing goes on listening for a phone
            w.Hide();
            Post(UpdateAutomaticallyIfIdle); // a new version waiting goes in now, while nothing is open
            foreach (var other in _windows.Where(x => x != w && !x.Visible).ToArray())
            {
                other.ForceClose = true;
                other.Close();
            }
        }
        else
        {
            Post(ExitApp);
        }
    }

    public void ExitApp()
    {
        if (_exiting) return;
        _exiting = true;
        // The user quit: a Store update must not start the app again, now or while the process still finishes the shell's
        // work after its windows have gone (Program.EndWithoutUnloading). Closed by Windows (a Store update), it comes back.
        if (StorePackage.IsInstalled && !IsDemo && !_closedByWindows) StorePackage.UnregisterRestartAfterUpdate();
        _updateCts?.Cancel(); // an Update now still downloading stops (its partial file is deleted)
        foreach (var w in _windows.Where(x => x != _lastActive)) w.SaveStateTo(Settings);
        _lastActive?.SaveStateTo(Settings);
        Settings.Save();
        foreach (var w in _windows.ToArray())
        {
            try { w.Close(); w.Dispose(); } catch { }
        }
        if (_tray is not null) { _tray.Visible = false; _tray.Dispose(); _tray = null; }
        _updateTimer?.Dispose();
        CloseNotifier();
        _welcome?.Close();
        _usbPrompt?.Close();
        _autoPlay.Dispose();
        _jumpListTimer?.Dispose();
        _nightlyTimer?.Dispose();
        _messageWindow.UnregisterHotkey();
        _messageWindow.DestroyHandle();
        StopThumbnailEstimate();
        StopContent();
        try { IndexManager.Save(); } catch { }
        try { IndexManager.Dispose(); } catch { }
        // The Store copy's helper goes now, its drives let go of: not later, with this process (which can linger over the
        // shell's work), where a restarted copy could find it still answering.
        StopIndexHelper();
        _helperWatch?.Dispose();
        // The thumbnail service last: nothing above needs it, and nothing it does at its end may cut the index's save short.
        StopThumbnails();
        ExitThread();
    }

    /// <summary>Saves everything, exits and starts again (used to apply settings that only take effect at startup).</summary>
    public void Restart()
    {
        var args = new List<string> { "-restarted" };
        if (IsDemo) args.Add("--demo");
        if (Program.Relaunch(args)) ExitApp();
    }

    /// <summary>
    /// Turns on instant indexing for good: installs (or updates: stops, replaces and starts again) the Rock Preview
    /// service (Windows asks for permission this once), then restarts indexing from the database so the drives are read
    /// through it: what offline network drives had is kept, and everything stays searchable meanwhile. Rock Preview
    /// itself keeps running as a normal app. The Store's copy starts its helper instead (<see cref="TurnOnIndexHelper"/>):
    /// a package can't leave a service behind, and its window may not run as administrator (Microsoft refused it
    /// allowElevation).
    /// </summary>
    public async void TurnOnInstantIndexing(IWin32Window? owner)
    {
        if (IsDemo) return;
        if (StorePackage.IsInstalled) { TurnOnIndexHelper(); return; }
        int code;
        if (Program.IsElevated())
        {
            code = await Task.Run(() =>
            {
                try { IndexService.Install(System.Security.Principal.WindowsIdentity.GetCurrent().User!); return 0; }
                catch (Exception) { return 1; }
            });
        }
        else
        {
            string user = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
            code = await Task.Run(() => Program.RunElevatedAndWait(["-installservice", "-for", user]));
        }
        if (code == -1) return; // the permission prompt was declined: nothing changed
        if (code != 0)
        {
            MessageBox.Show(owner, "Rock Preview couldn't turn on instant indexing.", "Rock Preview", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        OutdatedService = null;
        for (int i = 0; i < 40 && !Anything.Core.Indexing.VolumeService.IsRunning(); i++) await Task.Delay(250);
        try { IndexManager.Start(Settings.Index); }
        catch (Exception ex)
        {
            MessageBox.Show(owner, $"Unable to restart indexing.\n\n{ex.Message}", "Rock Preview", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        SubscribeIndex();
        foreach (var w in _windows) w.OnIndexStateChanged();
    }

    /// <summary>Tools › Run as Administrator: restarts elevated. Not in the Store's copy, whose package may not ask for it.</summary>
    public void RestartElevated()
    {
        if (StorePackage.IsInstalled) return;
        var args = new List<string> { "-restarted" };
        if (IsDemo) args.Add("--demo");
        if (Program.RelaunchElevated(args)) ExitApp();
    }

    // ---- tray / hotkey / options ------------------------------------------------------------

    public void UpdateTray()
    {
        if (Settings.ShowTrayIcon)
        {
            if (_tray is not null) return;
            var menu = new ContextMenuStrip();
            var show = new ToolStripMenuItem("&Search Rock Preview...", null, (_, _) => ShowSearchWindow(everything: true)) { ShortcutKeyDisplayString = ActiveHotkey };
            show.Font = new Font(show.Font, FontStyle.Bold);
            menu.Items.Add(show);
            menu.Items.Add(new ToolStripMenuItem("&New Search Window", null, (_, _) => ShowWindow(CreateWindow(_lastActive)))); // the search box focused, as before Ctrl+N's folder window
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("&Settings...", null, (_, _) => ShowSettings(null)));
            menu.Items.Add(new ToolStripMenuItem("", null, (_, _) => { if (CanUpdateInApp) UpdateNow(); else OpenReleasePage(); }) { Name = "update", Visible = false });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("E&xit", null, (_, _) => ExitApp()));
            _tray = new NotifyIcon
            {
                Icon = new Icon(AppIcon, SystemInformation.SmallIconSize),
                Text = TitleWithHotkey,
                ContextMenuStrip = menu,
                Visible = true,
            };
            _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowSearchWindow(); };
            _tray.MouseDoubleClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowSearchWindow(); };
            _tray.BalloonTipClicked += (_, _) => OpenReleasePage(); // its only notification: a new version
            UpdateTrayNotice();
        }
        else if (_tray is not null)
        {
            _tray.Visible = false;
            _tray.Dispose();
            _tray = null;
        }
    }

    public void RegisterHotkey()
    {
        _messageWindow.UnregisterHotkey();
        HotkeyError = null;
        ActiveHotkey = null;
        if (Hotkey.TryParse(Settings.Hotkey, out uint mods, out Keys key))
        {
            // The demo leaves the hotkey to a normal copy that is running (it would only take it away from it).
            bool leaveToRunningCopy = IsDemo && Program.RunningInstanceId() is int other && other != Environment.ProcessId;
            if (leaveToRunningCopy) { }
            else if (_messageWindow.RegisterHotkey(mods, key)) ActiveHotkey = Hotkey.Format(mods, key);
            else if (!HeldByAnotherCopy())
                HotkeyError = $"The hotkey {Settings.Hotkey} is already in use by another program. Choose another in Settings › Keyboard.";
        }
        else if (Settings.Hotkey.Length > 0) // from before a key alone was refused, or typed into the settings file
            HotkeyError = $"{Settings.Hotkey} can't be the hotkey: it needs Ctrl, Alt or the Windows key with it. Choose another in Settings › Keyboard.";
        if (_tray is not null)
        {
            _tray.Text = TitleWithHotkey;
            if (_tray.ContextMenuStrip?.Items[0] is ToolStripMenuItem show) show.ShortcutKeyDisplayString = ActiveHotkey;
        }
        foreach (var w in _windows) w.UpdateTitle();
    }

    /// <summary>
    /// Whether another copy of Rock Preview (a demo next to the normal one, or the normal one next to a demo)
    /// is running: then the hotkey is ours already, not another program's, and there is nothing to complain about.
    /// </summary>
    bool HeldByAnotherCopy()
    {
        int self = Environment.ProcessId;
        return Program.RunningInstanceId() is int normal && normal != self
               || Program.RunningInstanceId(demo: true) is int demo && demo != self;
    }

    /// <summary>Releases the hotkey while Options records a new one, so that pressing it there is seen.</summary>
    public void SuspendHotkey() => _messageWindow.UnregisterHotkey();

    /// <summary>Something the getting-started window teaches was just done.</summary>
    public event Action<GettingStarted>? StepTried;

    public void Tried(GettingStarted step) => StepTried?.Invoke(step);

    internal void OnHotkey()
    {
        IntPtr fg = Native.GetForegroundWindow();
        // The Help window (F1) or RShare in front counts as its window: the hotkey hides both (they go with their window).
        var active = _windows.FirstOrDefault(x => x.Visible && x.IsHandleCreated
            && (x.Handle == fg || SearchSyntaxForm.IsHelpOf(x, fg) || PhoneTransferForm.IsOpenFor(x, fg)));
        if (active is not null) active.Hide();
        else ShowSearchWindow(everything: true);
        Tried(active is null ? GettingStarted.Show : GettingStarted.Hide);
    }

    /// <summary>
    /// Once per user, the first time a window opens (normally right after setup): the getting-started window in the
    /// corner of the screen. After an update whose tour has new steps, the first window to open shows those, however it
    /// opens (the hotkey, a folder, the tray), so updating never skips them.
    /// </summary>
    void ShowWelcomeOnce()
    {
        if (IsDemo || _welcome is not null || Settings.LoadProblem is not null) return; // not known whether it was shown
        if (!Settings.WelcomeShown)
        {
            if (ActiveHotkey is null) return;
            Settings.WelcomeShown = true;
            Settings.TourSeen = GetStartedForm.TourVersion;
            Settings.Save();
            Post(ShowGetStarted);
        }
        else if (Settings.TourSeen < GetStartedForm.TourVersion)
        {
            int seen = Settings.TourSeen;
            Settings.TourSeen = GetStartedForm.TourVersion;
            Settings.Save();
            Post(() => ShowTour(newSince: seen));
        }
    }

    /// <summary>The getting-started window (Help › Get Started, Settings › About).</summary>
    public void ShowGetStarted() => ShowTour(newSince: null);

    /// <summary>The whole tour, or (after an update) only the steps newer than <paramref name="newSince"/>.</summary>
    void ShowTour(int? newSince)
    {
        if (_exiting) return;
        if (_welcome is { IsDisposed: false }) return;
        _welcome = new GetStartedForm(this, ActiveHotkey ?? (Settings.Hotkey.Length > 0 ? Settings.Hotkey : "the hotkey"), newSince);
        _welcome.FormClosed += (_, _) => _welcome = null;
        _welcome.ShowNear(_lastActive);
    }

    // ---- starting with Windows, offered once (the Store copy) ------------------------------------

    bool _startupOfferLooked;

    /// <summary>The offer to start with Windows showed in this run: the bar offering instant indexing waits for another start.</summary>
    public bool StartupOfferedThisRun { get; private set; }

    /// <summary>
    /// Asked by each window as it opens; true for the first window of the run only, when it is to offer starting with
    /// Windows: the Store copy, where it's off unless turned on (the package's startup task), once ever. Without it the
    /// shortcut does nothing after each restart of the PC, and each start catches up on the drives first. A start in the
    /// tray (with Windows) has it on already. Kept as made at once, answered or not: an offer left unanswered must not
    /// come back at every start and hold back the bar offering instant indexing each time (Settings › General has it).
    /// </summary>
    public bool TakeStartupOffer()
    {
        if (_startupOfferLooked) return false;
        _startupOfferLooked = true;
        StartupOfferedThisRun = StorePackage.IsInstalled && !IsDemo && !Settings.StartWithWindows && !Settings.StoreStartupOffered;
        if (StartupOfferedThisRun)
        {
            Settings.StoreStartupOffered = true;
            Settings.Save();
        }
        return StartupOfferedThisRun;
    }

    /// <summary>
    /// The offer's answer (Settings › General keeps the switch). Turn on returns whether Windows starts Rock Preview with
    /// Windows now: not when Task Manager › Startup apps turned it off, which only the user can undo there.
    /// </summary>
    public bool AnswerStartupOffer(bool turnOn)
    {
        if (!turnOn) return false;
        Settings.StartWithWindows = true;
        Settings.ApplyStartWithWindows(); // what Windows did
        Settings.Save();
        return Settings.StartWithWindows;
    }

    // ---- new versions -------------------------------------------------------------------------

    public static Version CurrentVersion => typeof(AnythingApp).Assembly.GetName().Version is { } v
        ? new Version(v.Major, v.Minor, Math.Max(0, v.Build)) : new Version(1, 0, 0);

    /// <summary>A newer Rock Preview on GitHub (from the latest check), or null.</summary>
    public Version? NewVersion { get; private set; }

    /// <summary>Whether windows show the new-version bar ("Not now" hides it until Rock Preview starts again).</summary>
    public bool ShowUpdateNotice => NewVersion is not null && NewVersion != _updateNoticeHidden;

    // ---- Update now --------------------------------------------------------------------------

    /// <summary>Where Update now keeps the installers it downloads (deleted once they are this version or older).</summary>
    static string UpdatesFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Setup.DataFolderName, "Updates");

    Setup.Installed? _installedCopy;
    bool _installedLooked;

    /// <summary>The installation this copy runs from (where its Settings › Apps entry says), or null (portable, another folder, the demo).</summary>
    Setup.Installed? InstalledCopy
    {
        get
        {
            if (IsDemo) return null;
            if (!_installedLooked)
            {
                _installedLooked = true;
                _installedCopy = Setup.FindInstalled() is { } inst && Environment.ProcessPath is { } exe
                    && AppSettings.SamePath(Path.GetDirectoryName(exe) ?? "", inst.Folder) ? inst : null;
            }
            return _installedCopy;
        }
    }

    /// <summary>
    /// Update now can update this copy: it is the installed one. A portable copy, a copy in another folder and the demo get
    /// the release page instead.
    /// </summary>
    public bool CanUpdateInApp => InstalledCopy is not null;

    /// <summary>Update now's download: the share received (0 to 1) while it runs, else null.</summary>
    public double? UpdateProgress { get; private set; }

    /// <summary>Why the last Update now stopped, as a sentence (shown in the bar until it is tried again), or null.</summary>
    public string? UpdateError { get; private set; }

    CancellationTokenSource? _updateCts;

    /// <summary>
    /// Update now: asks GitHub for the latest release (always the newest, however many came out since), downloads its
    /// installer while the windows' bars show how far, checks its size and SHA-256 against GitHub's, then starts it to
    /// update this copy in place (every choice kept) and closes. The installer waits for this copy to close, updates it
    /// and opens the new version.
    /// </summary>
    /// <param name="background">The new version starts in the tray (nothing was open).</param>
    /// <param name="unattended">An automatic update: a problem waits in the bar, and no window opens to say it.</param>
    public async void UpdateNow(bool background = false, bool unattended = false)
    {
        if (_exiting || UpdateProgress is not null || InstalledCopy is not { } installed) return;
        UpdateError = null;
        SetUpdateProgress(0);
        var cts = _updateCts = new CancellationTokenSource();
        try
        {
            string name = UpdateCheck.InstallerName(RuntimeInformation.ProcessArchitecture);
            var release = await UpdateCheck.FetchLatestReleaseAsync(Setup.Version, name, cts.Token);
            if (release is null || !UpdateCheck.IsNewer(release.Version, CurrentVersion))
            {
                SetUpdateProgress(null);
                SetNewVersion(null); // nothing newer after all (a release taken back)
                return;
            }
            if (release.Version != NewVersion)
            {
                // A newer one came out since the notice: that one is installed, and nothing is announced again.
                NewVersion = release.Version;
                Settings.LatestVersion = Settings.NotifiedVersion = release.Version.ToString(3);
                Settings.Save();
            }
            if (release.Installer is null)
                throw new InvalidOperationException("This release has no installer the app can update from: get it from its page on GitHub.");
            int shown = 0;
            var progress = new Progress<double>(p =>
            {
                int percent = (int)(p * 100);
                if (percent == shown || cts.IsCancellationRequested || _exiting) return;
                shown = percent;
                SetUpdateProgress(p);
            });
            string setup = await UpdateDownload.DownloadAsync(release, UpdatesFolder, Setup.Version, progress, cts.Token);
            if (_exiting) return;
            cts.Token.ThrowIfCancellationRequested(); // cancelled as it finished: nothing is started
            // Held open (others may read it, not change, rename or delete it) from its last check until Windows has started
            // it: the installer that runs is the one checked. An installation for everyone asks Windows' permission here,
            // before this copy closes: declined, nothing has changed and the app stays open.
            await using (var held = new FileStream(setup, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (!await UpdateDownload.MatchesAsync(held, release.Installer, cts.Token))
                    throw new InvalidDataException("The downloaded installer changed before it could be started. Try again.");
                // Looked at again, now that the download is done: the user may be back, or copying files. The installer is
                // kept, and goes in the next time nothing is open (a nightly update of open windows: the next minute).
                if (!NightlyUpdate.MayCloseNow(unattended, background, _windows.Any(w => w.Visible), ShellProcessReference.Busy))
                {
                    _nightlyWaits = !background;
                    SetUpdateProgress(null);
                    return;
                }
                bool elevate = installed.AllUsers && !Program.IsElevated();
                var start = new ProcessStartInfo(setup)
                {
                    UseShellExecute = elevate,
                    Verb = elevate ? "runas" : "",
                    WorkingDirectory = Path.GetDirectoryName(setup)!,
                    // The installation this copy is, named: the installer updates that one, whoever's account elevates it.
                    // For everyone it runs elevated, maybe as an administrator's account: it is told whose update it is.
                    Arguments = CommandLine.Quote([.. installed.AllUsers
                        ? ["-update", "-launch", "-dir", installed.Folder, "-allusers", "-asuser", System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value]
                        : new[] { "-update", "-launch", "-dir", installed.Folder }, .. background ? ["-background"] : Array.Empty<string>()]),
                };
                try { Process.Start(start)?.Dispose(); }
                catch (Win32Exception e) when (e.NativeErrorCode == 1223) // ERROR_CANCELLED: Windows' question declined
                {
                    UpdateError = "Windows' permission to update it for everyone on this PC was declined, so nothing changed.";
                    SetUpdateProgress(null);
                    if (_windows.Count == 0 && !_exiting && !unattended) ShowSearchWindow(); // asked from the tray: the bar says it
                    return;
                }
            }
            ExitApp();
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            SetUpdateProgress(null);
        }
        catch (Exception ex)
        {
            UpdateError = ex switch
            {
                HttpRequestException => "GitHub couldn't be reached. Check your internet connection and try again.",
                TaskCanceledException => "GitHub didn't answer in time. Try again in a moment.",
                IOException or UnauthorizedAccessException => "It couldn't be saved on this PC: " + ex.Message,
                Win32Exception => "Its installer couldn't be started: " + ex.Message,
                _ => ex.Message,
            };
            SetUpdateProgress(null);
            // Asked from the tray with no window open: one opens, so the reason shows in its bar (an automatic update
            // waits for the next window instead, and tries again with the next check).
            if (_windows.Count == 0 && !_exiting && !unattended) ShowSearchWindow();
        }
        finally
        {
            if (_updateCts == cts) _updateCts = null;
            cts.Dispose();
        }
    }

    /// <summary>
    /// Settings › General › Update automatically: a newer version found is installed by itself once no window is open
    /// (closed into the background, or started with Windows), and comes back in the background. Not where Windows would
    /// have to ask for permission (installed for everyone, or run as administrator): there the bar offers Update now.
    /// </summary>
    void UpdateAutomaticallyIfIdle()
    {
        if (!UpdatesItself || _exiting || NewVersion is null || UpdateProgress is not null) return;
        if (UpdateError is not null && _autoUpdateTried == NewVersion) return; // it didn't work for this version: Update now in the bar
        if (_windows.Any(w => w.Visible)) return; // in use: when its windows are closed, or tonight
        if (ShellProcessReference.Busy) return; // a copy from the folder view, or a delete or drop Rock Preview started, still going: the next hourly look tries again
        _autoUpdateTried = NewVersion;
        UpdateNow(background: true, unattended: true);
    }

    Version? _autoUpdateTried;

    /// <summary>Stops Update now's download (nothing of it is kept).</summary>
    public void CancelUpdate() => _updateCts?.Cancel();

    void SetUpdateProgress(double? share)
    {
        UpdateProgress = share;
        if (_exiting) return;
        UpdateTrayNotice();
        foreach (var w in _windows) w.UpdateUpdateBar();
        UpdateStateChanged?.Invoke();
    }

    /// <summary>A new version was found or went, or updating to it moved on, stopped or didn't work (Settings › About shows it).</summary>
    public event Action? UpdateStateChanged;

    /// <summary>
    /// Updates install by themselves here (Settings › General › Update automatically): this copy is the installed one,
    /// just for this user, and nothing about it makes Windows ask for permission (run as administrator).
    /// </summary>
    public bool UpdatesItself => Settings.AutoUpdate && Settings.CheckForUpdates && !IsDemo && !StorePackage.IsInstalled && WhyNotByItself is null;

    /// <summary>Why updates never install by themselves in this copy, whatever the switches say, as a sentence; null when they can.</summary>
    public string? WhyNotByItself => NightlyUpdate.WhyNot(InstalledCopy is not null, InstalledCopy is { AllUsers: true }, Program.IsElevated() || Setup.InstalledRunsAsAdmin(false));

    // ---- the nightly update -------------------------------------------------------------------

    System.Windows.Forms.Timer? _nightlyTimer;

    /// <summary>Looks every minute whether the nightly update is due (a sleeping PC catches up when it wakes).</summary>
    void StartNightlyUpdates()
    {
        if (IsDemo || StorePackage.IsInstalled) return; // the Store updates its copy
        _nightlyTimer = new System.Windows.Forms.Timer { Interval = 30_000 }; // the first look half a minute after starting
        _nightlyTimer.Tick += (_, _) =>
        {
            _nightlyTimer.Interval = 60_000;
            _ = UpdateNightlyIfDue();
        };
        _nightlyTimer.Start();
    }

    /// <summary>The last time the nightly update was due, at <paramref name="at"/> local time, at or before <paramref name="now"/> (UTC).</summary>
    public static DateTime LastNightlySlot(DateTime now, TimeSpan at) => NightlyUpdate.LastSlot(now, at);

    bool _nightlyBusy;
    bool _nightlyWaits; // tonight's update is downloaded, but files were being copied when it was to go in: it isn't done yet

    /// <summary>
    /// The nightly update: at the time set (11:00 PM unless changed) it asks GitHub and installs a newer version, windows
    /// open or not (they open again after). Missed (the PC off or asleep then), it runs the next time it can.
    /// </summary>
    async Task UpdateNightlyIfDue()
    {
        if (_nightlyBusy || _exiting || !UpdatesItself || UpdateProgress is not null) return;
        var slot = LastNightlySlot(DateTime.UtcNow, Settings.AutoUpdateAt);
        if (Settings.LastScheduledUpdate == default)
        {
            // The first night is the next one: it doesn't update on the spot just because it was never done.
            Settings.LastScheduledUpdate = slot;
            Settings.Save();
            return;
        }
        if (Settings.LastScheduledUpdate >= slot && !_nightlyWaits) return;
        if (ShellProcessReference.Busy) return; // a copy from the folder view, or a delete or drop Rock Preview started, still going (overnight): the next minute's look tries again
        _nightlyBusy = true;
        try
        {
            Version? latest;
            try { latest = await CheckForUpdatesNow(); }
            catch (Exception) { return; } // offline: the next minute's look tries again
            _nightlyWaits = false;
            Settings.LastScheduledUpdate = slot;
            Settings.Save();
            if (UpdateCheck.IsNewer(latest, CurrentVersion) && !_exiting)
                UpdateNow(background: !_windows.Any(w => w.Visible), unattended: true);
        }
        finally { _nightlyBusy = false; }
    }

    /// <summary>Tells about a version found earlier right away, then asks GitHub when a day has passed (looked at hourly).</summary>
    void StartUpdateChecks()
    {
        if (IsDemo || StorePackage.IsInstalled) return; // the Store updates its copy: nothing is asked of GitHub
        // Installers Update now downloaded for this version (the one that just updated it) or older ones go.
        _ = Task.Run(() => UpdateDownload.CleanUp(UpdatesFolder, CurrentVersion));
        if (Settings.CheckForUpdates && UpdateCheck.ParseTag(Settings.LatestVersion) is { } known && UpdateCheck.IsNewer(known, CurrentVersion))
            SetNewVersion(known);
        _updateTimer = new System.Windows.Forms.Timer { Interval = 20_000 };
        _updateTimer.Tick += async (_, _) =>
        {
            _updateTimer.Interval = 60 * 60 * 1000;
            await CheckForUpdatesIfDue();
            UpdateAutomaticallyIfIdle();
        };
        _updateTimer.Start();
    }

    async Task CheckForUpdatesIfDue()
    {
        if (IsDemo || _exiting || StorePackage.IsInstalled || !Settings.CheckForUpdates || DateTime.UtcNow - Settings.LastUpdateCheck < TimeSpan.FromDays(1)) return;
        try { await CheckForUpdatesNow(); }
        catch (Exception) { /* offline, or GitHub didn't answer: the next hourly look tries again */ }
    }

    /// <summary>Asks GitHub now for the latest release (null when there is none). Throws when GitHub can't be reached.</summary>
    public async Task<Version?> CheckForUpdatesNow()
    {
        if (_updateCheck is { } running) return await running;
        var check = UpdateCheck.FetchLatestAsync(Setup.Version, CancellationToken.None);
        _updateCheck = check;
        Version? latest;
        try { latest = await check; }
        finally { _updateCheck = null; }
        if (_exiting) return latest;
        Settings.LastUpdateCheck = DateTime.UtcNow;
        Settings.LatestVersion = latest?.ToString(3) ?? "";
        Settings.Save();
        SetNewVersion(UpdateCheck.IsNewer(latest, CurrentVersion) ? latest : null);
        return latest;
    }

    /// <summary>Shows or clears the notice everywhere; a new version also gets one Windows notification.</summary>
    void SetNewVersion(Version? version)
    {
        if (version != NewVersion) UpdateError = null; // an Update now that didn't work was for another version
        NewVersion = version;
        UpdateTrayNotice();
        foreach (var w in _windows) w.UpdateUpdateBar();
        UpdateStateChanged?.Invoke();
        UpdateAutomaticallyIfIdle();
        // No notification: Settings › About's Updates card is where a new version shows (and the bar, for a copy that
        // can't install it by itself).
        if (version is null || Settings.NotifiedVersion == version.ToString(3)) return;
        Settings.NotifiedVersion = version.ToString(3);
        Settings.Save();
    }

    /// <summary>
    /// A Windows notification that opens the new version's page when clicked. Should Windows refuse it, a tray balloon
    /// instead (from a tray icon that is there just for it when the tray icon is turned off).
    /// </summary>
    void Notify(string title, string text)
    {
        if (!IsDemo && NewVersion is { } v && Toast.TryShow(title, text + " See what's new and get it.", UpdateCheck.ReleasePage(v), "See what's new"))
            return;
        text += " Click here to see what's new and get it.";
        if (_tray is not null)
        {
            _tray.ShowBalloonTip(15_000, title, text, ToolTipIcon.Info);
            return;
        }
        CloseNotifier();
        var icon = new NotifyIcon { Icon = new Icon(AppIcon, SystemInformation.SmallIconSize), Text = Title, Visible = true };
        icon.BalloonTipClicked += (_, _) => { OpenReleasePage(); Post(CloseNotifier); };
        icon.BalloonTipClosed += (_, _) => Post(CloseNotifier);
        _notifier = icon;
        icon.ShowBalloonTip(15_000, title, text, ToolTipIcon.Info);
    }

    void CloseNotifier()
    {
        if (_notifier is not { } icon) return;
        _notifier = null;
        icon.Visible = false;
        icon.Icon?.Dispose();
        icon.Dispose();
    }

    void UpdateTrayNotice()
    {
        if (_tray?.ContextMenuStrip?.Items["update"] is not ToolStripMenuItem item) return;
        item.Visible = NewVersion is not null && !UpdatesItself; // silent where it updates itself
        item.Enabled = UpdateProgress is null;
        if (NewVersion is { } v)
            item.Text = UpdateProgress is { } p ? $"Downloading Rock Preview {v.ToString(3)}... {(int)(p * 100)}%"
                : CanUpdateInApp ? $"&Update to Rock Preview {v.ToString(3)}" : $"&Get Rock Preview {v.ToString(3)}...";
    }

    public void HideUpdateNotice()
    {
        _updateNoticeHidden = NewVersion;
        UpdateError = null;
        foreach (var w in _windows) w.UpdateUpdateBar();
    }

    /// <summary>The new version's page on GitHub: what's new, and the installer.</summary>
    public void OpenReleasePage()
    {
        if (NewVersion is { } v) OpenWebPage(UpdateCheck.ReleasePage(v));
    }

    bool _checkOnOpen;

    /// <summary>Help › Check for Updates: Settings › About, checking there (its Updates card shows what happens).</summary>
    public void ShowUpdates(IWin32Window? owner)
    {
        if (StorePackage.IsInstalled) { StorePackage.OpenStorePage(); return; } // the Store shows a new version and installs it
        _checkOnOpen = true;
        ShowSettings(owner, "About");
        _checkOnOpen = false;
    }

    /// <summary>Settings › About was opened to check for updates (once).</summary>
    public bool TakeCheckOnOpen()
    {
        bool check = _checkOnOpen;
        _checkOnOpen = false;
        return check;
    }

    /// <summary>The version this one replaced, when it was just updated (until Rock Preview starts again), else null.</summary>
    public Version? JustUpdatedFrom { get; private set; }

    /// <summary>Remembers the version that ran: a newer one starting says, in Settings › About, that it was updated.</summary>
    void NoteVersionRun()
    {
        if (IsDemo) return;
        string now = CurrentVersion.ToString(3);
        if (UpdateCheck.ParseTag(Settings.LastRunVersion) is { } before && UpdateCheck.IsNewer(CurrentVersion, before)) JustUpdatedFrom = before;
        if (Settings.LastRunVersion == now) return;
        Settings.LastRunVersion = now;
        Settings.Save();
    }

    /// <summary>
    /// Help › Check for Updates, Settings › About: asks GitHub now, and a newer version starts installing right away (the
    /// bar, and Settings › About, show how far), no question asked. <paramref name="report"/>, when given, is told what
    /// was found instead of a message box (Settings › About says it on its card).
    /// </summary>
    public async void CheckForUpdatesInteractive(IWin32Window? owner, Action<string>? report = null)
    {
        var current = CurrentVersion;
        Version? latest;
        report?.Invoke("Looking for a newer version...");
        try { latest = await CheckForUpdatesNow(); }
        catch (Exception)
        {
            if (owner is Control { IsDisposed: true }) return;
            if (report != null) { report("Rock Preview couldn't reach GitHub. Check your internet connection and try again."); return; }
            TaskDialog.ShowDialog(owner!, new TaskDialogPage
            {
                Caption = Title,
                Heading = "Couldn't check for a new version",
                Text = "Rock Preview couldn't reach GitHub. Check your internet connection and try again.",
                Icon = TaskDialogIcon.Warning,
            });
            return;
        }
        if (owner is Control { IsDisposed: true }) return;
        if (UpdateCheck.IsNewer(latest, current) && CanUpdateInApp)
        {
            report?.Invoke($"Updating to Rock Preview {latest!.ToString(3)}...");
            UpdateNow();
            return;
        }
        if (report != null)
        {
            report(UpdateCheck.IsNewer(latest, current)
                ? $"Rock Preview {latest!.ToString(3)} is out. This copy isn't the installed one, so it can't update itself: Download gets it."
                : $"Rock Preview is up to date: you have the latest version, {current.ToString(3)}.");
            return;
        }
        if (UpdateCheck.IsNewer(latest, current))
        {
            bool inApp = CanUpdateInApp;
            var update = new TaskDialogButton("Update now");
            var get = new TaskDialogButton(inApp ? "See what's new" : "See what's new and get it");
            var page = new TaskDialogPage
            {
                Caption = Title,
                Heading = $"Rock Preview {latest!.ToString(3)} is available",
                Text = inApp
                    ? $"You have {current.ToString(3)}. Update now downloads it from GitHub and updates this copy: Rock Preview closes " +
                      "and opens again, with your settings, index and choices kept."
                    : $"You have {current.ToString(3)}. Its page on GitHub has what's new and the installer.",
                Icon = TaskDialogIcon.Information,
                DefaultButton = inApp ? update : get,
            };
            if (inApp) page.Buttons.Add(update);
            page.Buttons.Add(get);
            page.Buttons.Add(new TaskDialogButton("Not now"));
            var answer = TaskDialog.ShowDialog(owner!, page);
            if (answer == update) UpdateNow();
            else if (answer == get) OpenReleasePage();
        }
        else
        {
            if (report != null) { report($"Rock Preview is up to date: you have the latest version, {current.ToString(3)}."); return; }
            TaskDialog.ShowDialog(owner!, new TaskDialogPage
            {
                Caption = Title,
                Heading = "Rock Preview is up to date",
                Text = $"You have the latest version, {current.ToString(3)}.",
                Icon = TaskDialogIcon.Information,
            });
        }
    }

    /// <summary>Opens a page in the default browser, with normal rights even when Rock Preview runs as administrator.</summary>
    internal static void OpenWebPage(string url)
    {
        try
        {
            if (!DesktopShell.Needed) Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
            else if (!DesktopShell.Open(url)) Process.Start(new ProcessStartInfo(DesktopShell.ExplorerPath, "\"" + url + "\"") { UseShellExecute = false })?.Dispose();
        }
        catch (Exception) { }
    }

    /// <summary>The Settings window, at <paramref name="section"/> (General when null).</summary>
    public void ShowSettings(IWin32Window? owner, string? section = null)
    {
        if (_settings is { IsDisposed: false })
        {
            // Asked for at a section (a bar's "Turn on...", a link): it goes there, whatever page it showed.
            if (section != null) _settings.ShowSectionNamed(section);
            _settings.Activate();
            return;
        }
        _settings = new SettingsForm(this, section);
        try { _settings.ShowDialog(owner); }
        finally { _settings.Dispose(); _settings = null; }
    }

    /// <summary>
    /// Applies changed settings everywhere. Changed index settings go to the index, which adds or drops only the drives
    /// and folders that changed and keeps everything else searchable meanwhile. <paramref name="rebuildIndex"/>
    /// (Settings › Indexing › Rebuild now) discards the index and scans everything again instead.
    /// </summary>
    public void ApplySettings(bool indexChanged, bool rebuildIndex = false)
    {
        Settings.Save();
        if (!IsDemo)
        {
            Settings.ApplyStartWithWindows();
            Settings.ApplyExplorerReplacement();
        }
        UpdateTray();
        RegisterHotkey();
        _autoPlay.Set(Settings.UsbPrompt && !IsDemo);
        _coverage.Clear();
        FindLeftOutDrives();
        foreach (var w in _windows) w.ApplyUiSettings();
        foreach (var w in _windows) w.UpdateFolderBar();
        if (!IsDemo)
        {
            if (!Settings.CheckForUpdates) { if (NewVersion is not null) SetNewVersion(null); }
            else _ = CheckForUpdatesIfDue();
            UpdateAutomaticallyIfIdle();
        }
        if (rebuildIndex) RebuildIndex();
        else if (indexChanged) ApplyIndexSettings();
        // A folder read from the disk that is searched now ("Show them in searches") has a name in the index it may not
        // have had: its tab finds its words there.
        foreach (var w in _windows) w.RefreshListingNames();
        if (indexChanged || rebuildIndex) RefreshDrives();
    }

    /// <summary>Hands the index the changed settings (it keeps its own copy): it returns at once and works in the background.</summary>
    void ApplyIndexSettings()
    {
        if (IsDemo) return; // the sample index doesn't follow the settings (and would only be added again)
        try { IndexManager.Apply(Settings.Index); }
        catch (Exception ex)
        {
            MessageBox.Show($"Unable to apply the new index settings.\n\n{ex.Message}", "Rock Preview", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        SubscribeIndex();
    }

    // ---- USB drives plugged in ------------------------------------------------------------------

    /// <summary>
    /// A USB drive (or a card) just plugged in: Rock Preview offers to open it, one click (Settings › Defaults), in
    /// place of Windows' AutoPlay. The offer goes when its drive does.
    /// </summary>
    void OfferPluggedDrives(IReadOnlyList<DriveEntry> drives)
    {
        var plugged = DriveArrival.Plugged(_drivesSeen, drives);
        _drivesSeen = drives;
        if (_usbPrompt is { IsDisposed: false } shown && !drives.Any(d => d.IsReady && string.Equals(d.Root, shown.Drive, StringComparison.OrdinalIgnoreCase)))
            shown.Close();
        if (plugged.Count == 0 || !Settings.UsbPrompt || IsDemo) return;
        var drive = plugged[^1];
        _usbPrompt?.Close();
        var prompt = new UsbPromptForm(drive.Root, DriveArrival.Name(drive));
        prompt.OpenClicked += () => OpenDrive(drive.Root);
        prompt.FormClosed += (_, _) => { if (_usbPrompt == prompt) _usbPrompt = null; };
        _usbPrompt = prompt;
        prompt.ShowNear(RecentWindow());
    }

    /// <summary>Opens a drive the way a folder opened from Windows opens: a new tab in the window used last, or a window.</summary>
    void OpenDrive(string root)
    {
        if (_exiting) return;
        if (Settings.OpenFoldersInTabs && RecentWindow() is { } recent)
        {
            recent.NewTab(root);
            ShowWindow(recent);
            return;
        }
        var w = CreateWindow(RecentWindow());
        w.OpenAsExplorer(root);
        ShowWindow(w);
    }

    // ---- drives left out ----------------------------------------------------------------------

    /// <summary>Lists the drives in the background (a network drive can take a moment to answer), then updates the windows' bar.</summary>
    void RefreshDrives()
    {
        int seq = ++_drivesSeq;
        Task.Run(() => Drives.List()).ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully) return;
            Post(() =>
            {
                if (seq != _drivesSeq || _exiting) return; // a newer listing is on its way
                KnownDrives = t.Result;
                OfferPluggedDrives(t.Result);
                _coverage.Clear();
                FindLeftOutDrives();
                foreach (var w in _windows)
                {
                    w.UpdateFolderBar(); // and the left-out drive bar
                    w.UpdateOfferBar(); // the folders it says aren't searched by name follow the drives too
                    w.RefreshListingNames(); // a SUBST or mapped letter made or gone renames folders read from the disk
                }
            });
        }, TaskScheduler.Default);
    }

    /// <summary>
    /// Which drives are left out whole by Folders › Leave these folders out (C:\ on the list, say) although they would
    /// be searched otherwise, leaving out the ones the user chose to keep left out and those added to Also search
    /// these folders, which are searched anyway.
    /// </summary>
    void FindLeftOutDrives()
    {
        var found = new List<string>();
        if (!IsDemo)
        {
            var ix = Settings.Index;
            var filter = new ExclusionFilter(ix);
            var leftOut = new List<string>(); // found or kept left out: what is mounted in their folders is left out with them
            // Drive letters first, so a drive comes before the volumes mounted in its folders.
            foreach (var d in KnownDrives.OrderBy(d => d.IsDriveLetter ? 0 : 1).ThenBy(d => d.Root, StringComparer.OrdinalIgnoreCase))
            {
                if (IndexPlan.ForDrive(ix, d, filter) != DriveIndexing.LeftOut || Settings.IsSearchedAsFolder(d.Root)) continue;
                bool inside = leftOut.Any(r => AppSettings.IsUnder(d.Root, r)); // mounted in a folder of a drive named already, or kept left out
                leftOut.Add(d.Root);
                if (!inside && !Settings.IsLeftOutDriveKept(d.Root)) found.Add(d.Root);
            }
        }
        LeftOutDrives = found;
    }

    /// <summary>
    /// The bar's "Show C: in searches": takes the drives off the list of folders to leave out (or, for one mounted in a
    /// folder that is left out, adds it to the folders to search), and indexes them. False when no folder on the list
    /// was the reason (a name in "Leave out files named like" is).
    /// </summary>
    public bool IncludeLeftOutDrives(IEnumerable<string> roots)
    {
        bool changed = false;
        foreach (var root in roots) changed |= Settings.IncludeDrive(root);
        if (changed) ApplySettings(indexChanged: true);
        return changed;
    }

    /// <summary>The bar's "Keep it left out": stops asking about these drives.</summary>
    public void KeepDrivesLeftOut(IEnumerable<string> roots)
    {
        foreach (var root in roots) Settings.KeepDriveLeftOut(root);
        Settings.Save();
        _coverage.Clear();
        FindLeftOutDrives();
        foreach (var w in _windows) w.UpdateFolderBar();
    }

    // ---- folders the index doesn't have ---------------------------------------------------------

    readonly Dictionary<string, (FolderCoverage Coverage, List<string> Names)> _coverage = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the index holds <paramref name="folder"/> and, if not, why: worked out from the settings, the drives
    /// listed and the attributes of the folder and its parents (a junction, a hidden folder), never anything on the
    /// network, so the UI thread can ask. Remembered until the settings or the drives change; <paramref name="fresh"/>
    /// looks again, at the folder's own local drive too (the drive list is only as new as its last listing). Null in the
    /// demo, whose sample index ignores the settings.
    /// </summary>
    public FolderCoverage? CoverageOf(string folder, bool fresh = false) => Look(folder, fresh)?.Coverage;

    /// <summary>
    /// The names a folder listing of <paramref name="folder"/> finds its files' words under (<see cref="IndexPlan.ListingNames"/>:
    /// its name in the index, then its own, what its drive shows, where the links on its way point; behind a link, only as
    /// the step of that way a searched folder lies nearest below has it), found in the same look as <see cref="CoverageOf"/>'s
    /// and remembered with it. Empty in the demo.
    /// </summary>
    public IReadOnlyList<string> ListingNamesOf(string folder) => Look(folder, fresh: false)?.Names ?? [];

    (FolderCoverage Coverage, List<string> Names)? Look(string folder, bool fresh)
    {
        if (IsDemo) return null;
        if (!fresh && _coverage.TryGetValue(folder, out var known)) return known;
        var look = Look(folder, DrivesFor(folder, fresh));
        if (_coverage.Count >= 256) _coverage.Clear();
        return _coverage[folder] = look;
    }

    /// <summary>
    /// <see cref="CoverageOf"/> under the settings as they are this moment, worked out again and not remembered: Settings
    /// changes them before they're applied. Never asks anything on the network either. Null in the demo.
    /// </summary>
    public FolderCoverage? CoverageNow(string folder) => IsDemo ? null : Look(folder, DrivesFor(folder)).Coverage;

    /// <summary>
    /// The plan's answer under the settings, and the names a listing of the folder uses, reading only the folder's own
    /// chain (never the network: the UI thread asks), once for both.
    /// </summary>
    (FolderCoverage Coverage, List<string> Names) Look(string folder, IReadOnlyList<DriveEntry> drives)
    {
        var ix = Settings.Index;
        var (attributes, links) = IndexPlan.ChainReaders(drives, folder);
        var filter = new ExclusionFilter(ix);
        var coverage = IndexPlan.Coverage(ix, drives, folder, filter, attributes, links);
        return (coverage, IndexPlan.ListingNames(ix, drives, coverage, filter, attributes, links));
    }

    /// <summary>"C:\" for any spelling of a drive's root (c:, C:\., \\?\C:\).</summary>
    static string DriveRootOf(string root)
    {
        string r = root.StartsWith(@"\\?\", StringComparison.Ordinal) || root.StartsWith(@"\\.\", StringComparison.Ordinal) ? root[4..] : root;
        return char.ToUpperInvariant(r[0]) + @":\";
    }

    /// <summary>A drive's root (not a SUBST letter, which stands for a folder): it has its own switches and entry.</summary>
    public bool IsWholeDrive(string folder) => IndexPlan.IsWholeDrive(DrivesFor(folder), folder);

    /// <summary>
    /// The drives listed, plus the folder's own drive letter when no listing has seen it yet (taken as ready).
    /// <paramref name="fresh"/>: a local letter the list lacks, or has as not ready, is looked at again (a card put in, a
    /// drive unlocked or a SUBST made since it was listed; a network one never is, as that can wait on the server). When
    /// that look differs from the list, every drive is listed again in the background.
    /// </summary>
    List<DriveEntry> DrivesFor(string folder, bool fresh = false)
    {
        var drives = KnownDrives.ToList();
        if (folder.Length >= 2 && folder[1] == ':' && char.IsAsciiLetter(folder[0]))
        {
            string root = char.ToUpperInvariant(folder[0]) + @":\";
            int i = drives.FindIndex(d => string.Equals(d.Root, root, StringComparison.OrdinalIgnoreCase));
            if (i >= 0 && (!fresh || drives[i].IsReady)) return drives;
            var kind = i >= 0 ? drives[i].Kind : Drives.KindOf(root);
            DriveEntry? now = null;
            if (fresh && kind != DriveKind.Network)
            {
                try { now = Drives.Describe(root); }
                catch (Exception) { /* gone while we looked: as listed */ }
            }
            // The list is old: every drive is listed again, for the bars and the lookups that don't look again.
            if (now != null && (i < 0 || now.IsReady != drives[i].IsReady || now.Kind != drives[i].Kind || now.SubstTarget != drives[i].SubstTarget))
                RefreshDrives();
            if (i >= 0) { if (now != null) drives[i] = now; }
            else drives.Add(now ?? new DriveEntry(root, kind, "", "", true, null, null));
        }
        return drives;
    }

    /// <summary>What kind of drive <paramref name="root"/> is, as the drive list has it (a share is a network drive): never asks a share.</summary>
    public DriveKind KindOfDrive(string root) => root.StartsWith(@"\\", StringComparison.Ordinal) ? DriveKind.Network
        : DrivesFor(root).Find(d => string.Equals(d.Root, root, StringComparison.OrdinalIgnoreCase))?.Kind ?? DriveKind.Unknown;

    /// <summary>
    /// The folder bar's "Show them in searches": takes the folders off the list of folders to leave out, or adds them to
    /// Also search these folders, then indexes them. A whole drive comes off the list the way the left-out drive bar does
    /// it. False when nothing could change (a drive switch is the reason: that is in Settings › Indexing).
    /// </summary>
    public bool ShowFolderInSearches(IEnumerable<string> folders)
    {
        if (IsDemo) return false;
        bool changed = false;
        foreach (var folder in folders)
        {
            var drives = DrivesFor(folder);
            var (attributes, links) = IndexPlan.ChainReaders(drives, folder);
            changed |= IndexPlan.SearchFolder(Settings.Index, drives, folder, attributes, links) switch
            {
                SearchFolderResult.Added or SearchFolderResult.Unexcluded => true,
                SearchFolderResult.DriveRoot => Settings.IncludeDrive(IndexPlan.IsWholeDrive(drives, folder) ? DriveRootOf(folder) : folder),
                _ => false,
            };
        }
        if (changed) ApplySettings(indexChanged: true);
        return changed;
    }

    /// <summary>Discards the index and scans everything again (Rebuild now, and after turning on instant indexing).</summary>
    public void RebuildIndex()
    {
        // Rebuild takes a fresh copy of the settings it was given, so changes not applied yet are included.
        try { IndexManager.Rebuild(); }
        catch (Exception ex)
        {
            MessageBox.Show($"Unable to rebuild the index.\n\n{ex.Message}", "Rock Preview", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        SubscribeIndex();
    }

    public void BookmarksChanged()
    {
        Settings.Save();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _tray?.Dispose();
            AppIcon.Dispose();
        }
        base.Dispose(disposing);
    }

    sealed class MessageWindow : NativeWindow
    {
        /// <summary>In bytes: Windows' longest command line (32,767 characters) and then some. Any program can send one.</summary>
        const int MaxCommandLine = 1 << 17;

        readonly AnythingApp _app;
        bool _hotkey;

        public MessageWindow(AnythingApp app, string title)
        {
            _app = app;
            CreateHandle(new CreateParams { Caption = title, Parent = Native.HWND_MESSAGE });
            // Allow a non-elevated second instance to forward its command line to an elevated first instance. Only there: to
            // a normal copy Windows already lets the user's programs send it, but not one it keeps in a sandbox.
            if (Program.IsElevated()) Native.ChangeWindowMessageFilterEx(Handle, Native.WM_COPYDATA, Native.MSGFLT_ALLOW, IntPtr.Zero);
        }

        public bool RegisterHotkey(uint mods, Keys key)
        {
            _hotkey = Native.RegisterHotKey(Handle, 1, mods | Native.MOD_NOREPEAT, (uint)key);
            return _hotkey;
        }

        public void UnregisterHotkey()
        {
            if (_hotkey && Handle != IntPtr.Zero) Native.UnregisterHotKey(Handle, 1);
            _hotkey = false;
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_COPYDATA)
            {
                var cds = Marshal.PtrToStructure<Native.COPYDATASTRUCT>(m.LParam);
                if (cds.dwData == Program.CopyDataMagic && cds.cbData is >= 0 and <= MaxCommandLine)
                {
                    string payload = cds.cbData > 0 && cds.lpData != IntPtr.Zero ? Marshal.PtrToStringUni(cds.lpData, cds.cbData / 2) : "";
                    string[] args = payload.Length == 0 ? [] : payload.Split('\0');
                    var cmd = CommandLine.Parse(args);
                    _app.Post(() => _app.HandleCommandLine(cmd, initial: false));
                    m.Result = new IntPtr(1);
                    return;
                }
            }
            else if (m.Msg == Native.WM_HOTKEY)
            {
                _app.OnHotkey();
                return;
            }
            base.WndProc(ref m);
        }
    }
}
