using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Anything.Core;
using Microsoft.Win32;

namespace Anything.Preview.Interop;

/// <summary>Looks up registered shell preview handlers (HKCR\.ext\ShellEx\{8895b1c6…}, then the ProgID, then SystemFileAssociations).</summary>
public static class PreviewHandlerRegistry
{
    private const string Key = "ShellEx\\{8895b1c6-b41f-4c1c-a562-0d564250836f}";
    private static readonly ConcurrentDictionary<string, (Guid Clsid, string? Name)> _cache = new(StringComparer.OrdinalIgnoreCase);

    public static bool TryFind(string extension, out Guid clsid, out string? name)
    {
        var r = _cache.GetOrAdd(extension, Lookup);
        clsid = r.Clsid;
        name = r.Name;
        return clsid != Guid.Empty;
    }

    private static (Guid, string?) Lookup(string ext)
    {
        try
        {
            if (string.IsNullOrEmpty(ext)) return (Guid.Empty, null);
            Guid g = Read(ext + "\\" + Key);
            if (g == Guid.Empty)
            {
                using var k = Registry.ClassesRoot.OpenSubKey(ext);
                string? progId = k?.GetValue(null) as string;
                if (!string.IsNullOrEmpty(progId)) g = Read(progId + "\\" + Key);
                if (g == Guid.Empty)
                {
                    string? perceived = k?.GetValue("PerceivedType") as string;
                    g = Read("SystemFileAssociations\\" + ext + "\\" + Key);
                    if (g == Guid.Empty && !string.IsNullOrEmpty(perceived)) g = Read("SystemFileAssociations\\" + perceived + "\\" + Key);
                }
            }
            if (g == Guid.Empty) return (Guid.Empty, null);
            string? name = null;
            using (var ck = Registry.ClassesRoot.OpenSubKey("CLSID\\" + g.ToString("B")))
                name = ck?.GetValue(null) as string ?? ck?.GetValue("DisplayName") as string;
            return (g, name);
        }
        catch
        {
            return (Guid.Empty, null);
        }
    }

    private static Guid Read(string sub)
    {
        using var k = Registry.ClassesRoot.OpenSubKey(sub);
        return k?.GetValue(null) is string s && Guid.TryParse(s, out var g) ? g : Guid.Empty;
    }
}

