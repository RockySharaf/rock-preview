using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Anything.Preview.Interop;

/// <summary>
/// Windows ties the mouse and the keyboard of this thread to those of every program with a window in the frame: one line for
/// all their clicks and keys, one focus. That gives a previewer the keyboard inside our window. But when its program hangs,
/// our clicks wait behind the ones it doesn't take, and taking the focus from it waits for its answer. So the tie is cut while
/// it hangs, and made again afterwards. Its window stays where it is.
/// </summary>
internal sealed class InputTie : IMessageFilter, IDisposable
{
    private const int ClickPatienceMs = 250, HeldTimes = 10;

    private readonly IntPtr _frame, _host;            // the window with the program's in it, and ours around it
    private readonly int _everyMs;
    private readonly uint _patienceMs;
    private readonly uint _ours = GetCurrentThreadId();
    private readonly System.Threading.Timer _ask;
    private readonly object _gate = new();
    private readonly HashSet<uint> _cut = new();      // the threads no longer tied to this one
    private readonly HashSet<uint> _answered = new(); // those that have answered before (used by Ask only)
    private long _silentSince;                        // 0: every program in the frame answers
    private long _noticed;                            // when one last failed to answer something else than Ask
    private readonly List<(IntPtr Window, IntPtr Owner)> _freed = new();
    private IntPtr _focus;                            // the window that had the focus when its tie was cut
    private long _clicked;                            // when one of the programs last took a click while its tie was cut
    private bool _held, _ended, _had;
    private int _heldTimes, _emptyTimes;

    /// <summary>Made, used and disposed of on the frame's thread. Asks the programs every so often, and gives them so long to answer.</summary>
    public InputTie(IntPtr frame, int everyMs, int patienceMs)
    {
        _frame = frame;
        _host = GetParent(frame);
        _everyMs = everyMs;
        _patienceMs = (uint)patienceMs;
        Application.AddMessageFilter(this);
        _ask = new System.Threading.Timer(_ => Ask());
        _ask.Change(everyMs, System.Threading.Timeout.Infinite); // not before the field is set
    }

    /// <summary>For how long a program in the frame hasn't answered; 0 when all do.</summary>
    public long SilentMs
    {
        get { lock (_gate) return _silentSince == 0 ? 0 : Math.Max(1, Environment.TickCount64 - _silentSince); }
    }

    /// <summary>There was a window in the frame and there is none any more: its program ended.</summary>
    public bool Gone => _emptyTimes >= 2;

    /// <summary>Something looks wrong: worth another <see cref="Look"/> soon.</summary>
    public bool Suspicious => _heldTimes > 0;

    /// <summary>Asks the programs whether they still answer. On a thread of its own, as ours may be the one that waits for them.</summary>
    private void Ask()
    {
        long asked = Environment.TickCount64;
        bool silent = false;
        foreach (IntPtr window in Inside(_frame, _ours))
        {
            uint thread = GetWindowThreadProcessId(window, 0);
            if (Answers(window, _patienceMs)) { _answered.Add(thread); continue; }
            // Deeper in there may be the window of a thread that never answers anyone, and nothing is wrong.
            if (GetParent(window) != _frame && !_answered.Contains(thread) || !IsWindow(window)) continue;
            silent = true;
            lock (_gate) if (!_ended) Cut(window);
        }
        lock (_gate)
        {
            if (_ended) return;
            if (silent)
            {
                if (_silentSince == 0) _silentSince = asked;
                _held = false; // its answers tell when it is well again
            }
            else if (asked > _noticed) _silentSince = 0;
            _ask.Change(_everyMs, System.Threading.Timeout.Infinite);
        }
    }

    /// <summary>One of the programs left something unanswered for that long.</summary>
    public void Unanswered(int ms)
    {
        lock (_gate)
        {
            _noticed = Environment.TickCount64;
            if (_silentSince == 0) _silentSince = _noticed - ms;
        }
    }

    /// <summary>To be called by a timer of the frame's thread, every second and ten times a second while <see cref="Suspicious"/>.</summary>
    public void Look()
    {
        var inside = Inside(_frame, _ours);
        _had |= inside.Count > 0;
        _emptyTimes = _had && inside.Count == 0 ? _emptyTimes + 1 : 0;
        // A program can hang and still answer (one in .NET that waits for something). Then the clicks tell: a timer comes after
        // every one there is for this thread, so if some are waiting still, another program is first in line and doesn't move.
        _heldTimes = GetQueueStatus(QS_KEY | QS_MOUSE) >> 16 != 0 ? _heldTimes + 1 : 0;
        lock (_gate)
        {
            if (_heldTimes >= HeldTimes)
            {
                _heldTimes = 0;
                _held = true;
                foreach (IntPtr window in inside) Cut(window);
            }
            else if (!_held)
            {
                if (_silentSince != 0 && JustClicked && inside.TrueForAll(window => Answers(window, 50))) _silentSince = 0;
                Mend();
            }
            // With the focus nowhere, Windows would tell that program, not us, when the user goes to another window.
            if (_cut.Count > 0 && _focus != 0 && GetFocus() == 0) SetFocus(_host);
        }
    }

    /// <summary>The program answers again and its window is where it was: it gets the focus back, unless the user has moved on.</summary>
    public void Refocus()
    {
        lock (_gate)
        {
            if (_focus == 0 || _cut.Count > 0) return;
            if (GetFocus() is var now && (now == 0 || now == _host)) SetFocus(_focus);
            _focus = 0;
        }
    }

