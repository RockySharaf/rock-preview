using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Anything.Preview.Interop;

/// <summary>
/// Windows ties the mouse and the keyboard of every program with a window in a frame to those of the frame's thread, and
/// that thread's can be tied to ours: one line for all their clicks and keys, one focus. That gives a previewer the keyboard
/// inside our window. But when its program hangs, our clicks wait behind the ones it doesn't take, and taking the focus from
/// it waits for its answer. So the tie is made only when the user comes to the preview with the mouse, once the file is loaded
/// and the program is done with it; and it is cut when they go on elsewhere, and while that hangs. Its window stays where it is.
/// </summary>
internal sealed class InputTie : IDisposable
{
    private const int ClickPatienceMs = 250, WellMs = 300, LoadingMs = 15, ApartMs = 100, GoneMs = 1000, NowhereMs = 1000, ClickMs = 30;

    /// <summary>What is not tied for now, with the panes that keep it so. All of them share it, as Windows ties threads, not windows.</summary>
    internal static readonly Dictionary<(uint Thread, uint With), HashSet<InputTie>> Untied = new();

    /// <summary>The windows whose owner was taken away, with that one (see <see cref="Own"/>). Under the same lock.</summary>
    private static readonly Dictionary<IntPtr, IntPtr> Freed = new();

    private static bool _seen;                        // somebody sees this desktop: on one that nobody does, no window is ever in front
    [ThreadStatic] private static uint _lostTo;       // the thread that has taken the keyboard from our windows; 0 while one of them has it
    [ThreadStatic] private static long _pressed;      // when the user last clicked into a program tied to ours: the keyboard may go there with that
    [ThreadStatic] private static long _asked;        // when we last asked which buttons were pressed (see Ours)

    private readonly IntPtr _frame, _host;            // the window with the program's in it, and ours around it
    private readonly PreviewFrame? _own;              // that frame
    private readonly int _everyMs;
    private readonly uint _patienceMs;
    private readonly uint _ours = GetCurrentThreadId();
    private readonly System.Threading.Timer _ask;
    private readonly Timer _keep = new() { Interval = LoadingMs };
    private readonly Timer _line = new() { Interval = ApartMs }; // while they are tied and the user is at the preview (see Line)
    private readonly object _gate = new();
    private readonly HashSet<(uint Thread, uint With)> _cut = new(); // what this one cut
    private readonly HashSet<uint> _others = new();   // threads that have windows only outside of the frame (see Others)
    private readonly HashSet<uint> _answered = new(); // those that have answered before (used by Ask only)
    private long _silentSince;                        // 0: every program in the frame answers
    private long _noticed;                            // when one last failed to answer something else than Ask
    private long _well;                               // since when they all do again
    private int _wellMs = WellMs;                     // for how long they have to before they are tied again
    private IntPtr _focus;                            // the window that had the focus when its tie was cut
    private long _clicked;                            // when one of the programs last took a click while its tie was cut,
    private IntPtr _clickedIn;                        // and in which window
    private bool _beside;                             // since it was cut, a window of ours has taken one
    private bool _touched;                            // since the file shows, the mouse has moved over it
    private POINT _mouse;                             // where that was last
    private long _empty;                              // since when there is no window in the frame any more
    private long _nowhere;                            // since when the keyboard is nowhere (see Nowhere),
    private bool _stranded;                           // and whether a click into a window in the frame is why
    private long _amid;                               // when one was last tied just as a click came in (see Mend)
    private bool _lent;                               // cut only for a click beside, or for our hotkey: nothing is wrong (see Before)
    private bool _busy;                               // then, with something that the click was waiting for (see Line)
    private long _at;                                 // when the user last was at the preview,
    private bool _waits;                              // something of ours waited when we last looked (see Line),
    private bool _its;                                // or what waits of the mouse is the program's (see Ours)
    private long _holds;                              // since when that has the mouse, though no button is pressed any more (see Holds),
    private bool _behind;                             // and whether a click of ours waits for it already
    private readonly Queue<Message> _typed = new();   // keys that wait until it lets go of the mouse (see PassesOn)
    private bool _held, _ended, _had;
    private volatile bool _loading;                   // a program is loading a file for the frame: whatever it ties is cut
    private volatile bool _settling;                  // it is done, and may go on with it: that is cut still
    private volatile bool _apart;                     // one is to stay cut for now, although it may be well (see Mend)
    private IntPtr _users;                            // the window that has the focus, for as long as one of these is so

    /// <summary>
    /// Made, used and disposed of on the thread of the window around the frame. Asks the programs every so often, and gives them
    /// so long to answer; with <paramref name="loading"/> not before the file has <see cref="Loaded"/>.
    /// </summary>
    public InputTie(IntPtr frame, int everyMs, int patienceMs, bool loading = false)
    {
        (_frame, _own, _host) = (frame, PreviewFrames.Of(frame), GetParent(frame));
        _everyMs = everyMs;
        _patienceMs = (uint)patienceMs;
        (_loading, _touched) = (loading, !loading);
        _users = GetFocus();
        InputWatch.Its.Add(this);
        _keep.Tick += (_, _) =>
        {
            Keep();
            if (_lent)
            {
                if (!Elsewhere() && (InTheMiddle() || StillHolds && Environment.TickCount64 - _holds < _patienceMs)) return;
                Look();
                Refocus();
            }
            else if (Comes()) Touch();
            else if (_apart && _users == 0) _keep.Interval = 10 * ApartMs; // the user is elsewhere; until the next Look, that is
        };
        _keep.Enabled = loading;
        _line.Tick += (_, _) => Line();
        _ask = new System.Threading.Timer(_ => Ask());
        _ask.Change(loading ? LoadingMs : everyMs, System.Threading.Timeout.Infinite); // not before the field is set
    }

