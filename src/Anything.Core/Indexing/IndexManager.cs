using System.Security.Principal;
using Anything.Core.Content.Indexing;

namespace Anything.Core.Indexing;

/// <summary>
/// Owns the <see cref="FileIndex"/>: loads the database, indexes every drive the plan names (<see cref="IndexPlan"/>:
/// NTFS from the MFT + USN journal, anything else by scanning with FindFirstFileEx + FileSystemWatcher, catching up from
/// the journal where the drive has one), applies exclusions, and saves the database. While running it follows the drives:
/// USB drives and mapped network drives that come and go are added and dropped, network roots are rescanned on a schedule
/// and kept while offline, and drives being ejected are let go of first.
/// </summary>
public sealed class IndexManager : IIndexManager, IIndexerHost
{
    const int DriveTickMs = 3000;
    /// <summary>Drive readiness (a locked drive unlocked, a card put in a reader) has no event: look again this often.</summary>
    const int FullDriveCheckMs = 30_000;
    /// <summary>How often an offline root is checked for being back.</summary>
    const int OfflineProbeMs = 60_000;
    /// <summary>A scan that failed (the service restarted mid-read, say) is tried again after this long.</summary>
    const int RetryFailedScanMs = 120_000;
    /// <summary>The longest a run waits before planning for <see cref="PlanAfter"/>'s answer: it plans without it then.</summary>
    const int PlanWaitMs = 180_000;
    /// <summary>The longest a run waits for the pipe of an installed service that isn't there yet (Windows starting it).</summary>
    const int ServiceWaitMs = 10_000;
    /// <summary>The longest between two looks for the service (<see cref="ServiceLookEveryMs"/>).</summary>
    const int MaxServiceLookMs = 10 * 60_000;
    /// <summary>A save for the sake of a journal position alone comes at most this often.</summary>
    const int PositionSaveMs = 30 * 60_000;
    /// <summary>
    /// How long stopping waits for a root's task. Probes and scans give up quickly when cancelled; one stuck in a slow
    /// network call is left behind, and whatever it reads later is thrown away (it checks the index generation).
    /// </summary>
    static readonly TimeSpan RootTaskWait = TimeSpan.FromSeconds(3);

    /// <summary>Scans running for one Start/Rebuild; a new run gets a new one, so scans left behind can't skew its count.</summary>
    sealed class ScanCounter { public int Active; }

    readonly object _gate = new();
    readonly object _saveGate = new();
    readonly List<RootIndexer> _roots = [];
    readonly Dictionary<RootIndexer, Task> _rescans = [];
    /// <summary>Those of them that work quietly, for minutes perhaps: they keep nobody waiting, and nothing shows (under _rescans).</summary>
    readonly HashSet<RootIndexer> _quiet = [];
    /// <summary>How many have left it and still save what they found (test hook: <see cref="WaitForBackgroundWork"/>).</summary>
    int _ending;
    readonly Dictionary<RootIndexer, IDisposable> _removalWatches = [];
    readonly Dictionary<RootIndexer, long> _lastProbe = [];
    readonly Dictionary<RootIndexer, long> _lastWatchAttempt = [];
    readonly Timer _tick;
    readonly Timer _driveTick;
    /// <summary>The object Start/Apply was given (Settings edits it in place) and the snapshot the index works from.</summary>
    IndexSettings _live = new();
    IndexSettings _settings = new();
    ExclusionFilter _filter = ExclusionFilter.None;
    CancellationTokenSource _cts = new();
    Task? _worker;
    DeviceWatcher? _devices;
    ScanCounter _scans = new();
    uint _planMask;
    long _lastFullPlanTicks;
    volatile IReadOnlyList<DriveEntry> _plannedDrives = [];
    volatile IndexState _state = IndexState.Idle;
    volatile string _status = "";
    volatile RootIndexer? _scanningRoot;
    volatile bool _fallbackMode;
    volatile bool _usesService;
    volatile bool _planned;
    volatile Task? _planAfter;
    volatile bool _loaded;
    /// <summary>The startup (or rebuild) pass has attached or scanned every root it planned; drives may change from here.</summary>
    volatile bool _settled;
    volatile bool _replanRequested;
    volatile bool _releasePending;
    volatile bool _unsaved;
    /// <summary>Settings handed to <see cref="Apply"/>, applied by the drive tick once the startup pass has settled.</summary>
    IndexSettings? _pendingApply;
    int _changePending;
    int _driveTickBusy;
    bool? _serviceAvailable;
    long _lastServiceLook;
    long _lastCompactLook;
    long _lastSaveTicks;
    /// <summary>When the save after a start comes (Environment.TickCount64), 0 = none to come.</summary>
    long _saveAt;
    bool _disposed;
    bool _started;

    public IndexManager()
    {
        IsElevated = CheckElevated();
        _tick = new Timer(_ => OnTick(), null, 250, 250);
        _driveTick = new Timer(_ => OnDriveTick(), null, DriveTickMs, DriveTickMs);
    }

    public FileIndex Index { get; } = new();
    public IndexState State => _state;
    public bool IsElevated { get; }
    public bool UsesService => _usesService;
    public bool ScansInsteadOfReading => _fallbackMode;

    public bool ReadsDrivesAgain
    {
        get
        {
            if (!_fallbackMode) return false;
            lock (_roots) return _roots.Exists(r => r is FolderIndexer { ReadAgainEachStart: true });
        }
    }

    public bool HasPlanned => _planned;

    /// <summary>
    /// Holds the planning of each run until <paramref name="decision"/> is done, three minutes at most: the Microsoft Store
    /// copy's helper starting, Windows asking. The run loads the database first, so everything is searchable meanwhile,
    /// then plans its roots once it knows whether the helper's pipe answers: the NTFS drives are read through it and
    /// catch up from their journals, rather than being scanned, and read all over again once it answers.
    /// </summary>
    public void PlanAfter(Task decision) => _planAfter = decision;

    public event Action? StateChanged;
    public event Action? DrivesChanged;
    public IReadOnlyList<DriveEntry> PlannedDrives => _plannedDrives;

    /// <summary>Exceptions from background work, for diagnostics (last one wins).</summary>
    public Exception? LastError { get; private set; }

    /// <summary>
    /// Test hooks: where drives come from, and whether to listen for device notifications. The index never asks network
    /// servers whether they answer: it keeps network drives either way, and finds out when it scans them.
    /// </summary>
    internal Func<IReadOnlyList<DriveEntry>> DriveSource { get; set; } = () => Drives.List(probeNetwork: false);
    internal Func<uint> LetterSource { get; set; } = Drives.LetterMask;
    internal bool WatchDevices { get; set; } = true;
    /// <summary>Test hooks: the change journal of a local folder's drive (null: none, everything is read at each start)...</summary>
    internal Func<string, IFolderJournal?>? JournalSource { get; set; } = FolderJournal.TryOpen;
    /// <summary>...what the service's pipe answers, and whether there is a service to wait for.</summary>
    internal Func<VolumePipe> ServicePipe { get; set; } = () => ServiceVolumeSource.Probe();
    internal Func<bool> ServiceExpected { get; set; } = ServiceVolumeSource.IsExpected;
    /// <summary>How often the service is looked for while the drives are scanned for want of it; doubled each time it was found.</summary>
    internal long ServiceLookEveryMs { get; set; } = 30_000;
    /// <summary>How often the index is looked at for entries removed since, to clear them.</summary>
    internal long CompactLookEveryMs { get; set; } = 10 * 60_000;
    /// <summary>Test hook: how long the keyboard and the mouse haven't been touched. After <see cref="Away"/> nobody is taken to be there.</summary>
    internal Func<TimeSpan> IdleTime { get; set; } = ContentNative.IdleTime;
    static readonly TimeSpan Away = TimeSpan.FromMinutes(5);
    /// <summary>Test hook: the clock scanned roots pace themselves by.</summary>
    internal Func<long> RootTicks { get; set; } = () => Environment.TickCount64;
    /// <summary>How long after a start that scanned nothing the index is saved: the drives are done catching up by then.</summary>
    internal long SaveAfterStartMs { get; set; } = 15_000;
    /// <summary>Test hook: reads an NTFS drive (null: the drive itself, or the service).</summary>
    internal Func<string, IVolumeSource?>? VolumeSource { get; set; }

