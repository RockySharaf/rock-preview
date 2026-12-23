using System.Runtime.InteropServices;
using Anything.Core;
using Anything.Interop;

namespace Anything;

/// <summary>
/// F10, or Alt pressed and let go by itself, moves the keyboard to the window's command bar, and once there, back to where
/// it was (<see cref="ExplorerToolStrip.SwitchKeyboard"/>). Windows sends the window its menu key for either, and also when
/// Alt was part of a shortcut that the window took itself, so the keys are watched as well (<see cref="MenuKeyPress"/>).
/// </summary>
internal sealed class MenuKey : IMessageFilter
{
    const int WM_KEYDOWN = 0x0100, WM_SYSKEYDOWN = 0x0104, WM_SYSCOMMAND = 0x0112, WM_HOTKEY = 0x0312, SC_KEYMENU = 0xF100;

    [ThreadStatic] static MenuKey? t_watch;
    readonly MenuKeyPress _press = new();

    /// <summary>Watches the keys from now on, once per UI thread (every window torn off a tab shares it).</summary>
    public static void Watch()
    {
        if (t_watch == null) Application.AddMessageFilter(t_watch = new MenuKey());
    }

    public bool PreFilterMessage(ref Message m)
    {
        switch (m.Msg)
        {
            case WM_KEYDOWN or WM_SYSKEYDOWN:
                var key = (Keys)(int)m.WParam;
                _press.KeyDown((int)key, repeat: ((long)m.LParam & 0x40000000) != 0,
                    othersHeld: Native.IsKeyDown(Keys.ControlKey) || Native.IsKeyDown(Keys.ShiftKey) || Native.IsKeyDown(Keys.LWin)
                                || Native.IsKeyDown(Keys.RWin) || key == Keys.F10 && Native.IsKeyDown(Keys.Menu));
                break;
            case 0x0201 or 0x0204 or 0x0207 or 0x020B // a mouse button down in the window,
                 or 0x00A1 or 0x00A4 or 0x00A7 or 0x00AB // on its frame or title bar,
                 or 0x020A or 0x020E or WM_HOTKEY: // the wheel (either way), or a hotkey with Alt
                _press.Other();
                break;
        }
        return false;
    }

    /// <summary>
    /// The window's menu key; true when it was handled. One that names a menu (Alt+Space, the window's own) stays Windows'.
    /// </summary>
    public static bool Handle(ref Message m, ExplorerToolStrip bar)
    {
        if (m.Msg != WM_SYSCOMMAND || ((long)m.WParam & 0xFFF0) != SC_KEYMENU || m.LParam != IntPtr.Zero || !bar.CanFocus) return false;
        m.Result = IntPtr.Zero;
        // Sent by a window of another program shown in this one (a file's preview): its keys aren't seen here, so its word is taken.
        if (InSendMessage() || t_watch is not { _press.Alone: false })
            bar.BeginInvoke(bar.SwitchKeyboard); // once the key has been dealt with
        return true;
    }

    [DllImport("user32.dll")] static extern bool InSendMessage();
}