    /// <summary>
    /// For what the window around the previews is told: that is the only one to hear which thread takes the keyboard from it. (A
    /// program that hangs says nothing of a click.)
    /// </summary>
    public static void Hear(in Message m)
    {
        if (m.Msg == WM_ACTIVATEAPP) _lostTo = m.WParam == 0 ? (uint)m.LParam : 0;
    }

    /// <summary>For how long a program in the frame hasn't answered; 0 when all do.</summary>
    public long SilentMs
    {
        get { lock (_gate) return _silentSince == 0 ? 0 : Math.Max(1, Environment.TickCount64 - _silentSince); }
    }

    /// <summary>One of them leaves things unanswered, and isn't just busy for a moment: with the file it has loaded, or with a click.</summary>
    public bool Hangs => SilentMs is var ms && ms >= (_settling ? _patienceMs : Math.Max(1, _patienceMs / 2));

    /// <summary>There was a window in the frame and there is none any more: its program ended.</summary>
    public bool Gone => _empty != 0 && Environment.TickCount64 - _empty >= GoneMs;

    /// <summary>Something looks wrong, or is about to be put right: worth another <see cref="Look"/> soon.</summary>
    public bool Suspicious { get; private set; }

    /// <summary>
    /// A program that loads a file is cut off from us, and so is whoever comes into the frame meanwhile. What it ties to us
    /// itself, with a window of its own that ours owns, is cut too, and Windows tells nobody of that: so this is to be called
    /// over and over. On any thread, as ours may be the one that waits already.
    /// </summary>
    public void Part()
    {
        lock (_gate)
        {
            if (_ended) return;
            if (!_loading) lock (Untied) _cut.RemoveWhere(tie => !Untied.ContainsKey(tie)); // another pane has tied them again
            bool anew = _loading || _settling;
            var inside = Inside(_frame, _ours);
            _had |= inside.Count > 0;
            foreach (uint thread in inside.ConvertAll(ThreadOf))
                if ((anew || _apart && _cut.Contains((thread, _ours))) && Cut(thread, _ours, anew ? this : null, atRest: !anew)) _cut.Add((thread, _ours));
            if (anew) Others(inside, atRest: false); // (at rest, once a second is enough: see Look)
        }
    }

    /// <summary>
    /// Other threads of the programs in the frame may have no window in there, only some that ours owns: a tooltip, say. The keyboard
    /// isn't for them, so they are never tied. (Those of any other program are no business of a preview: "Open with", for one.)
    /// </summary>
    private void Others(List<IntPtr> inside, bool atRest)
    {
        var programs = new HashSet<uint>();
        foreach (IntPtr window in inside)
            if (GetWindowThreadProcessId(window, out uint program) != 0) programs.Add(program);
        if (programs.Count > 0)
            EnumWindows((window, _) =>
            {
                if (GetWindow(window, GW_OWNER) is var owner && owner != 0 && ThreadOf(owner) == _ours &&
                    GetWindowThreadProcessId(window, out uint program) is var thread && programs.Contains(program)) _others.Add(thread);
                return true;
            }, 0);
        _others.ExceptWith(inside.ConvertAll(ThreadOf));
        _others.RemoveWhere(thread => PreviewFrames.Holding(thread, _ours).Count > 0);
        lock (Untied)
            foreach (uint thread in _others)
            {
                Own(thread, _ours, atRest ? IsWindowVisible : _ => false);
                Detach(thread, _ours);
            }
    }

    /// <summary>
    /// The same for the programs in another pane's frame: this file is about to be loaded by one of them. What it does with the
    /// keyboard after that is no more wanted over there than here, until the user comes back.
    /// </summary>
    public void PartFrom(InputTie other)
    {
        lock (_gate)
            if (!_ended)
                foreach (uint thread in Inside(other._frame, _ours).ConvertAll(ThreadOf))
                    if (Cut(thread, _ours, this)) _cut.Add((thread, _ours));
        lock (other._gate)
        {
            GetCursorPos(out other._mouse);
            other._touched = false;
        }
    }

    /// <summary>
    /// Where the focus is, it stays, whatever a program does with it as it makes its windows: with one that ours owns it was tied
    /// to us for a moment, and may have taken it. Only a question that locks our window gets it, and Windows gives it back after that.
    /// </summary>
    private void Keep()
    {
        Part();
        if (_loading) ComeBack(); // or Look sees to it
        IntPtr now = GetFocus(), front = GetForegroundWindow(), root = GetAncestor(now != 0 ? now : _users, GA_ROOT);
        if (root != 0 && !IsWindowEnabled(root))
        {
            // It hasn't if its program was cut off before it could be seen. What the user types would go to a window that is locked.
            if (front == root && Question(root) is var question && question != 0) SetForegroundWindow(question);
            return;
        }
        if (now != 0) { _users = now; return; }
        HashSet<uint> programs;
        lock (_gate) programs = _cut.Select(tie => tie.Thread).Union(_others).ToHashSet();
        if (_users == 0 || programs.Count == 0) return;
        if (GetActiveWindow() == 0)
        {
            if (front == 0) return; // the user is on the way from one window to another
            if (IsWindowVisible(front) || !programs.Contains(ThreadOf(front)) || !SetForegroundWindow(root)) { _users = 0; return; } // or was
        }
        IntPtr to = _users;
        while (to != 0 && ThreadOf(to) != _ours && programs.Contains(ThreadOf(to))) to = GetAncestor(to, GA_PARENT);
        if (PreviewFrames.Of(to) != null) to = GetAncestor(to, GA_PARENT);
        if (IsWindowVisible(to) && IsWindowEnabled(to) && !IsIconic(root)) SetFocus(to);
        else _users = 0;
    }

