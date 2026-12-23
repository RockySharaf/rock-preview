using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Anything.Preview.Interop;

/// <summary>
/// Windows ties the mouse and the keyboard of this thread to those of every program with a window in the frame: one line for
/// all their clicks and keys, one focus. That gives a previewer the keyboard inside our window. But when its program hangs,
/// our clicks wait behind the ones it doesn't take, and taking the focus from it waits for its answer. So the tie is cut while
/// it loads a file, for as long as it goes on with it afterwards, and while it hangs. Then it is made again. Its window stays
/// where it is.
/// </summary>
internal sealed class InputTie : IMessageFilter, IDisposable
{
    private const int ClickPatienceMs = 250, HeldTimes = 10, WellMs = 300, LoadingMs = 15, ApartMs = 100, GoneMs = 1000;

    /// <summary>What was tied and is not now. All panes share it, as Windows ties threads, not windows.</summary>
    private static readonly Dictionary<(uint Thread, uint With), Untying> Untied = new();

    private sealed class Untying
    {
        public readonly List<(IntPtr Window, IntPtr Owner)> Freed = new(); // the windows whose owner was taken away
        public readonly HashSet<InputTie> By = new();                      // the panes that keep it so
    }

    private readonly IntPtr _frame, _host;            // the window with the program's in it, and ours around it
    private readonly int _everyMs;
    private readonly uint _patienceMs;
    private readonly uint _ours = GetCurrentThreadId();
    private readonly System.Threading.Timer _ask;
    private readonly Timer _keep = new() { Interval = LoadingMs };
    private readonly object _gate = new();
    private readonly HashSet<(uint Thread, uint With)> _cut = new(); // what this one cut
    private readonly HashSet<uint> _answered = new(); // those that have answered before (used by Ask only)
    private long _silentSince;                        // 0: every program in the frame answers
    private long _noticed;                            // when one last failed to answer something else than Ask
    private long _well;                               // since when they all do again
    private int _wellMs = WellMs;                     // for how long they have to before they are tied again
    private IntPtr _focus;                            // the window that had the focus when its tie was cut
    private long _clicked;                            // when one of the programs last took a click while its tie was cut
    private bool _beside;                             // since it was cut, a window of ours has taken one
    private long _empty;                              // since when there is no window in the frame any more
    private bool _held, _ended, _had;
    private int _heldTimes;
    private volatile bool _loading;                   // a program is loading a file for the frame: whatever it ties is cut
    private volatile bool _settling;                  // it is done, and may go on with it: that is cut still
    private volatile bool _apart;                     // one is to stay cut for now, although it may be well (see TakesFocus)
    private IntPtr _users;                            // the window that has the focus, for as long as one of these is so

    /// <summary>
    /// Made, used and disposed of on the frame's thread. Asks the programs every so often, and gives them so long to answer; with
    /// <paramref name="loading"/> not before the file has <see cref="Loaded"/>.
    /// </summary>
    public InputTie(IntPtr frame, int everyMs, int patienceMs, bool loading = false)
    {
        _frame = frame;
        _host = GetParent(frame);
        _everyMs = everyMs;
        _patienceMs = (uint)patienceMs;
        _loading = loading;
        _users = GetFocus();
        Application.AddMessageFilter(this);
        _keep.Tick += (_, _) => Keep();
        _keep.Enabled = loading;
        _ask = new System.Threading.Timer(_ => Ask());
        _ask.Change(loading ? LoadingMs : everyMs, System.Threading.Timeout.Infinite); // not before the field is set
    }

    /// <summary>For how long a program in the frame hasn't answered; 0 when all do.</summary>
    public long SilentMs
    {
        get { lock (_gate) return _silentSince == 0 ? 0 : Math.Max(1, Environment.TickCount64 - _silentSince); }
    }

    /// <summary>One of them leaves things unanswered, and isn't just busy for a moment with the file it has loaded.</summary>
    public bool Hangs => SilentMs is var ms && ms > 0 && (!_settling || ms >= _patienceMs);

    /// <summary>There was a window in the frame and there is none any more: its program ended.</summary>
    public bool Gone => _empty != 0 && Environment.TickCount64 - _empty >= GoneMs;

