using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace Anything.Preview.Interop;

/// <summary>
/// The window in ours that a program puts its own into. Windows ties the mouse and the keyboard of that program to those of the
/// thread the outer window belongs to: one line for all their clicks and keys, one focus. And whoever has something to tell a
/// window inside its own waits until that was taken. So this one belongs to a thread that does nothing else and may wait. Ours
/// is tied to it in its turn only when the program is to have the keyboard (see <see cref="InputTie"/>): not while it loads a
/// file, so what it does with the focus meanwhile never reaches us.
/// </summary>
internal sealed class PreviewFrame
{
    private readonly IntPtr _host;
    private readonly uint _ours = InputTie.GetCurrentThreadId();
    private readonly ManualResetEvent _made = new(false), _gone = new(false);
    private readonly object _gate = new();
    private uint _its; // the thread it belongs to
    private bool _tied, _left;
    private volatile bool _taking;

    /// <summary>To be made on the thread of the window it is to be in.</summary>
    public PreviewFrame(IntPtr host, int width, int height)
    {
        _host = host;
        new Thread(() => Run(width, height)) { IsBackground = true, Name = "A previewer's frame" }.Start();
        WaitForSingleObject(_made.SafeWaitHandle, Timeout.Infinite); // .NET's own wait would let other programs' calls in
        Put(inside: true);
    }

    public IntPtr Window { get; private set; }

    /// <summary>The thread it belongs to, and the one of the window it is in.</summary>
    public (uint Its, uint Ours) Threads => (_its, _ours);

    /// <summary>It is no longer in our window, and is there only until the program has let go of it.</summary>
    public bool Left { get { lock (_gate) return _left; } }

    /// <summary>Whether the mouse and the keyboard of the programs in it are tied to ours. On any thread.</summary>
    public bool Tied
    {
        get { lock (_gate) return _tied; }
        set
        {
            lock (_gate)
            {
                if (value == _tied || value && _left) return;
                _tied = value;
                Attach();
            }
        }
    }

    private void Attach()
    {
        InputTie.Detach(_its, _ours);
        if (_tied) AttachThreadInput(_its, _ours, true);
    }

    /// <summary>The programs with a window right in it, each by the thread of that window.</summary>
    public HashSet<uint> Programs()
    {
        var programs = new HashSet<uint>();
        for (IntPtr window = 0; (window = FindWindowExW(Window, window, null, null)) != 0;) programs.Add(InputTie.ThreadOf(window));
        return programs;
    }

    public void Fit(int width, int height) => SetWindowPos(Window, 0, 0, 0, width, height, SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);

    /// <summary>
    /// Into our window, or out of it: nobody sees it there, and whatever Windows has to tell the windows in ours, those of the
    /// program don't hear of it. As it goes in, Windows ties the two threads, whoever has the focus.
    /// </summary>
    public void Put(bool inside)
    {
        IntPtr focus = GetFocus();
        SetParent(Window, inside ? _host : HWND_MESSAGE);
        lock (_gate) Attach();
        if (focus != 0 && GetFocus() != focus) SetFocus(focus);
    }

    /// <summary>Out of our window for good. The program still has it until it is to <see cref="Close"/>.</summary>
    public void Leave()
    {
        lock (_gate) _left = true;
        Tied = false;
        Put(inside: false);
    }

    /// <summary>
    /// The user has gone elsewhere: the program loses the keyboard, if it has it. That may wait for the program, though none of ours does.
    /// Not while it is tied to ours: that would lose it.
    /// </summary>
    public void TakeFocus()
    {
        _taking = true;
        if (!PostThreadMessageW(_its, WM_APP + 1, 0, 0)) _taking = false;
    }

    /// <summary>It is still at that.</summary>
    public bool Taking => _taking;

    /// <summary>
    /// The program is done with it: it goes, with whatever is left in it. That waits for the program, though none of ours does.
    /// When the program doesn't answer, it goes once there is nothing left in it. On any thread.
    /// </summary>
    public void Close(bool answers) => PostThreadMessageW(_its, WM_APP, answers ? 1 : 0, 0);

    /// <summary>Whether it has gone, or does so within that time.</summary>
    public bool Gone(int withinMs) => _gone.WaitOne(withinMs);

    private void Run(int width, int height)
    {
        _its = InputTie.GetCurrentThreadId();
        Window = CreateWindowExW(0, Class.Value, null, WS_CHILD | WS_VISIBLE | WS_CLIPCHILDREN, 0, 0, width, height, HWND_MESSAGE, 0, 0, 0);
        PreviewFrames.Add(this);
        _made.Set();
        bool closing = false;
        while (GetMessageW(out var m, 0, 0, 0) > 0)
        {
            if (m is { Window: 0, What: WM_APP })
            {
                if (m.W != 0) break;
                closing = true;
                SetTimer(0, 0, 1000, 0);
            }
            else if (m is { Window: 0, What: WM_APP + 1 })
            {
                if (!Tied && InputTie.ThreadOf(GetForegroundWindow()) != InputTie.ThreadOf(GetFocus())) SetFocus(0); // or the user is with it, outside of ours
                _taking = false;
            }
            else DispatchMessageW(ref m);
            if (closing && GetWindow(Window, GW_CHILD) == 0) break;
        }
        DestroyWindow(Window);
        PreviewFrames.Remove(this);
        _gone.Set();
    }