    /// <summary>Whether every program with a window right in the frame answers within that time. On any thread.</summary>
    public bool Answer(uint withinMs) => Inside(_frame, _ours).TrueForAll(window => GetParent(window) != _frame || Answers(window, withinMs));

    /// <summary>
    /// The programs say they are done with the file. Many go on with it all the same: with the rest of its pages, or with all of
    /// it. So they are tied only when they have answered at once for <paramref name="settleMs"/> and the user <see cref="Comes"/>,
    /// or when one takes a click.
    /// </summary>
    public void Loaded(bool answer, int settleMs)
    {
        Keep();
        GetCursorPos(out _mouse);
        lock (_gate)
        {
            (_loading, _settling, _wellMs, _well) = (false, true, settleMs, Environment.TickCount64);
            Share(Inside(_frame, _ours).ConvertAll(ThreadOf)); // from a hang before, too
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
            _users = GetFocus() is var now && (Within(now) || _lent && now == 0) ? _host : now;
            _typed.Clear();
            (_loading, _settling, _apart, _lent, _focus) = (true, false, false, false, 0);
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
        _keep.Interval = _settling || _lent ? LoadingMs : ApartMs;
        _keep.Enabled = keep;
    }

    /// <summary>
    /// The user comes to the preview with the mouse, for the first time since the file shows. What they do there is best done with
    /// a program that is tied by then. While nobody does, it stays cut, whatever it is up to. (A mouse that just lies there says
    /// nothing: many go through files with the keyboard.)
    /// </summary>
    private bool Comes()
    {
        if (_loading || _touched || !GetCursorPos(out var at) || (at.X, at.Y) == (_mouse.X, _mouse.Y)) return false;
        _mouse = at;
        return UnderTheMouse() != 0;
    }

    /// <summary>The user has come: from now on the programs are tied whenever they are well.</summary>
    internal void Touch()
    {
        _touched = true;
        if (!_loading) Look();
    }

    /// <summary>
    /// Tied, a program with a focus of its own would take ours away. So it is left alone until a click in its window shows that
    /// the keyboard is wanted there; unless that is where it was, in a pane, and nobody has taken it since.
    /// </summary>
    private bool TakesFocus(uint program)
    {
        IntPtr its = FocusOf(program), now = GetFocus();
        bool here = Within(its) || ThreadOf(GetAncestor(its, GA_ROOT)) == _ours; // Excel has it in a window that nobody sees
        return its != 0 && (!here || now != 0 && now != _host);
    }

    /// <summary>The frame, or a window in it. (When a window with the focus goes, Windows gives that to the one around it.)</summary>
    private bool Within(IntPtr window) => window != 0 && (window == _frame || IsChild(_frame, window));

    private static IntPtr FocusOf(uint thread) => InfoOf(thread).Focus;

    private static GuiThreadInfo InfoOf(uint thread)
    {
        var its = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        return GetGUIThreadInfo(thread, ref its) ? its : default;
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
        bool silent = false, busy = SilentMs > 0;
        foreach (IntPtr window in Inside(_frame, _ours))
        {
            uint thread = ThreadOf(window);
            // Deeper in there may be the window of a thread that never answers anyone, and nothing is wrong.
            bool counts = GetParent(window) == _frame || _answered.Contains(thread);
            // One that goes on with the file is to be found out soon. But then the question waits until it looks up: asked for a moment
            // now and then, it could miss that every time.
            if (Answers(window, counts && (busy || !_settling) ? _patienceMs : 50, evenIfHung: true)) { _answered.Add(thread); continue; }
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

    /// <summary>To be called by a timer of our thread, every second and ten times a second while <see cref="Suspicious"/>.</summary>
    public void Look()
    {
        var inside = Inside(_frame, _ours);
        Late();
        PassOn(); // before they are tied: what comes after that is taken after these
        _had |= inside.Count > 0;
        if (!_had || inside.Count > 0) _empty = 0;
        else if (_empty == 0) _empty = Environment.TickCount64;
        bool well = false, mended = false;
        lock (_gate)
        {
            lock (Untied) _cut.RemoveWhere(tie => !Untied.ContainsKey(tie)); // another pane has tied them again
            if (_cut.Count == 0) (_held, _beside, _lent) = (false, false, false);
            // A program can hang and still answer (one in .NET that waits for something). Then it hasn't taken a click that has left the
            // keyboard nowhere a second ago.
            else if (!Nowhere() && _stranded && _clicked < _nowhere && GetForegroundWindow() == 0) _held = true;
            if (_lent && Elsewhere()) MovedOn();
            bool holds = StillHolds;
            _held |= holds && Environment.TickCount64 - _holds >= _patienceMs;
            if (!_held && !holds)
            {
                Adopt(inside);
                if (_silentSince != 0 && JustClicked && !Nowhere() && inside.TrueForAll(window => Answers(window, 50))) _silentSince = 0;
                // One that has only just come round may be about to take a click from before (see Takes).
                well = _silentSince == 0 && (_lent || JustClicked || Environment.TickCount64 - _well >= _wellMs);
                if (well)
                {
                    (_settling, _wellMs) = (false, WellMs);
                    mended = Mend();
                }
            }
            _lent &= !mended && _silentSince == 0 && !_held;
            // With the focus nowhere, Windows would tell that program, not us, when the user goes to another window.
            if (_cut.Count > 0 && _focus != 0 && !_lent && GetFocus() == 0) SetFocus(_host);
            Suspicious = _settling || Nowhere() || _silentSince == 0 && !_held && (JustClicked || _cut.Count > 0 && !mended);
            KeepApart(well || holds);
            bool atRest = !_settling && !_held && _silentSince == 0;
            if (atRest)
                lock (Untied)
                    foreach (uint thread in inside.ConvertAll(ThreadOf))
                        if (!Untied.ContainsKey((thread, _ours))) Own(thread, _ours, SeenOrForInput);
            Others(inside, atRest);
        }
        ComeBack();
        if (!_line.Enabled) Line();
    }

    /// <summary>
    /// Tied, there is one line for all clicks and keys: while a program is busy with one, say with a click that takes it two seconds, those for
    /// our windows wait. So while the user is at the preview, or was just now, this looks ten times a second. A click or a key of ours that is
    /// there twice does wait, as a timer comes after all there is for this thread to do: then ours is cut off, and hears it.
    /// </summary>
    private void Line()
    {
        bool tied = _cut.Count == 0 && !_loading;
        uint waiting = tied ? GetQueueStatus(QS_KEY | QS_MOUSE | QS_FINGER) >> 16 : 0;
        int buttons = Buttons();
        bool ours = Ours(waiting, buttons), still = ours && _waits;
        if (still || tied && Holds(buttons)) Lend(waits: true);
        _waits = ours && !still;
        _line.Interval = _waits || _its || _holds != 0 ? LoadingMs : ApartMs;
        if (UnderTheMouse() != 0 || GetFocus() is var focus && focus != 0 && ThreadOf(focus) != _ours) _at = Environment.TickCount64;
        _line.Enabled = waiting != 0 || tied && Environment.TickCount64 - _at < _patienceMs; // it may be busy still with what they did there
    }

    /// <summary>
    /// Whether a click or a key waits that is for a window of ours. A mere move of the mouse is none: where some program puts the mouse in one
    /// place and clicks at once, Windows still counts that as a click for the previewer, and it is ours once that is done; cut off before, it
    /// would be lost. And not all that Windows counts for us is ours. Right after they were tied it may be the release of a tap in the
    /// preview, whose program is busy with the press. Cut off then, it would never get there: the program would hold the mouse, and take
    /// the next click, wherever that is. And a key that comes while the program is busy with a click is for whoever has the keyboard after
    /// that. Only of a finger's or a pen's Windows knows from the start whose it is. (It may also count a turn of the wheel in the preview for
    /// us, for as long as the program is busy with that. No click or key of ours waits for it: at worst the next turn gets lost.)
    /// </summary>
    private bool Ours(uint waiting, int buttons)
    {
        IntPtr its = InfoOf(_ours).Capture, focus = GetFocus();
        if (its == 0 && GetCursorPos(out var at)) its = WindowFromPoint(at);
        bool there = ThreadOf(its) != _ours, mouse = (waiting & QS_MOUSEBUTTON) != 0;
        long now = Environment.TickCount64;
        if (now - _asked > 2 * ApartMs) buttons &= DOWN; // else one that was pressed since may have been somewhere else
        if (there && buttons != 0) _pressed = now;
        _asked = now;
        bool clicked = now - _pressed < _patienceMs;
        _its = mouse && (there || _its && clicked);
        if (mouse && !_its) return true;
        return (waiting & QS_FINGER) != 0 && !(_its && clicked) ||
            (waiting & QS_KEY) != 0 && !clicked && (focus == 0 || ThreadOf(focus) == _ours);
    }

    /// <summary>
    /// A window that takes a click has the mouse until its program hears that the button isn't pressed any more. While that is busy with the
    /// press, each click is for this window, wherever it is: Windows tells us nothing of one in ours, and cut off after it, that would be lost.
    /// So they are cut off when the user has come back to ours, before they click. One that was quicker comes when the program is done.
    /// </summary>
    private bool Holds(int buttons)
    {
        bool here = GetCursorPos(out var at) && ThreadOf(WindowFromPoint(at)) == _ours, down = (buttons & DOWN) != 0;
        bool heard = GetKeyState(VK_LBUTTON) >= 0 && GetKeyState(VK_RBUTTON) >= 0 && GetKeyState(VK_MBUTTON) >= 0; // of the release
        if (heard || !HasTheMouse() || down && !here) (_holds, _behind) = (0, false);
        else
        {
            _behind |= here && buttons != 0;
            if (_holds == 0 && !down) _holds = Environment.TickCount64;
        }
        return here && !_behind && _holds != 0 && Environment.TickCount64 - _holds >= ApartMs;
    }

    /// <summary>They were cut off because of that, and it hasn't changed: tied now, the program would have all our clicks again.</summary>
    private bool StillHolds => _lent && _holds != 0 && HasTheMouse();

    /// <summary>One of the windows in the frame has it, whether or not they are tied.</summary>
    private bool HasTheMouse() => Inside(_frame, _ours).ConvertAll(ThreadOf).Append(_ours).Any(thread => InfoOf(thread).Capture is var its && IsChild(_frame, its));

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
    /// soon, and ties it again: once the click is over (see <see cref="Nowhere"/>).
    /// If it was busy, the click may be an old one, and the user has clicked elsewhere since: that is where the keyboard stays then.
    /// </summary>
    public bool Takes(bool click)
    {
        if (click) InputWatch.Its.Elsewhere();
        if (GetCursorPos(out var at) && WindowFromPoint(at) == _frame) return false; // that was the frame, where nothing of theirs is
        Late();
        lock (_gate)
        {
            if (click && _seen && GetForegroundWindow() == 0) (_nowhere, _stranded) = (Environment.TickCount64, true);
            if (_cut.Count == 0) // another pane may have cut it, and waits for this in its own window
                lock (Untied)
                    if (Untied.Count > 0) Share(Inside(_frame, _ours).ConvertAll(ThreadOf));
            _at = Environment.TickCount64;
            if (click) _pressed = _at;
            _line.Enabled = true;
            if (_cut.Count == 0 && !(click && Environment.TickCount64 - _amid < 1000)) return false;
            _held = false;
            if (click && UnderTheMouse() is var there && (there != 0 || !_beside)) (_clicked, _clickedIn, _touched, _lent) = (Environment.TickCount64, there, true, false);
            return click || !_apart;
        }
    }

    /// <summary>The window in the frame that the mouse is over; 0 when it is elsewhere.</summary>
    private IntPtr UnderTheMouse() => GetCursorPos(out var at) && WindowFromPoint(at) is var there && IsChild(_frame, there) ? there : 0;

    private bool JustClicked => Environment.TickCount64 - _clicked < 1000;

    /// <summary>
    /// A click beside the preview takes the keyboard from the program that has it, and so does our hotkey. Tied, ours waits while that
    /// takes note; and if it hangs just then, all that the user does next waits as well. So before that they are cut off from each other.
    /// </summary>
    public void Before(bool click, bool hotkey)
    {
        if (_keep.Enabled) Keep();
        if (click) (_beside, _clicked, _pressed) = (true, 0, 0);
        if (click || hotkey) Lend();
    }

    /// <summary>
    /// While they are cut off for a click beside, or before one, the keyboard is still the program's as far as the user knows: what they type is for
    /// that, and no window of ours has it. (Of a key with others held down, as for a capital letter, the program couldn't tell what it is.)
    /// </summary>
    public bool PassesOn(in Message key)
    {
        if (!_lent || _focus == 0 || Elsewhere() || Control.ModifierKeys != Keys.None) return false;
        _typed.Enqueue(Message.Create(_focus, key.Msg - WM_SYSKEYDOWN + WM_KEYDOWN, key.WParam, key.LParam));
        PassOn();
        return true;
    }

    /// <summary>
    /// Sent like this, a key overtakes the release of the mouse button that waits for the program, too, and a text box takes no letter before it
    /// has heard of that. So the keys wait until it has, but no longer than a program has to answer.
    /// </summary>
    private void PassOn()
    {
        if (_typed.Count == 0) return;
        if (!HasTheMouse()) foreach (var key in _typed) PostMessageW(key.HWnd, key.Msg, key.WParam, key.LParam);
        else if (Environment.TickCount64 - _holds < _patienceMs) return;
        _typed.Clear();
    }

    /// <summary>
    /// Cuts them off if one of the programs has the keyboard, until the click is dealt with. If a window of ours has it by then, the user
    /// has <see cref="MovedOn"/>. Else they are tied again, and the program has noticed nothing. A click that <paramref name="waits"/>
    /// isn't there yet, and gets here only once they are cut off, whoever has the keyboard (see <see cref="Line"/>).
    /// </summary>
    private void Lend(bool waits = false)
    {
        IntPtr focus = GetFocus();
        if (!waits && (focus == 0 || ThreadOf(focus) == _ours)) return;
        var inside = Inside(_frame, _ours);
        var programs = inside.ConvertAll(ThreadOf);
        bool its = programs.Contains(ThreadOf(focus)) && !PreviewFrames.Mine().Exists(frame => frame != _own && IsChild(frame.Window, focus)); // or another pane's
        if (!its && !waits) return;
        lock (_gate)
        {
            if (_ended) return;
            foreach (uint program in programs)
                if (Cut(program, _ours, this)) _cut.Add((program, _ours));
            Others(inside, atRest: false);
            (_lent, _busy, _touched, _focus, _users) = (true, waits, true, its ? focus : 0, ThreadOf(focus) == _ours ? focus : 0);
        }
        (_keep.Interval, _keep.Enabled) = (LoadingMs, true); // it comes after all there is to do
    }

    /// <summary>A window of ours has the keyboard, or another program does.</summary>
    private bool Elsewhere() => GetFocus() != 0 || GetActiveWindow() != GetAncestor(_host, GA_ROOT);

    /// <summary>
    /// The program hears that it has lost the keyboard from the frame's thread, which may wait for it. It is left alone from now on, as
    /// before the user came to it.
    /// </summary>
    private void MovedOn()
    {
        (_lent, _touched, _focus) = (false, false, 0);
        GetCursorPos(out _mouse);
        _own?.TakeFocus();
    }

    private void Cut(uint thread)
    {
        if (thread == 0) return;
        if (FocusOf(_ours) is var now && Within(now)) _focus = now;
        // One with a window inside a third program's is tied to that one, and through it to us.
        var tied = new HashSet<uint> { _ours };
        EnumChildWindows(_frame, (window, _) =>
        {
            if (ThreadOf(window) == thread && GetAncestor(window, GA_PARENT) is var around && around != _frame && ThreadOf(around) != thread) tied.Add(ThreadOf(around));
            return true;
        }, 0);
        foreach (uint with in tied)
            if (Cut(thread, with, this)) _cut.Add((thread, with));
    }

    /// <summary>
    /// A program that puts its window into the frame only after the file shows, or when the pane has seen to all the others, was
    /// never tied to us. It counts as one that was cut and left so.
    /// </summary>
    private void Late()
    {
        if (_own is not { Tied: false, Left: false }) return;
        lock (Untied)
            if (_own.Programs() is var programs && !programs.Any(program => Untied.ContainsKey((program, _ours))))
                foreach (uint program in programs) Cut(program, _ours, atRest: true);
    }

    /// <summary>
    /// What another pane has cut between these programs, or between one of them and us, is this one's business as well. (Not what is cut
    /// between one of them and somebody whose windows are elsewhere.)
    /// </summary>
    private void Share(List<uint> programs)
    {
        lock (Untied) _cut.UnionWith(Untied.Keys.Where(tie => programs.Contains(tie.Thread) && (tie.With == _ours || programs.Contains(tie.With))));
    }

    /// <summary>A pane that has gone may have left something cut that has a window in this one as well.</summary>
    private void Adopt(List<IntPtr> inside)
    {
        foreach (IntPtr window in inside)
        {
            uint thread = ThreadOf(window);
            List<(uint, uint)> left;
            lock (Untied) left = Untied.Where(tie => tie.Key.Thread == thread && tie.Value.Count == 0).Select(tie => tie.Key).Except(_cut).ToList();
            if (left.Count == 0 || !Answers(window, 50)) continue;
            _cut.UnionWith(left);
            _well = Environment.TickCount64;
        }
    }

    /// <summary>
    /// Ties what is well and wanted. The rest stays cut: a program that the user hasn't come to yet, and one that would take the
    /// keyboard from where it is. False: something is to be tied soon, but not right now.
    /// </summary>
    private bool Mend()
    {
        // One that was tied just as a click came in may have lost the keyboard to ours again, as that was brought to the front.
        bool clicked = JustClicked, amid = clicked && _amid != 0;
        if (_cut.Count == 0 && !amid) return true;
        var alone = clicked || _lent ? new() : _cut.Where(tie => tie.With == _ours && (!_touched || TakesFocus(tie.Thread))).ToHashSet();
        if (alone.Count > 0)
        {
            _focus = 0; // the user has moved on
            lock (Untied)
                foreach (var tie in alone)
                    if (Untied.TryGetValue(tie, out var by)) by.Remove(this); // another pane may see to it
        }
        bool answers = true; // while that waits, a click may come in
        int within = _lent && !_busy ? ClickPatienceMs : 50;
        if ((_cut.Count > alone.Count || amid) &&
            (_own is { Taking: true } || !(answers = Answer((uint)within)) || InTheMiddle() || JustClicked != clicked))
        {
            if (_lent && !answers) Unanswered(within);
            if (clicked) _clicked = Environment.TickCount64;
            else _well = Environment.TickCount64;
            return false;
        }
        // A click gives the keyboard to the window that took it, or to the one its program has chosen since.
        IntPtr wants = clicked ? IsChild(_frame, _clickedIn) ? _clickedIn : UnderTheMouse() : 0;
        if (wants != 0)
            foreach (var (thread, _) in _cut)
                if (FocusOf(thread) is var its && IsChild(_frame, its)) wants = its;
        if (amid && IsChild(_frame, GetFocus())) wants = 0; // it has it
        _amid = 0;
        bool tied = _cut.RemoveWhere(tie => !alone.Contains(tie) && Again(tie)) > 0;
        // The program may be busy with the click still, or one has come in just now.
        if (tied && GetForegroundWindow() == 0 && (_nowhere != 0 ? _stranded : _seen && UnderTheMouse() != 0))
        {
            _amid = Environment.TickCount64;
            ToTheFront();
        }
        if (wants == 0 || _cut.Count > 0) return true;
        SetFocus(wants);
        _focus = 0;
        return true;
    }

    /// <summary>A mouse button is down, or one of the programs or ours shows a menu: tied now, it would lose the mouse. Or a click isn't over.</summary>
    private bool InTheMiddle() => (Buttons() & DOWN) != 0 || Nowhere() ||
        Environment.TickCount64 - _clicked < ClickMs ||
        Inside(_frame, _ours).ConvertAll(ThreadOf).Append(_ours).Any(thread => (InfoOf(thread).Flags & (GUI_INMENUMODE | GUI_POPUPMENUMODE)) != 0);

    /// <summary>The mouse's buttons, taken together: <see cref="DOWN"/> while one is, and 1 if one was pressed since we last asked.</summary>
    private static int Buttons() => (ushort)GetAsyncKeyState(VK_LBUTTON) | (ushort)GetAsyncKeyState(VK_RBUTTON) | (ushort)GetAsyncKeyState(VK_MBUTTON);

    /// <summary>
    /// A click into a window of a program that isn't tied takes the keyboard from ours, which gets it back when that program has dealt
    /// with the click. Until then no window is in front. Tied in that moment, none would be from then on, and no key arrive anywhere. A
    /// program that lets no click activate its window leaves it at that, so this ends after a second (see <see cref="ComeBack"/>).
    /// </summary>
    private bool Nowhere()
    {
        IntPtr front = GetForegroundWindow();
        _seen |= front != 0;
        // Or it is made after all, in the very moment a click comes in. Then ours may be in front, but our thread knows of none that is.
        bool torn = front != 0 && GetActiveWindow() == 0 && front == GetAncestor(_host, GA_ROOT);
        if (front != 0 && !torn) (_nowhere, _stranded, _lostTo) = (0, false, 0);
        else if (_seen)
        {
            if (_nowhere == 0) _nowhere = Environment.TickCount64;
            _stranded |= torn || _lostTo != 0 && (_lostTo == _ours || Inside(_frame, _ours).Exists(window => ThreadOf(window) == _lostTo));
        }
        return _nowhere != 0 && Environment.TickCount64 - _nowhere < NowhereMs;
    }

    /// <summary>
    /// Ours is brought to the front when a click has left the keyboard nowhere for a second, unless the mouse still does something in
    /// there. (Without a click the user is on the way to another program, which takes its time.) That is for a program that can't be
    /// tied. Any other is tied first: else it would take ours from the front again when it is done with the click.
    /// </summary>
    private void ComeBack()
    {
        if (Nowhere() || _nowhere == 0 || !_stranded) return;
        lock (_gate)
            if (InTheMiddle() || _cut.Count == 0 && !Answer(50)) return; // tied to one that hangs, ours would wait for it
        ToTheFront();
    }

    private void ToTheFront()
    {
        (_nowhere, _stranded) = (0, false);
        if (GetAncestor(_host, GA_ROOT) is var root && IsWindowEnabled(root) && !IsIconic(root)) SetForegroundWindow(root);
    }

    /// <summary>
    /// Cuts all ties between two threads: those of the frames that one has windows in, and those with windows that the other's
    /// own. These lose their owner; one that is <paramref name="atRest"/>, with no pane that keeps it cut, has it for those that can
    /// be seen. False: they had nothing to do with each other.
    /// </summary>
    internal static bool Cut(uint thread, uint with, InputTie? by = null, bool atRest = false)
    {
        lock (Untied)
        {
            bool tied = Untied.TryGetValue((thread, with), out var untied) | Detach(thread, with);
            untied ??= new();
            if (by != null) untied.Add(by);
            atRest &= untied.Count == 0;
            tied |= Own(thread, with, atRest ? IsWindowVisible : _ => false);
            Detach(thread, with); // to give one its owner back makes a tie
            foreach (var frame in PreviewFrames.Holding(thread, with)) (frame.Tied, tied) = (false, true);
            if (tied) Untied[(thread, with)] = untied;
            return tied;
        }
    }

    /// <summary>
    /// Ours may own some of a program's windows: its tooltips, say, or a box to search with. Whenever ours comes to the front, opens a
    /// menu or is hidden, Windows asks all of these first, and waits for each. So of one thread's windows that another's own, only
    /// those that <paramref name="may"/> have their owner, and a question that is to be answered first; the others get it back when
    /// they may. That is for those that can be seen: they are to stay in front of ours, and to go with it. Nobody sees a tooltip most
    /// of the time. False: there are none.
    /// </summary>
    private static bool Own(uint thread, uint with, Func<IntPtr, bool> may)
    {
        bool any = false;
        EnumThreadWindows(thread, (window, _) =>
        {
            IntPtr owner = OwnerOf(window);
            if (ThreadOf(owner) != with) return true;
            any = true;
            bool has = GetWindow(window, GW_OWNER) != 0;
            if (has == (may(window) || Asks(window, owner) && (has || IsWindowVisible(window)))) return true;
            SetWindowLongPtrW(window, GWLP_HWNDPARENT, has ? 0 : owner);
            if (has && !IsForInput(window)) Freed[window] = owner;
            else Freed.Remove(window);
            if (!has && IsWindowVisible(window)) PutBefore(window, owner);
            return true;
        }, 0);
        return any;
    }

    /// <summary>
    /// Windows keeps a window in front of its owner, but leaves one where it is that has just got one, and ours may have come to the
    /// front meanwhile. Moved from a thread that is tied to nobody: with one that is, Windows waits for the window's program.
    /// </summary>
    private static void PutBefore(IntPtr window, IntPtr owner)
    {
        IntPtr first = 0;
        EnumWindows((it, _) => (first = it == window || it == owner ? it : 0) == 0, 0);
        if (first == owner)
            System.Threading.ThreadPool.UnsafeQueueUserWorkItem(_ => SetWindowPos(window, GetWindow(owner, GW_HWNDPREV), 0, 0, 0, 0,
                SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_ASYNCWINDOWPOS), null);
    }

    /// <summary>The one it has, or had before (see <see cref="Own"/>); 0 if none.</summary>
    private static IntPtr OwnerOf(IntPtr window) => GetWindow(window, GW_OWNER) is var owner && owner != 0 ? owner : Freed.GetValueOrDefault(window);

    /// <summary>For a program that is tied: the one for keyboard input is Windows' own business then.</summary>
    private static bool SeenOrForInput(IntPtr window) => IsWindowVisible(window) || IsForInput(window);

    /// <summary>
    /// A question that is to be answered first: Windows gives the owner back to the user when it goes, if it has one then. (It may be
    /// one of ours that locks the owner, though, so a tooltip is none. Those have no title.)
    /// </summary>
    private static bool Asks(IntPtr window, IntPtr owner) => !IsWindowEnabled(owner) &&
        ((GetWindowLongPtrW(window, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) == 0 || (GetWindowLongPtrW(window, GWL_STYLE) & WS_CAPTION) == WS_CAPTION);

    /// <summary>What another program asks in front of a window of ours that is locked until it is answered; 0 while nothing is to be seen.</summary>
    private IntPtr Question(IntPtr ours)
    {
        IntPtr question = 0;
        lock (Untied)
            EnumWindows((window, _) =>
            {
                if (OwnerOf(window) == ours && ThreadOf(window) != _ours && IsWindowVisible(window) && IsWindowEnabled(window) && Asks(window, ours) &&
                    (GetWindowLongPtrW(window, GWL_EXSTYLE) & WS_EX_NOACTIVATE) == 0) question = window;
                return question == 0;
            }, 0);
        return question;
    }

    /// <summary>
    /// Whether there is something that has to be answered before the window of ours around another one can be used again: one to be
    /// seen that ours owns, or a dialog of our own, which may take a while to show. Null when ours isn't locked.
    /// </summary>
    internal static bool? Asked(IntPtr inside)
    {
        IntPtr ours = GetAncestor(inside, GA_ROOT);
        if (ours == 0 || IsWindowEnabled(ours)) return null;
        bool asked = false;
        lock (Untied)
            EnumWindows((window, _) =>
            {
                asked = ThreadOf(window) == GetCurrentThreadId() && (Control.FromHandle(window) is Form { Modal: true } || Is(window, "#32770"));
                if (IsWindowVisible(window) && IsWindowEnabled(window))
                    for (IntPtr owner = OwnerOf(window); !asked && owner != 0; owner = GetWindow(owner, GW_OWNER)) asked = owner == ours && Asks(window, ours);
                return !asked;
            }, 0);
        return asked;
    }

    internal static void Unlock(IntPtr inside) => EnableWindow(GetAncestor(inside, GA_ROOT), true);

    /// <summary>
    /// Ties two threads: the frames that one has windows in, unless another program in there is still to stay cut; and, as Windows
    /// does itself, once for each window of the one's in or owned by one of the other's. It ends one with each of them that goes.
    /// So with fewer the keyboard would be lost, and what is left over would outlive them.
    /// </summary>
    private static void Tie(uint thread, uint with, Func<IntPtr, bool> owned)
    {
        lock (Untied)
        {
            Untied.Remove((thread, with));
            Own(thread, with, owned);
            Detach(thread, with); // those of windows that are new since, or have their owner again
            for (int ties = Between(thread, with); ties > 0; ties--) Attach(thread, with);
            foreach (var frame in PreviewFrames.Holding(thread, with))
                if (!frame.Programs().Any(other => Untied.ContainsKey((other, with)))) frame.Tied = true;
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
            if (!Untied.TryGetValue(tie, out var by)) return true;
            if (by.Any(pane => pane._loading || pane._settling && !JustClicked)) return false;
            if (PreviewFrames.Holding(tie.Thread, tie.With).Exists(frame => frame.Taking)) return false; // ours would lose the keyboard
            foreach (var pane in by) pane._settling = false;
            Tie(tie.Thread, tie.With, tie.With == _ours ? SeenOrForInput : _ => true);
            return true;
        }
    }

    /// <summary>
    /// To be called for a program that had a window in a frame which is gone, or out of our window for good: when there is none in
    /// or owned by ours any more, nothing is left of its ties.
    /// </summary>
    internal static void End(uint thread, uint with)
    {
        lock (Untied)
        {
            if (PreviewFrames.Holding(thread, with).Count > 0 || Between(thread, with) > 0) return;
            Detach(thread, with);
            Untied.Remove((thread, with));
        }
    }

    /// <summary>That for all that had to do with this one, after its end.</summary>
    public void Forget()
    {
        List<(uint, uint)> ties;
        lock (_gate) ties = Inside(_frame, _ours).ConvertAll(ThreadOf).Union(_others).Select(thread => (thread, _ours)).Union(_cut).ToList();
        foreach (var (thread, with) in ties) End(thread, with);
        lock (Untied)
            foreach (IntPtr window in Freed.Keys.Where(window => !IsWindow(window)).ToList()) Freed.Remove(window);
    }

    internal static bool Detach(uint thread, uint with)
    {
        int ties = 0;
        while (ties < 1000 && AttachThreadInput(thread, with, false)) ties++;
        if (ties > 0) InputWatch.Changed();
        return ties > 0;
    }

    internal static void Attach(uint thread, uint with)
    {
        AttachThreadInput(thread, with, true);
        InputWatch.Changed();
    }

    /// <summary>How many windows of a thread are right in or owned by one of another's.</summary>
    private static int Between(uint thread, uint with)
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
        foreach (var frame in PreviewFrames.Mine()) EnumChildWindows(frame.Window, each, 0); // some are out of sight
        return found.Count;
    }

    /// <summary>The hidden window for a thread's keyboard input. Windows changes its owner with the focus, and makes no tie for it.</summary>
    private static bool IsForInput(IntPtr window) => Is(window, "IME");

    private static bool Is(IntPtr window, string type)
    {
        var name = new char[8];
        return name.AsSpan(0, GetClassNameW(window, name, name.Length)).SequenceEqual(type);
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
                foreach (var by in Untied.Values) by.Remove(this);
        }
        _ask.Dispose();
        _keep.Dispose();
        _line.Dispose();
        InputWatch.Its.Remove(this);
    }

    private const int WM_ACTIVATEAPP = 0x1C, WM_KEYDOWN = 0x100, WM_SYSKEYDOWN = 0x104;
    private const uint SMTO_ABORTIFHUNG = 2, QS_KEY = 1, QS_MOUSEBUTTON = 4, QS_MOUSE = 6, QS_FINGER = 0x1800, GW_HWNDPREV = 3, GW_OWNER = 4, GA_PARENT = 1, GA_ROOT = 2;
    private const uint SWP_NOSIZE = 1, SWP_NOMOVE = 2, SWP_NOACTIVATE = 0x10, SWP_NOOWNERZORDER = 0x200, SWP_ASYNCWINDOWPOS = 0x4000;
    private const int GWLP_HWNDPARENT = -8, GWL_STYLE = -16, GWL_EXSTYLE = -20, WS_CAPTION = 0xC00000, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x8000000, DOWN = 0x8000, VK_LBUTTON = 1, VK_RBUTTON = 2, VK_MBUTTON = 4, GUI_INMENUMODE = 4, GUI_POPUPMENUMODE = 0x10;

    private delegate bool EachWindow(IntPtr window, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EachWindow each, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumThreadWindows(uint thread, EachWindow each, IntPtr data);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint which);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetWindowLongPtrW(IntPtr window, int what);
    [DllImport("user32.dll")] private static extern IntPtr SetWindowLongPtrW(IntPtr window, int what, IntPtr value);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr window, EachWindow each, IntPtr data);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, IntPtr process);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern short GetKeyState(int key);
    [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr window, int message, IntPtr w, IntPtr l);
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
    [DllImport("user32.dll")] private static extern bool EnableWindow(IntPtr window, bool enabled);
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

