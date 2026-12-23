using Anything.Core;

namespace Anything;

/// <summary>Global hotkey text format: "Ctrl+Alt+Shift+Win+F" (<see cref="HotkeyRules"/>), with WinForms' keys.</summary>
internal static class Hotkey
{
    public static bool TryParse(string? text, out uint modifiers, out Keys key) => HotkeyRules.TryParse(text, out modifiers, out key);

    public static string Format(uint modifiers, Keys key) => HotkeyRules.Format(modifiers, key);

    /// <summary>Whether it can be the hotkey: not a key alone, which would stop working in every program.</summary>
    public static bool IsUsable(uint modifiers, Keys key) => HotkeyRules.IsUsable<Keys>(modifiers, (int)key);

    public static bool IsModifierKey(Keys k) => HotkeyRules.IsModifierKey((int)k);
}
