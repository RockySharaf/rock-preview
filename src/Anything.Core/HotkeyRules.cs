namespace Anything.Core;

/// <summary>
/// The global hotkey as text, "Ctrl+Alt+Shift+Win+F": modifiers in any order, the key last. The keys go by their names in
/// <c>TKey</c>, WinForms' Keys (which Core doesn't know), except the digits, which are written as they are typed.
/// </summary>
public static class HotkeyRules
{
    /// <summary>RegisterHotKey's flags for the modifiers.</summary>
    public const uint Alt = 1, Control = 2, Shift = 4, Win = 8;

    const int VkD0 = 0x30, VkF1 = 0x70, VkF24 = 0x87;

    /// <summary>Reads a hotkey; false, with nothing in it, for text that isn't one <see cref="IsUsable"/> as a hotkey.</summary>
    public static bool TryParse<TKey>(string? text, out uint modifiers, out TKey key) where TKey : struct, Enum
    {
        modifiers = 0;
        key = default;
        uint mods = 0;
        int code = 0;
        foreach (string p in (text ?? "").Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            switch (p.ToLowerInvariant())
            {
                case "ctrl": case "control": mods |= Control; break;
                case "alt": mods |= Alt; break;
                case "shift": mods |= Shift; break;
                case "win": case "windows": mods |= Win; break;
                default:
                    if (KeyCode<TKey>(p) is not { } k) return false;
                    code = k;
                    break;
            }
        }
        if (!IsUsable<TKey>(mods, code)) return false;
        modifiers = mods;
        key = (TKey)Enum.ToObject(typeof(TKey), code);
        return true;
    }

    /// <summary>
    /// The key a name stands for. A digit is its own key: Enum.TryParse reads any number as a value of the enum, so "9" came
    /// out as key 9, which is Tab, and Alt+9 took Alt+Tab. Names only, therefore, and none but the enum's.
    /// </summary>
    static int? KeyCode<TKey>(string name) where TKey : struct, Enum
    {
        if (name.Length == 1 && char.IsAsciiDigit(name[0])) return VkD0 + (name[0] - '0');
        return name.All(char.IsAsciiLetterOrDigit) && char.IsAsciiLetter(name[0]) && Enum.TryParse(name, ignoreCase: true, out TKey key)
            ? Convert.ToInt32(key) : null;
    }

    /// <summary>The text <see cref="TryParse"/> reads back; empty for no key.</summary>
    public static string Format<TKey>(uint modifiers, TKey key) where TKey : struct, Enum
    {
        int code = Convert.ToInt32(key);
        if (code == 0) return "";
        var parts = new List<string>();
        if ((modifiers & Control) != 0) parts.Add("Ctrl");
        if ((modifiers & Alt) != 0) parts.Add("Alt");
        if ((modifiers & Shift) != 0) parts.Add("Shift");
        if ((modifiers & Win) != 0) parts.Add("Win");
        parts.Add(code is >= VkD0 and <= VkD0 + 9 ? ((char)code).ToString() : key.ToString());
        return string.Join('+', parts);
    }

    /// <summary>
    /// Whether Windows may be asked for it: a key of the keyboard with Ctrl, Alt, Shift or the Windows key, or a function key
    /// by itself. Any other key alone would stop working in every program, and so would capital letters with Shift alone.
    /// </summary>
    public static bool IsUsable<TKey>(uint modifiers, int code) where TKey : struct, Enum =>
        // 1 to 6 are the mouse's buttons, but for 3, Ctrl+Break.
        code is 3 or > 6 and < 255 && Enum.IsDefined((TKey)Enum.ToObject(typeof(TKey), code)) && !IsModifierKey(code)
        && ((modifiers & (Alt | Control | Win)) != 0 || (modifiers & Shift) != 0 && !Types(code) || code is >= VkF1 and <= VkF24);

    /// <summary>A key that types, with Shift too: letters, digits, signs, the number pad, Space, Tab, Enter and Backspace.</summary>
    static bool Types(int code) =>
        code is 0x08 or 0x09 or 0x0D or 0x20 or >= VkD0 and <= 0x5A or >= 0x60 and <= 0x6F or >= 0xBA and <= 0xE2;

    /// <summary>Shift, Ctrl, Alt and the Windows key themselves, either side's: held with another key, never the key.</summary>
    public static bool IsModifierKey(int code) => code is >= 0x10 and <= 0x12 or 0x5B or 0x5C or >= 0xA0 and <= 0xA5;
}
