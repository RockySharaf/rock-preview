using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Anything.Core;
using Anything.Preview.Util;
using Microsoft.Win32;

namespace Anything.Preview.Interop;

/// <summary>
/// One file in a handler that runs in a process of its own. That program may have to start first, reads the file for as long as
/// it takes, and may hang at any time. So the window's thread asks nothing of it. A thread made for this one file creates the
/// handler, has it show the file, tells it the size of the pane, and in the end to put the file away. (It is in COM's
/// multithreaded apartment, where a call waits without any window's messages.) A file that is left before it shows isn't shown
/// any more: once the handler has answered what it was asked last, it is told to put it away.
/// </summary>
internal sealed class OutsideHandler
{
    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, uint ctx, ref Guid iid, out IntPtr ppv);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr window, out RECT r);

    private const uint CLSCTX_LOCAL_SERVER = 4;

    /// <summary>
    /// The handler's object with all it can be asked for. That is asked for right after it was created, where nobody gives up on
    /// the answer: the program counts it as a reference, and when the answer finds nobody, it holds on to the object for good.
    /// </summary>
    private sealed record Made(object Object, IPreviewHandler? Handler, WaysIn Ways)
    {
        public Made(object its) : this(its, its as IPreviewHandler, new(its)) { }
    }

    private readonly int _patienceMs, _shortPatienceMs;
    private readonly Turn _turn;
    private readonly Action<OutsideHandler> _changed;
    private readonly SynchronizationContext _window = SynchronizationContext.Current as WindowsFormsSynchronizationContext ?? new WindowsFormsSynchronizationContext();
    private readonly AutoResetEvent _wake = new(false);
    private readonly CancellationTokenSource _leaving = new();
    private readonly ManualResetEvent _away = new(false);
    private readonly object _gate = new();
    private bool _left, _hasTurn, _given;
    private Made? _made;  // the thread's own, as is the next
    private bool _hasFile;

    /// <summary>
    /// To be made on the window's thread, which gives it a frame for the handler's window and what keeps that window's program
    /// from our input. It is told (<paramref name="changed"/>) when the file shows or can't be shown, and, once it was left, when
    /// it is <see cref="Away"/>.
    /// </summary>
    public OutsideHandler(string path, Guid clsid, PreviewFrame frame, InputTie tie, int patienceMs, int shortPatienceMs, Action<OutsideHandler> changed)
    {
        (Path, Clsid, Frame, Tie, _patienceMs, _shortPatienceMs, _changed) = (path, clsid, frame, tie, patienceMs, shortPatienceMs, changed);
        Program = ProgramOf(clsid);
        _turn = Turns.GetOrAdd(Program, _ => new());
        Going[this] = true;
        var thread = new Thread(Run) { IsBackground = true, Name = "A file in a previewer" };
        thread.SetApartmentState(ApartmentState.MTA);
        // Whoever starts a thread waits until that runs, which may take a while on a busy computer: not the window's.
        ThreadPool.UnsafeQueueUserWorkItem(_ => Start(thread), null);
    }

    private void Start(Thread thread)
    {
        try { thread.Start(); }
        catch (Exception e) // there is no memory for one more
        {
            Error = e.Message;
            End();
        }
    }

    public string Path { get; }
    public Guid Clsid { get; }
    public PreviewFrame Frame { get; }
    public InputTie Tie { get; }

    /// <summary>What the handler runs in, as the registry has it: the same for all that share a program.</summary>
    public string Program { get; }

    // How loading it ended; for the window's thread, once it was told.

    /// <summary>The handler shows the file.</summary>
    public bool Shown { get; private set; }

    /// <summary>The handler was created, or time ran out while its program was starting (the next file may find it running).</summary>
    public bool Started { get; private set; }

    /// <summary>It was given the file: it may have it open, and how long it took is its own doing. True from that moment on.</summary>
    public bool Given { get { lock (_gate) return _given; } }

    /// <summary>Its program had other files to load, for all the time there was.</summary>
    public bool NoTurn { get; private set; }

    /// <summary>The handler left something unanswered, and is not to be waited for.</summary>
    public bool Silent { get; private set; }

    /// <summary>It didn't load the file in the time it had for that.</summary>
    public bool Overran { get; private set; }

    /// <summary>What Windows answered instead of a handler in a process of its own; 0 when there was one, or no answer.</summary>
    public int NotCreated { get; private set; }

    public string? Error { get; private set; }

    /// <summary>Its window answered right after the file showed; if not, it goes on with something.</summary>
    public bool Answers { get; private set; }

    /// <summary>How long it took, from when it was its turn.</summary>
    public long Ms { get; private set; }

    /// <summary>For the window's thread to remember that it has dealt with how the loading ended, and with the end of it all.</summary>
    public bool Seen { get; set; }
    public bool Dropped { get; set; }

    // Afterwards; all of it on the window's thread, which never waits here unless it says for how long.

    /// <summary>The frame has another size: the handler is told, unless it doesn't need to be.</summary>
    public void Fit() => _wake.Set();

    /// <summary>
    /// The file isn't wanted any more, whether it shows already or not. A handler that is <paramref name="silent"/> may be so for
    /// long, and holds up no other file of its program. The frame goes out of the window, and by itself in the end.
    /// </summary>
    public void Leave(bool silent)
    {
        Tie.Leave(); // or this could wait for the program
        Frame.Leave();
        bool shown;
        lock (_gate)
        {
            if (_left) return;
            (_left, shown, Silent) = (true, Shown, Silent || silent);
            // The next file is often asked for right after this, and is to come after it.
            if (shown && !silent && !_hasTurn) _hasTurn = _turn.Take(0);
        }
        if (!shown || silent) File.Dispose(); // the handler gets no more of it to read, and is done the sooner
        _leaving.Cancel();
        _wake.Set();
    }

    /// <summary>Whether a file that was left has been put away, or will be some time by a handler that doesn't answer.</summary>
    public bool Away(int withinMs = 0) => _away.WaitOne(withinMs);

    /// <summary>The handler's program is dealing with this file right now, not with another one's.</summary>
    public bool HasTurn { get { lock (_gate) return _hasTurn; } }

    private GivenFile File { get; } = new();
    private bool Left { get { lock (_gate) return _left; } }

    private static readonly ConcurrentDictionary<OutsideHandler, bool> Going = new();

    /// <summary>
    /// For files that are about to be renamed or deleted: waits until those that no pane shows any more are free, put away by every
    /// handler that was given one. It isn't for long, and one that is known not to answer isn't waited for.
    /// </summary>
    public static void WaitUntilFree(Func<string, bool> which, int atMostMs = PreviewHandlerRules.ShortPatienceMs)
    {
        var clock = Stopwatch.StartNew();
        foreach (var its in Going.Keys)
            if (its is { Left: true, Given: true, Silent: false } && which(its.Path))
                its.Away((int)Math.Max(0, atMostMs - clock.ElapsedMilliseconds));
    }

    /// <summary>
    /// For the end of the app, on the thread its windows were on: waits until the files left while they were loading have been put
    /// away. Without that, each would leave a hidden Excel behind, say. (While this thread waits it still answers what a
    /// handler's program asks of the frame.) One that is known not to answer isn't waited for.
    /// </summary>
    public static void WaitForAll(int atMostMs)
    {
        var clock = Stopwatch.StartNew();
        foreach (var its in Going.Keys)
            while (!its.Silent && !its.Away(50))
                if (clock.ElapsedMilliseconds >= atMostMs) return;
    }

    // ---------------------------------------------------------------- one after the other

    /// <summary>
    /// A program is asked one thing at a time, whichever pane it is for: asked to load a second file meanwhile, it would say it
    /// is busy, or let it wait for the first and be blamed for the time.
    /// </summary>
    private sealed class Turn
    {
        private readonly SemaphoreSlim _free = new(1, 1);
        private long _ended;

        public bool Take(int withinMs, CancellationToken unless = default) => _free.Wait(withinMs, unless);

        public void End(bool worked)
        {
            if (worked) Volatile.Write(ref _ended, Environment.TickCount64);
            _free.Release();
        }

        public long IdleMs => _free.CurrentCount == 0 ? 0 : Math.Max(1, Environment.TickCount64 - Volatile.Read(ref _ended));
    }

    private static readonly ConcurrentDictionary<string, Turn> Turns = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>For how long a program (<see cref="Program"/>) has had no file to load or to put away; 0 while it is dealing with one.</summary>
    public static long IdleMs(string program) => Turns.TryGetValue(program, out var turn) ? turn.IdleMs : long.MaxValue;

    private static string ProgramOf(Guid clsid)
    {
        if (LocalServerCommand(clsid) is { Length: > 0 } command) return command;
        try
        {
            using var k = Registry.ClassesRoot.OpenSubKey("CLSID\\" + clsid.ToString("B"));
            if (k?.GetValue("AppID") is string { Length: > 0 } app) return app; // Windows' preview host, or another one's
        }
        catch { }
        return clsid.ToString("B");
    }

    /// <summary>The handler's LocalServer32 command line (HKCR\CLSID\{id}\LocalServer32), or null when it has none.</summary>
    internal static string? LocalServerCommand(Guid clsid)
    {
        try
        {
            using var k = Registry.ClassesRoot.OpenSubKey("CLSID\\" + clsid.ToString("B") + "\\LocalServer32");
            return k?.GetValue(null) as string;
        }
        catch
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- on the thread made for it

    private void Run()
    {
        if (TakesTurn(_patienceMs))
        {
            // Where the program shows a file already, its window may have the keyboard: it won't answer until this one is loaded.
            foreach (var other in Going.Keys)
                if (other != this && other.Program == Program) Tie.PartFrom(other.Tie);
            Load();
            if (Shown)
            {
                Pause(worked: true);
                Tell();
                do FitNow();
                while (!Left && _wake.WaitOne());
            }
            PutAway();
        }
        else NoTurn = !Left;
        End();
    }

    private void End()
    {
        _away.Set();
        Going.TryRemove(this, out _);
        if (Tell()) _leaving.Token.WaitHandle.WaitOne(1000); // until the window has nothing more to do with the frame
        else Tie.Dispose(); // the window's thread has ended
        // The program may have a window in there still, which only goes at once while it has nothing else to do.
        Frame.Close(answers: !Silent);
        if (HasTurn) Frame.Gone(1000);
        EndTurn();
    }

    /// <summary>Tells the window's thread. False when that has ended.</summary>
    private bool Tell()
    {
        try { _window.Post(_ => _changed(this), null); return true; }
        catch (InvalidOperationException) { return false; }
    }

    /// <summary>False when the file was left before it was its turn, or it never was.</summary>
    private bool TakesTurn(int withinMs)
    {
        try { return _turn.Take(withinMs, _leaving.Token) && (HasTurnNow = true); }
        catch (OperationCanceledException) { return false; }
    }

    private bool HasTurnNow { set { lock (_gate) _hasTurn = value; } }

    /// <summary>Another one may go on, unless this one was left meanwhile and is to be put away at once. With
    /// <paramref name="worked"/> false the program had no file to deal with, only a new size.</summary>
    private void Pause(bool worked)
    {
        lock (_gate)
        {
            if (!_hasTurn || _left) return;
            _hasTurn = false;
        }
        _turn.End(worked);
    }

    private void EndTurn()
    {
        lock (_gate)
        {
            if (!_hasTurn) return;
            _hasTurn = false;
        }
        _turn.End(worked: true);
    }

    internal const string NoWayIn = "handler does not support any initialization interface";

    /// <summary>Creates the handler, gives it the file and has it shown.</summary>
    private void Load()
    {
        var clock = Stopwatch.StartNew();
        string? error = null;
        bool shows = false;
        var limit = new CallLimit(_patienceMs);
        try
        {
            _made = Create(limit);
            Started = _made != null || limit.Over;
            lock (_gate) _given = _made != null && !_left;
            if (Given)
            {
                _hasFile = true; // as far as we know, should it not answer
                _hasFile = File.GiveTo(_made!.Ways, Path, limit, ref error);
                if (_hasFile && _made.Handler != null && !Left) shows = Show(_made.Handler);
            }
        }
        catch (Exception e) { error = e.Message; }
        finally { limit.Dispose(); }
        Ms = clock.ElapsedMilliseconds;
        lock (_gate) Shown = shows && !_left;
        if (Shown) return;
        Silent = Overran = limit.Over;
        Error = Overran ? PreviewHandlerRules.NoAnswer(_patienceMs) : error ?? NoWayIn;
    }

    private bool Show(IPreviewHandler handler)
    {
        var r = Room();
        handler.SetWindow(Frame.Window, ref r);
        Tie.Part();
        handler.SetRect(ref r);
        _told = (r.Right, r.Bottom);
        Tie.Part();
        if (Left) return false;
        handler.DoPreview();
        Answers = Tie.Answer(100);
        return true;
    }

    private (int, int) _told; // the size the handler was told last, by a call that may still have been given up on

    /// <summary>Tells the handler the size of the frame, unless it was told. One that was given up on still follows, only later.</summary>
    private void FitNow()
    {
        var r = Room();
        if ((r.Right, r.Bottom) == _told || !TakesTurn(Timeout.Infinite)) return;
        r = Room(); // it may have changed again while another file was loaded
        bool? answered = Answered(_shortPatienceMs, () => _made!.Handler!.SetRect(ref r));
        _told = answered == null ? default : (r.Right, r.Bottom);
        if (answered == false) Tie.Unanswered(_shortPatienceMs);
        Pause(worked: false);
    }

    private RECT Room()
    {
        GetClientRect(Frame.Window, out var r);
        return new() { Right = Math.Max(1, r.Right), Bottom = Math.Max(1, r.Bottom) };
    }

    /// <summary>
    /// The handler is told to put the file away, and let go. Both are calls, and one that is given up on early may never get
    /// there. So a handler that doesn't answer has plenty of time for them, but nobody waits for it any longer. (When it comes
    /// round after that, it finds them.) One that is busy with a question of its own, say, turns them away: it is told once it
    /// listens, or it would have the file open for good.
    /// </summary>
    private void PutAway()
    {
        if (Silent) GoOn();
        else if (Shown && !HasTurn && _turn.Take(_shortPatienceMs)) HasTurnNow = true;
        using var late = new System.Threading.Timer(_ => GoOn(), null, _shortPatienceMs, Timeout.Infinite);
        bool? answered = true;
        if (_hasFile && _made?.Handler is { } handler)
        {
            var clock = Stopwatch.StartNew();
            while ((answered = Answered(_patienceMs, handler.Unload)) == null)
            {
                if (clock.ElapsedMilliseconds >= _patienceMs) Silent = true; // nobody is to wait for it any longer
                Thread.Sleep(Silent ? 1000 : BusyRetryDelayMs);
            }
        }
        if (_made != null && Answered(answered == true ? _patienceMs : _shortPatienceMs, () => Marshal.FinalReleaseComObject(_made.Object)) != true) answered = false;
        Silent = answered != true;
        File.Dispose();

        void GoOn()
        {
            EndTurn();
            Tell();
        }
    }

    /// <summary>Whether a call was answered in time; null when the program is busy and turned it away, so it never got there.</summary>
    private static bool? Answered(int withinMs, Action call)
    {
        using var limit = new CallLimit(withinMs);
        try { call(); }
        catch (COMException e) when (PreviewHandlerRules.IsBusy(e.HResult)) { return null; }
        catch { }
        return !limit.Over;
    }

    /// <summary>
    /// Creates the handler, keeping what Windows answered if there is none. A program that is just starting answers "busy" for a
    /// moment, so a busy answer is asked again a few times. A class that ended busy in the last few seconds gets one attempt and
    /// no waits (see <see cref="PreviewHandlerRules.CreateAttempts"/>), so that each file of a folder of them shows as something
    /// else at once.
    /// </summary>
    private Made? Create(CallLimit limit)
    {
        long? lastBusy = LastBusy.TryGetValue(Clsid, out long tick) ? tick : null;
        int attempts = PreviewHandlerRules.CreateAttempts(lastBusy, Environment.TickCount64);
        int hr = CreateOutside(limit, out var made);
        for (int attempt = 1; attempt < attempts && PreviewHandlerRules.IsBusy(hr) && !Left; attempt++)
        {
            Thread.Sleep(BusyRetryDelayMs);
            hr = CreateOutside(limit, out made);
        }
        // Remember a busy ending (the next few seconds' creations make one attempt); any other answer forgets it.
        if (PreviewHandlerRules.IsBusy(hr)) LastBusy[Clsid] = Environment.TickCount64;
        else LastBusy.TryRemove(Clsid, out _);
        if (!limit.Over) NotCreated = hr != 0 ? hr : made == null ? E_NOINTERFACE : 0;
        return made;
    }

    private const int BusyRetryDelayMs = 150, E_NOINTERFACE = unchecked((int)0x80004002);

    /// <summary>
    /// Asks for the handler in a process of its own (Windows' preview host, or its own program), on another thread once more:
    /// Windows may wait minutes for a program that started but never reports, and such a call can't be given up on. This one
    /// waits for as long as there is time; an answer that comes later is thrown away, and so is an object with a failure code.
    /// </summary>
    private int CreateOutside(CallLimit limit, out Made? handler)
    {
        var gate = new object();
        bool left = false;
        int answer = PreviewHandlerRules.CallCanceled;
        Made? made = null;
        var asking = new Thread(() =>
        {
            var iid = PreviewHandlerHost.IID_IUnknown;
            var id = Clsid;
            int hr = CoCreateInstance(ref id, 0, CLSCTX_LOCAL_SERVER, ref iid, out IntPtr got);
            Made? its = null;
            if (got != 0)
            {
                if (hr == 0) its = new(Marshal.GetUniqueObjectForIUnknown(got));
                Marshal.Release(got);
            }
            lock (gate)
            {
                if (!left) { (answer, made) = (hr, its); return; }
            }
            if (its != null) PreviewHandlerHost.Release(its.Object);
        }) { IsBackground = true, Name = "Starting a previewer" };
        asking.SetApartmentState(ApartmentState.MTA);
        asking.Start();
        if (!asking.Join(limit.LeftMs)) lock (gate) left = true;
        handler = made;
        if (made == null && answer == PreviewHandlerRules.CallCanceled) limit.Cancel();
        return answer;
    }

    /// <summary>When a creation for each handler class last ended busy (Environment.TickCount64); shared by every pane
    /// and thread, hence concurrent.</summary>
    private static readonly ConcurrentDictionary<Guid, long> LastBusy = new();
}

