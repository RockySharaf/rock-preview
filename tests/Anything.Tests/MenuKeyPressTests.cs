using Anything.Core;

namespace Anything.Tests;

/// <summary>
/// F10, or Alt pressed and let go by itself, moves the keyboard to the command bar. Alt that was part of something else
/// must not: a shortcut (Alt+P), typing with AltGr, changing the keyboard language (Alt+Shift), a click with Alt held.
/// </summary>
public class MenuKeyPressTests
{
    const int Alt = 0x12, F10 = 0x79, Control = 0x11, Shift = 0x10, P = 0x50, Left = 0x25, Numpad1 = 0x61;

    readonly MenuKeyPress _press = new();

    void Down(int key, bool repeat = false, bool othersHeld = false) => _press.KeyDown(key, repeat, othersHeld);

    [Fact]
    public void Alt_and_F10_by_themselves()
    {
        Down(Alt);
        Assert.True(_press.Alone);
        Down(F10);
        Assert.True(_press.Alone);
        Down(P); // typed before
        Down(Alt);
        Assert.True(_press.Alone);
    }

    [Theory]
    [InlineData(P)]
    [InlineData(Left)]
    [InlineData(Numpad1)] // Alt+0169 types a ©
    [InlineData(Shift)]
    public void Alt_with_another_key_is_that_shortcut(int key)
    {
        Down(Alt);
        Down(key);
        Assert.False(_press.Alone);
        Down(Alt, repeat: true); // still held, the other key let go
        Assert.False(_press.Alone);
        Down(Alt); // pressed again, by itself
        Assert.True(_press.Alone);
    }

    [Fact]
    public void Held_down_it_is_still_one_press()
    {
        Down(Alt);
        for (int i = 0; i < 20; i++) Down(Alt, repeat: true);
        Assert.True(_press.Alone);
    }

    [Fact]
    public void AltGr_is_typing()
    {
        Down(Control);
        Down(Alt, othersHeld: true);
        Assert.False(_press.Alone);
        Down(Alt, repeat: true, othersHeld: true);
        Assert.False(_press.Alone);
    }

    [Fact]
    public void Shift_F10_opens_a_context_menu()
    {
        Down(Shift);
        Down(F10, othersHeld: true);
        Assert.False(_press.Alone);
    }

    [Fact]
    public void Alt_held_for_the_mouse_or_a_hotkey_is_not_alone()
    {
        Down(Alt);
        _press.Other();
        Assert.False(_press.Alone);
        Down(Alt, repeat: true);
        Assert.False(_press.Alone);
    }
}
