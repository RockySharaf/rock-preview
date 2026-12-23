using System.Windows.Forms;
using Anything.Core;

namespace Anything.Tests;

/// <summary>The global hotkey is saved as text: the key it names has to be the key that was pressed, and never a key alone.</summary>
public sealed class HotkeyRulesTests
{
    const uint Alt = HotkeyRules.Alt, Control = HotkeyRules.Control, Shift = HotkeyRules.Shift, Win = HotkeyRules.Win;

    [Theory]
    [InlineData("Alt+X", Alt, Keys.X)]
    [InlineData("ctrl + shift+f", Control | Shift, Keys.F)]
    [InlineData("Win+Alt+X", Win | Alt, Keys.X)]
    [InlineData("Alt+9", Alt, Keys.D9)] // was Alt+Tab
    [InlineData("Ctrl+8", Control, Keys.D8)] // was Ctrl+Backspace
    [InlineData("Ctrl+Alt+5", Control | Alt, Keys.D5)] // was a mouse button
    [InlineData("Ctrl+0", Control, Keys.D0)] // was nothing
    [InlineData("F9", 0u, Keys.F9)]
    [InlineData("Shift+Insert", Shift, Keys.Insert)]
    [InlineData("Ctrl+Oemtilde", Control, Keys.Oemtilde)]
    public void A_hotkey_is_read(string text, uint modifiers, Keys key)
    {
        Assert.True(HotkeyRules.TryParse(text, out uint mods, out Keys k));
        Assert.Equal((modifiers, key), (mods, k));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("none")]
    [InlineData("Alt")]
    [InlineData("Alt+")]
    [InlineData("X")] // no X in any program any more
    [InlineData("9")]
    [InlineData("Space")]
    [InlineData("Shift+A")] // no capital A
    [InlineData("Shift+Oemcomma")]
    [InlineData("Alt+12")] // a number isn't a key's name: 12 is Clear
    [InlineData("Alt+0x41")]
    [InlineData("Alt+-1")]
    [InlineData("Alt+65,1")]
    [InlineData("Alt+A,B")] // two names make a third key's number
    [InlineData("Alt+ControlKey")]
    [InlineData("Ctrl+Alt+XButton1")]
    [InlineData("Alt+LButton")]
    [InlineData("Alt+Nonsense")]
    [InlineData("Alt+KeyCode")]
    public void What_can_t_be_a_hotkey_is_refused(string? text)
    {
        Assert.False(HotkeyRules.TryParse(text, out uint mods, out Keys key));
        Assert.Equal((0u, Keys.None), (mods, key));
    }

    /// <summary>Every key there is, with every combination of modifiers: what the box lets through is read back as the same key.</summary>
    [Fact]
    public void Every_key_the_box_takes_comes_back_as_itself()
    {
        int taken = 0;
        for (int code = 0; code <= 0xFF; code++)
        {
            for (uint mods = 0; mods <= (Alt | Control | Shift | Win); mods++)
            {
                if (!HotkeyRules.IsUsable<Keys>(mods, code)) continue;
                taken++;
                string text = HotkeyRules.Format(mods, (Keys)code);
                Assert.True(HotkeyRules.TryParse(text, out uint m, out Keys k), text);
                Assert.True((mods, (Keys)code) == (m, k), $"{text} came back as {HotkeyRules.Format(m, k)}");
            }
        }
        Assert.True(taken > 1500, taken.ToString());
    }

    [Fact]
    public void Letters_digits_signs_and_the_number_pad_need_more_than_Shift()
    {
        foreach (var key in new[] { Keys.A, Keys.Z, Keys.D0, Keys.D9, Keys.Space, Keys.Tab, Keys.Enter, Keys.Back, Keys.NumPad0, Keys.Divide, Keys.OemPeriod, Keys.OemBackslash })
        {
            Assert.False(HotkeyRules.IsUsable<Keys>(0, (int)key), key.ToString());
            Assert.False(HotkeyRules.IsUsable<Keys>(Shift, (int)key), key.ToString());
            foreach (uint m in new[] { Alt, Control, Win, Shift | Alt }) Assert.True(HotkeyRules.IsUsable<Keys>(m, (int)key), key.ToString());
        }
        foreach (var key in new[] { Keys.F1, Keys.F12, Keys.F24 }) Assert.True(HotkeyRules.IsUsable<Keys>(0, (int)key), key.ToString());
    }

    [Fact]
    public void No_key_is_no_text() => Assert.Equal("", HotkeyRules.Format(Alt, Keys.None));
}