    /// <summary>
    /// One of the programs takes what the mouse does in its window, so it is well. True: the next <see cref="Look"/> is to come
    /// soon, and ties it again. (Tied in the middle of the click, no window at all would be in front, and no key arrive anywhere.)
    /// </summary>
    public bool Takes(bool click)
    {
        lock (_gate)
        {
            if (_cut.Count == 0) return false;
            _held = false;
            if (click) _clicked = Environment.TickCount64;
            return true;
        }
    }

    private bool JustClicked => Environment.TickCount64 - _clicked < 1000;

    /// <summary>A click outside of the program that has the focus takes it away, which would wait for that program.</summary>
    public bool PreFilterMessage(ref Message m)
    {
        if (m.Msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN or WM_XBUTTONDOWN &&
            GetFocus() is var focus && focus != 0 && GetWindowThreadProcessId(focus, 0) != _ours && !Answers(focus, ClickPatienceMs))
        {
            Unanswered(ClickPatienceMs);
            lock (_gate) Cut(focus);
        }
        return false;
    }

    private void Cut(IntPtr window)
    {
        uint thread = GetWindowThreadProcessId(window, 0);
        if (thread == 0) return;
        var now = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        if (GetGUIThreadInfo(_ours, ref now) && now.Focus != 0 && GetWindowThreadProcessId(now.Focus, 0) == thread) _focus = now.Focus;
        _cut.Add(thread);
        _freed.AddRange(Cut(thread, _ours));
    }

    private void Mend()
    {
        if (_cut.Count == 0 || _silentSince != 0) return;
        // A click gives the keyboard to the window under the mouse, or to the one its program has chosen since.
        IntPtr wants = JustClicked && GetCursorPos(out var at) && WindowFromPoint(at) is var there && IsChild(_frame, there) ? there : 0;
        if (wants != 0)
            foreach (uint thread in _cut)
            {
                var its = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
                if (GetGUIThreadInfo(thread, ref its) && its.Focus != 0) wants = its.Focus;
            }
        foreach (uint thread in _cut) AttachThreadInput(thread, _ours, true);
        _cut.Clear();
        foreach (var (window, owner) in _freed)
            if (GetWindow(window, GW_OWNER) == 0) SetWindowLongPtrW(window, GWLP_HWNDPARENT, owner);
        _freed.Clear();
        if (wants == 0) return;
        SetFocus(wants);
        _focus = 0;
    }

    /// <summary>
    /// Cuts the tie (each window in the frame may have made one of its own), and takes from the thread's other windows that
    /// ours owns them: its tooltips, and the hidden one for its keyboard input, which Windows gives to the window that has the
    /// focus in it. Whenever a window comes to the front, Windows asks all it owns first. Returns those windows.
    /// </summary>
    internal static List<(IntPtr Window, IntPtr Owner)> Cut(uint thread, uint ours)
    {
        for (int i = 0; i < 100 && AttachThreadInput(thread, ours, false); i++) { }
        var freed = new List<(IntPtr, IntPtr)>();
        EnumThreadWindows(thread, (window, _) =>
        {
            IntPtr owner = GetWindow(window, GW_OWNER);
            if (owner == 0 || GetWindowThreadProcessId(owner, 0) != ours) return true;
            SetWindowLongPtrW(window, GWLP_HWNDPARENT, 0);
            freed.Add((window, owner));
            return true;
        }, 0);
        return freed;
    }

    /// <summary>One window, the outermost, for each thread of another program with any in the frame: a handler's program may
    /// show another one's window in its own, as Windows' preview host does with Office's.</summary>
    internal static List<IntPtr> Inside(IntPtr frame, uint ours)
    {
        var windows = new List<IntPtr>();
        var threads = new HashSet<uint> { ours };
        if (frame != 0)
            EnumChildWindows(frame, (window, _) =>
            {
                if (threads.Add(GetWindowThreadProcessId(window, 0))) windows.Add(window);
                return true;
            }, 0);
        return windows;
    }

    internal static bool Answers(IntPtr window, uint withinMs) => SendMessageTimeoutW(window, 0, 0, 0, SMTO_ABORTIFHUNG, withinMs, out _) != 0;

    public void Dispose()
    {
        lock (_gate) _ended = true;
        _ask.Dispose();
        Application.RemoveMessageFilter(this);
    }

    private const int WM_LBUTTONDOWN = 0x201, WM_RBUTTONDOWN = 0x204, WM_MBUTTONDOWN = 0x207, WM_XBUTTONDOWN = 0x20B;
    private const uint SMTO_ABORTIFHUNG = 2, QS_KEY = 1, QS_MOUSE = 6, GW_OWNER = 4;
    private const int GWLP_HWNDPARENT = -8;

    private delegate bool EachWindow(IntPtr window, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumThreadWindows(uint thread, EachWindow each, IntPtr data);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint which);
    [DllImport("user32.dll")] private static extern IntPtr SetWindowLongPtrW(IntPtr window, int what, IntPtr value);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr window, EachWindow each, IntPtr data);
    [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(IntPtr window, IntPtr process);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint attach, uint to, bool attached);
    [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeoutW(IntPtr window, uint message, IntPtr w, IntPtr l, uint flags, uint ms, out IntPtr result);
    [DllImport("user32.dll")] private static extern uint GetQueueStatus(uint which);
    [DllImport("user32.dll")] private static extern IntPtr GetFocus();
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsChild(IntPtr parent, IntPtr window);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT at);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT at);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo { public int Size, Flags; public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret; public RECT CaretRect; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [DllImport("kernel32.dll")] internal static extern uint GetCurrentThreadId();
}