    ExclusionFilter IIndexerHost.Filter => _filter;
    bool IIndexerHost.RecentChangesFromJournal => _settings.RecentChangesFromJournal;

    /// <summary>
    /// Whether the status bar tells that instant indexing is off while a fixed drive is scanned instead: the GitHub copy,
    /// turned on for good with the service (or a restart as administrator). The Microsoft Store's copy says only that
    /// it scans folders: its helper is opt-in, asks Windows' permission at each start, and its own bar offers it.
    /// </summary>
    public bool CanTurnOnInstantIndexing { get; init; } = true;

    public string StatusText
    {
        get
        {
            var root = _scanningRoot;
            if (root != null && _state == IndexState.Scanning)
            {
                if (root is FolderIndexer { FollowingJournal: true }) return CatchingUpText(root.RootPath);
                bool scannedInstead = _fallbackMode && root.Kind == RootKind.Folder && root.RootPath.Length == 3 && root.DriveKind == DriveKind.Fixed;
                // Catching up when the root had its entries as the scan began: a rescan, or a copy the helper read and saved
                // (not "complete" for a folder scan, yet all searchable). Not during its first scan.
                return ScanningText(root.RootPath, root.ProgressCount, scannedInstead, CanTurnOnInstantIndexing,
                    catchingUp: root is FolderIndexer { CatchingUp: true });
            }
            return _status;
        }
    }

    /// <summary>
    /// The status bar while a root is scanned. A fixed drive scanned because neither the service nor administrator rights
    /// could read it says instant indexing is off, where it can be turned on. Where it can't (the Store copy), it says
    /// whether this is the drive's first scan or a scan catching up on what changed (at each start, say): its files are
    /// all searchable meanwhile, and changes show up during it.
    /// </summary>
    internal static string ScanningText(string rootPath, long objects, bool scannedInstead, bool canTurnOnInstantIndexing, bool catchingUp = false) =>
        !scannedInstead ? $"Scanning {rootPath} ({objects:N0} objects)"
        : canTurnOnInstantIndexing ? $"Instant indexing is off: scanning folders ({rootPath}, {objects:N0} objects)"
        : catchingUp ? $"Catching up on changes: scanning folders ({rootPath}, {objects:N0} objects)"
        : $"Scanning folders for the first time ({rootPath}, {objects:N0} objects)";

    /// <summary>The status bar while a root catches up from its drive's change journal: seconds, so no count.</summary>
    static string CatchingUpText(string rootPath) => $"Catching up on changes ({rootPath})";

