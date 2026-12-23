using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Threading;
using System.Windows.Forms;
using Anything.Core;
using Anything.Preview.Util;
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
    void Initialize([MarshalAs(UnmanagedType.IUnknown)] object psi, uint grfMode);
}

[StructLayout(LayoutKind.Sequential)]
internal struct RECT { public int Left, Top, Right, Bottom; }

[StructLayout(LayoutKind.Sequential)]
internal struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }

/// <summary>A read-only COM IStream over a shared FileStream (so the file is never locked against delete/rename).</summary>
internal sealed class ReadOnlyComStream : IStream, IDisposable
{
    private readonly Stream _s;
    private readonly string _name;
    public ReadOnlyComStream(Stream s, string name) { _s = s; _name = name; }

    public void Read(byte[] pv, int cb, IntPtr pcbRead)
    {
        int total = 0;
        while (total < cb)
        {
            int r = _s.Read(pv, total, cb - total);
            if (r <= 0) break;
            total += r;
        }
        if (pcbRead != IntPtr.Zero) Marshal.WriteInt32(pcbRead, total);
    }

    public void Write(byte[] pv, int cb, IntPtr pcbWritten) => throw new COMException("read-only", unchecked((int)0x80030005)); // STG_E_ACCESSDENIED

    public void Seek(long dlibMove, int dwOrigin, IntPtr plibNewPosition)
    {
        long pos = _s.Seek(dlibMove, (SeekOrigin)dwOrigin);
        if (plibNewPosition != IntPtr.Zero) Marshal.WriteInt64(plibNewPosition, pos);
    }

    public void SetSize(long libNewSize) => throw new COMException("read-only", unchecked((int)0x80030005));

    public void CopyTo(IStream pstm, long cb, IntPtr pcbRead, IntPtr pcbWritten)
    {
        var buf = new byte[81920];
        long done = 0;
        while (done < cb)
        {
            int r = _s.Read(buf, 0, (int)Math.Min(buf.Length, cb - done));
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
        pstatstg = new STATSTG
        {
            type = 2, // STGTY_STREAM
            cbSize = _s.Length,
            grfMode = 0,
            pwcsName = (grfStatFlag & 1) != 0 ? null! : _name, // STATFLAG_NONAME
        };
    }

    public void Clone(out IStream ppstm) => throw new COMException("not supported", unchecked((int)0x80004001));

    public void Dispose() => _s.Dispose();
}

/// <summary>
/// The previewers not to start again while Rock Preview runs. They load on the window's own thread, which answers nothing
/// until they are done. A file whose previewer was slow, or took its time to fail, isn't given to it again; after two such
/// files in a row, or when it can't be started at all, no other file is either, until one loads quickly.
/// </summary>
internal sealed class HandlerMemory
{
    /// <summary>Loads that take this long are slow. A failure this quick costs nothing: the file may be tried again.</summary>
    internal const long SlowMs = 4000, QuickFailureMs = 300;
    private const int InARow = 2, MaxFiles = 1000;

    /// <summary>What was seen since Rock Preview started.</summary>
    public static readonly HandlerMemory Session = new();

    private readonly Dictionary<Guid, (int Count, string Why)> _handlers = new();
    private readonly Dictionary<string, string> _files = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How giving a file to a previewer ended. Not for one that was busy: that passes.</summary>
    /// <param name="started">False when the previewer could not be created.</param>
    public void Note(Guid handler, string path, bool started, bool loaded, long ms)
    {
        if (!loaded && ms < QuickFailureMs) return;
        lock (_files)
        {
            if (loaded && ms < SlowMs)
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

    private readonly uint _thread = PreviewHandlerHost.GetCurrentThreadId();
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private readonly object _gate = new();
    private readonly System.Threading.Timer _timer;
    private bool _over, _ended;

    public CallLimit(int ms)
    {
        Ms = ms;
        CoEnableCallCancellation(0);
        _timer = new System.Threading.Timer(_ => Cancel(), null, ms, 100);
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
/// thread. Tries out-of-process activation first (prevhost.exe surrogate, like Explorer), then in-process.
/// Initialization order: IInitializeWithFile → IInitializeWithStream → IInitializeWithItem.
/// A handler in a process of its own that stops answering is given up on (<see cref="CallLimit"/>), and left behind with
/// the window it was given.
/// </summary>
internal sealed class PreviewHandlerHost : Control
{
    private IPreviewHandler? _handler;
    private bool _ownProcess;   // the handler runs in a process of its own: calls to it can be given up on
    private bool _silent;       // it was given up on: nothing more is asked of it
    private IntPtr _frame;      // the window the handler puts its own into
    private ReadOnlyComStream? _stream;
    private object? _shellItem;

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, uint ctx, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    [DllImport("ole32.dll", EntryPoint = "CoCreateInstance")]
    private static extern int CoCreateUnknown(ref Guid clsid, IntPtr outer, uint ctx, ref Guid iid, out IntPtr ppv);
    [DllImport("ole32.dll")]
    private static extern int CoMarshalInterThreadInterfaceInStream(ref Guid iid, IntPtr unknown, out IntPtr stream);
    [DllImport("ole32.dll")]
    private static extern int CoGetInterfaceAndReleaseStream(IntPtr stream, ref Guid iid, out IntPtr ppv);

    [DllImport("kernel32.dll")] internal static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string cls, string? name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool MoveWindow(IntPtr window, int x, int y, int w, int h, bool repaint);
    [DllImport("user32.dll")] private static extern IntPtr SetParent(IntPtr window, IntPtr parent);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint which);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, IntPtr process);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint attach, uint to, bool attached);
    [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeoutW(IntPtr window, uint message, IntPtr w, IntPtr l, uint flags, uint ms, out IntPtr result);

    private const uint CLSCTX_INPROC_SERVER = 1, CLSCTX_LOCAL_SERVER = 4;
    private static readonly Guid IID_IUnknown = new("00000000-0000-0000-C000-000000000046");

    public PreviewHandlerHost()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint, true);
        BackColor = Color.White;
    }