    /// <summary>Something looks wrong, or is about to be put right: worth another <see cref="Look"/> soon.</summary>
    public bool Suspicious { get; private set; }

    /// <summary>
    /// Cuts what a program that loads a file has tied since. It does so with each window it puts into the frame, and Windows
    /// tells nobody: so this is to be called over and over. On any thread, as ours may be the one that waits already.
    /// </summary>
    public void Part()
    {
        lock (_gate)
        {
            if (_ended) return;
            if (!_loading) lock (Untied) _cut.RemoveWhere(tie => !Untied.ContainsKey(tie)); // another pane has tied them again
            foreach (IntPtr window in Inside(_frame, _ours))
            {
                _had = true;
                var tie = (ThreadOf(window), _ours);
                if ((_loading || _settling || _apart && _cut.Contains(tie)) && Cut(tie.Item1, _ours, this)) _cut.Add(tie);
            }
        }
    }

    /// <summary>
    /// Where the focus is, it stays, whatever a program does with it as it makes its windows: before its tie was cut it may have
    /// taken it, to one in the frame or to one of its own that nobody sees (as Excel does).
    /// </summary>
    private void Keep()
    {
        Part();
        if (GetFocus() is var now && now != 0) { _users = now; return; }
        HashSet<uint> programs;
        lock (_gate) programs = _cut.Select(tie => tie.Thread).ToHashSet();
        if (_users == 0 || programs.Count == 0) return;
        IntPtr root = GetAncestor(_users, GA_ROOT), front = GetForegroundWindow();
        if (GetActiveWindow() == 0)
        {
            if (front == 0) return; // the user is on the way from one window to another
            if (IsWindowVisible(front) || !programs.Contains(ThreadOf(front)) || !SetForegroundWindow(root)) { _users = 0; return; } // or was
        }
        IntPtr to = _users;
        while (to != 0 && ThreadOf(to) != _ours && programs.Contains(ThreadOf(to))) to = GetAncestor(to, GA_PARENT);
        if (to != _users) to = GetAncestor(to, GA_PARENT); // the frame it is in is nothing to have the focus
        if (IsWindowVisible(to) && IsWindowEnabled(to) && !IsIconic(root)) SetFocus(to);
        else _users = 0;
    }

    /// <summary>The programs with a window in the frame, and those that had one when it was cut.</summary>
    public List<uint> Programs()
    {
        lock (_gate) return Inside(_frame, _ours).ConvertAll(ThreadOf).Union(_cut.Where(tie => tie.With == _ours).Select(tie => tie.Thread)).ToList();
    }

    /// <summary>Whether every program with a window right in the frame answers within that time. On any thread.</summary>
    public bool Answer(uint withinMs) => Inside(_frame, _ours).TrueForAll(window => GetParent(window) != _frame || Answers(window, withinMs));

    /// <summary>
    /// The programs say they are done with the file. Many go on with it all the same: with the rest of its pages, or with all of
    /// it. So they are tied only when they have answered at once for <paramref name="settleMs"/>, or when one takes a click; but
    /// see <see cref="TakesFocus"/>.
    /// </summary>
    public void Loaded(bool answer, int settleMs)
    {
        Keep();
        lock (_gate)
        {
            (_loading, _settling, _wellMs, _well) = (false, true, settleMs, Environment.TickCount64);
            var programs = Inside(_frame, _ours).ConvertAll(ThreadOf);
            lock (Untied) _cut.UnionWith(Untied.Keys.Where(tie => programs.Contains(tie.Thread))); // from a hang before, too
            if (!answer) _silentSince = _noticed = _well;
            _ask.Change(10, System.Threading.Timeout.Infinite);
        }
        Look();
    }

    /// <summary>
    /// The file isn't wanted any more: from now on it is as while one loads, whatever the programs still do in the frame. If one
    /// of them has the keyboard, the window around the frame gets it.
    /// </summary>
    public void Leave()
    {
        lock (_gate)
        {
            if (_ended) return;
            (_loading, _settling, _apart, _focus) = (true, false, false, 0);
            _users = GetFocus() is var now && now != 0 && IsChild(_frame, now) ? _host : now;
            _ask.Change(LoadingMs, System.Threading.Timeout.Infinite);
        }
        Part();
        if (_users != 0 && GetFocus() == 0) SetFocus(_users);
        (_keep.Interval, _keep.Enabled) = (LoadingMs, true);
    }

