using System.Runtime.InteropServices;
using Anything.Core;

namespace Anything.Interop;

/// <summary>
/// Keeps the process alive for the shell's work in it. A copy, move or delete started in the hosted Explorer view (paste,
/// drag and drop, its progress window) or a Properties window runs on the shell's own threads inside Rock Preview, and
/// the shell takes a reference on the process for as long as that work goes (CTF_PROCESS_REF) when the process has
/// registered one, as File Explorer does. This registers it (SetProcessReference from shcore.dll, and SHSetInstanceExplorer, which sets the same slot, for older
/// shell code), counts what the shell holds (<see cref="ShellWork"/>), and at exit waits for that work to finish instead
/// of ending the process under it, which cut a copy short mid-file. A drop or paste Rock Preview hands to the shell's
/// own thread (<see cref="AsyncDropData"/>) and a results delete on a thread of its own (<see cref="BackgroundDelete"/>)
/// are counted the same way (<see cref="Hold"/>).
/// </summary>
internal static unsafe class ShellProcessReference
{
    static readonly ShellWork s_work = new();
    static nint s_object; // the IUnknown the shell is given: a pointer to its table of three functions
    static bool s_registered;
    static int s_own; // Rock Preview's own holds (Hold), counted in s_work too

    /// <summary>The name of the event that tells Setup this process (its ID added) is waiting for the shell's work to finish before it ends.</summary>
    public const string FinishingEventPrefix = @"Local\Rock Preview.FinishingFileOperations.";

    /// <summary>Gives the shell the process's reference. Once, on the UI thread, before any shell view exists.</summary>
    public static void Register()
    {
        if (s_object != 0) return;
        // Never freed: the shell may call it until the process ends.
        var table = (nint*)NativeMemory.Alloc((nuint)(3 * sizeof(nint)));
        table[0] = (nint)(delegate* unmanaged<nint, Guid*, nint*, int>)&QueryInterface;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&AddRef;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&Release;
        var obj = (nint*)NativeMemory.Alloc((nuint)sizeof(nint));
        *obj = (nint)table;
        s_object = (nint)obj;
        // Neither function takes a reference of its own: the one this keeps is the app's, never counted.
        try { SetProcessReference(s_object); s_registered = true; } catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        try { SHSetInstanceExplorer(s_object); s_registered = true; } catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
    }

    /// <summary>
    /// Counts a file operation Rock Preview runs off the UI thread (a drop or paste the shell copies on its own thread, a
    /// results delete on a thread of its own) as shell work: exit and automatic updates wait for it as for the shell's
    /// own. Dispose once, on any thread.
    /// </summary>
    public static IDisposable Hold()
    {
        s_work.AddRef();
        Interlocked.Increment(ref s_own);
        return new Holding();
    }