    public string? LoadedPath { get; private set; }
    public string? Error { get; private set; }

    /// <summary>The last Load got its handler (it may still have failed on the file); false when it could not be created.</summary>
    public bool Started { get; private set; }

    /// <summary>The last Load failed because the handler's program answered busy.</summary>
    public bool Busy { get; private set; }

    /// <summary>With <see cref="Busy"/>, the program's name when it is worth telling (see
    /// <see cref="PreviewHandlerRules.NamedProgram"/>); otherwise null.</summary>
    public string? BusyProgram { get; private set; }

    /// <summary>
    /// Creates, initializes and shows the handler. Returns false (and leaves the host empty) on failure. With
    /// <paramref name="outOfProcess"/> it runs in a process of its own or not at all (see
    /// <see cref="PreviewResult.HandlerOutOfProcess"/>). One in a process of its own has <paramref name="patienceMs"/>.
    /// </summary>
    public bool Load(string path, Guid clsid, bool outOfProcess = false, int patienceMs = PreviewHandlerRules.PatienceMs)
    {
        Unload();
        Error = null;
        Started = false;
        Busy = false;
        BusyProgram = null;
        if (!IsHandleCreated) CreateControl();
        object? obj = null;
        var limit = new CallLimit(patienceMs);
        try
        {
            obj = Create(clsid, outOfProcess, limit, out int localHr, out int inprocHr, out _ownProcess);
            if (obj == null) { Error = limit.Over ? PreviewHandlerRules.NoAnswer(patienceMs) : CreateError(clsid, localHr, inprocHr); return false; }
            Started = true;
            if (!_ownProcess) { limit.Dispose(); limit = null; } // its code runs on this very thread
            bool ok = false;
            if (obj is IInitializeWithFile iwf)
            {
                try { iwf.Initialize(path, 0); ok = true; } catch (Exception ex) when (limit is not { Over: true }) { Error = "IInitializeWithFile: " + ex.Message; }
            }
            if (!ok && obj is IInitializeWithStream iws)
            {
                try
                {
                    _stream = new ReadOnlyComStream(FileUtil.OpenShared(path, 1 << 16), Path.GetFileName(path));
                    iws.Initialize(_stream, 0);
                    ok = true;
                }
                catch (Exception ex) when (limit is not { Over: true }) { Error = "IInitializeWithStream: " + ex.Message; _stream?.Dispose(); _stream = null; }
            }
            if (!ok && obj is IInitializeWithItem iwi)
            {
                try
                {
                    _shellItem = Shell.CreateShellItem(path);
                    if (_shellItem != null) { iwi.Initialize(_shellItem, 0); ok = true; }
                }
                catch (Exception ex) when (limit is not { Over: true }) { Error = "IInitializeWithItem: " + ex.Message; }
            }
            if (!ok || obj is not IPreviewHandler h)
            {
                Error ??= "handler does not support any initialization interface";
                Release(obj);
                ReleaseExtras();
                return false;
            }
            _handler = h;
            var r = ClientRect();
            _frame = CreateWindowExW(0, "STATIC", null, WS_CHILD | WS_VISIBLE | WS_CLIPCHILDREN | SS_WHITERECT, 0, 0, r.Right, r.Bottom, Handle, 0, 0, 0);
            _handler.SetWindow(_frame, ref r);
            _handler.SetRect(ref r);
            _handler.DoPreview();
            LoadedPath = path;
            return true;
        }
        catch (Exception ex)
        {
            _silent = limit is { Over: true };
            Error = _silent ? PreviewHandlerRules.NoAnswer(patienceMs) : ex.Message;
            if (obj != null && !ReferenceEquals(obj, _handler)) Release(obj);
            Unload();
            return false;
        }
        finally { limit?.Dispose(); }
    }