    static bool CheckElevated()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    public void Start(IndexSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            StartNoLock(settings, forceRescan: false);
        }
    }

    void StartNoLock(IndexSettings settings, bool forceRescan)
    {
        if (_started)
        {
            // Restart with new settings: persist what we have, then reload from the database.
            StopAllNoLock(saveFirst: true);
            Index.Clear();
            _loaded = false;
        }
        _started = true;
        _live = settings;
        _settings = settings.Clone();
        _pendingApply = null;
        _filter = new ExclusionFilter(_settings);
        ConfigureIndex(_settings);
        EnsureDeviceWatcher();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _planned = false;
        _worker = Task.Run(() => Run(loadDatabase: true, forceRescan, ct), ct);
    }

    /// <summary>
    /// Changed settings, applied to the running index without starting over: drives and folders switched on or off
    /// are added or dropped, and changed exclusions rescan each root in the background, swapping in the new copy when
    /// done (so everything stays searchable meanwhile and offline network drives keep what they had). Returns at once;
    /// during the startup pass the change waits until it is done.
    /// </summary>
    public void Apply(IndexSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ObjectDisposedException.ThrowIf(_disposed, this);
        // Just recorded, without taking _gate: a re-plan holding it can take a few seconds, and the caller is the UI.
        // A Rebuild racing with this rebuilds from the same settings, so applying them once more is harmless.
        if (Volatile.Read(ref _started) && string.Equals(settings.DatabasePath, Volatile.Read(ref _settings).DatabasePath, StringComparison.OrdinalIgnoreCase))
        {
            Volatile.Write(ref _live, settings);
            Interlocked.Exchange(ref _pendingApply, settings.Clone());
            Task.Run(OnDriveTick); // now rather than on the next tick (off the caller's thread: it may list drives)
            return;
        }
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            StartNoLock(settings, forceRescan: false);
        }
    }

    /// <summary>Applies <see cref="Apply"/>'s settings (on the drive tick, once settled).</summary>
    void ApplyPending()
    {
        bool exclusionsChanged, accessedOn, journalChanges;
        lock (_gate)
        {
            var next = Interlocked.Exchange(ref _pendingApply, null);
            if (next == null || _disposed || !_settled) { if (next != null) _pendingApply ??= next; return; }
            exclusionsChanged = !SameExclusions(_settings, next);
            accessedOn = next.IndexDateAccessed && !_settings.IndexDateAccessed;
            // Recent changes from the journal asked for now: the NTFS monitors start over to read it.
            journalChanges = next.IndexRecentChanges && next.RecentChangesFromJournal
                             && !(_settings.IndexRecentChanges && _settings.RecentChangesFromJournal);
            _settings = next;
            if (exclusionsChanged) _filter = new ExclusionFilter(next);
            ConfigureIndex(next);
        }
        Reconcile(drivesChanged: true);
        RootIndexer[] roots;
        lock (_roots) roots = [.. _roots];
        foreach (var root in roots)
        {
            if (root.Released) continue;
            // Roots whose entries were built with other rules (their stamp says which) are rescanned in place, and so
            // are the ones without dates accessed once those are indexed (Everything rebuilds for either).
            if (exclusionsChanged && root.RulesStamp != root.Filter.Stamp)
                ((IIndexerHost)this).RequestRescan(root, "exclusions changed");
            else if (accessedOn && !root.HasDateAccessed && root.CanReadDateAccessed)
                ((IIndexerHost)this).RequestRescan(root, "reading dates accessed");
            else if (journalChanges && root is NtfsVolumeIndexer && Volatile.Read(ref root.ScanBusy) == 0)
            {
                root.StopMonitoring();
                root.StartMonitoring();
            }
        }
    }

    /// <summary>
    /// Turns the index's optional information on or off (date accessed, folder sizes, recent changes). Dates accessed
    /// turned off are gone: the roots no longer have them, so turning them on again reads them anew.
    /// </summary>
    void ConfigureIndex(IndexSettings settings)
    {
        Index.Configure(settings.IndexDateAccessed, settings.IndexFolderSizes, settings.IndexRecentChanges);
        if (settings.IndexDateAccessed) return;
        lock (_roots) foreach (var r in _roots) r.HasDateAccessed = false;
    }

    static bool SameExclusions(IndexSettings a, IndexSettings b) =>
        a.ExcludeHidden == b.ExcludeHidden && a.ExcludeSystem == b.ExcludeSystem
        && a.ExcludeFolders.SequenceEqual(b.ExcludeFolders, StringComparer.OrdinalIgnoreCase)
        && a.ExcludePatterns.SequenceEqual(b.ExcludePatterns, StringComparer.OrdinalIgnoreCase);

    /// <summary>Rescans everything from the start, with the settings Start or Apply was given as they are now.</summary>
    public void Rebuild()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            StopAllNoLock(saveFirst: false);
            _started = true;
            Index.Clear();
            _loaded = false;
            _settings = _live.Clone();
            _pendingApply = null;
            _filter = new ExclusionFilter(_settings);
            ConfigureIndex(_settings);
            EnsureDeviceWatcher();
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            SetState(IndexState.Scanning, "Rebuilding...");
            _planned = false;
            _worker = Task.Run(() => Run(loadDatabase: false, forceRescan: false, ct), ct);
        }
    }

    void EnsureDeviceWatcher()
    {
        if (_devices != null || !WatchDevices) return;
        try
        {
            _devices = new DeviceWatcher();
            _devices.VolumesChanged += () => _replanRequested = true;
        }
        catch (Exception ex) { LastError = ex; }
    }

    /// <summary>Cancels background work and stops all monitors (caller holds _gate).</summary>
    void StopAllNoLock(bool saveFirst)
    {
        _settled = false;
        Volatile.Write(ref _saveAt, 0);
        _cts.Cancel();
        try { _worker?.Wait(TimeSpan.FromSeconds(30)); } catch { }
        WaitForRootTasks();
        RootIndexer[] roots;
        lock (_roots) roots = [.. _roots];
        foreach (var r in roots) { try { r.Lifetime.Cancel(); } catch (ObjectDisposedException) { } }
        foreach (var r in roots) { try { r.StopMonitoring(); } catch { } }
        if (saveFirst) TrySave();
        lock (_saveGate)
        {
            // From here the index no longer matches the database: nothing may save until the next run has attached its roots.
            _loaded = false;
            lock (_roots) _roots.Clear();
        }
        foreach (var r in roots) { UnwatchRemoval(r); try { r.Dispose(); } catch { } }
        lock (_lastProbe) _lastProbe.Clear();
        lock (_lastWatchAttempt) _lastWatchAttempt.Clear();
        lock (_rescans) // tasks left behind finish on their own; they no longer count
        {
            _rescans.Clear();
            _quiet.Clear();
        }
        _worker = null;
        _scanningRoot = null;
        _scans = new ScanCounter();
    }

    void WaitForRootTasks()
    {
        Task[] rescans;
        lock (_rescans) rescans = [.. _rescans.Values];
        try { Task.WaitAll(rescans, RootTaskWait); } catch { }
    }

    void SetState(IndexState state, string status)
    {
        _state = state;
        _status = status;
        try { StateChanged?.Invoke(); } catch { }
    }

    /// <summary>Ready once the startup pass is done and no scan runs or waits to start any more.</summary>
    void SettleState()
    {
        if (!_settled || Volatile.Read(ref _scans.Active) != 0) return;
        lock (_rescans) if (_rescans.Count > _quiet.Count) return; // a root task queued but not scanning yet

        SetState(IndexState.Ready, _fallbackMode && CanTurnOnInstantIndexing ? "Instant indexing is off: scanning folders" : "");
    }

    void Run(bool loadDatabase, bool forceRescan, CancellationToken ct)
    {
        try
        {
            var settings = _settings;
            var loaded = new List<LoadedRoot>();
            if (loadDatabase)
            {
                SetState(IndexState.Loading, "Loading database...");
                loaded = IndexDatabase.Load(settings.DatabasePath, Index) ?? [];
            }
            ct.ThrowIfCancellationRequested();

            // The Store copy's helper still starting (Windows asking): its answer decides how the NTFS drives are read.
            if (_planAfter is { IsCompleted: false } decision)
            {
                if (_state == IndexState.Loading) SetState(IndexState.Loading, "Starting instant indexing...");
                try { decision.Wait(PlanWaitMs, ct); }
                catch (AggregateException) { }
            }
            ct.ThrowIfCancellationRequested();
            // From here this run finds out whether the service's pipe answers (UsesService): a helper that answers only
            // later needs a new start to be read through.
            _planned = true;

            // Decide the roots and match them with what the database had. Drives are listed even when whole drives
            // aren't indexed: they tell which added folders are on a network or USB drive.
            _planMask = LetterSource();
            var drives = DriveSource();
            var plan = IndexPlan.Plan(settings, drives, _filter);
            _lastFullPlanTicks = Environment.TickCount64;
            _fallbackMode = false;
            _usesService = false;
            _serviceAvailable = null;
            if (plan.Exists(x => x.Volume && x.Kind == DriveKind.Fixed)) AwaitService(ct);
            var pending = new List<RootIndexer>();
            var routine = new List<RootIndexer>();
            var background = new List<RootIndexer>();
            foreach (var planned in plan)
            {
                ct.ThrowIfCancellationRequested();
                var root = CreateRoot(planned);
                var match = loaded.FirstOrDefault(l => string.Equals(RootIndexer.NormalizeRootName(l.Path), root.RootName, StringComparison.OrdinalIgnoreCase))
                    ?? SavedUnderOtherName(loaded, plan, root);
                bool current = false;
                if (match != null)
                {
                    loaded.Remove(match);
                    if (!string.Equals(RootIndexer.NormalizeRootName(match.Path), root.RootName, StringComparison.OrdinalIgnoreCase))
                        Index.Rename(match.RootId, root.RootName, FileIndex.NoParent);
                    try { current = root.AttachLoaded(match) && !forceRescan; } catch { current = false; }
                    // Built with other exclusions (changed while the app was closed, or a rescan for them interrupted):
                    // not current, whatever the journal says. 0: a database from before stamps.
                    if (match.RulesStamp != 0 && match.RulesStamp != root.Filter.Stamp) current = false;
                    // Dates accessed are indexed now but weren't saved: read again (unless the source can't give them).
                    if (settings.IndexDateAccessed && !match.HasDateAccessed && root.CanReadDateAccessed) current = false;
                    // A database from before stamps is taken as built with today's rules, as "current" assumes: from now
                    // on an exclusion rescan cut short leaves a real mismatch behind instead of "unknown".
                    root.RulesStamp = match.RulesStamp != 0 ? match.RulesStamp : root.Filter.Stamp;
                }
                AddRoot(root);
                // Scanned roots go to their own tasks: a network share can take long or not answer at all, and a big
                // exFAT or ReFS drive has no journal to catch up from, so neither holds up the NTFS drives.
                if (root is FolderIndexer) background.Add(root);
                else if (current)
                {
                    root.StartMonitoring(); // replays the journal from the saved USN (catch-up)
                    // Saved by a version before 1.7.37, which could lose the sizes of files that were new just then (they
                    // showed as empty for good): read once more.
                    if (match!.WholeReadUtc == 0) routine.Add(root);
                }
                else pending.Add(root);
            }
            // Roots that are no longer configured.
            foreach (var stale in loaded) Index.Remove(stale.RootId);
            // Every planned root holds its entries now: from here a save writes everything that was loaded.
            _loaded = true;
            MarkChanged();
            if (PlannedWith(drives)) RaiseDrivesChanged();

            foreach (var root in background) StartScannedRoot(root, startup: !forceRescan);

            if (pending.Count + routine.Count > 0) SetState(IndexState.Scanning, "Scanning...");
            foreach (var root in pending.Concat(routine))
            {
                ct.ThrowIfCancellationRequested();
                ScanRoot(root, ct, routine.Contains(root));
                // What it read, and the entries it replaced: gone before the next drive's, or the memory for all of them adds up.
                CompactIfWorthwhile(releaseMemory: true);
            }
            if (pending.Count + routine.Count > 0 && !ct.IsCancellationRequested) TrySave();
            // Nothing new but what the drives are just catching up on, and that would wait for the save: a bit later then.
            else if (loadDatabase) Volatile.Write(ref _saveAt, Environment.TickCount64 + SaveAfterStartMs);
            _settled = true;
            if (Volatile.Read(ref _scans.Active) > 0 || background.Count > 0 && _state == IndexState.Loading)
                SetState(IndexState.Scanning, "Scanning...");
            SettleState();
            // Rescans replace whole roots, leaving the old copies as removed slots; and loading/scanning leaves
            // large temporary buffers behind. Reclaim both now that indexing has settled.
            CompactIfWorthwhile(releaseMemory: true);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            LastError = ex;
            SetState(IndexState.Error, "Indexing failed: " + ex.Message);
        }
    }

    /// <summary>
    /// A mapped network drive's saved copy, when the drive goes by its other name now. Run as administrator, its letter can
    /// be missing, and it is planned by its share ("\\server\share"); in a normal session it has the letter again. Taken
    /// for another root, its files were thrown away, and with the server off nothing could give them back.
    /// </summary>
    static LoadedRoot? SavedUnderOtherName(List<LoadedRoot> loaded, List<PlannedRoot> plan, RootIndexer root)
    {
        if (root is not FolderIndexer { WholeShare: true } share) return null;
        return loaded.FirstOrDefault(l => l.Kind == RootKind.Folder && share.IsSameShare(l)
            && !plan.Exists(x => string.Equals(x.Name, RootIndexer.NormalizeRootName(l.Path), StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// The service is installed, but its pipe isn't there: Windows is still starting it (Rock Preview starts with Windows
    /// too), or starts it again after a failure. Some seconds' wait is worth it, as every drive would be read folder by
    /// folder without it; what the database had is searchable meanwhile.
    /// </summary>
    void AwaitService(CancellationToken ct)
    {
        if (IsElevated) return;
        var pipe = ServicePipe();
        if (pipe == VolumePipe.Missing && ServiceExpected())
        {
            if (_state == IndexState.Loading) SetState(IndexState.Loading, "Waiting for the indexing service...");
            long until = Environment.TickCount64 + ServiceWaitMs;
            while (pipe == VolumePipe.Missing && Environment.TickCount64 < until)
            {
                if (ct.WaitHandle.WaitOne(500)) ct.ThrowIfCancellationRequested();
                pipe = ServicePipe();
            }
        }
        _serviceAvailable = pipe == VolumePipe.Answers;
    }

    /// <summary>
    /// While drives are scanned because the service wasn't there when they were planned: looks for it, and once it answers
    /// saves the index and starts over from that, with the service. True when it did.
    /// </summary>
    bool StartedOverWithService(long now)
    {
        if (!_fallbackMode || _serviceAvailable != false || IsElevated || now - _lastServiceLook < ServiceLookEveryMs) return false;
        _lastServiceLook = now;
        if (!ServiceExpected() || ServicePipe() != VolumePipe.Answers) return false;
        ServiceLookEveryMs = Math.Min(ServiceLookEveryMs * 2, MaxServiceLookMs); // a service that keeps failing: less often each time
        lock (_gate)
        {
            if (_disposed || !_settled) return false;
            StartNoLock(_live, forceRescan: false);
        }
        return true;
    }

    /// <summary>Makes the indexer for one planned root (NTFS through the service or as administrator, else scanning).</summary>
    RootIndexer CreateRoot(PlannedRoot p)
    {
        if (p.Volume)
        {
            var source = OpenVolume(p.Name);
            if (source != null)
            {
                if (source is ServiceVolumeSource) _usesService = true;
                return new NtfsVolumeIndexer(this, p.Name, source) { DriveKind = p.Kind, Plan = p };
            }
            // A fixed drive scanned instead is what the "turn on instant indexing" bar is about; a USB drive that an
            // older service won't read is just scanned.
            if (!IsElevated && p.Kind == DriveKind.Fixed) _fallbackMode = true;
        }
        // A local drive's change buffer is 1 MB (about 2,000 files of a burst while the app is held up); a share takes 64 KB at most.
        return new FolderIndexer(this, p.Name, p.Explicit)
        {
            DriveKind = p.Kind, IsNetwork = p.Network, Plan = p, WatchBuffer = p.Network ? 64 * 1024 : 1 << 20,
            Journal = p.Network ? null : JournalSource, Ticks = RootTicks, NobodyThere = () => IdleTime() >= Away,
        };
    }

    /// <summary>An NTFS volume's records: directly as administrator, else through the Rock Preview service (checked once).</summary>
    IVolumeSource? OpenVolume(string drive)
    {
        if (VolumeSource != null) return VolumeSource(drive);
        _serviceAvailable ??= !IsElevated && ServicePipe() == VolumePipe.Answers;
        return IsElevated ? LocalVolumeSource.TryOpen(drive) : _serviceAvailable == true ? ServiceVolumeSource.TryConnect(drive, 3000) : null;
    }

    /// <summary>Adds a root under the save lock, so a compaction or save sees it with consistent ids.</summary>
    void AddRoot(RootIndexer root)
    {
        lock (_saveGate) lock (_roots) _roots.Add(root);
        WatchRemoval(root);
    }

    /// <summary>
    /// Scans one root. Never twice at once for the same root: a request that comes while it scans (a watcher overflow)
    /// makes the running scan go once more when it finishes. <paramref name="routine"/>: an NTFS drive whose entries are
    /// current is read again (<see cref="NtfsVolumeIndexer.ReadDue"/>), and stays as it is when that fails.
    /// </summary>
    void ScanRoot(RootIndexer root, CancellationToken ct, bool routine = false)
    {
        if (Interlocked.CompareExchange(ref root.ScanBusy, 1, 0) != 0)
        {
            root.RescanPending = true;
            return;
        }
        var counter = _scans;
        Interlocked.Increment(ref counter.Active);
        root.ScanIdle.Reset();
        _scanningRoot = root;
        try { StateChanged?.Invoke(); } catch { }
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, root.Lifetime.Token);
            ulong rules;
            do
            {
                root.RescanPending = false;
                rules = root.Filter.Stamp;
                long before = root.LastScanUtc;
                if (routine && root is NtfsVolumeIndexer drive) drive.Scan(linked.Token, routine);
                else root.Scan(linked.Token);
                routine = false; // once more: for a reason
                // A scan that completed (not one that found the root offline) built the entries with these rules.
                if (root.LastScanUtc != before) root.RulesStamp = rules;
                root.RetryAtTicks = 0;
                _unsaved = true;
            }
            // Again if asked meanwhile, or if the exclusions changed while it ran (changed, then changed back, say).
            while ((root.RescanPending || (root.Status == RootStatus.Ready && root.Filter.Stamp != rules)) && !linked.IsCancellationRequested);
            if (!linked.IsCancellationRequested) root.StartMonitoring();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { /* this root was dropped or released */ }
        catch (Exception ex)
        {
            LastError = ex;
            // Keep what it has (and its journal, if that still works), and try again in a while.
            if (!routine)
            {
                root.Detail = ex.Message;
                root.RetryAtTicks = Environment.TickCount64 + RetryFailedScanMs;
            }
            try { if (!root.Lifetime.IsCancellationRequested) root.StartMonitoring(); } catch { }
        }
        finally
        {
            if (_scanningRoot == root) _scanningRoot = null;
            Interlocked.Decrement(ref counter.Active);
            Volatile.Write(ref root.ScanBusy, 0);
            root.ScanIdle.Set();
            MarkChanged();
        }
    }

    // ---- background work per root ----

    /// <summary>
    /// Runs <paramref name="work"/> for one root on its own task, unless that root already has one; then a
    /// <paramref name="rescan"/> is remembered and run when the current task ends. <paramref name="quiet"/>: nothing that
    /// shows, so nobody is told when it is done.
    /// </summary>
    bool RunRootTask(RootIndexer root, string? status, Action<CancellationToken> work, bool rescan = false, bool quiet = false)
    {
        // Not under _gate: the indexing worker gets here while Start or Rebuild may hold it, waiting for the worker.
        if (_disposed || root.Lifetime.IsCancellationRequested) return false;
        CancellationToken ct;
        try { ct = _cts.Token; }
        catch (ObjectDisposedException) { return false; }
        lock (_rescans)
        {
            if (ct.IsCancellationRequested) return false;
            if (_rescans.ContainsKey(root))
            {
                if (rescan) root.RescanPending = true;
                return false;
            }
            var task = Task.Run(() =>
            {
                try
                {
                    if (status != null) SetState(IndexState.Scanning, status);
                    work(ct);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { LastError = ex; }
                finally
                {
                    Interlocked.Increment(ref _ending);
                    lock (_rescans)
                    {
                        if (_rescans.TryGetValue(root, out var t) && t.Id == Task.CurrentId)
                        {
                            _rescans.Remove(root);
                            _quiet.Remove(root);
                        }
                    }
                    if (!ct.IsCancellationRequested && root.RescanPending && !root.Lifetime.IsCancellationRequested)
                        RunRootTask(root, $"Rescanning {root.RootPath}", c => ScanRoot(root, c), rescan: true);
                    else if (!ct.IsCancellationRequested) AfterRootWork(quiet);
                    Interlocked.Decrement(ref _ending);
                }
            });
            _rescans[root] = task;
            if (quiet) _quiet.Add(root);
        }
        return true;
    }

    /// <summary>When the last root task is done: Ready, then save what the scans found and reclaim memory.</summary>
    void AfterRootWork(bool quiet)
    {
        if (!_settled || Volatile.Read(ref _scans.Active) != 0) return;
        lock (_rescans) if (_rescans.Count > _quiet.Count) return; // others still running (this one has left already)
        if (!quiet || _state != IndexState.Ready) SettleState();
        try
        {
            CompactIfWorthwhile(releaseMemory: _releasePending);
            if (_unsaved || PositionsDue()) TrySave();
        }
        catch (Exception ex) { LastError = ex; }
    }

    /// <summary>
    /// A drive's journal has gone on so far that the saved copy will soon be too old to catch up on
    /// (<see cref="FolderIndexer.SaveDue"/>). Every half hour at most: a save that fails (a full disk) isn't tried each minute.
    /// </summary>
    bool PositionsDue()
    {
        if (_lastSaveTicks != 0 && Environment.TickCount64 - _lastSaveTicks < PositionSaveMs) return false;
        RootIndexer[] roots;
        lock (_roots) roots = [.. _roots];
        return Array.Exists(roots, r => r is FolderIndexer { SaveDue: true });
    }

    /// <summary>
    /// Follows a scanned root's journal (<see cref="FolderIndexer.KeepUp"/>). Not a scan as far as anyone can see, but an
    /// eject waits for it as for one, and no scan of the root starts meanwhile.
    /// </summary>
    static void KeepUp(FolderIndexer root, CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref root.ScanBusy, 1, 0) != 0) return;
        root.ScanIdle.Reset();
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, root.Lifetime.Token);
            root.KeepUp(linked.Token);
        }
        finally
        {
            Volatile.Write(ref root.ScanBusy, 0);
            root.ScanIdle.Set();
        }
    }

    /// <summary>
    /// A scanned root (network share, non-NTFS drive, added folder) at startup or when added. A network root scanned
    /// recently resumes its loaded entries after checking the share answers; anything else is (re)scanned, or caught up
    /// from its drive's journal, keeping what it had searchable meanwhile. Off the indexing thread, since an unreachable
    /// server can take long to answer.
    /// </summary>
    void StartScannedRoot(RootIndexer root, bool startup)
    {
        RunRootTask(root, null, ct =>
        {
            if (startup && root.IsNetwork && root is FolderIndexer f && f.ScannedWithin(RescanInterval(fallback: TimeSpan.FromHours(1)))
                && (root.RulesStamp == 0 || root.RulesStamp == root.Filter.Stamp) && (!_settings.IndexDateAccessed || root.HasDateAccessed)
                && f.ResumeLoaded(ct))
            {
                MarkChanged();
                return;
            }
            SetState(IndexState.Scanning, root is FolderIndexer { CanFollowJournal: true } ? CatchingUpText(root.RootPath) : $"Scanning {root.RootPath}");
            ScanRoot(root, ct);
        });
    }

    TimeSpan RescanInterval(TimeSpan fallback) =>
        _settings.NetworkRescanMinutes > 0 ? TimeSpan.FromMinutes(_settings.NetworkRescanMinutes) : fallback;

    // ---- drives coming and going ----

    void OnDriveTick()
    {
        if (Interlocked.Exchange(ref _driveTickBusy, 1) != 0) return;
        try
        {
            if (!_settled || _disposed) return;
            if (Volatile.Read(ref _pendingApply) != null) ApplyPending();
            uint mask = LetterSource();
            long now = Environment.TickCount64;
            if (StartedOverWithService(now)) return;
            bool changed = mask != _planMask || _replanRequested;
            if (changed || now - _lastFullPlanTicks >= FullDriveCheckMs || AnyReleased())
            {
                _replanRequested = false;
                _planMask = mask;
                _lastFullPlanTicks = now;
                Reconcile(drivesChanged: changed);
            }
            ScheduleRootWork(now);
            // Otherwise only done after a scan, which drives read through the service never have again: with every build and
            // install the entries of deleted files piled up in memory (200 MB per 600,000) until the app was closed.
            // Rows chosen in the results are let go of when it happens, so not while somebody works, unless it is a lot.
            if (now - _lastCompactLook >= CompactLookEveryMs && (IdleTime() >= Away || Index.DeadCount > Index.Count / 3))
            {
                _lastCompactLook = now;
                CompactIfWorthwhile(releaseMemory: false);
            }
            if (Volatile.Read(ref _saveAt) is not 0 and long due && now >= due) TrySave();
        }
        catch (Exception ex) { LastError = ex; }
        finally { Volatile.Write(ref _driveTickBusy, 0); }
    }

    bool AnyReleased()
    {
        lock (_roots) return _roots.Exists(r => r.Released && (r.EjectFailed || Environment.TickCount64 - r.ReleasedAtTicks > 60_000));
    }

    /// <summary>
    /// Brings the roots in line with the drives there are now: new ones are scanned, gone ones dropped. Then, when the
    /// drives differ from those of the last plan, <see cref="DrivesChanged"/>.
    /// </summary>
    void Reconcile(bool drivesChanged)
    {
        var settings = _settings;
        var drives = DriveSource();
        var plan = IndexPlan.Plan(settings, drives, _filter);
        bool drivesNew;
        lock (_gate)
        {
            if (_disposed || !_settled || !ReferenceEquals(settings, _settings)) return;
            RootIndexer[] current;
            lock (_roots) current = [.. _roots];
            var drop = new List<RootIndexer>();
            var add = new List<PlannedRoot>();
            var revive = new List<RootIndexer>();
            long now = Environment.TickCount64;
            foreach (var r in current)
            {
                var p = plan.FirstOrDefault(x => string.Equals(x.Name, r.RootName, StringComparison.OrdinalIgnoreCase));
                if (p == null) { drop.Add(r); continue; } // its drive is gone, or Settings no longer wants it
                if (r.Plan != null && !SameShape(r.Plan, p)) { drop.Add(r); continue; } // reformatted, now a network share...
                if (r.Released)
                {
                    // Let go of for an eject or a volume lock: wait until Windows says it didn't happen (or a minute
                    // passes) before touching the drive again, or the new handles would block it. Then pick up where it
                    // was (a failed "chkdsk C: /f" lock must not mean reading all of C: again).
                    if (r.EjectFailed || now - r.ReleasedAtTicks > 60_000)
                    {
                        IVolumeSource? source = r is NtfsVolumeIndexer ? OpenVolume(r.RootName) : null;
                        if ((r is not NtfsVolumeIndexer || source != null) && r.Revive(source)) revive.Add(r);
                        else { source?.Dispose(); drop.Add(r); }
                    }
                }
            }
            foreach (var p in plan)
            {
                bool have = current.Any(r => !drop.Contains(r) && string.Equals(r.RootName, p.Name, StringComparison.OrdinalIgnoreCase));
                if (!have) add.Add(p);
            }
            // Drives changed: an offline folder (on a USB drive just plugged back in, say) is worth checking now.
            if (drivesChanged || drop.Count > 0 || add.Count > 0) lock (_lastProbe) _lastProbe.Clear();
            foreach (var r in revive)
            {
                UnwatchRemoval(r);
                WatchRemoval(r);
                if (r is NtfsVolumeIndexer)
                {
                    r.StartMonitoring(); // resumes the journal from where it stopped
                    // A rescan for changed exclusions that the release cut short (or that skipped it) is still owed.
                    if (r.RulesStamp != r.Filter.Stamp) ((IIndexerHost)this).RequestRescan(r, "exclusions changed");
                }
                else ((IIndexerHost)this).RequestRescan(r, "the eject didn't happen");
            }
            if (drop.Count > 0 || add.Count > 0)
            {
                // A mapped drive whose letter came (or went) keeps its files under its new name.
                var renamed = new Dictionary<PlannedRoot, FolderIndexer>();
                foreach (var p in add)
                    if (drop.Find(r => r is FolderIndexer f && f.IsSameShare(p)) is FolderIndexer was)
                    {
                        drop.Remove(was);
                        renamed[p] = was;
                    }
                foreach (var r in drop) DropRoot(r);
                foreach (var p in add)
                {
                    var root = CreateRoot(p);
                    if (renamed.TryGetValue(p, out var before) && root is FolderIndexer after)
                    {
                        RenameRoot(before, after);
                        StartScannedRoot(root, startup: true);
                        continue;
                    }
                    AddRoot(root);
                    if (root is FolderIndexer) StartScannedRoot(root, startup: false);
                    else RunRootTask(root, $"Scanning {root.RootPath} (new drive)", ct => ScanRoot(root, ct));
                }
                MarkChanged();
            }
            // Under the gate, once the roots are in line: a restart (which plans again) can't come in between.
            drivesNew = PlannedWith(drives);
        }
        if (drivesNew) RaiseDrivesChanged();
    }

    /// <summary>Records the drives a plan was made with; true when they differ from the last plan's.</summary>
    bool PlannedWith(IReadOnlyList<DriveEntry> drives)
    {
        if (_plannedDrives.SequenceEqual(drives)) return false;
        _plannedDrives = [.. drives];
        return true;
    }

    void RaiseDrivesChanged()
    {
        try { DrivesChanged?.Invoke(); } catch { }
    }

    static bool SameShape(PlannedRoot a, PlannedRoot b) => a with { Ready = b.Ready } == b;

    /// <summary>Stops a root's scan, its watcher and its eject watch.</summary>
    void StopRoot(RootIndexer root)
    {
        UnwatchRemoval(root);
        try { root.Lifetime.Cancel(); } catch (ObjectDisposedException) { }
        Task? running;
        lock (_rescans) _rescans.TryGetValue(root, out running);
        try { running?.Wait(RootTaskWait); } catch { }
        try { root.StopMonitoring(); } catch { }
    }

    /// <summary>A root goes on under another name (the same share), with the entries it has.</summary>
    void RenameRoot(FolderIndexer old, FolderIndexer now)
    {
        StopRoot(old);
        lock (_saveGate)
        {
            now.TakeOver(old);
            lock (_roots)
            {
                _roots.Remove(old);
                _roots.Add(now);
            }
        }
        WatchRemoval(now);
        try { old.Dispose(); } catch { }
    }

    /// <summary>Stops a root and takes its entries out of the index (its drive went away or is no longer wanted).</summary>
    void DropRoot(RootIndexer root)
    {
        StopRoot(root);
        // The root stays in the list until its entries are gone, so a compaction meanwhile renumbers its ids too.
        lock (_saveGate)
        {
            lock (root.Sync)
            {
                if (root.RootId >= 0) Index.Remove(root.RootId);
            }
            lock (_roots) _roots.Remove(root);
        }
        lock (_lastProbe) _lastProbe.Remove(root);
        lock (_lastWatchAttempt) _lastWatchAttempt.Remove(root);
        try { root.Dispose(); } catch { }
    }

    /// <summary>
    /// Per scanned root: a quiet check whether an offline one is back, a retry of a scan that failed, for network roots a
    /// scheduled rescan when due, and for one on a drive with a change journal a look at that now and then.
    /// </summary>
    void ScheduleRootWork(long now)
    {
        RootIndexer[] roots;
        lock (_roots) roots = [.. _roots.Where(r => !r.Released)];
        bool reading = false;
        foreach (var root in roots)
        {
            EnsureRemovalWatch(root, now);
            lock (_rescans) if (_rescans.ContainsKey(root)) continue;
            if (root is FolderIndexer due && due.WatcherDue)
            {
                // Watched again first: only then is a rescan worth it (changes went unseen meanwhile). A watcher that still
                // can't be made costs nothing but its next try.
                RunRootTask(root, null, ct =>
                {
                    if (!due.TryWatchNow() || ct.IsCancellationRequested) return;
                    SetState(IndexState.Scanning, $"Rescanning {root.RootPath} (watching for changes again)");
                    ScanRoot(root, ct);
                });
            }
            else if (root.RetryAtTicks != 0 && now >= root.RetryAtTicks)
            {
                root.RetryAtTicks = 0;
                RunRootTask(root, $"Rescanning {root.RootPath} (trying again)", ct => ScanRoot(root, ct), rescan: true);
            }
            else if (root.Status == RootStatus.Offline && root is FolderIndexer folder)
            {
                lock (_lastProbe)
                {
                    if (_lastProbe.TryGetValue(root, out long last) && now - last < OfflineProbeMs) continue;
                    _lastProbe[root] = now;
                }
                RunRootTask(root, null, ct =>
                {
                    if (!folder.IsReachable(ct) || ct.IsCancellationRequested) return;
                    SetState(IndexState.Scanning, $"Rescanning {root.RootPath} (back online)");
                    ScanRoot(root, ct);
                });
            }
            else if (root.IsNetwork && root.Status == RootStatus.Ready && _settings.NetworkRescanMinutes > 0 && root.LastScanUtc > 0)
            {
                var since = DateTime.UtcNow - DateTime.FromFileTimeUtc(root.LastScanUtc);
                // A scan time in the future (the clock was wrong, then corrected) counts as due.
                if (since < TimeSpan.Zero || since >= TimeSpan.FromMinutes(_settings.NetworkRescanMinutes))
                    RunRootTask(root, $"Rescanning {root.RootPath} (checking for changes)", ct => ScanRoot(root, ct), rescan: true);
            }
            else if (root is FolderIndexer { KeepUpDue: true } followed)
                RunRootTask(root, null, ct => KeepUp(followed, ct), quiet: true);
            // One drive after the other, while nobody is there: rows chosen in the results are let go of.
            else if (root is NtfsVolumeIndexer { ReadDue: true } && !reading && Volatile.Read(ref _scans.Active) == 0 && IdleTime() >= Away)
                reading = RunRootTask(root, null, ct => ScanRoot(root, ct, routine: true), quiet: true);
        }
    }

    /// <summary>For drives that can be ejected: close every handle when Windows asks, so Safely Remove works.</summary>
    void WatchRemoval(RootIndexer root)
    {
        // Any local root, folders added from Settings too: a handle anywhere on a drive blocks its eject, and USB hard
        // disks report as fixed.
        if (_devices == null || root.IsNetwork) return;
        var watch = _devices.WatchRemoval(root.RootPath,
            release: () => LetGo(root),
            ejectFailed: () =>
            {
                root.EjectFailed = true;
                _replanRequested = true;
            },
            gone: () => DriveGone(root));
        if (watch == null) return;
        lock (_removalWatches) _removalWatches[root] = watch;
    }

    /// <summary>
    /// A root's drive was pulled out, and is maybe back before anyone looks (an external disk does that as the PC wakes):
    /// what is open on it is dead either way. Let go of, it is dropped when the drive is gone, and picked up where it was if
    /// not.
    /// </summary>
    void DriveGone(RootIndexer root)
    {
        if (!root.Released) LetGo(root);
        root.EjectFailed = true;
        _replanRequested = true;
    }

    /// <summary>Closes everything open on a root's drive.</summary>
    void LetGo(RootIndexer root)
    {
        root.ReleasedAtTicks = Environment.TickCount64;
        try { root.Lifetime.Cancel(); } catch (ObjectDisposedException) { }
        // A scan in progress closes its find handles once it sees the cancel; give it a moment to.
        root.ScanIdle.Wait(5000);
        root.Release();
        Index.Content?.LetGo(root.RootName); // a file being read inside there is open too
    }

    /// <summary>
    /// A local root whose eject watch couldn't be set up (its card reader was empty, its BitLocker drive locked) gets
    /// one now that it answers, at most every 30 seconds.
    /// </summary>
    void EnsureRemovalWatch(RootIndexer root, long now)
    {
        if (_devices == null || root.IsNetwork || root.Released || root.Status != RootStatus.Ready) return;
        lock (_removalWatches) if (_removalWatches.ContainsKey(root)) return;
        lock (_lastWatchAttempt)
        {
            if (_lastWatchAttempt.TryGetValue(root, out long last) && now - last < 30_000) return;
            _lastWatchAttempt[root] = now;
        }
        WatchRemoval(root);
    }

    void UnwatchRemoval(RootIndexer root)
    {
        IDisposable? watch;
        lock (_removalWatches)
        {
            if (!_removalWatches.Remove(root, out watch)) return;
        }
        try { watch.Dispose(); } catch { }
    }

    // ---- what Settings shows ----

    public IReadOnlyList<IndexedRootInfo> GetRoots()
    {
        RootIndexer[] roots;
        lock (_roots) roots = [.. _roots];
        var counts = Index.CountByRoot();
        var list = new List<IndexedRootInfo>(roots.Length);
        foreach (var r in roots)
        {
            int items = r.RootId >= 0 ? counts.GetValueOrDefault(r.RootId) : 0;
            list.Add(new IndexedRootInfo(r.RootPath, r.DriveKind, r.IsNetwork, r.Method, r.Status, items, r.Detail));
        }
        return list;
    }

    /// <summary>
    /// The root named <paramref name="rootName"/> as it is now, or null when there is none (not planned, the database
    /// still loading, a rebuild started over, stopped). A root let go of for an eject counts as none.
    /// </summary>
    public RootState? StateOfRoot(string rootName)
    {
        ArgumentNullException.ThrowIfNull(rootName);
        string name = RootIndexer.NormalizeRootName(rootName);
        // Only the list lock, briefly: never the index lock or a count, which a scan or save can hold for long.
        lock (_roots)
        {
            foreach (var r in _roots)
                if (!r.Released && string.Equals(r.RootName, name, StringComparison.OrdinalIgnoreCase))
                    return new RootState(r.Status, r.RootId >= 0, r.Complete);
        }
        return null;
    }

    /// <summary>
    /// A listing that lets go of a drive being ejected as the index does, told by this manager's device notifications
    /// (listened to from <see cref="Start"/> on).
    /// </summary>
    public FolderListing CreateListing(IReadOnlyList<string> folders, IndexSettings settings) =>
        new(folders, settings, Index.RunHistory, Volatile.Read(ref _devices));

    // ---- IIndexerHost ----

    void IIndexerHost.MarkChanged() => MarkChanged();

    void MarkChanged() => Interlocked.Exchange(ref _changePending, 1);

    void IIndexerHost.ReportProgress(RootIndexer root, long objects) { }

    void IIndexerHost.RequestRescan(RootIndexer root, string reason)
    {
        if (root.Lifetime.IsCancellationRequested) return;
        if (Volatile.Read(ref root.ScanBusy) != 0) { root.RescanPending = true; return; }
        RunRootTask(root, $"Rescanning {root.RootPath} ({reason})", ct => ScanRoot(root, ct), rescan: true);
    }

    // On a thread of its own: letting go waits for the root's thread, which is the one that asks.
    void IIndexerHost.DriveLost(RootIndexer root) => Task.Run(() => DriveGone(root));

    void OnTick()
    {
        if (Interlocked.Exchange(ref _changePending, 0) != 0)
        {
            try { Index.RaiseChanged(); } catch { }
        }
        if (_state is IndexState.Scanning or IndexState.Loading)
        {
            try { StateChanged?.Invoke(); } catch { }
        }
    }

    // ---- memory ----

    /// <summary>
    /// Renumbers the index without its removed slots once they make up a meaningful share, translating every
    /// root's stored ids under the same locks <see cref="Save"/> uses. Skipped while any scan is running.
    /// </summary>
    void CompactIfWorthwhile(bool releaseMemory)
    {
        if (Volatile.Read(ref _scans.Active) != 0)
        {
            _releasePending |= releaseMemory; // do it when the scans are done
            return;
        }
        int dead = Index.DeadCount;
        if (dead > 50_000 && dead > Index.Count / 16)
        {
            lock (_saveGate)
            {
                // Under the save lock: roots are added and dropped under it too, so this list matches the ids.
                RootIndexer[] roots;
                lock (_roots) roots = [.. _roots];
                var taken = new List<object>();
                try
                {
                    foreach (var r in roots) { Monitor.Enter(r.Sync); taken.Add(r.Sync); }
                    if (Volatile.Read(ref _scans.Active) == 0)
                    {
                        var remap = Index.Compact();
                        foreach (var r in roots) r.Remap(remap);
                    }
                }
                finally
                {
                    for (int i = taken.Count - 1; i >= 0; i--) Monitor.Exit(taken[i]);
                }
            }
            releaseMemory = true;
        }
        if (releaseMemory)
        {
            _releasePending = false;
            ReleaseMemory();
        }
    }

    /// <summary>
    /// Gives the memory back: the full compacting collection, or with folders watched a background one now and the full one
    /// once they are quiet (<see cref="MemoryRelease"/>: a quarter-second stop would overflow their change buffers).
    /// </summary>
    static void ReleaseMemory() => MemoryRelease.Release();

    // ---- persistence ----

    public void Save()
    {
        if (!_loaded) return; // never overwrite a database we have not read yet
        lock (_saveGate)
        {
            if (!_loaded) return; // stopped meanwhile: the roots may be gone already
            RootIndexer[] roots;
            lock (_roots) roots = [.. _roots];
            // Lock order: every root's Sync, then the index lock (taken inside IndexDatabase.Save).
            var taken = new List<object>();
            try
            {
                foreach (var r in roots) { Monitor.Enter(r.Sync); taken.Add(r.Sync); }
                int count = Index.Count;
                var infos = new List<DbRoot>(roots.Length);
                foreach (var r in roots)
                {
                    if (r.RootId < 0 || !Index.IsAlive(r.RootId)) continue;
                    var (jid, usn) = r.JournalPosition;
                    infos.Add(new DbRoot
                    {
                        Path = r.RootName,
                        Kind = r.Kind,
                        JournalId = jid,
                        NextUsn = usn,
                        RulesStamp = r.RulesStamp,
                        HasDateAccessed = r.HasDateAccessed,
                        WholeReadUtc = r.WholeReadUtc,
                        RootId = r.RootId,
                        IdToFrn = r.Kind == RootKind.Ntfs ? r.BuildIdToFrn(count) : null,
                    });
                }
                _unsaved = false;
                Volatile.Write(ref _saveAt, 0);
                _lastSaveTicks = Environment.TickCount64;
                IndexDatabase.Save(_settings.DatabasePath, Index, infos);
                Saves++;
                foreach (var r in roots) (r as FolderIndexer)?.Saved();
            }
            finally
            {
                for (int i = taken.Count - 1; i >= 0; i--) Monitor.Exit(taken[i]);
            }
        }
    }

    void TrySave()
    {
        try { Save(); } catch (Exception ex) { LastError = ex; }
    }

    /// <summary>
    /// Saves at once, then closes. Closed by Windows, the app has a few seconds, and closing can take longer (a server that
    /// doesn't answer). Not saved a second time after that, as <see cref="Dispose"/> does, unless a scan ended meanwhile:
    /// what changed since then is in the drives' journals, or read again at the next start.
    /// </summary>
    public void End()
    {
        bool saved = false;
        try
        {
            Save();
            saved = true;
        }
        catch (Exception ex) { LastError = ex; }
        Close(save: !saved);
    }

    public void Dispose() => Close(save: true);

    void Close(bool save)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _settled = false;
            _cts.Cancel();
            try { _worker?.Wait(TimeSpan.FromSeconds(30)); } catch { }
            WaitForRootTasks();
            RootIndexer[] roots;
            lock (_roots) roots = [.. _roots];
            foreach (var r in roots) { try { r.Lifetime.Cancel(); } catch (ObjectDisposedException) { } }
            foreach (var r in roots) { try { r.StopMonitoring(); } catch { } }
            if (save || _unsaved) TrySave();
            foreach (var r in roots) { UnwatchRemoval(r); try { r.Dispose(); } catch { } }
            lock (_saveGate)
            {
                _loaded = false;
                lock (_roots) _roots.Clear();
            }
        }
        _driveTick.Dispose();
        _tick.Dispose();
        try { _devices?.Dispose(); } catch { }
        _cts.Dispose();
    }

    /// <summary>Test hook: how often the index was saved.</summary>
    internal int Saves { get; private set; }

    /// <summary>Test hook: applies queued folder-watcher events immediately.</summary>
    internal void FlushPendingChanges()
    {
        RootIndexer[] roots;
        lock (_roots) roots = [.. _roots];
        foreach (var r in roots) if (r is FolderIndexer f) f.ProcessPending();
    }

    /// <summary>Test hook: looks at the drives now instead of on the next tick.</summary>
    internal void CheckDrivesNow()
    {
        _replanRequested = true;
        OnDriveTick();
    }

    /// <summary>Test hook: what the device watcher says when a root's drive has been pulled out.</summary>
    internal void DriveGoneForTest(string rootName)
    {
        RootIndexer root;
        lock (_roots) root = _roots.Single(r => string.Equals(r.RootName, rootName, StringComparison.OrdinalIgnoreCase));
        DriveGone(root);
    }

    /// <summary>Test hook: waits until no root task is running, nor the save after one.</summary>
    internal bool WaitForBackgroundWork(int timeoutMs)
    {
        var until = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < until)
        {
            Task[] running;
            lock (_rescans) running = [.. _rescans.Values];
            if (running.Length == 0 && Volatile.Read(ref _ending) == 0 && (_worker?.IsCompleted ?? true)) return true;
            try { Task.WaitAll(running, 100); } catch { }
            Thread.Sleep(10);
        }
        return false;
    }
}