    sealed class Holding : IDisposable
    {
        int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0) return;
            Interlocked.Decrement(ref s_own);
            s_work.Release();
        }
    }

    /// <summary>
    /// A delete the folder view hands to the shell's own thread (its delete verb), watched until it looks over: that
    /// thread takes no reference on the process and never says it has ended (measured: none held through a 9 s recycle
    /// of 2,000 files), so exit would have ended the process mid-delete, and a second Delete could start the same delete
    /// again. Made just before the verb runs, noting the shell's windows already open then (a Properties window, a
    /// message box: not the delete's, FileOpRules.CountsForDelete) and, right before the verb, the process's threads;
    /// started once the verb has taken the delete, and from then counted as work exit and updates wait for. Over a few
    /// seconds after a window of the delete's (its question, its progress) has gone, or when none came at all
    /// (FileOpRules.DeleteLooksOver); at most 10 minutes. Settled, for the window (a second Delete of its items, the
    /// preview of one), once the thread the verb started for the delete has ended, and only then, for 30 minutes at most
    /// (FileOpRules.DeleteSettled):
    /// the progress window every operation of the process shares can stay open for another one long after this delete
    /// has ended or was cancelled, and the window rule can say over while the delete still runs. UI thread; looked at
    /// every half second until it is both over and settled, also while exit waits (its wait runs the window messages).
    /// </summary>
    internal sealed class ShellVerbWatch
    {
        const long MaxMs = 10 * 60 * 1000;
        readonly HashSet<IntPtr> _openBefore;
        readonly long _created = Environment.TickCount64;
        long _windowSeenAt = -1;
        IDisposable? _hold;
        HashSet<int>? _threadsBefore;
        /// <summary>
        /// The threads the verb started, each a handle to wait on, and whether it runs from shcore.dll (SHCreateThread's
        /// start, as the delete's own thread does). Kept past Over, until settled.
        /// </summary>
        List<(IntPtr Handle, bool Shell)> _threads = [];
        int _threadsStarted, _shellThreads;
        bool _settled;

        internal ShellVerbWatch(HashSet<IntPtr> openBefore, TouchedPaths holds)
        {
            _openBefore = openBefore;
            Holds = holds;
        }

        /// <summary>
        /// What the delete works on (its items, or for a selection too big to read whole their folders): a second Delete
        /// of any of them, and the preview of one, wait until it has settled.
        /// </summary>
        public TouchedPaths Holds { get; }

        /// <summary>The delete looks over, or never started: exit and updates stop waiting for it.</summary>
        public bool Over { get; private set; }

        /// <summary>
        /// The delete has ended, was cancelled or never started (its thread has ended; with no such thread seen, it looks
        /// over): a second Delete of its items, and the preview it held back, may go on.
        /// </summary>
        public bool Settled
        {
            get
            {
                if (_settled) return true;
                var (alive, shellAlive) = ThreadsAlive();
                if (!FileOpRules.DeleteSettled(Over, _threadsStarted, alive, _shellThreads, shellAlive, Environment.TickCount64 - _created))
                    return false;
                _settled = true;
                CloseThreads();
                return true;
            }
        }

        /// <summary>Right before the verb runs: the process's threads, so the one it starts for the delete is told apart.</summary>
        public void NoteThreads() => _threadsBefore = ProcessThreads();

        /// <summary>The verb has taken the delete: exit and updates wait for it from now on, until it looks over.</summary>
        public void Start()
        {
            if (Over || _hold != null) return;
            if (_threadsBefore != null && OpenProcessThreads(SYNCHRONIZE | THREAD_QUERY_INFORMATION) is { } after)
            {
                var started = FileOpRules.ThreadsStarted(_threadsBefore, after.Select(t => t.Id)).ToHashSet();
                foreach (var (id, handle) in after)
                {
                    if (started.Contains(id)) _threads.Add((handle, StartsInShcore(handle)));
                    else CloseHandle(handle);
                }
                _threadsStarted = _threads.Count;
                _shellThreads = _threads.Count(t => t.Shell);
            }
            _threadsBefore = null;
            _hold = Hold();
            s_verbWatches.Add(this);
            if (s_verbTimer == null)
            {
                s_verbTimer = new System.Windows.Forms.Timer { Interval = 500 };
                s_verbTimer.Tick += (_, _) => LookAtShellVerbs();
            }
            s_verbTimer.Start();
        }

        /// <summary>The verb refused it: nothing to wait for.</summary>
        public void Cancel() => End();

        internal void Look(List<(IntPtr Handle, bool Progress)> windows, long now)
        {
            bool shown = false;
            foreach (var (handle, progress) in windows)
                if (FileOpRules.CountsForDelete(_openBefore.Contains(handle), progress)) { shown = true; break; }
            if (shown) _windowSeenAt = now;
            long elapsed = now - _created;
            if (elapsed >= MaxMs || FileOpRules.DeleteLooksOver(_windowSeenAt >= 0, shown, elapsed, now - _windowSeenAt)) End();
        }

        // The threads' handles stay open: Settled still needs them (the window rule can end the watch while the delete's
        // own thread runs on). They are closed once it has settled.
        void End()
        {
            if (Over) return;
            Over = true;
            Interlocked.Exchange(ref _hold, null)?.Dispose();
        }

        /// <summary>How many of the threads the verb started still run, and how many of those run from shcore.dll.</summary>
        (int All, int Shell) ThreadsAlive()
        {
            int all = 0, shell = 0;
            foreach (var (handle, inShell) in _threads)
            {
                if (WaitForSingleObject(handle, 0) != WAIT_TIMEOUT) continue;
                all++;
                if (inShell) shell++;
            }
            return (all, shell);
        }

        void CloseThreads()
        {
            foreach (var (handle, _) in _threads) CloseHandle(handle);
            _threads = [];
        }
    }

    /// <summary>
    /// The process's threads now, each opened with <paramref name="access"/> (the caller closes every handle), with its
    /// ID; null when they can't be listed. ntdll's NtGetNextThread walks this process's own threads, in hundredths of a
    /// millisecond: Toolhelp's snapshot of every thread of the system took 70 to 95 ms, twice for each Delete, the window
    /// frozen meanwhile (measured with 7,800 threads running).
    /// </summary>
    static List<(int Id, IntPtr Handle)>? OpenProcessThreads(uint access)
    {
        var threads = new List<(int Id, IntPtr Handle)>();
        IntPtr current = IntPtr.Zero;
        try
        {
            // Each handle stays open while the walk goes on: the next thread is found from the one before.
            while (NtGetNextThread(GetCurrentProcess(), current, access, 0, 0, out IntPtr next) == 0)
            {
                current = next;
                threads.Add(((int)GetThreadId(next), next));
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        return threads.Count > 0 ? threads : null;
    }

    /// <summary>The process's threads now, by ID; null when they can't be listed.</summary>
    static HashSet<int>? ProcessThreads()
    {
        if (OpenProcessThreads(THREAD_QUERY_LIMITED_INFORMATION) is not { } threads) return null;
        var ids = new HashSet<int>();
        foreach (var (id, handle) in threads)
        {
            if (id != 0) ids.Add(id);
            CloseHandle(handle);
        }
        return ids;
    }

    /// <summary>
    /// Whether a thread runs from shcore.dll: where SHCreateThread starts the threads it makes, the folder view's delete's
    /// among them (measured: every time, at the same address). Only such a thread holds a delete back past the window
    /// rule: another one born at the same moment (the thread pool's, .NET's) could live on for long after the delete.
    /// </summary>
    static bool StartsInShcore(IntPtr thread)
    {
        try
        {
            if (NtQueryInformationThread(thread, ThreadQuerySetWin32StartAddress, out IntPtr start, IntPtr.Size, IntPtr.Zero) != 0 || start == IntPtr.Zero)
                return false;
            IntPtr shcore = GetModuleHandle("shcore.dll");
            return shcore != IntPtr.Zero
                   && GetModuleHandleEx(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, start, out IntPtr module)
                   && module == shcore;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }

    /// <summary>Watches looked at every half second: until each is over (the window rule) and settled (its thread).</summary>
    static readonly List<ShellVerbWatch> s_verbWatches = [];
    static System.Windows.Forms.Timer? s_verbTimer;

    /// <summary>
    /// Watches a delete of <paramref name="holds"/> about to be handed to the shell's own thread (<see cref="ShellVerbWatch"/>).
    /// UI thread.
    /// </summary>
    public static ShellVerbWatch WatchShellVerb(TouchedPaths holds)
    {
        var open = new HashSet<IntPtr>();
        foreach (var (handle, _) in ShellWindows()) open.Add(handle);
        return new ShellVerbWatch(open, holds);
    }

    static void LookAtShellVerbs()
    {
        List<(IntPtr Handle, bool Progress)>? windows = null;
        long now = Environment.TickCount64;
        foreach (var w in s_verbWatches.ToArray())
        {
            if (!w.Over) w.Look(windows ??= ShellWindows(), now);
            // Over can come before the delete's thread has ended: looked at until then too, which lets go of its handles
            // even if nothing in the window asks any more.
            if (w.Over && w.Settled) s_verbWatches.Remove(w);
        }
        if (s_verbWatches.Count == 0) s_verbTimer?.Stop();
    }

    /// <summary>Holds Rock Preview took itself (<see cref="Hold"/>) and hasn't let go of yet.</summary>
    internal static int OwnHolds => Volatile.Read(ref s_own);

    /// <summary>References counted now: the shell's and Rock Preview's own.</summary>
    internal static int HeldNow => s_work.Held;

    /// <summary>
    /// Whether the shell is working in the process now (a copy from the Explorer view going on, a drop Rock Preview
    /// handed to the shell's thread, or a results delete): automatic updates wait for it. Looks at the process's
    /// windows: call it on the UI thread. Rock Preview's own holds count even when the shell couldn't be given the
    /// process's reference.
    /// </summary>
    public static bool Busy => s_work.Busy(ShellWindowShown());

    /// <summary>
    /// At exit, after the app's windows have gone: takes the reference back from the shell, so nothing new holds the
    /// process, then waits (pumping messages, as the shell's threads may call back into this thread) while its work
    /// goes on. Returns at once when there is none.
    /// </summary>
    public static void WaitForShellWork()
    {
        if (s_registered)
        {
            try { SetProcessReference(0); } catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
            try { SHSetInstanceExplorer(0); } catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        }
        // Rock Preview's own holds are let go of on the shell's threads, so this ends even once nothing can be posted.
        if (!Busy) return;
        // Setup (an update, or an uninstall) waits for this process to end: this tells it why it is taking a while.
        using var finishing = new EventWaitHandle(false, EventResetMode.ManualReset, FinishingEventPrefix + Environment.ProcessId);
        using var tick = new ManualResetEvent(false);
        while (Busy)
        {
            tick.WaitOne(250); // on this STA thread the wait also lets COM calls in
            try { Application.DoEvents(); } catch (Exception) { }
        }
    }

    /// <summary>
    /// Whether a window of this process that isn't one of the app's own is on screen: the shell's progress or Properties
    /// window. A helper window some component keeps "visible" but with no size, hidden by Windows (cloaked), on no
    /// monitor, or a tooltip, doesn't count: with a reference never let go it would keep an invisible process alive.
    /// The shell's progress window and dialogs are exempt from those checks (see below).
    /// </summary>
    static bool ShellWindowShown()
    {
        bool shown = false;
        EnumShellWindows((_, _) => { shown = true; return false; });
        return shown;
    }

    /// <summary>Whether the shell's progress window (every file operation of the process shares it) is up now. UI thread.</summary>
    internal static bool ProgressWindowShown()
    {
        bool shown = false;
        EnumShellWindows((_, progress) => { shown = progress; return !progress; });
        return shown;
    }

    /// <summary>The windows <see cref="ShellWindowShown"/> counts, each with whether it is the shell's progress window.</summary>
    static List<(IntPtr Handle, bool Progress)> ShellWindows()
    {
        var windows = new List<(IntPtr, bool)>();
        EnumShellWindows((hwnd, progress) => { windows.Add((hwnd, progress)); return true; });
        return windows;
    }

    /// <summary>Calls <paramref name="visit"/> (window, is the progress window) for each such window, while it says go on.</summary>
    static void EnumShellWindows(Func<IntPtr, bool, bool> visit)
    {
        uint self = (uint)Environment.ProcessId;
        var cls = new char[64];
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            Native.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid != self || Control.FromHandle(hwnd) is not null) return true;
            int n = GetClassName(hwnd, cls, cls.Length);
            string name = n > 0 ? new string(cls, 0, n) : "";
            if (name.Equals("tooltips_class32", StringComparison.OrdinalIgnoreCase)) return true;
            // The shell's copy progress window and its dialogs (Properties, "Replace or skip") always count: Windows
            // cloaks them while they sit on another virtual desktop, and one can be left off-screen after a monitor is
            // unplugged, yet the copy behind them is still going on and must not be cut short.
            bool progress = name.Equals("OperationStatusWindow", StringComparison.OrdinalIgnoreCase);
            if (!progress && name != "#32770")
            {
                if (!GetWindowRect(hwnd, out var r) || r.Right <= r.Left || r.Bottom <= r.Top) return true;
                if (MonitorFromWindow(hwnd, 0 /* MONITOR_DEFAULTTONULL */) == IntPtr.Zero) return true;
                try { if (DwmGetWindowAttribute(hwnd, 14 /* DWMWA_CLOAKED */, out uint cloaked, sizeof(uint)) == 0 && cloaked != 0) return true; }
                catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
            }
            return visit(hwnd, progress);
        }, IntPtr.Zero);
    }

    static readonly Guid IID_IUnknown = new("00000000-0000-0000-C000-000000000046");
    const int S_OK = 0, E_NOINTERFACE = unchecked((int)0x80004002), E_POINTER = unchecked((int)0x80004003);

    [UnmanagedCallersOnly]
    static int QueryInterface(nint self, Guid* iid, nint* result)
    {
        if (result == null) return E_POINTER;
        if (iid != null && *iid == IID_IUnknown)
        {
            *result = self;
            s_work.AddRef();
            return S_OK;
        }
        *result = 0;
        return E_NOINTERFACE;
    }

    [UnmanagedCallersOnly]
    static uint AddRef(nint self) => (uint)s_work.AddRef() + 1; // and the app's own

    [UnmanagedCallersOnly]
    static uint Release(nint self) => (uint)s_work.Release() + 1;

    delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    // Declared in shlwapi.h, but shlwapi.dll doesn't export it by name: shcore.dll does (and shell32 imports it from there).
    [DllImport("shcore.dll")] static extern void SetProcessReference(nint punk);
    [DllImport("shell32.dll")] static extern void SHSetInstanceExplorer(nint punk);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd, char[] name, int max);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out uint value, int size);

    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }

    const uint THREAD_QUERY_INFORMATION = 0x0040, THREAD_QUERY_LIMITED_INFORMATION = 0x0800, SYNCHRONIZE = 0x00100000, WAIT_TIMEOUT = 0x102;
    const int ThreadQuerySetWin32StartAddress = 9;
    const uint GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT = 0x2, GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS = 0x4;

    // Exported by ntdll since Windows Vista (not in the SDK's headers): the next thread of a process after the one given.
    [DllImport("ntdll.dll")] static extern int NtGetNextThread(IntPtr process, IntPtr thread, uint access, uint attributes, uint flags, out IntPtr next);
    [DllImport("ntdll.dll")] static extern int NtQueryInformationThread(IntPtr thread, int infoClass, out IntPtr info, int length, IntPtr returnLength);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] static extern uint GetThreadId(IntPtr thread);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetModuleHandleW")] static extern IntPtr GetModuleHandle(string name);
    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleExW")] static extern bool GetModuleHandleEx(uint flags, IntPtr address, out IntPtr module);
}