    private const uint WS_CHILD = 0x40000000, WS_VISIBLE = 0x10000000, WS_CLIPCHILDREN = 0x02000000, SS_WHITERECT = 6;

    /// <summary>
    /// Creates the handler, keeping what each attempt answered (0 when it was not made). A program that is just
    /// starting answers "busy" for a moment, so a busy answer is asked again a few times; this runs on the UI thread,
    /// so the waits stay under half a second in all. A class that ended busy in the last few seconds gets one attempt
    /// and no waits (see <see cref="PreviewHandlerRules.CreateAttempts"/>), so arrowing through a folder of its files
    /// does not stall on each. An object that comes back with a failure code is released. <paramref name="ownProcess"/>: the handler runs in a
    /// process of its own.
    /// </summary>
    private static object? Create(Guid clsid, bool outOfProcess, CallLimit limit, out int localHr, out int inprocHr, out bool ownProcess)
    {
        var iid = IID_IUnknown;
        inprocHr = 0;
        ownProcess = false;
        long? lastBusy = LastBusy.TryGetValue(clsid, out long tick) ? tick : null;
        int attempts = PreviewHandlerRules.CreateAttempts(lastBusy, Environment.TickCount64);
        // Out-of-proc (prevhost surrogate) keeps a crashing handler from taking the app down.
        localHr = CreateOutside(clsid, limit, out var o);
        for (int attempt = 1; attempt < attempts && PreviewHandlerRules.IsBusy(localHr); attempt++)
        {
            if (o != null) Release(o);
            Thread.Sleep(BusyRetryDelayMs);
            localHr = CreateOutside(clsid, limit, out o);
        }
        // Remember a busy ending (the next few seconds' creations make one attempt); any other answer forgets it.
        if (PreviewHandlerRules.IsBusy(localHr)) LastBusy[clsid] = Environment.TickCount64;
        else LastBusy.TryRemove(clsid, out _);
        if (localHr == 0 && o != null) { ownProcess = true; return o; }
        if (o != null) Release(o);
        // Nor on this thread after a program that did not answer: it could keep the window waiting for good.
        if (outOfProcess || limit.Over) return null;
        inprocHr = CoCreateInstance(ref clsid, IntPtr.Zero, CLSCTX_INPROC_SERVER, ref iid, out o);
        if (inprocHr == 0 && o != null) return o;
        if (o != null) Release(o);
        return null;
    }

    private const int BusyRetryDelayMs = 150;

    /// <summary>
    /// Asks for the handler in a process of its own, on a thread of its own: Windows may wait minutes for a program that
    /// started but never reports. This thread waits for as long as there is time; an answer that comes later is thrown away.
    /// </summary>
    private static int CreateOutside(Guid clsid, CallLimit limit, out object? handler)
    {
        handler = null;
        var gate = new object();
        bool left = false;
        int answer = PreviewHandlerRules.CallCanceled;
        IntPtr parcel = 0;
        var asking = new Thread(() =>
        {
            var iid = IID_IUnknown;
            var id = clsid;
            int hr = CoCreateUnknown(ref id, 0, CLSCTX_LOCAL_SERVER, ref iid, out IntPtr made);
            IntPtr stream = 0;
            if (hr >= 0 && made != 0) hr = CoMarshalInterThreadInterfaceInStream(ref iid, made, out stream);
            if (made != 0) Marshal.Release(made);
            lock (gate)
            {
                if (!left) { answer = hr; parcel = stream; return; }
            }
            if (stream != 0 && CoGetInterfaceAndReleaseStream(stream, ref iid, out IntPtr late) >= 0 && late != 0) Marshal.Release(late);
        }) { IsBackground = true, Name = "Starting a previewer" };
        asking.Start();
        if (!asking.Join(limit.LeftMs)) lock (gate) left = true;
        if (parcel == 0)
        {
            if (answer == PreviewHandlerRules.CallCanceled) limit.Cancel();
            return answer;
        }
        var unknown = IID_IUnknown;
        int got = CoGetInterfaceAndReleaseStream(parcel, ref unknown, out IntPtr here);
        if (here == 0) return got < 0 ? got : E_NOINTERFACE;
        try { handler = Marshal.GetObjectForIUnknown(here); }
        finally { Marshal.Release(here); }
        return answer;
    }

