using System.Runtime.InteropServices;
using System.Text;
using Anything.Core;
using Anything.Explorer;
using Anything.Interop;
using ComTypes = System.Runtime.InteropServices.ComTypes;

namespace Anything;

/// <summary>IDataObject with every argument a plain pointer, so each call passes to the real object untouched.</summary>
[ComImport, Guid("0000010e-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDataObjectForward
{
    [PreserveSig] int GetData(IntPtr pformatetcIn, IntPtr pmedium);
    [PreserveSig] int GetDataHere(IntPtr pformatetc, IntPtr pmedium);
    [PreserveSig] int QueryGetData(IntPtr pformatetc);
    [PreserveSig] int GetCanonicalFormatEtc(IntPtr pformatectIn, IntPtr pformatetcOut);
    [PreserveSig] int SetData(IntPtr pformatetc, IntPtr pmedium, int fRelease);
    [PreserveSig] int EnumFormatEtc(uint dwDirection, out IntPtr ppenumFormatEtc);
    [PreserveSig] int DAdvise(IntPtr pformatetc, uint advf, IntPtr pAdvSink, out uint pdwConnection);
    [PreserveSig] int DUnadvise(uint dwConnection);
    [PreserveSig] int EnumDAdvise(out IntPtr ppenumAdvise);
}

/// <summary>The shell's async drop interface (shobjidl_core.h, IDataObjectAsyncCapability, was IAsyncOperation).</summary>
[ComImport, Guid("3D8B0590-F691-11D2-8EA9-006097DF5BD4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDataObjectAsyncCapability
{
    [PreserveSig] int SetAsyncMode(int fDoOpAsync);
    [PreserveSig] int GetAsyncMode(out int pfIsOpAsync);
    [PreserveSig] int StartOperation(IntPtr pbcReserved);
    [PreserveSig] int InOperation(out int pfInAsyncOp);
    [PreserveSig] int EndOperation(int hResult, IntPtr pbcReserved, uint dwEffects);
}

/// <summary>
/// One user's hold on the data handed to a drop target (a drag over one window, one paste, one drag out). Made and
/// disposed on the UI thread.
/// </summary>
internal sealed class DropLease : IDisposable
{
    readonly bool _inProcessTarget;
    bool _disposed;

    internal DropLease(IntPtr data, AsyncDropData? wrapper, bool sourceAsksAsync, bool inProcessTarget)
    {
        Data = data;
        Wrapper = wrapper;
        SourceAsksAsync = sourceAsksAsync;
        _inProcessTarget = inProcessTarget;
    }

    /// <summary>What the targets get: the wrapper's IDataObject or the original, AddRef'd for this lease (zero for none).</summary>
    public IntPtr Data { get; }

    /// <summary>The wrapper, or null when the data was passed through as it was (its drop then runs as it always did).</summary>
    public AsyncDropData? Wrapper { get; }

    /// <summary>The source said itself that it keeps serving its data until the drop ends (its GetAsyncMode said TRUE).</summary>
    public bool SourceAsksAsync { get; }

    /// <summary>Just before the target's Drop: a "Performed DropEffect" written inside it is no end yet.</summary>
    public void BeforeDrop() => Wrapper?.EnterDrop(_inProcessTarget);

    /// <summary>Just after the target's Drop: true when the shell goes on with the copy or move on its own thread.</summary>
    public bool AfterDrop() => Wrapper?.LeaveDrop() ?? false;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (Data != IntPtr.Zero) Marshal.Release(Data);
        Wrapper?.Leave();
    }
}

/// <summary>
/// The data a drop target is handed in place of the drag's or the clipboard's own: every IDataObject call goes on to
/// the real object, and it says the drop may run on the shell's own thread (IDataObjectAsyncCapability, GetAsyncMode
/// TRUE). The shell's drop targets ran the whole copy or move inside Drop otherwise, on the window's thread, and every
/// window froze until it ended (6.6-12 s for 2,000 files); with this, Drop returns at once and the shell copies on a
/// thread of its own. The shell's own data objects can't be asked for it (they ignore SetAsyncMode).
/// </summary>
/// <remarks>
/// The object .NET makes for COM is agile, so the shell's thread calls it directly; the real object belongs to the UI
/// thread's apartment, so from another thread it is reached through the Global Interface Table (a proxy for that thread).
/// Completion: the shell writes "Performed DropEffect" once the operation has ended (or a later Windows calls
/// EndOperation). The real object is let go of a while after that, or once nothing holds the wrapper any more.
/// </remarks>
[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
internal sealed unsafe class AsyncDropData : IDataObjectForward, IDataObjectAsyncCapability
{
    const int S_OK = 0, E_UNEXPECTED = unchecked((int)0x8000FFFF);
    const int Fresh = 0, Running = 1, Completed = 2, Closed = 3;
    const int MaxFormats = 128;
    static readonly Guid IID_IDataObject = new("0000010e-0000-0000-C000-000000000046");
    static readonly Guid IID_IAsyncCapability = new("3D8B0590-F691-11D2-8EA9-006097DF5BD4");
    static readonly ushort s_cfPerformed = (ushort)RegisterClipboardFormat(AsyncDropRules.PerformedDropEffect);
    static int s_open;

    /// <summary>How long a wrapper whose operation has ended still serves the real object, for a late call.</summary>
    internal static TimeSpan CloseGrace = TimeSpan.FromSeconds(10);

    readonly IntPtr _inner;            // AddRef'd here; the UI thread's (the object itself or a proxy it holds)
    readonly uint _cookie;             // the inner's entry in the Global Interface Table, registered on the UI thread
    readonly int _uiThread;
    readonly SynchronizationContext _ui;
    readonly bool _forwardAsync;       // the source asked for async itself: its StartOperation and EndOperation are called
    readonly bool _sourceAsksAsync;
    volatile bool _holdWhenRunning;    // the target that drops runs in this process: exit and updates wait for its work
    volatile bool _forwardedStart, _finished;
    int _users;                        // UI only: leases sharing it
    int _state;                        // Fresh, Running (StartOperation came), Completed, Closed
    int _dropDepth;                    // UI only: > 0 inside one of Rock Preview's own Drop calls
    int _inFlight, _released;          // calls from other threads under way; set once Close starts
    int _endHr;
    long _performed = -1, _performedSeen = -1; // the completion's effect, the last "Performed DropEffect" seen; -1 none
    IDisposable? _hold;
    Action<int?>? _whenDone;

    AsyncDropData(IntPtr inner, bool forwardAsync, bool sourceAsksAsync, bool holdWhenRunning, SynchronizationContext ui)
    {
        _uiThread = Environment.CurrentManagedThreadId;
        _ui = ui;
        _forwardAsync = forwardAsync;
        _sourceAsksAsync = sourceAsksAsync;
        _holdWhenRunning = holdWhenRunning;
        try { _cookie = Git.Register(inner, IID_IDataObject); }
        catch { GC.SuppressFinalize(this); throw; } // nothing taken: nothing for the finalizer to let go of
        _inner = inner;
        Marshal.AddRef(inner);
        _users = 1;
        Interlocked.Increment(ref s_open);
    }

    // ---- making one ------------------------------------------------------------------------------------------

    /// <summary>
    /// The data a drop target is given for <paramref name="data"/> (an IDataObject pointer on the UI thread): wrapped when
    /// its drop may run on the shell's thread (<see cref="AsyncDropRules.MayRunAsync"/>), else the same pointer. Rock
    /// Preview's own wrapper is never wrapped again: this lease shares it. <paramref name="inProcessTarget"/>: the drop
    /// target runs in this process (the shell's work then counts as work exit and updates wait for).
    /// <paramref name="formats"/> and <paramref name="sourceAsksAsync"/>, when given, aren't read from the object again.
    /// </summary>
    public static DropLease Lease(IntPtr data, DropDataSource source, bool inProcessTarget,
        IReadOnlySet<string>? formats = null, bool? sourceAsksAsync = null)
    {
        if (data == IntPtr.Zero) return new DropLease(IntPtr.Zero, null, false, inProcessTarget);
        // Only the UI thread may make one: the real object must belong to its apartment, and the end is posted to it.
        if (SynchronizationContext.Current is not WindowsFormsSynchronizationContext ui) return PassThrough(data, sourceAsksAsync ?? false, inProcessTarget);
        if (Of(data) is { } existing)
            return existing.Join() ? new DropLease(existing.ComPointer(), existing, existing._sourceAsksAsync, inProcessTarget)
                : PassThrough(data, false, inProcessTarget);
        formats ??= FormatsOf(data);
        bool capable, asks;
        if (sourceAsksAsync is { } given) capable = asks = given;
        else (capable, asks) = AsyncModeOf(data);
        // A managed object behind the pointer was made by this process's code (WinForms' data in the fallback drag).
        bool own = source == DropDataSource.Own || IsManaged(data);
        if (!AsyncDropRules.MayRunAsync(formats, asks, own ? DropDataSource.Own : source)) return PassThrough(data, asks, inProcessTarget);
        AsyncDropData? wrapper = null;
        try
        {
            wrapper = new AsyncDropData(data, AsyncDropRules.ForwardsAsyncCalls(capable, asks), asks, inProcessTarget, ui);
            return new DropLease(wrapper.ComPointer(), wrapper, asks, inProcessTarget);
        }
        catch (Exception)
        {
            // The table refused it, say: the drop runs as it always did. A wrapper made on the way closes when collected.
            if (wrapper != null) wrapper._users = 0;
            return PassThrough(data, asks, inProcessTarget);
        }
    }

    static DropLease PassThrough(IntPtr data, bool sourceAsksAsync, bool inProcessTarget)
    {
        Marshal.AddRef(data);
        return new DropLease(data, null, sourceAsksAsync, inProcessTarget);
    }

    /// <summary>The wrapper's IDataObject, AddRef'd.</summary>
    IntPtr ComPointer() => Marshal.GetComInterfaceForObject(this, typeof(IDataObjectForward));

    /// <summary>Rock Preview's own wrapper behind <paramref name="data"/>, or null.</summary>
    internal static AsyncDropData? Of(IntPtr data)
    {
        if (data == IntPtr.Zero) return null;
        object? obj = null;
        try
        {
            obj = Marshal.GetObjectForIUnknown(data); // the object itself for one of ours
            return obj as AsyncDropData;
        }
        catch (Exception) { return null; }
        finally { if (obj != null && Marshal.IsComObject(obj)) Marshal.ReleaseComObject(obj); }
    }

    /// <summary>For readers on the UI thread (the dragged paths, the preferred effect): the real object behind a wrapper of ours, else the pointer itself.</summary>
    internal static IntPtr Unwrap(IntPtr data) => Of(data)?.InnerOrZero is { } inner && inner != IntPtr.Zero ? inner : data;

    /// <summary>Whether the object behind the pointer is managed: made by this process's own code.</summary>
    static bool IsManaged(IntPtr data)
    {
        try { if (ComWrappers.TryGetObject(data, out _)) return true; }
        catch (Exception) { }
        object? obj = null;
        try
        {
            obj = Marshal.GetObjectForIUnknown(data);
            return !Marshal.IsComObject(obj);
        }
        catch (Exception) { return false; }
        finally { if (obj != null && Marshal.IsComObject(obj)) Marshal.ReleaseComObject(obj); }
    }

    /// <summary>Whether the object can say how it drops (IDataObjectAsyncCapability), and whether it asks for async itself.</summary>
    internal static (bool Capable, bool Asks) AsyncModeOf(IntPtr data)
    {
        var iid = IID_IAsyncCapability;
        if (Marshal.QueryInterface(data, in iid, out IntPtr p) != S_OK || p == IntPtr.Zero) return (false, false);
        try
        {
            int mode = 0;
            int hr = Vt.Call(p, 4, &mode); // GetAsyncMode
            return (true, hr == S_OK && mode != 0);
        }
        catch (Exception) { return (true, false); }
        finally { Marshal.Release(p); }
    }

    /// <summary>
    /// The names of the formats the data offers (case-insensitive; CF_HDROP by that name): from its list when it gives
    /// one, else by asking for each format the rules look at.
    /// </summary>
    internal static IReadOnlySet<string> FormatsOf(IntPtr data)
    {
        var formats = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (data == IntPtr.Zero) return formats;
        object? obj = null;
        try
        {
            obj = Marshal.GetObjectForIUnknown(data);
            if (obj is ComTypes.IDataObject dataObject && !Enumerate(dataObject, formats)) Probe(dataObject, formats);
        }
        catch (Exception) { } // a data object that won't say has none
        finally { if (obj != null && Marshal.IsComObject(obj)) Marshal.ReleaseComObject(obj); }
        return formats;
    }

    static bool Enumerate(ComTypes.IDataObject dataObject, HashSet<string> formats)
    {
        ComTypes.IEnumFORMATETC? e = null;
        try
        {
            e = dataObject.EnumFormatEtc(ComTypes.DATADIR.DATADIR_GET);
            if (e == null) return false;
            var batch = new ComTypes.FORMATETC[16];
            var fetched = new int[1];
            for (int total = 0; total < MaxFormats;)
            {
                fetched[0] = 0;
                int hr = e.Next(batch.Length, batch, fetched);
                int n = Math.Clamp(fetched[0], 0, batch.Length);
                for (int i = 0; i < n; i++)
                {
                    formats.Add(FormatName(batch[i].cfFormat));
                    if (batch[i].ptd != IntPtr.Zero) Marshal.FreeCoTaskMem(batch[i].ptd);
                }
                total += n;
                if (hr != S_OK || n == 0) break;
            }
            return true;
        }
        catch (Exception) { return false; }
        finally { if (e != null && Marshal.IsComObject(e)) Marshal.ReleaseComObject(e); }
    }

    static readonly string[] s_probed =
    [
        AsyncDropRules.ShellIdList, AsyncDropRules.HDrop, AsyncDropRules.FileContents,
        AsyncDropRules.FileGroupDescriptor, AsyncDropRules.FileGroupDescriptorW, AsyncDropRules.PreferredDropEffect,
    ];

    static void Probe(ComTypes.IDataObject dataObject, HashSet<string> formats)
    {
        const ComTypes.TYMED Contents = ComTypes.TYMED.TYMED_HGLOBAL | ComTypes.TYMED.TYMED_ISTREAM | ComTypes.TYMED.TYMED_ISTORAGE;
        foreach (string name in s_probed)
        {
            short cf = name == AsyncDropRules.HDrop ? (short)15 : unchecked((short)RegisterClipboardFormat(name));
            if (cf == 0) continue;
            bool offered = name == AsyncDropRules.FileContents
                ? Query(dataObject, cf, -1, Contents) || Query(dataObject, cf, 0, Contents)
                : Query(dataObject, cf, -1, ComTypes.TYMED.TYMED_HGLOBAL);
            if (offered) formats.Add(name);
        }
    }

    static bool Query(ComTypes.IDataObject dataObject, short cf, int lindex, ComTypes.TYMED tymed)
    {
        var format = new ComTypes.FORMATETC { cfFormat = cf, dwAspect = ComTypes.DVASPECT.DVASPECT_CONTENT, lindex = lindex, tymed = tymed };
        try { return dataObject.QueryGetData(ref format) == S_OK; }
        catch (Exception) { return false; }
    }

    static string FormatName(short format)
    {
        ushort cf = unchecked((ushort)format);
        if (cf >= 0xC000)
        {
            var sb = new StringBuilder(256);
            if (GetClipboardFormatName(cf, sb, sb.Capacity) > 0) return sb.ToString();
        }
        return cf switch
        {
            1 => "CF_TEXT", 2 => "CF_BITMAP", 8 => "CF_DIB", 13 => "CF_UNICODETEXT", 15 => AsyncDropRules.HDrop, 17 => "CF_DIBV5",
            _ => "CF_" + cf,
        };
    }

    // ---- sharing and the end ---------------------------------------------------------------------------------

    /// <summary>Another lease shares it (UI): false when it has closed already.</summary>
    bool Join()
    {
        if (Volatile.Read(ref _state) == Closed || Volatile.Read(ref _released) != 0) return false;
        _users++;
        return true;
    }

    /// <summary>One of Rock Preview's own Drop calls starts (UI): its target, when in this process, makes exit wait for the work.</summary>
    internal void EnterDrop(bool inProcessTarget)
    {
        _dropDepth++;
        if (inProcessTarget) _holdWhenRunning = true;
    }

    /// <summary>That Drop has returned (UI): true when the target started an async operation.</summary>
    internal bool LeaveDrop()
    {
        _dropDepth--;
        return Volatile.Read(ref _state) is Running or Completed;
    }

    /// <summary>A lease let go (UI).</summary>
    internal void Leave()
    {
        if (--_users <= 0 && _finished) ScheduleClose();
    }

    /// <summary>
    /// Runs <paramref name="action"/> on the UI thread once the operation has ended, with the effect it reported (MOVE
    /// for a move), posted at once when it has already. Never, when the shell never says it ended. UI thread.
    /// </summary>
    public void WhenDone(Action<int?> action)
    {
        if (_finished) { Post(() => action(AsEffect(Interlocked.Read(ref _performed)))); return; }
        _whenDone += action;
    }

    void Complete(int? effect, int hr) // any thread
    {
        if (Interlocked.CompareExchange(ref _state, Completed, Running) != Running) return; // once, and only after StartOperation
        Interlocked.Exchange(ref _performed, effect is { } e ? unchecked((uint)e) : -1L);
        Volatile.Write(ref _endHr, hr);
        Interlocked.Exchange(ref _hold, null)?.Dispose(); // exit and updates stop waiting now, from this thread
        Post(FinishOnUi);
    }

    void FinishOnUi()
    {
        if (Volatile.Read(ref _released) != 0) return;
        // The source that asked for async cleans up now (EndOperation), as it would after a drop on Explorer.
        if (_forwardedStart) CallAsync(p => Vt.Call(p, 7, Volatile.Read(ref _endHr), IntPtr.Zero, (uint)(AsEffect(Interlocked.Read(ref _performed)) ?? 0)));
        _finished = true;
        var done = Interlocked.Exchange(ref _whenDone, null);
        try { done?.Invoke(AsEffect(Interlocked.Read(ref _performed))); }
        catch (Exception) { } // a paste's follow-up: nothing it throws may stop the close
        if (_users <= 0) ScheduleClose();
    }

    void ScheduleClose() => _ = Task.Delay(CloseGrace).ContinueWith(_ => Post(Close), TaskScheduler.Default);

    void Close() // UI
    {
        if (_inner == IntPtr.Zero || _users > 0) return; // a lease still holds it: its Leave closes it
        Interlocked.Exchange(ref _released, 1); // calls from other threads refuse from now on
        if (Volatile.Read(ref _inFlight) > 0)
        {
            // One is still under way with the table's entry: never revoked under it. The UI thread doesn't wait for it.
            _ = Task.Delay(50).ContinueWith(_ => Post(Close), TaskScheduler.Default);
            return;
        }
        if (Interlocked.Exchange(ref _state, Closed) == Closed) return;
        Git.Revoke(_cookie);
        Marshal.Release(_inner);
        Interlocked.Decrement(ref s_open);
        Interlocked.Exchange(ref _hold, null)?.Dispose();
        _whenDone = null; // the shell never said it ended: no follow-up
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// No COM client holds it any more: the shell let go of it, so its work is over (or never started). Covers a drag that
    /// only passed over, a drop that ran inside Drop, and a target that never says it ended. No COM on this thread.
    /// </summary>
    ~AsyncDropData()
    {
        if (_inner == IntPtr.Zero) return;
        Interlocked.Exchange(ref _hold, null)?.Dispose();
        Post(Close);
    }

    void Post(Action action)
    {
        try { _ui.Post(static a => ((Action)a!)(), action); }
        catch (Exception) { } // at exit the UI may be gone: the process ends anyway
    }

    static int? AsEffect(long value) => value < 0 ? null : unchecked((int)(uint)value);

    // ---- for the window and the prove harness ----------------------------------------------------------------

    /// <summary>Wrappers not closed yet.</summary>
    internal static int OpenCount => Volatile.Read(ref s_open);

    /// <summary>The target started an async operation (StartOperation came).</summary>
    internal bool StartedAsync => Volatile.Read(ref _state) is Running or Completed;

    /// <summary>The operation has ended and the UI thread has heard (its follow-ups run). UI thread.</summary>
    internal bool Finished => _finished;

    /// <summary>The effect the operation reported: the completion's, else the last "Performed DropEffect" written.</summary>
    internal int? PerformedEffect => AsEffect(Interlocked.Read(ref _performed)) ?? AsEffect(Interlocked.Read(ref _performedSeen));

    /// <summary>The real object, for the UI thread; zero elsewhere or once closed.</summary>
    internal IntPtr InnerOrZero => Environment.CurrentManagedThreadId == _uiThread && Volatile.Read(ref _released) == 0 ? _inner : IntPtr.Zero;

    /// <summary>The real object, for the UI thread only, while the wrapper is open.</summary>
    internal IntPtr InnerForUiThread => InnerOrZero is var inner && inner != IntPtr.Zero ? inner
        : throw new InvalidOperationException("The wrapper's data object is read on the UI thread while it is open");

    // ---- IDataObject: every call goes on to the real object --------------------------------------------------

    int Forward(Func<IntPtr, int> call)
    {
        if (Environment.CurrentManagedThreadId == _uiThread)
            return Volatile.Read(ref _released) != 0 ? E_UNEXPECTED : call(_inner); // its own apartment: as it always was
        Interlocked.Increment(ref _inFlight);
        try
        {
            if (Volatile.Read(ref _released) != 0) return E_UNEXPECTED;
            int hr = Git.Get(_cookie, IID_IDataObject, out IntPtr p); // a proxy for this thread
            if (hr < 0 || p == IntPtr.Zero) return hr < 0 ? hr : E_UNEXPECTED;
            try { return call(p); }
            finally { Marshal.Release(p); }
        }
        finally { Interlocked.Decrement(ref _inFlight); }
    }

    int CallAsync(Func<IntPtr, int> call) => Forward(p =>
    {
        var iid = IID_IAsyncCapability;
        if (Marshal.QueryInterface(p, in iid, out IntPtr a) != S_OK || a == IntPtr.Zero) return E_UNEXPECTED;
        try { return call(a); }
        finally { Marshal.Release(a); }
    });

    public int GetData(IntPtr f, IntPtr m) => Forward(p => Vt.Call(p, 3, f, m));
    public int GetDataHere(IntPtr f, IntPtr m) => Forward(p => Vt.Call(p, 4, f, m));
    public int QueryGetData(IntPtr f) => Forward(p => Vt.Call(p, 5, f));
    public int GetCanonicalFormatEtc(IntPtr a, IntPtr b) => Forward(p => Vt.Call(p, 6, a, b));

    public int SetData(IntPtr f, IntPtr m, int release)
    {
        // Read first: with fRelease the real object owns the medium once it has it.
        int? performed = f != IntPtr.Zero && unchecked((ushort)Marshal.ReadInt16(f)) == s_cfPerformed ? ReadDword(m) : null;
        int hr = Forward(p => Vt.Call(p, 7, f, m, release));
        if (performed is { } value)
        {
            Interlocked.Exchange(ref _performedSeen, unchecked((uint)value));
            // The shell writes it as the operation ends; inside our own Drop on this thread it would only be an early answer.
            bool onUi = Environment.CurrentManagedThreadId == _uiThread;
            if (AsyncDropRules.IsCompletion(Volatile.Read(ref _state) == Running, onUi && _dropDepth > 0)) Complete(value, S_OK);
        }
        return hr;
    }

    public int EnumFormatEtc(uint direction, out IntPtr e)
    {
        IntPtr result = IntPtr.Zero;
        int hr = Forward(p => { IntPtr x = IntPtr.Zero; int h = Vt.Call(p, 8, direction, &x); result = x; return h; });
        e = result;
        return hr;
    }

    public int DAdvise(IntPtr f, uint advf, IntPtr sink, out uint connection)
    {
        uint result = 0;
        int hr = Forward(p => { uint x = 0; int h = Vt.Call(p, 9, f, advf, sink, &x); result = x; return h; });
        connection = result;
        return hr;
    }

    public int DUnadvise(uint connection) => Forward(p => Vt.Call(p, 10, connection));

    public int EnumDAdvise(out IntPtr e)
    {
        IntPtr result = IntPtr.Zero;
        int hr = Forward(p => { IntPtr x = IntPtr.Zero; int h = Vt.Call(p, 11, &x); result = x; return h; });
        e = result;
        return hr;
    }

    /// <summary>The DWORD in an HGLOBAL medium, or null.</summary>
    static int? ReadDword(IntPtr medium)
    {
        if (medium == IntPtr.Zero || Marshal.ReadInt32(medium) != 1 /* TYMED_HGLOBAL */) return null;
        IntPtr global = Marshal.ReadIntPtr(medium, IntPtr.Size); // STGMEDIUM { DWORD tymed; union; IUnknown* pUnkForRelease }
        if (global == IntPtr.Zero || (ulong)GlobalSize(global) < 4) return null;
        IntPtr block = GlobalLock(global);
        if (block == IntPtr.Zero) return null;
        try { return Marshal.ReadInt32(block); }
        finally { GlobalUnlock(global); }
    }

    // ---- IDataObjectAsyncCapability ----------------------------------------------------------------------------

    /// <summary>Only a source calls it, and nobody but the drop targets holds the wrapper: nothing changes.</summary>
    public int SetAsyncMode(int fDoOpAsync) => S_OK;

    /// <summary>Always TRUE: a wrapper is only made for data whose drop may run on the shell's thread.</summary>
    public int GetAsyncMode(out int pfIsOpAsync)
    {
        pfIsOpAsync = 1;
        return S_OK;
    }

    /// <summary>The target goes on on its own thread (measured: called on the UI thread inside Drop).</summary>
    public int StartOperation(IntPtr pbcReserved)
    {
        if (Interlocked.CompareExchange(ref _state, Running, Fresh) == Fresh)
        {
            if (_holdWhenRunning) Interlocked.Exchange(ref _hold, ShellProcessReference.Hold())?.Dispose();
            if (_forwardAsync) _forwardedStart = CallAsync(p => Vt.Call(p, 5, IntPtr.Zero)) >= 0;
        }
        return S_OK;
    }

    public int InOperation(out int pfInAsyncOp)
    {
        pfInAsyncOp = Volatile.Read(ref _state) == Running ? 1 : 0;
        return S_OK;
    }

    /// <summary>Never called by Windows 11 build 26300 (the shell writes "Performed DropEffect" instead); kept for a later Windows.</summary>
    public int EndOperation(int hResult, IntPtr pbcReserved, uint dwEffects)
    {
        Complete(unchecked((int)dwEffects), hResult);
        return S_OK;
    }

    // ---- native ------------------------------------------------------------------------------------------------

    /// <summary>The process's Global Interface Table: one object for every thread, made once and kept.</summary>
    static class Git
    {
        static IntPtr s_table;
        static readonly object s_lock = new();

        static IntPtr Table
        {
            get
            {
                IntPtr table = Volatile.Read(ref s_table);
                if (table != IntPtr.Zero) return table;
                lock (s_lock) // made by the UI thread with the first wrapper; nothing in it calls into another thread
                {
                    if (s_table != IntPtr.Zero) return s_table;
                    var clsid = new Guid("00000323-0000-0000-C000-000000000046"); // CLSID_StdGlobalInterfaceTable
                    var iid = new Guid("00000146-0000-0000-C000-000000000046");   // IID_IGlobalInterfaceTable
                    Marshal.ThrowExceptionForHR(ShellNative.CoCreateInstance(ref clsid, IntPtr.Zero, 1 /* CLSCTX_INPROC_SERVER */, ref iid, out IntPtr created));
                    Volatile.Write(ref s_table, created);
                    return created;
                }
            }
        }

        public static uint Register(IntPtr unknown, Guid iid)
        {
            uint cookie;
            Marshal.ThrowExceptionForHR(Vt.Call(Table, 3, unknown, &iid, &cookie));
            return cookie;
        }

        public static int Revoke(uint cookie) => Vt.Call(Table, 4, cookie);

        public static int Get(uint cookie, Guid iid, out IntPtr ppv)
        {
            IntPtr p = IntPtr.Zero;
            int hr = Vt.Call(Table, 5, cookie, &iid, &p);
            ppv = p;
            return hr;
        }
    }

    /// <summary>Calls a COM method by its slot in the object's table of functions.</summary>
    static class Vt
    {
        static IntPtr Slot(IntPtr p, int i) => (*(IntPtr**)p)[i];
        public static int Call(IntPtr p, int i, IntPtr a) => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Slot(p, i))(p, a);
        public static int Call(IntPtr p, int i, IntPtr a, IntPtr b) => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, int>)Slot(p, i))(p, a, b);
        public static int Call(IntPtr p, int i, IntPtr a, IntPtr b, int c) => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, int, int>)Slot(p, i))(p, a, b, c);
        public static int Call(IntPtr p, int i, int a, IntPtr b, uint c) => ((delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr, uint, int>)Slot(p, i))(p, a, b, c);
        public static int Call(IntPtr p, int i, uint a, IntPtr* b) => ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Slot(p, i))(p, a, b);
        public static int Call(IntPtr p, int i, uint a) => ((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)Slot(p, i))(p, a);
        public static int Call(IntPtr p, int i, IntPtr* a) => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(p, i))(p, a);
        public static int Call(IntPtr p, int i, int* a) => ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(p, i))(p, a);
        public static int Call(IntPtr p, int i, IntPtr a, uint b, IntPtr c, uint* d) => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, IntPtr, uint*, int>)Slot(p, i))(p, a, b, c, d);
        public static int Call(IntPtr p, int i, IntPtr unknown, Guid* iid, uint* cookie) => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, uint*, int>)Slot(p, i))(p, unknown, iid, cookie);
        public static int Call(IntPtr p, int i, uint cookie, Guid* iid, IntPtr* ppv) => ((delegate* unmanaged[Stdcall]<IntPtr, uint, Guid*, IntPtr*, int>)Slot(p, i))(p, cookie, iid, ppv);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterClipboardFormat(string format);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClipboardFormatName(uint format, StringBuilder name, int max);
    [DllImport("kernel32.dll")] static extern IntPtr GlobalLock(IntPtr global);
    [DllImport("kernel32.dll")] static extern bool GlobalUnlock(IntPtr global);
    [DllImport("kernel32.dll")] static extern UIntPtr GlobalSize(IntPtr global);
}
