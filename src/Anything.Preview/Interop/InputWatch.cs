using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace Anything.Preview.Interop;

/// <summary>
/// Sees the clicks and keys for all windows of a thread that has previews, before those do. The ties hear of them first (see
/// <see cref="InputTie.Before"/>). And it counts the clicks: Windows begins anew with that whenever another thread is tied to ours
/// or cut from it. The first click on a file brings its preview, and with that a frame of another thread, so this often happens
/// between the two halves of a double click. The second one would come as one more first click then: instead of the file, the
/// box for a new name would open.
/// </summary>
internal sealed class InputWatch : IMessageFilter
{
    [ThreadStatic] private static InputWatch? t_its;
    private static int s_changes; // how often any thread was tied to another one, or cut from it

    private readonly List<InputTie> _ties = new();
    private Click _last;

    /// <summary>What Windows had seen of those changes as it counted it; and whether that no longer counts right, so that we do.</summary>
    private readonly record struct Click(IntPtr Window, int Button, int Time, int At, int Nth, int Changes, bool Ours);

    /// <summary>The one of this thread. It is there from the first time on that somebody asks for it, for as long as the thread is.</summary>
    public static InputWatch Its
    {
        get
        {
            if (t_its == null) Application.AddMessageFilter(t_its = new());
            return t_its;
        }
    }

    /// <summary>Two threads were tied to each other, or cut. On any thread.</summary>
    public static void Changed() => Interlocked.Increment(ref s_changes);

    public void Add(InputTie tie)
    {
        // It comes after all others the window has, which hear of a click whatever becomes of it here.
        Application.RemoveMessageFilter(this);
        Application.AddMessageFilter(this);
        _ties.Add(tie);
    }

    public void Remove(InputTie tie) => _ties.Remove(tie);

    /// <summary>A click went to a window of another program: the next one in ours is a first one, however soon it comes.</summary>
    public void Elsewhere() => _last = default;

    public bool PreFilterMessage(ref Message m)
    {
        int button = m.Msg switch
        {
            WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN or WM_XBUTTONDOWN => m.Msg,
            WM_LBUTTONDOWN + DBLCLK or WM_RBUTTONDOWN + DBLCLK or WM_MBUTTONDOWN + DBLCLK or WM_XBUTTONDOWN + DBLCLK => m.Msg - DBLCLK,
            _ => 0,
        };
        if (button == 0 && m.Msg is not (WM_KEYDOWN or WM_SYSKEYDOWN or WM_HOTKEY)) return false;
        int changes = Volatile.Read(ref s_changes); // what they change now is for the next click: this one Windows has counted already
        if (_ties.Count > 0)
            foreach (var tie in _ties.ToArray()) tie.Before(click: button != 0, hotkey: m.Msg == WM_HOTKEY);
        return button != 0 && Counts(m, button, changes);
    }

    /// <summary>True: Windows had counted it wrong, and the window has been given what it should have been.</summary>
    private bool Counts(in Message m, int button, int changes)
    {
        var (last, size) = (_last, SystemInformation.DoubleClickSize);
        int time = GetMessageTime(), at = unchecked((int)m.LParam);
        bool ours = (last.Ours || last.Changes != changes) && last.Nth > 0 && (last.Window, last.Button) == (m.HWnd, button) &&
            time - last.Time <= SystemInformation.DoubleClickTime &&
            Math.Abs((short)at - (short)last.At) <= size.Width / 2 && Math.Abs((at >> 16) - (last.At >> 16)) <= size.Height / 2;
        int nth = ours ? last.Nth + 1 : m.Msg == button ? 1 : 2;
        _last = button == WM_XBUTTONDOWN ? default : new(m.HWnd, button, time, at, nth, changes, ours); // (there are two of those)
        if (!ours) return false;
        int right = nth % 2 == 0 && (GetClassLongPtrW(m.HWnd, GCL_STYLE) & CS_DBLCLKS) != 0 ? button + DBLCLK : button;
        if (right == m.Msg) return false;
        SendMessageW(m.HWnd, right, m.WParam, m.LParam);
        return true;
    }

    private const int WM_KEYDOWN = 0x100, WM_SYSKEYDOWN = 0x104, WM_LBUTTONDOWN = 0x201, WM_RBUTTONDOWN = 0x204, WM_MBUTTONDOWN = 0x207, WM_XBUTTONDOWN = 0x20B, WM_HOTKEY = 0x312;
    private const int DBLCLK = 2, GCL_STYLE = -26, CS_DBLCLKS = 8; // the first: from what tells of a click to what does of a second one

    [DllImport("user32.dll")] private static extern IntPtr SendMessageW(IntPtr window, int message, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern int GetMessageTime();
    [DllImport("user32.dll")] private static extern IntPtr GetClassLongPtrW(IntPtr window, int what);
}
