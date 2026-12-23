namespace Anything.Core;

/// <summary>
/// Whether the Alt or F10 being let go was pressed by itself, which moves the keyboard to the command bar. Windows says
/// so too, but only from the keys that got to it: when the window took the P of Alt+P itself, Windows takes that Alt for
/// one pressed alone.
/// </summary>
public sealed class MenuKeyPress
{
    const int Alt = 0x12, F10 = 0x79; // VK_MENU, VK_F10

    /// <summary>Nothing else was held as the key went down, nor pressed since.</summary>
    public bool Alone { get; private set; } = true;

    /// <summary>
    /// A key went down: <paramref name="repeat"/> when it was down already and repeats, <paramref name="othersHeld"/> when
    /// Ctrl, Shift or the Windows key is down with it (AltGr comes as Ctrl and Alt), or Alt with F10.
    /// </summary>
    public void KeyDown(int key, bool repeat, bool othersHeld)
    {
        if (key is not (Alt or F10)) Alone = false;
        else if (!repeat) Alone = !othersHeld;
    }

    /// <summary>Something other than a key was used meanwhile: a mouse button, its wheel, a hotkey.</summary>
    public void Other() => Alone = false;
}