/// <summary>The ways in which a handler takes a file. Finding out asks its program.</summary>
internal sealed record WaysIn(IInitializeWithFile? ByName, IInitializeWithStream? AsStream, IInitializeWithItem? AsItem)
{
    public WaysIn(object handler) : this(handler as IInitializeWithFile, handler as IInitializeWithStream, handler as IInitializeWithItem) { }
}

/// <summary>
/// The file as a handler gets it: by its name, as a stream or as a shell item, whichever it takes (in this order). Disposed of
/// when the handler is to read no more of it, from any thread.
/// </summary>
internal sealed class GivenFile : IDisposable
{
    private readonly object _gate = new();
    private ReadOnlyComStream? _stream;
    private object? _shellItem;
    private bool _closed;

    /// <summary>False when the handler took it in none of these ways, or it is wanted no more. A call that <paramref name="limit"/>
    /// ended throws.</summary>
    public bool GiveTo(WaysIn handler, string path, CallLimit? limit, ref string? error)
    {
        if (handler.ByName is { } byName)
        {
            try { byName.Initialize(path, 0); return true; }
            catch (Exception ex) when (limit is not { Over: true }) { error = "IInitializeWithFile: " + ex.Message; }
        }
        if (!Closed && handler.AsStream is { } asStream)
        {
            try
            {
                var stream = new ReadOnlyComStream(FileUtil.OpenShared(path, 1 << 16), System.IO.Path.GetFileName(path));
                lock (_gate) _stream = stream;
                if (Closed) stream.Dispose();
                asStream.Initialize(stream, 0);
                return true;
            }
            catch (Exception ex) when (limit is not { Over: true })
            {
                error = "IInitializeWithStream: " + ex.Message;
                lock (_gate) { _stream?.Dispose(); _stream = null; }
            }
        }
        if (!Closed && handler.AsItem is { } asItem)
        {
            try
            {
                object? item = Shell.CreateShellItem(path);
                lock (_gate) _shellItem = item;
                if (item != null) { asItem.Initialize(item, 0); return true; }
            }
            catch (Exception ex) when (limit is not { Over: true }) { error = "IInitializeWithItem: " + ex.Message; }
        }
        return false;
    }

    private bool Closed { get { lock (_gate) return _closed; } }

    public void Dispose()
    {
        object? item;
        lock (_gate)
        {
            _closed = true;
            _stream?.Dispose();
            _stream = null;
            (item, _shellItem) = (_shellItem, null);
        }
        if (item != null) PreviewHandlerHost.Release(item);
    }
}