    private const int E_NOINTERFACE = unchecked((int)0x80004002);

    /// <summary>When a creation for each handler class last ended busy (Environment.TickCount64); shared by every pane
    /// and thread, hence concurrent.</summary>
    private static readonly ConcurrentDictionary<Guid, long> LastBusy = new();

    /// <summary>
    /// The error for a handler that could not be created, in words the user can act on (see
    /// <see cref="PreviewHandlerRules.CreateError"/>); also sets <see cref="Busy"/> and <see cref="BusyProgram"/>, so the
    /// pane need not read the text to know.
    /// </summary>
    private string CreateError(Guid clsid, int localHr, int inprocHr)
    {
        string program = PreviewHandlerRules.ProgramName(LocalServerCommand(clsid));
        Busy = PreviewHandlerRules.IsBusy(localHr);
        BusyProgram = Busy ? PreviewHandlerRules.NamedProgram(program) : null;
        return PreviewHandlerRules.CreateError(localHr, inprocHr, program);
    }

    /// <summary>The handler's LocalServer32 command line (HKCR\CLSID\{id}\LocalServer32), or null when it has none.</summary>
    private static string? LocalServerCommand(Guid clsid)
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

    private RECT ClientRect() => new() { Left = 0, Top = 0, Right = Math.Max(1, ClientSize.Width), Bottom = Math.Max(1, ClientSize.Height) };

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (_handler != null && ClientSize.Width > 0 && ClientSize.Height > 0)
        {
            var r = ClientRect();
            if (_frame != 0) MoveWindow(_frame, 0, 0, r.Right, r.Bottom, false);
            Ask(h => h.SetRect(ref r));
        }
    }

    /// <summary>The time the handler has to follow the pane's size, or to put the file away.</summary>
    internal int ShortPatienceMs { get; init; } = PreviewHandlerRules.ShortPatienceMs;

    /// <summary>Asks something of the loaded handler, unless it stopped answering; it is given up on when it does so now.</summary>
    private void Ask(Action<IPreviewHandler> what)
    {
        if (_handler == null || _silent) return;
        using var limit = _ownProcess ? new CallLimit(ShortPatienceMs) : null;
        try { what(_handler); }
        catch { _silent = limit is { Over: true }; }
    }

    public void Unload()
    {
        Ask(h => h.Unload());
        if (_handler is { } handler)
        {
            _handler = null;
            // Letting go of it is a call as well. Of one that doesn't answer, it is over at once.
            using var limit = _ownProcess ? new CallLimit(_silent ? 1 : ShortPatienceMs) : null;
            Release(handler);
            _silent |= limit is { Over: true };
        }
        DropFrame();
        _silent = false;
        ReleaseExtras();
        LoadedPath = null;
        Invalidate();
    }

    /// <summary>
    /// Destroys the handler's frame. Windows waits for every program that has a window in it, so one with a window that
    /// doesn't answer is put aside instead, and with it the tie between that program's input and ours.
    /// </summary>
    private void DropFrame()
    {
        lock (Aside)
            for (int i = Aside.Count - 1; i >= 0; i--)
                if (Aside[i].Thread == GetCurrentThreadId() && GetWindow(Aside[i].Frame, GW_CHILD) == 0) // it came round and went
                {
                    DestroyWindow(Aside[i].Frame);
                    Aside.RemoveAt(i);
                }
        IntPtr frame = _frame;
        _frame = 0;
        if (frame == 0) return;
        IntPtr inside = GetWindow(frame, GW_CHILD);
        if (inside == 0 || !_silent && SendMessageTimeoutW(inside, 0, 0, 0, SMTO_ABORTIFHUNG, 500, out _) != 0)
        {
            DestroyWindow(frame);
            return;
        }
        SetParent(frame, HWND_MESSAGE);
        AttachThreadInput(GetWindowThreadProcessId(inside, 0), GetCurrentThreadId(), false);
        lock (Aside) Aside.Add((frame, GetCurrentThreadId()));
    }

    private const uint GW_CHILD = 5, SMTO_ABORTIFHUNG = 2;
    private static readonly IntPtr HWND_MESSAGE = -3;

    /// <summary>The frames put aside, and the threads that made them (only those can destroy them).</summary>
    private static readonly List<(IntPtr Frame, uint Thread)> Aside = new();

    private void ReleaseExtras()
    {
        if (_stream != null) { try { _stream.Dispose(); } catch { } _stream = null; }
        if (_shellItem != null) { Release(_shellItem); _shellItem = null; }
    }

    private static void Release(object o)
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
        if (disposing) Unload();
        base.Dispose(disposing);
    }
}
