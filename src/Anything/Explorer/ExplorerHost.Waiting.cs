using System.Runtime.InteropServices;
using Anything.Core;

namespace Anything.Explorer;

/// <summary>
/// Folders on other computers. Windows can take 20 seconds or more to say that one doesn't answer, and the window stood
/// still for as long as it was asked here. They are asked on a thread of their own instead: one that answers at once opens
/// as any folder does; for another the window goes on, and it opens when it answers, unless the user has gone elsewhere
/// by then, or the window says that it doesn't.
/// </summary>
internal sealed partial class ExplorerHost
{
    /// <summary>How long opening a folder may hold up the window (as long as a double-clicked shortcut to one may).</summary>
    static readonly TimeSpan AtOnce = ShortcutTargetWait;
    /// <summary>When a computer that hasn't answered is given up: Windows itself mostly has by then.</summary>
    static readonly TimeSpan GiveUpAfter = TimeSpan.FromSeconds(30);
    /// <summary>How long the status bar goes on saying so: it comes long after the click, when the user may look elsewhere.</summary>
    static readonly TimeSpan GivenUpNote = TimeSpan.FromSeconds(10);

    /// <summary>One place being waited for, or given up a moment ago.</summary>
    sealed class Wait(string place)
    {
        public readonly string Place = place;
        public bool GivenUp;
    }

    Wait? _wait;
    bool _keepWaiting; // what is opened now only fills the view meanwhile (Meanwhile)
    byte[]? _told;     // the place the view was last told to open

    /// <summary>The view waits for a place on another computer; it still shows what it showed before, or nothing.</summary>
    public bool Waiting => _wait is { GivenUp: false };

    /// <summary>What the status bar says about the place waited for, and for a while after it was given up; null for none.</summary>
    public string? WaitingNote => _wait is not { } wait ? null : wait.GivenUp ? NotAnswering(wait.Place) : $"Opening {wait.Place}…";

    /// <summary><see cref="WaitingNote"/> changed.</summary>
    public event Action? WaitingChanged;

    static string NotAnswering(string place) => $"Can't open \"{place}\": it isn't answering";

    /// <summary>Forgets the place waited for: the user went elsewhere, so it must not open over that when it answers.</summary>
    public void StopWaiting()
    {
        if (_wait == null || _keepWaiting) return;
        _wait = null;
        WaitingChanged?.Invoke();
    }

    /// <summary>
    /// The view begins to open a place. It says so a little after it was told to, when something else may be waited for
    /// already; one it wasn't told to open is the user's own way elsewhere (a double-click, "Open" in the view's menu).
    /// </summary>
    void OnOpening(IntPtr place)
    {
        if (_wait != null && (_told == null || !SamePlace(_told, ShellNative.CopyPidl(place)))) StopWaiting();
    }

    /// <summary>Opens something to look at while a place is waited for, which still opens when it answers.</summary>
    public void Meanwhile(Action open)
    {
        _keepWaiting = true;
        try { open(); }
        finally { _keepWaiting = false; }
    }

    /// <summary>
    /// Asks something of a place that may be on another computer, on a thread of its own, and opens it with the answer.
    /// Returns what <paramref name="open"/> did when the answer came at once, false when the computer doesn't answer (which
    /// the window has said then), and null when it is still being waited for.
    /// </summary>
    /// <param name="ask">Asks the disk or the shell; null when the computer doesn't answer.</param>
    /// <param name="open">Opens it. Told whether the answer came late: the caller has gone on by then, so what goes wrong is
    /// said there.</param>
    public bool? WhenItAnswers<T>(string place, Func<T?> ask, Func<T, bool, bool> open) where T : class
    {
        StopWaiting();
        if (place.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)) place = place[6..]; // as it is shown
        var answer = new SlowAnswer<T>("Open " + place, ask);
        bool came = answer.CameWithin(AtOnce);
        if (came && answer.Answer.Result is { } found) return open(found, false);
        if (_keepWaiting) return false; // something is to show while another place is waited for: not one more to wait for
        WaitFor(new Wait(place), answer, open);
        return came ? false : null;
    }

    async void WaitFor<T>(Wait wait, SlowAnswer<T> answer, Func<T, bool, bool> open) where T : class
    {
        try
        {
            _wait = wait;
            WaitingChanged?.Invoke();
            await Task.WhenAny(answer.Answer, Task.Delay(GiveUpAfter));
            if (_wait != wait) return; // gone elsewhere, or the tab is closed
            if (answer.Answer.IsCompleted && answer.Answer.Result is { } found)
            {
                StopWaiting();
                open(found, true);
                return;
            }
            wait.GivenUp = true;
            WaitingChanged?.Invoke();
            NavigationFailed?.Invoke(NotAnswering(wait.Place));
            await Task.Delay(GivenUpNote);
            if (_wait == wait) StopWaiting();
        }
        catch (Exception e) when (e is InvalidOperationException or COMException) { } // the window closed under it
    }

    /// <summary>What a computer answered about a place: its ID list, or none when there is no such place there.</summary>
    sealed record Found(byte[]? IdList);

    /// <summary>
    /// Asks for a place and, on another computer, that it can be reached: Windows may know a drive or a share from before
    /// without asking for it, and opening it would then wait. Null when its computer doesn't answer. It may take long:
    /// never on the window's thread.
    /// </summary>
    static Found? AskFor(string location)
    {
        if (NetworkPlaces.NotReached(NetworkPlaces.Connect(location))) return null;
        int error = SHParseDisplayName(location, IntPtr.Zero, out var pidl, 0, out _);
        if (error != ShellNative.S_OK || pidl == IntPtr.Zero) return NetworkPlaces.NotReached(error) ? null : new Found(null);
        try
        {
            string? path = ShellNative.NameOf(pidl, SIGDN.FileSysPath);
            if (path != null && NetworkPlaces.IsOnNetwork(path) && GetFileAttributes(path) == uint.MaxValue
                && NetworkPlaces.NotReached(Marshal.GetLastPInvokeError())) return null;
            return new Found(ShellNative.CopyPidl(pidl));
        }
        finally { ShellNative.ILFree(pidl); }
    }

    /// <summary>Whether the computer a place is on answers, also when there is no such place there. It may take long: never on the window's thread.</summary>
    public static bool Reaches(string location) => AskFor(location) != null;

    /// <summary>Does a step (Back, Forward, Up) to a place it has the ID list of, once the computer that place is on answers.</summary>
    void StepWhenItAnswers(byte[] place, Action step)
    {
        StopWaiting();
        if (NameOf(place, SIGDN.FileSysPath) is not { } path || !NetworkPlaces.MayKeepWaiting(path)) step();
        else WhenItAnswers(path, () => AskFor(path), (_, _) => { step(); return true; }); // deleted there: the step is tried, and undone when the shell says so
    }

    /// <summary>
    /// The view's own opening of the selected folder on another computer (a double-click, Enter): the shell opens it as
    /// always when that computer answers at once. True when it doesn't: the window would stand still, so the folder is
    /// opened here when it answers.
    /// </summary>
    bool OpensWhenItAnswers(string folder)
    {
        if (!NetworkPlaces.MayKeepWaiting(folder)) return false;
        // The view's own item, as the shell would open it (it asks for a password if the computer wants one).
        byte[]? item = _current != null && SelectedItemId() is { } id ? [.. _current.AsSpan(0, _current.Length - 2), .. id] : null;
        bool taken = true;
        WhenItAnswers(folder, () => AskFor(folder), (found, late) => late ? OpenFound(new(item ?? found.IdList), folder, late) : taken = false);
        return taken;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetFileAttributesW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint GetFileAttributes(string path);
}