[ComImport, Guid("8895b1c6-b41f-4c1c-a562-0d564250836f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPreviewHandler
{
    void SetWindow(IntPtr hwnd, ref RECT rect);
    void SetRect(ref RECT rect);
    void DoPreview();
    void Unload();
    void SetFocus();
    void QueryFocus(out IntPtr phwnd);
    [PreserveSig] int TranslateAccelerator(ref MSG pmsg);
}

[ComImport, Guid("b7d14566-0509-4cce-a71f-0a554233bd9b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IInitializeWithFile
{
    void Initialize([MarshalAs(UnmanagedType.LPWStr)] string pszFilePath, uint grfMode);
}

[ComImport, Guid("b824b49d-22ac-4161-ac8a-9916e8fa3f7f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IInitializeWithStream
{
    void Initialize(IStream pstream, uint grfMode);
}

[ComImport, Guid("7f73be3f-fb79-493c-a6c7-7ee14e245841"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IInitializeWithItem
{
    void Initialize(IShellItem psi, uint grfMode);
}

/// <summary>
/// Is only handed on. Declared as what it is, and not as an "object": that would go as its IUnknown, which Windows turns into
/// the right interface only on the way into another process.
/// </summary>
[ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IShellItem { }

[StructLayout(LayoutKind.Sequential)]
internal struct RECT { public int Left, Top, Right, Bottom; }

[StructLayout(LayoutKind.Sequential)]
internal struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }

/// <summary>
/// A read-only COM IStream over a shared FileStream (so the file is never locked against delete/rename). A handler in another
/// process reads it on any thread of ours, and it may be closed on any other meanwhile.
/// </summary>
internal sealed class ReadOnlyComStream : IStream, IDisposable
{
    private readonly Stream _s;
    private readonly string _name;
    private readonly object _gate = new();
    private volatile bool _closed;
    public ReadOnlyComStream(Stream s, string name) { _s = s; _name = name; }

    private Stream Open => !_closed ? _s : throw new COMException("closed", unchecked((int)0x80030102)); // STG_E_REVERTED

    public void Read(byte[] pv, int cb, IntPtr pcbRead)
    {
        int total = 0;
        lock (_gate)
            while (total < cb)
            {
                int r = Open.Read(pv, total, cb - total);
                if (r <= 0) break;
                total += r;
            }
        if (pcbRead != IntPtr.Zero) Marshal.WriteInt32(pcbRead, total);
    }

    public void Write(byte[] pv, int cb, IntPtr pcbWritten) => throw new COMException("read-only", unchecked((int)0x80030005)); // STG_E_ACCESSDENIED

    public void Seek(long dlibMove, int dwOrigin, IntPtr plibNewPosition)
    {
        long pos;
        lock (_gate) pos = Open.Seek(dlibMove, (SeekOrigin)dwOrigin);
        if (plibNewPosition != IntPtr.Zero) Marshal.WriteInt64(plibNewPosition, pos);
    }

    public void SetSize(long libNewSize) => throw new COMException("read-only", unchecked((int)0x80030005));

    public void CopyTo(IStream pstm, long cb, IntPtr pcbRead, IntPtr pcbWritten)
    {
        var buf = new byte[81920];
        long done = 0;
        while (done < cb)
        {
            int r;
            lock (_gate) r = Open.Read(buf, 0, (int)Math.Min(buf.Length, cb - done));
            if (r <= 0) break;
            pstm.Write(buf, r, IntPtr.Zero);
            done += r;
        }
        if (pcbRead != IntPtr.Zero) Marshal.WriteInt64(pcbRead, done);
        if (pcbWritten != IntPtr.Zero) Marshal.WriteInt64(pcbWritten, done);
    }

    public void Commit(int grfCommitFlags) { }
    public void Revert() { }
    public void LockRegion(long libOffset, long cb, int dwLockType) => throw new COMException("not supported", unchecked((int)0x80030001));
    public void UnlockRegion(long libOffset, long cb, int dwLockType) => throw new COMException("not supported", unchecked((int)0x80030001));

    public void Stat(out STATSTG pstatstg, int grfStatFlag)
    {
        long size;
        lock (_gate) size = Open.Length;
        pstatstg = new STATSTG
        {
            type = 2, // STGTY_STREAM
            cbSize = size,
            grfMode = 0,
            pwcsName = (grfStatFlag & 1) != 0 ? null! : _name, // STATFLAG_NONAME
        };
    }

    public void Clone(out IStream ppstm) => throw new COMException("not supported", unchecked((int)0x80004001));

    /// <summary>Doesn't wait for a read that is under way: a network drive may take its time.</summary>
    public void Dispose()
    {
        _closed = true;
        if (Monitor.TryEnter(_gate))
        {
            try { _s.Dispose(); }
            finally { Monitor.Exit(_gate); }
        }
        else ThreadPool.QueueUserWorkItem(_ => { lock (_gate) _s.Dispose(); });
    }
}

/// <summary>
/// The previewers not to start again while Rock Preview runs. There is nothing to see of a file until its previewer is done.
/// So one that took its time to fail isn't given the file again, nor is one that needed longer than it would get now, or that
/// kept the window waiting (only one in our own process does). After two such files in a row, or when it can't be started at
/// all, it is given no other file either, until one loads quickly.
/// </summary>
internal sealed class HandlerMemory
{
    /// <summary>A file that kept the window waiting this long was slow. A failure this quick costs nothing: it may be tried again.</summary>
    internal const long SlowMs = 4000, QuickFailureMs = 300;
    private const int InARow = 2, MaxFiles = 1000;

    /// <summary>What was seen since Rock Preview started.</summary>
    public static readonly HandlerMemory Session = new();

    private readonly Dictionary<Guid, (int Count, string Why)> _handlers = new();
    private readonly Dictionary<string, string> _files = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How long a previewer may take over a file while the window goes on.</summary>
    internal long PatienceMs { get; init; } = PreviewHandlerRules.PatienceMs;

    /// <summary>How giving a file to a previewer ended. Not for one that was busy: that passes.</summary>
    /// <param name="started">False when the previewer could not be created.</param>
    /// <param name="ms">How long that took.</param>
    /// <param name="heldMs">For how long of it the window was kept waiting.</param>
    public void Note(Guid handler, string path, bool started, bool loaded, long ms, long heldMs = 0)
    {
        if (!loaded && ms < QuickFailureMs) return;
        lock (_files)
        {
            if (loaded && ms < PatienceMs && heldMs < SlowMs)
            {
                _handlers.Remove(handler);
                _files.Remove(path);
                return;
            }
            string what = !started ? "could not be started" : !loaded ? "could not show " : "was slow with ";
            int count = started && _handlers.TryGetValue(handler, out var before) ? before.Count + 1 : started ? 1 : InARow;
            _handlers[handler] = (count, started ? what + "the last files" : what);
            if (_files.Count >= MaxFiles) _files.Clear();
            _files[path] = started ? what + "this file" : what;
        }
    }

    /// <summary>Why the file should not be given to its previewer again ("was slow with this file"); null when it may be.</summary>
    public string? WhyNot(Guid handler, string path)
    {
        lock (_files)
        {
            if (_files.TryGetValue(path, out string? why)) return why;
            return _handlers.TryGetValue(handler, out var seen) && seen.Count >= InARow ? seen.Why : null;
        }
    }
}

/// <summary>
/// Ends the calls a thread makes into other processes once the time is up: the one that waits for an answer fails with
/// RPC_E_CALL_CANCELED, and so does every later one, until this is disposed of on the same thread. The program that was
/// called is left alone; it may still finish what it was asked to do.
/// </summary>
internal sealed class CallLimit : IDisposable
{
    [DllImport("ole32.dll")] private static extern int CoEnableCallCancellation(IntPtr reserved);
    [DllImport("ole32.dll")] private static extern int CoDisableCallCancellation(IntPtr reserved);
    [DllImport("ole32.dll")] private static extern int CoCancelCall(uint thread, uint timeoutSeconds);

    private readonly uint _thread = InputTie.GetCurrentThreadId();
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private readonly object _gate = new();
    private readonly System.Threading.Timer _timer;
    private bool _over, _ended;

    public CallLimit(int ms)
    {
        Ms = ms;
        CoEnableCallCancellation(0);
        _timer = new System.Threading.Timer(_ => Cancel());
        _timer.Change(ms, 100); // not before the field is set
    }

    public int Ms { get; }
    public int LeftMs => (int)Math.Max(0, Ms - _clock.ElapsedMilliseconds);

    /// <summary>The time was up while the thread still had calls to make.</summary>
    public bool Over { get { lock (_gate) return _over; } }

    /// <summary>Ends the call in progress and those to come at once.</summary>
    public void Cancel()
    {
        lock (_gate)
        {
            if (_ended) return; // the thread may be in a call by now that is none of our business
            if (!_over) { _over = true; _timer.Change(100, 100); }
            CoCancelCall(_thread, 0);
        }
    }

    public void Dispose()
    {
        lock (_gate) _ended = true;
        _timer.Dispose();
        CoDisableCallCancellation(0);
    }
}

/// <summary>
/// WinForms host for a shell IPreviewHandler (Office, Outlook, Visio, PowerToys, Adobe…). Must live on the UI STA
/// thread. Runs the handler in a process of its own (Windows' preview host prevhost.exe, as Explorer does, or its own
/// program), and in ours only if Windows has none for it.
/// Initialization order: IInitializeWithFile → IInitializeWithStream → IInitializeWithItem.
/// The window never waits for a handler in a process of its own, except for a moment when its file has to be free
/// (<see cref="OutsideHandler"/>). One that stops answering is given up on (<see cref="Watch"/>) and left behind with the
/// window it was given.
/// </summary>
internal sealed class PreviewHandlerHost : Control
{
    private OutsideHandler? _load;  // the file on its way into a handler in a process of its own
    private OutsideHandler? _shown; // the one that such a handler shows
    private (IPreviewHandler? Handler, GivenFile File, string Path, IntPtr Frame)? _here; // the one that a handler in this process shows, and the window it was given
    private Size _told;          // the size that one was told last
    private TaskCompletionSource<bool>? _loading; // for whoever asked for the last file
    private int _turn;           // goes up with every file asked for, and every one put away
    private bool _outOfProcess;  // the handler is to run in a process of its own or not at all
    private bool _silent;        // it doesn't answer
    private int _patienceMs;     // what it has to load the file, and when it hangs later on
    private InputTie? _tie;      // while a handler in a process of its own loads or shows a file
    private readonly System.Windows.Forms.Timer _watch = new(), _unlock = new() { Interval = 1000 };
    private bool _forNothing;    // our window was locked at the last tick of that one, with nothing to be answered
    private bool _aside;         // the frame is out of our window until the handler answers again

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, uint ctx, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string cls, string? name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool MoveWindow(IntPtr window, int x, int y, int w, int h, bool repaint);
    [DllImport("user32.dll")] private static extern IntPtr SetParent(IntPtr window, IntPtr parent);
    [DllImport("user32.dll")] private static extern bool InSendMessage();

    private const uint CLSCTX_INPROC_SERVER = 1;
    internal static readonly Guid IID_IUnknown = new("00000000-0000-0000-C000-000000000046");

    public PreviewHandlerHost()
    {
        _ = InputWatch.Its;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint, true);
        BackColor = Color.White;
        _watch.Tick += (_, _) => Watch();
        _unlock.Tick += (_, _) => Unlock();
    }

    /// <summary>The handler that showed the file hangs or has ended: nothing shows here any more, and <see cref="Error"/> says why.</summary>
    public event EventHandler? Stopped;

    public string? LoadedPath => _shown?.Path ?? (_here is { Handler: not null } here ? here.Path : null);
    public string? Error { get; private set; }

    /// <summary>The last load got its handler (it may still have failed on the file), or ran out of time while its program was
    /// starting (the next file may find it running); false when it could not be created.</summary>
    public bool Started { get; private set; }

    /// <summary>The last load failed because the handler's program answered busy, or had other files to load all the time.</summary>
    public bool Busy { get; private set; }

    /// <summary>With <see cref="Busy"/>, the program's name when it is worth telling (see
    /// <see cref="PreviewHandlerRules.NamedProgram"/>); otherwise null.</summary>
    public string? BusyProgram { get; private set; }

    /// <summary>What is known of the handlers; how each load ended is noted there.</summary>
    internal HandlerMemory Memory { get; init; } = HandlerMemory.Session;

    /// <summary>
    /// Has the handler show the file. In a process of its own it has <paramref name="patienceMs"/> for that. When Windows has
    /// none for it, it runs in ours, on this thread, unless <paramref name="outOfProcess"/> (see
    /// <see cref="PreviewResult.HandlerOutOfProcess"/>); not when its own one fails, or the same fault could end Rock Preview.
    /// The answer is false, and the host empty, when that failed. It is false at once when the file isn't wanted any more: when
    /// another one is asked for, or after <see cref="Unload"/>.
    /// </summary>
    public Task<bool> LoadAsync(string path, Guid clsid, bool outOfProcess = false, int patienceMs = PreviewHandlerRules.PatienceMs)
    {
        int turn = _turn + 1;
        Unload();
        if (turn != _turn) return Task.FromResult(false); // another one was asked for while the last was put away
        (Error, Started, Busy, BusyProgram) = (null, false, false, null);
        (_outOfProcess, _patienceMs) = (outOfProcess, patienceMs);
        if (!IsHandleCreated) CreateControl();
        var r = ClientRect();
        PreviewFrame frame;
        try { frame = new PreviewFrame(Handle, r.Right, r.Bottom); }
        catch (Exception e) // there is no memory for one more thread
        {
            Error = e.Message;
            return Task.FromResult(false);
        }
        _tie = new InputTie(frame.Window, Hang.AskMs, Hang.AnswerMs, loading: true);
        _load = new OutsideHandler(path, clsid, frame, _tie, patienceMs, ShortPatienceMs, Changed);
        _loading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return _loading.Task;
    }

    /// <summary>A handler in a process of its own shows the file or has failed, or it has put away one that was left.</summary>
    private void Changed(OutsideHandler its)
    {
        if (its == _load) { Ended(its); return; }
        if (its == _shown) return;
        if (its.Overran) Note(its);
        if (its.Away()) Clear(its);
    }

    /// <summary>Remembers how the loading of a file ended that was left before.</summary>
    private void Note(OutsideHandler its)
    {
        if (!its.Seen && !PreviewHandlerRules.IsBusy(its.NotCreated))
            Memory.Note(its.Clsid, its.Path, its.Started, loaded: !its.Overran && !its.Silent, its.Ms);
        its.Seen = true;
    }

    private void Ended(OutsideHandler load)
    {
        var (turn, loading, clock) = (_turn, _loading, Stopwatch.StartNew());
        load.Seen = true;
        (_load, _shown, Started) = (null, load, load.Started);
        string? why = load.Shown ? null : load.NoTurn ? NoTurn(load) : load.NotCreated == 0 ? load.Error
            : _outOfProcess || load.NotCreated != PreviewHandlerRules.ClassNotRegistered ? CreateError(load.Clsid, load.NotCreated, 0) : LoadHere(load);
        if (turn != _turn) return; // something else is wanted by now
        if (!Busy) Memory.Note(load.Clsid, load.Path, Started, loaded: why == null, load.Ms + clock.ElapsedMilliseconds, clock.ElapsedMilliseconds);
        if (why != null)
        {
            Unload();
            Error = why;
            return;
        }
        if (_tie != null)
        {
            _tie.Loaded(load.Answers, Hang.SettleMs);
            _watch.Interval = _tie.Suspicious ? 100 : Hang.WatchMs;
            _watch.Start();
        }
        loading?.TrySetResult(true);
    }

    private string NoTurn(OutsideHandler load)
    {
        Busy = true;
        BusyProgram = PreviewHandlerRules.NamedProgram(PreviewHandlerRules.ProgramName(OutsideHandler.LocalServerCommand(load.Clsid)));
        return PreviewHandlerRules.BusyAdvice(BusyProgram);
    }

    /// <summary>Loads the file into a handler in this process and on this thread, as Windows has no other for it. Or says why it can't.</summary>
    private string? LoadHere(OutsideHandler load)
    {
        load.Leave(silent: false);
        Clear(load);
        (_shown, _tie) = (null, null);
        var file = new GivenFile();
        var r = ClientRect();
        IntPtr frame = CreateWindowExW(0, "STATIC", null, WS_CHILD | WS_VISIBLE | WS_CLIPCHILDREN | SS_WHITERECT, 0, 0, r.Right, r.Bottom, Handle, 0, 0, 0);
        _here = (null, file, load.Path, frame);
        var (turn, clsid, iid) = (_turn, load.Clsid, IID_IUnknown);
        int hr = CoCreateInstance(ref clsid, 0, CLSCTX_INPROC_SERVER, ref iid, out object? made);
        Started = hr == 0 && made != null;
        if (!Started)
        {
            if (made != null) Release(made);
            return turn == _turn ? CreateError(clsid, load.NotCreated, hr) : null;
        }
        string? error = null;
        IPreviewHandler? handler = null;
        try
        {
            // While this waits for something, the window's messages can come through and ask for another file.
            if (!file.GiveTo(new(made!), load.Path, null, ref error) || (handler = made as IPreviewHandler) == null || turn != _turn)
            {
                Release(made!);
                return error ?? OutsideHandler.NoWayIn;
            }
            _here = (handler, file, load.Path, frame);
            (_told, r) = (ClientSize, ClientRect());
            handler.SetWindow(frame, ref r);
            handler.SetRect(ref r);
            handler.DoPreview();
            return null;
        }
        catch (Exception e)
        {
            if (_here?.Handler == null || turn != _turn) Release(made!);
            return e.Message;
        }
    }

    private const uint WS_CHILD = 0x40000000, WS_VISIBLE = 0x10000000, WS_CLIPCHILDREN = 0x02000000, SS_WHITERECT = 6;

    /// <summary>A handler in a process of its own has put away a file that was left, or it will when it answers again.</summary>
    private void Clear(OutsideHandler its)
    {
        if (its.Dropped) return;
        its.Dropped = true;
        // Left before it showed, that it was quick says nothing for the handler: it was given only part of the file, or not told to
        // show it. Nor does it say anything against it that its program took long to start.
        if (its.Silent || its.Given && its.Ms >= Memory.PatienceMs) Note(its);
        its.Tie.Dispose(); // first, or it could cut one more after they were counted
        its.Tie.Forget();
        if (!_unlock.Enabled) Unlock();
    }

    /// <summary>
    /// The error for a handler that could not be created, in words the user can act on (see
    /// <see cref="PreviewHandlerRules.CreateError"/>); also sets <see cref="Busy"/> and <see cref="BusyProgram"/>, so the
    /// pane need not read the text to know.
    /// </summary>
    private string CreateError(Guid clsid, int localHr, int inprocHr)
    {
        string program = PreviewHandlerRules.ProgramName(OutsideHandler.LocalServerCommand(clsid));
        Busy = PreviewHandlerRules.IsBusy(localHr);
        BusyProgram = Busy ? PreviewHandlerRules.NamedProgram(program) : null;
        return PreviewHandlerRules.CreateError(localHr, inprocHr, program);
    }

    private RECT ClientRect() => new() { Left = 0, Top = 0, Right = Math.Max(1, ClientSize.Width), Bottom = Math.Max(1, ClientSize.Height) };

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (ClientSize.Width <= 0 || ClientSize.Height <= 0) return;
        var r = ClientRect();
        (_load ?? _shown)?.Frame.Fit(r.Right, r.Bottom);
        if (_here is { } here) MoveWindow(here.Frame, 0, 0, r.Right, r.Bottom, false);
        Fit(); // one that is still loading is told once it has the file
    }

    /// <summary>Has the handler told the size of the frame. One that doesn't answer is asked nothing; it is told when it does again.</summary>
    private void Fit()
    {
        if (_shown is { } shown)
        {
            _silent |= _tie is { SilentMs: > 0 };
            if (!_silent) shown.Fit();
        }
        else if (_here is { Handler: { } handler } && ClientSize != _told)
        {
            _told = ClientSize;
            var r = ClientRect();
            try { handler.SetRect(ref r); } catch { }
        }
    }

    /// <summary>The time the handler has to follow the pane's size, or to put the file away.</summary>
    internal int ShortPatienceMs { get; init; } = PreviewHandlerRules.ShortPatienceMs;

    /// <summary>
    /// A handler that shows a file: how often its program is asked whether it still answers, and how long it has for that; how
    /// often the results are looked at; for how long it may hang before it is put aside, and before it is given up on (null:
    /// as long as it had to load the file). Before all that: for how long it has to answer at once until it counts as done with
    /// loading (Word goes on for a few tenths of a second, with a pause here and there).
    /// </summary>
    internal sealed record HangRules(int AskMs = 1000, int AnswerMs = 2000, int WatchMs = 1000, int AsideMs = 5000, int? GiveUpMs = null, int SettleMs = 500);
    internal HangRules Hang { get; init; } = new();

    /// <summary>
    /// Once a second, while a handler in a process of its own shows a file. Whatever Windows has to tell a window inside ours
    /// (that it lost the focus, that keyboard cues show now), our thread waits until that was taken. So the frame of one that
    /// hangs for some seconds is taken out of our window, and put back when it answers again.
    /// </summary>
    private void Watch()
    {
        if (_tie is not { } tie || _shown is not { } shown) return;
        tie.Look();
        if (!_unlock.Enabled) Unlock();
        _watch.Interval = tie.Suspicious ? 100 : Hang.WatchMs;
        long silent = tie.SilentMs;
        if (tie.Gone) { GiveUp("closed while it showed the file"); return; }
        if (silent > 0)
        {
            _silent = true;
            // The time it takes to load a file for another pane isn't held against it.
            if (Math.Min(silent, OutsideHandler.IdleMs(shown.Program)) >= (Hang.GiveUpMs ?? _patienceMs)) GiveUp("stopped answering");
            else if (silent >= Hang.AsideMs && !_aside) SetAside(true);
            return;
        }
        if (_aside) SetAside(false);
        tie.Refocus();
        _silent = false;
        Fit(); // the last size may have passed it by
    }

    /// <summary>
    /// A question of a handler's locks our window until it is answered. When its program ends before that, say, nobody unlocks it any
    /// more. So as long as it is locked this looks once a second, and unlocks it when there was nothing to be answered twice.
    /// </summary>
    private void Unlock()
    {
        bool? asked = IsHandleCreated ? InputTie.Asked(Handle) : null;
        if (asked == false && _forNothing)
        {
            InputTie.Unlock(Handle);
            asked = null;
        }
        _forNothing = asked == false;
        _unlock.Enabled = asked != null;
    }

    /// <summary>As if the user came to the preview with the mouse, for tests: they have none.</summary>
    internal void Touch() => _tie?.Touch();

    private void SetAside(bool aside)
    {
        _aside = aside;
        _shown!.Frame.Put(inside: !aside);
        Invalidate();
    }

    private void GiveUp(string why)
    {
        Memory.Note(_shown!.Clsid, _shown.Path, started: true, loaded: false, PreviewHandlerRules.PatienceMs);
        Unload();
        Error = why;
        Stopped?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (_aside)
            TextRenderer.DrawText(e.Graphics, "The previewer isn't answering. Waiting for it…", Font, ClientRectangle, Color.FromArgb(96, 96, 96), BackColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
    }

    protected override void WndProc(ref Message m)
    {
        // Windows passes these up from a window in the frame as its program takes a click or a move of the mouse.
        bool click = m.Msg == WM_MOUSEACTIVATE || m.Msg == WM_PARENTNOTIFY && (ushort)m.WParam >= WM_MOUSEFIRST;
        if ((click || m.Msg == WM_SETCURSOR) && InSendMessage() && _tie is { } tie && tie.Takes(click))
        {
            bool runs = _watch.Enabled;
            if (click) _watch.Stop(); // counted from now, however soon it was to be
            (_watch.Interval, _watch.Enabled) = (50, runs);
        }
        base.WndProc(ref m);
    }

    private const int WM_SETCURSOR = 0x20, WM_MOUSEACTIVATE = 0x21, WM_MOUSEFIRST = 0x200, WM_PARENTNOTIFY = 0x210;

    /// <summary>
    /// Empties the host. A handler in a process of its own puts the file away a little later, when it can: until then the file may
    /// be in use (<see cref="OutsideHandler.WaitUntilFree"/>).
    /// </summary>
    public void Unload()
    {
        _turn++;
        _watch.Stop();
        // While a handler puts the file away, a timer's message can come through and ask for another one.
        var (loading, its, here) = (_loading, _load ?? _shown, _here);
        // The time its program takes for another pane's file isn't held against it.
        bool silent = its is { Silent: true } || _tie is { Hangs: true } && (its!.HasTurn || OutsideHandler.IdleMs(its.Program) >= Hang.AnswerMs);
        (_loading, _load, _shown, _here, _tie) = (null, null, null, null, null);
        (_silent, _aside, _told) = (false, false, default);
        loading?.TrySetResult(false);
        if (its != null)
        {
            its.Leave(silent);
            if (its.Away()) Clear(its);
        }
        if (here is { } file)
        {
            if (file.Handler != null)
            {
                try { file.Handler.Unload(); } catch { }
                Release(file.Handler);
            }
            file.File.Dispose();
            Drop(file.Frame);
        }
        Invalidate();
    }

    /// <summary>
    /// Destroys the frame of a handler in this process. That may have shown the window of another program in it, and Windows waits
    /// for each of these. So with one that doesn't answer it is left behind instead, out of our window.
    /// </summary>
    private static void Drop(IntPtr frame)
    {
        uint ours = InputTie.GetCurrentThreadId();
        var inside = InputTie.Inside(frame, ours);
        var programs = inside.ConvertAll(InputTie.ThreadOf);
        if (inside.TrueForAll(window => InputTie.Answers(window, 500))) DestroyWindow(frame);
        else
        {
            SetParent(frame, HWND_MESSAGE);
            foreach (uint program in programs) InputTie.Cut(program, ours);
        }
        foreach (uint program in programs) InputTie.End(program, ours);
    }

    private static readonly IntPtr HWND_MESSAGE = -3;

    internal static void Release(object o)
    {
        try { if (Marshal.IsComObject(o)) Marshal.FinalReleaseComObject(o); } catch { }
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        Unload();
        base.OnHandleDestroyed(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Unload();
            _watch.Dispose();
            _unlock.Dispose();
        }
        base.Dispose(disposing);
    }
}