    /// <summary>What is cut now stays so until it is tied again: also when the program goes on making windows.</summary>
    private void KeepApart(bool now)
    {
        _apart = (now || _apart) && _cut.Count > 0;
        bool keep = _settling || _apart;
        if (keep && !_keep.Enabled) _users = GetFocus();
        _keep.Interval = _settling ? LoadingMs : ApartMs;
        _keep.Enabled = keep;
    }

    /// <summary>
    /// Tied, a program with a focus of its own would take ours away. So it is left alone until a click in its window shows that
    /// the keyboard is wanted there; unless that is where it was, in a pane, and nobody has taken it since.
    /// </summary>
    private bool TakesFocus(uint program)
    {
        IntPtr its = FocusOf(program), now = GetFocus();
        return its != 0 && (ThreadOf(GetAncestor(its, GA_ROOT)) != _ours || now != 0 && now != _host);
    }

    private static IntPtr FocusOf(uint thread)
    {
        var its = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        return GetGUIThreadInfo(thread, ref its) ? its.Focus : 0;
    }

    /// <summary>Asks the programs whether they still answer. On a thread of its own, as ours may be the one that waits for them.</summary>
    private void Ask()
    {
        if (_loading || _settling) Part();
        if (_loading)
        {
            lock (_gate)
                if (!_ended && _loading && IsWindow(_frame)) _ask.Change(LoadingMs, System.Threading.Timeout.Infinite);
            return;
        }
        long asked = Environment.TickCount64;
        bool silent = false;
        foreach (IntPtr window in Inside(_frame, _ours))
        {
            uint thread = ThreadOf(window);
            // Deeper in there may be the window of a thread that never answers anyone, and nothing is wrong.
            bool counts = GetParent(window) == _frame || _answered.Contains(thread);
            if (Answers(window, counts && !_settling ? _patienceMs : 50, evenIfHung: true)) { _answered.Add(thread); continue; }
            if (!counts || !IsWindow(window)) continue;
            silent = true;
            lock (_gate)
            {
                if (_ended) return;
                if (_silentSince == 0) _silentSince = asked; // first, or a Look in between would tie them again
                Cut(thread);
            }
        }
        lock (_gate)
        {
            if (_ended) return;
            if (silent) _held = false; // its answers tell when it is well again
            else if (_silentSince != 0 && asked > _noticed) (_silentSince, _well) = (0, Environment.TickCount64);
            // One that is busy again and again answers only what is there when it looks up for a moment, so something always is.
            _ask.Change(_silentSince != 0 || _settling ? 10 : _everyMs, System.Threading.Timeout.Infinite);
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
        if (!_had || inside.Count > 0) _empty = 0;
        else if (_empty == 0) _empty = Environment.TickCount64;
        // A program can hang and still answer (one in .NET that waits for something). Then the clicks tell: a timer comes after
        // every one there is for this thread, so if some are waiting still, another program is first in line and doesn't move.
        _heldTimes = GetQueueStatus(QS_KEY | QS_MOUSE) >> 16 != 0 ? _heldTimes + 1 : 0;
        bool mended = false;
        lock (_gate)
        {
            lock (Untied) _cut.RemoveWhere(tie => !Untied.ContainsKey(tie)); // another pane has tied them again
            if (_cut.Count == 0) (_held, _beside) = (false, false);
            if (_heldTimes >= HeldTimes)
            {
                _heldTimes = 0;
                _held = true;
                foreach (IntPtr window in inside) Cut(ThreadOf(window));
            }
            else if (!_held)
            {
                Adopt(inside);
                if (_silentSince != 0 && JustClicked && inside.TrueForAll(window => Answers(window, 50))) _silentSince = 0;
                // One that has only just come round may be about to take a click from before (see Takes).
                mended = _silentSince == 0 && (JustClicked || Environment.TickCount64 - _well >= _wellMs);
                if (mended)
                {
                    (_settling, _wellMs) = (false, WellMs);
                    Mend();
                }
            }
            // With the focus nowhere, Windows would tell that program, not us, when the user goes to another window.
            if (_cut.Count > 0 && _focus != 0 && GetFocus() == 0) SetFocus(_host);
            Suspicious = _heldTimes > 0 || _settling || _cut.Count > 0 && _silentSince == 0 && !_held && (!mended || JustClicked);
            KeepApart(mended);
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
    /// If it was busy, the click may be an old one, and the user has clicked elsewhere since: then that is where the keyboard stays.
    /// </summary>
    public bool Takes(bool click)
    {
        lock (_gate)
        {
            if (_cut.Count == 0) // another pane may have cut it, and waits for this in its own window
                lock (Untied)
                    if (Untied.Count > 0 && Inside(_frame, _ours).ConvertAll(ThreadOf) is var programs)
                        _cut.UnionWith(Untied.Keys.Where(tie => programs.Contains(tie.Thread)));
            if (_cut.Count == 0) return false;
            _held = false;
            if (click && (!_beside || UnderTheMouse() != 0)) _clicked = Environment.TickCount64;
            return click || !_apart;
        }
    }

    /// <summary>The window in the frame that the mouse is over; 0 when it is elsewhere.</summary>
    private IntPtr UnderTheMouse() => GetCursorPos(out var at) && WindowFromPoint(at) is var there && IsChild(_frame, there) ? there : 0;

    private bool JustClicked => Environment.TickCount64 - _clicked < 1000;

    /// <summary>A click outside of the program that has the focus takes it away, and so does our hotkey: that would wait for it.</summary>
    public bool PreFilterMessage(ref Message m)
    {
        if (_keep.Enabled && m.Msg is WM_KEYDOWN or WM_SYSKEYDOWN or WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN or WM_XBUTTONDOWN or WM_HOTKEY) Keep();
        _beside |= m.Msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN or WM_XBUTTONDOWN;
        if (m.Msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN or WM_XBUTTONDOWN or WM_HOTKEY &&
            ThreadOf(GetFocus()) is var program && program != 0 && program != _ours && Inside(_frame, _ours).Exists(window => ThreadOf(window) == program) &&
            !Answers(GetFocus(), ClickPatienceMs))
        {
            Unanswered(ClickPatienceMs);
            lock (_gate) Cut(program);
        }
        return false;
    }

    private void Cut(uint thread)
    {
        if (thread == 0) return;
        if (FocusOf(_ours) is var now && IsChild(_frame, now)) _focus = now;
        // One with a window inside a third program's is tied to that one, and through it to us.
        var tied = new HashSet<uint> { _ours };
        EnumChildWindows(_frame, (window, _) =>
        {
            if (ThreadOf(window) == thread && ThreadOf(GetAncestor(window, GA_PARENT)) is var around && around != thread) tied.Add(around);
            return true;
        }, 0);
        foreach (uint with in tied)
            if (Cut(thread, with, this)) _cut.Add((thread, with));
    }

    /// <summary>A pane that has gone may have left something cut that has a window in this one as well.</summary>
    private void Adopt(List<IntPtr> inside)
    {
        foreach (IntPtr window in inside)
        {
            uint thread = ThreadOf(window);
            List<(uint, uint)> left;
            lock (Untied) left = Untied.Where(tie => tie.Key.Thread == thread && tie.Value.By.Count == 0).Select(tie => tie.Key).Except(_cut).ToList();
            if (left.Count == 0 || !Answers(window, 50)) continue;
            _cut.UnionWith(left);
            _well = Environment.TickCount64;
        }
    }

    private void Mend()
    {
        if (_cut.Count == 0 || _silentSince != 0) return;
        // A click gives the keyboard to the window under the mouse, or to the one its program has chosen since.
        IntPtr wants = JustClicked ? UnderTheMouse() : 0;
        if (wants != 0)
            foreach (var (thread, _) in _cut)
                if (FocusOf(thread) is var its && IsChild(_frame, its)) wants = its;
        var alone = JustClicked ? new() : _cut.Where(tie => tie.With == _ours && TakesFocus(tie.Thread)).ToHashSet();
        if (alone.Count > 0) _focus = 0; // the user has moved on
        _cut.RemoveWhere(tie => !alone.Contains(tie) && Again(tie));
        if (wants == 0 || _cut.Count > 0) return;
        SetFocus(wants);
        _focus = 0;
    }

    /// <summary>
    /// Cuts all ties between two threads, and takes from the one's windows that the other's own them: its tooltips, and the
    /// hidden one for its keyboard input, which Windows gives to the window that has the focus in it. Whenever a window comes
    /// to the front, Windows asks all it owns first. False: they had nothing to do with each other.
    /// </summary>
    internal static bool Cut(uint thread, uint with, InputTie? by = null)
    {
        lock (Untied)
        {
            bool tied = Untied.TryGetValue((thread, with), out var untied) | Detach(thread, with);
            untied ??= new();
            EnumThreadWindows(thread, (window, _) =>
            {
                IntPtr owner = GetWindow(window, GW_OWNER);
                if (owner == 0 || ThreadOf(owner) != with) return true;
                SetWindowLongPtrW(window, GWLP_HWNDPARENT, 0);
                if (!IsForInput(window)) untied.Freed.Add((window, owner));
                return tied = true;
            }, 0);
            if (!tied) return false;
            if (by != null) untied.By.Add(by);
            Untied[(thread, with)] = untied;
            return true;
        }
    }

    /// <summary>
    /// Ties two threads as Windows does itself: once for each window of the one's in or owned by one of the other's. It ends
    /// one with each of them that goes. So with fewer the keyboard would be lost, and what is left over would outlive them.
    /// </summary>
    private static void Tie(uint thread, uint with)
    {
        lock (Untied)
        {
            Detach(thread, with); // those of windows that are new since
            int ties = 0;
            if (Untied.Remove((thread, with), out var untied))
                foreach (var (window, owner) in untied.Freed)
                {
                    if (ThreadOf(window) != thread || GetWindow(window, GW_OWNER) != 0) continue;
                    SetWindowLongPtrW(window, GWLP_HWNDPARENT, owner);
                    if (GetWindow(window, GW_OWNER) != 0) ties--; // that has made one
                }
            for (ties += Between(thread, with, PreviewFrames.Mine()); ties > 0; ties--) AttachThreadInput(thread, with, true);
        }
    }

    /// <summary>
    /// Ties again what was cut. False: the program loads a file for another pane, or goes on with it, and that one does it
    /// afterwards. (It is well enough if it takes a click.)
    /// </summary>
    private bool Again((uint Thread, uint With) tie)
    {
        lock (Untied)
        {
            if (!Untied.TryGetValue(tie, out var untied)) return true;
            if (untied.By.Any(by => by._loading || by._settling && !JustClicked)) return false;
            foreach (var by in untied.By) by._settling = false;
            Tie(tie.Thread, tie.With);
            return true;
        }
    }

    /// <summary>
    /// To be called for a program that had a window in a frame which is gone: what is left over of its ties when it has none in
    /// ours any more. (Windows ends one with each window its program destroys, but not with one that goes with our frame.)
    /// </summary>
    internal static void End(uint thread, uint with)
    {
        if (Between(thread, with, PreviewFrames.Mine(left: false)) > 0) return;
        lock (Untied)
        {
            Detach(thread, with);
            if (Between(thread, with, PreviewFrames.Mine(left: true)) == 0) Untied.Remove((thread, with));
            else Untied.TryAdd((thread, with), new()); // for the next file
        }
    }

    private static bool Detach(uint thread, uint with)
    {
        int ties = 0;
        while (ties < 1000 && AttachThreadInput(thread, with, false)) ties++;
        return ties > 0;
    }

    /// <summary>How many windows of a thread are in or owned by one of another's. Those in frames that are out of sight have to be named.</summary>
    private static int Between(uint thread, uint with, List<IntPtr> frames)
    {
        var found = new HashSet<IntPtr>();
        EachWindow each = (window, _) =>
        {
            // For a window that is in no other one, this is its owner.
            if (ThreadOf(window) == thread && ThreadOf(GetWindowLongPtrW(window, GWLP_HWNDPARENT)) == with && !IsForInput(window)) found.Add(window);
            return true;
        };
        EachWindow within = (window, _) => EnumChildWindows(window, each, 0) || true;
        EnumThreadWindows(thread, each, 0);
        // Another program's window may be anywhere: Windows' preview host shows files in File Explorer as well.
        if (with == GetCurrentThreadId()) EnumThreadWindows(with, within, 0);
        else EnumWindows(within, 0);
        foreach (IntPtr frame in frames) EnumChildWindows(frame, each, 0);
        return found.Count;
    }

    /// <summary>The hidden window for a thread's keyboard input. Windows changes its owner with the focus, and makes no tie for it.</summary>
    private static bool IsForInput(IntPtr window)
    {
        var name = new char[8];
        return GetClassNameW(window, name, name.Length) == 3 && name.AsSpan(0, 3).SequenceEqual("IME");
    }

    internal static uint ThreadOf(IntPtr window) => GetWindowThreadProcessId(window, 0);

    /// <summary>One window, the outermost, for each thread of another program with any in the frame: a handler's program may
    /// show another one's window in its own, as Windows' preview host does with Office's.</summary>
    internal static List<IntPtr> Inside(IntPtr frame, uint ours)
    {
        var windows = new List<IntPtr>();
        var threads = new HashSet<uint> { ours };
        if (frame != 0)
            EnumChildWindows(frame, (window, _) =>
            {
                if (threads.Add(ThreadOf(window))) windows.Add(window);
                return true;
            }, 0);
        return windows;
    }

    /// <summary>Whether a window's program answers. One that Windows calls hung (it took nothing for 5 seconds) gets no time, unless told otherwise.</summary>
    internal static bool Answers(IntPtr window, uint withinMs, bool evenIfHung = false) =>
        SendMessageTimeoutW(window, 0, 0, 0, evenIfHung ? 0 : SMTO_ABORTIFHUNG, withinMs, out _) != 0;

    public void Dispose()
    {
        lock (_gate)
        {
            _ended = true;
            lock (Untied)
                foreach (var untied in Untied.Values) untied.By.Remove(this);
        }
        _ask.Dispose();
        _keep.Dispose();
        Application.RemoveMessageFilter(this);
    }

    private const int WM_KEYDOWN = 0x100, WM_SYSKEYDOWN = 0x104, WM_LBUTTONDOWN = 0x201, WM_RBUTTONDOWN = 0x204, WM_MBUTTONDOWN = 0x207, WM_XBUTTONDOWN = 0x20B, WM_HOTKEY = 0x312;
    private const uint SMTO_ABORTIFHUNG = 2, QS_KEY = 1, QS_MOUSE = 6, GW_OWNER = 4, GA_PARENT = 1, GA_ROOT = 2;
    private const int GWLP_HWNDPARENT = -8;

    private delegate bool EachWindow(IntPtr window, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EachWindow each, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumThreadWindows(uint thread, EachWindow each, IntPtr data);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint which);
    [DllImport("user32.dll")] private static extern IntPtr GetWindowLongPtrW(IntPtr window, int what);
    [DllImport("user32.dll")] private static extern IntPtr SetWindowLongPtrW(IntPtr window, int what, IntPtr value);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr window, EachWindow each, IntPtr data);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, IntPtr process);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint attach, uint to, bool attached);
    [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeoutW(IntPtr window, uint message, IntPtr w, IntPtr l, uint flags, uint ms, out IntPtr result);
    [DllImport("user32.dll")] private static extern uint GetQueueStatus(uint which);
    [DllImport("user32.dll")] private static extern IntPtr GetFocus();
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetActiveWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint which);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(IntPtr window, [Out] char[] name, int room);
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

/// <summary>Our windows that previewers put theirs into, and the threads that made them (only those can destroy them).</summary>
internal static class PreviewFrames
{
    private static readonly Dictionary<IntPtr, (uint Thread, bool Left)> All = new();

    public static void Add(IntPtr frame) { lock (All) All[frame] = (InputTie.GetCurrentThreadId(), false); }

    /// <summary>The program with a window in it hangs, and nothing of ours shows it any more.</summary>
    public static void Leave(IntPtr frame) { lock (All) All[frame] = (InputTie.GetCurrentThreadId(), true); }

    public static void Remove(IntPtr frame) { lock (All) All.Remove(frame); }

    /// <summary>This thread's frames: those in use, those left behind, or all.</summary>
    public static List<IntPtr> Mine(bool? left = null)
    {
        uint ours = InputTie.GetCurrentThreadId();
        lock (All) return All.Where(frame => frame.Value.Thread == ours && (left ?? frame.Value.Left) == frame.Value.Left).Select(frame => frame.Key).ToList();
    }
}