    private static readonly WindowProc Proc = Answer; // for as long as there are windows of that class

    private static readonly Lazy<string> Class = new(() =>
    {
        var its = new WindowClass { Size = Marshal.SizeOf<WindowClass>(), Proc = Proc, Cursor = LoadCursorW(0, IDC_ARROW), Brush = GetStockObject(WHITE_BRUSH), Name = "Rock Preview's previewer frame" };
        RegisterClassExW(ref its);
        return its.Name;
    });

    private static IntPtr Answer(IntPtr window, int what, IntPtr w, IntPtr l)
    {
        switch (what)
        {
            case WM_UPDATEUISTATE or WM_INPUTLANGCHANGE:
                // Every window hands these down to those inside it, and waits until each has taken them. Not here: they get there all the same.
                for (IntPtr inside = 0; (inside = FindWindowExW(window, inside, null, null)) != 0;) SendNotifyMessageW(inside, what, w, l);
                return 0;
            case >= WM_LBUTTONDOWN and <= WM_XBUTTONDBLCLK and not WM_MOUSEWHEEL:
                // Where there is nothing of the program's. Our window hears of it as of a click on an edge, which it does nothing with; but an open
                // menu closes, and the mouse's Back button goes back.
                PostMessageW(GetParent(window), what - WM_LBUTTONDOWN + WM_NCLBUTTONDOWN, w & ~0xFFFF, (IntPtr)GetMessagePos());
                return 0;
            case >= WM_KEYFIRST and <= WM_KEYLAST:
                PostMessageW(GetParent(window), what, w, l); // a program has given it the focus
                return 0;
            default:
                return DefWindowProcW(window, what, w, l);
        }
    }

    private static readonly IntPtr HWND_MESSAGE = -3;
    private const uint WS_CHILD = 0x40000000, WS_VISIBLE = 0x10000000, WS_CLIPCHILDREN = 0x02000000, GW_CHILD = 5, SWP_NOMOVE = 2, SWP_NOZORDER = 4, SWP_NOACTIVATE = 0x10;
    private const int WM_INPUTLANGCHANGE = 0x51, WM_NCLBUTTONDOWN = 0xA1, WM_KEYFIRST = 0x100, WM_KEYLAST = 0x109, WM_UPDATEUISTATE = 0x128,
        WM_LBUTTONDOWN = 0x201, WM_MOUSEWHEEL = 0x20A, WM_XBUTTONDBLCLK = 0x20D, WM_APP = 0x8000, IDC_ARROW = 32512, WHITE_BRUSH = 0;

    private delegate IntPtr WindowProc(IntPtr window, int what, IntPtr w, IntPtr l);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass { public int Size; public uint Style; public WindowProc Proc; public int Extra, WindowExtra; public IntPtr Instance, Icon, Cursor, Brush; public string? Menu; public string Name; public IntPtr SmallIcon; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message { public IntPtr Window; public int What; public IntPtr W, L; public uint Time; public int X, Y; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassExW(ref WindowClass its);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string cls, string? name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string? cls, string? name);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProcW(IntPtr window, int what, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern int GetMessageW(out Message m, IntPtr window, uint from, uint to);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref Message m);
    [DllImport("user32.dll")] private static extern bool PostThreadMessageW(uint thread, int what, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr window, int what, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern bool SendNotifyMessageW(IntPtr window, int what, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern uint GetMessagePos();
    [DllImport("user32.dll")] private static extern IntPtr SetTimer(IntPtr window, IntPtr id, uint ms, IntPtr proc);
    [DllImport("user32.dll")] private static extern IntPtr LoadCursorW(IntPtr instance, IntPtr name);
    [DllImport("gdi32.dll")] private static extern IntPtr GetStockObject(int which);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint which);
    [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr SetParent(IntPtr window, IntPtr parent);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetFocus();
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr window);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint attach, uint to, bool attached);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(Microsoft.Win32.SafeHandles.SafeWaitHandle what, int ms);
}

/// <summary>All the frames there are.</summary>
internal static class PreviewFrames
{
    private static readonly List<PreviewFrame> All = new();

    public static void Add(PreviewFrame frame) { lock (All) All.Add(frame); }
    public static void Remove(PreviewFrame frame) { lock (All) All.Remove(frame); }

    /// <summary>Those made for a window of a thread's, also the ones that are out of it for good.</summary>
    private static List<PreviewFrame> Of(uint ours) { lock (All) return All.Where(frame => frame.Threads.Ours == ours).ToList(); }

    public static List<PreviewFrame> Mine() => Of(InputTie.GetCurrentThreadId());

    /// <summary>The frames in a window of a thread's that have one of that program right in them.</summary>
    public static List<PreviewFrame> Holding(uint program, uint ours) => Of(ours).FindAll(frame => !frame.Left && frame.Programs().Contains(program));

    public static PreviewFrame? Of(IntPtr window) { lock (All) return All.Find(frame => frame.Window == window); }
}
