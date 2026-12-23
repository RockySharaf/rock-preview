using System.Globalization;
using System.Text;

namespace Anything.Core.Phone;

/// <summary>
/// File names that cross between a phone and this PC. One the phone sends is only ever a name, whatever it holds: no
/// folder, no character Windows gives a meaning to, no device ("CON"), none of the characters that turn text around so
/// "gpj.exe" reads "exe.jpg". One the PC sends goes in a header without being able to end it.
/// </summary>
internal static class PhoneNames
{
    /// <summary>The longest name a received file gets, its extension included.</summary>
    public const int MaxLength = 200;

    /// <summary>What follows the last dot is the extension when it is no longer than this; otherwise the dot is just part of the name.</summary>
    const int LongestExtension = 20;

    /// <summary>A header value back to the text the phone's page percent-encoded (as UTF-8); null when it isn't that.</summary>
    public static string? FromHeader(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        var bytes = new byte[value.Length];
        int n = 0;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c is <= ' ' or > '~') return null; // the page encodes everything else
            if (c != '%') { bytes[n++] = (byte)c; continue; }
            if (i + 2 >= value.Length || !char.IsAsciiHexDigit(value[i + 1]) || !char.IsAsciiHexDigit(value[i + 2])) return null;
            bytes[n++] = Convert.ToByte(value.Substring(i + 1, 2), 16);
            i += 2;
        }
        try { return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes, 0, n); }
        catch (DecoderFallbackException) { return null; }
    }

    /// <summary>
    /// The name a file the phone sent is saved under, whatever the phone called it: at most <paramref name="max"/>
    /// characters with its extension kept, and "file" when nothing of the name can be.
    /// </summary>
    public static string ForSaving(string name, int max = MaxLength)
    {
        name = Composed(name[(name.LastIndexOfAny(['/', '\\']) + 1)..]);
        var kept = new StringBuilder(name.Length);
        foreach (var rune in name.EnumerateRunes())
            if (!ShowsNothing(rune)) kept.Append(rune.IsBmp && RenameRules.ForbiddenCharacters.Contains((char)rune.Value) ? "_" : rune.ToString());
        string safe = Shortened(Trimmed(kept.ToString()), max);
        if (safe.Length == 0) return "file";
        if (IsDevice(safe)) safe = Shortened("_" + safe, max);
        return Harmless(safe, max);
    }

    /// <summary>The name for the <paramref name="copy"/>-th file called this: "photo (2).jpg". The first keeps its own.</summary>
    public static string Numbered(string name, int copy)
    {
        if (copy < 2) return name;
        string extension = Extension(name);
        return string.Create(CultureInfo.InvariantCulture, $"{name[..^extension.Length]} ({copy}){extension}");
    }

    /// <summary>A name as the phone's page and the window show it: nothing in it turns the text around or ends the line.</summary>
    public static string ForShowing(string name)
    {
        var shown = new StringBuilder(name.Length);
        foreach (var rune in name.EnumerateRunes()) // half a surrogate pair becomes the replacement character
            if (!ShowsNothing(rune)) shown.Append(rune.ToString());
        return shown.ToString();
    }

    /// <summary>
    /// The Content-Disposition of a file the phone saves, or only opens: its name in plain ASCII for old readers, and as it
    /// is for all others (RFC 6266), with everything that could end the value or the header encoded.
    /// </summary>
    public static string Disposition(string name, bool open)
    {
        name = ForShowing(name);
        var plain = new StringBuilder(name.Length);
        foreach (var rune in name.EnumerateRunes())
            plain.Append(rune.Value is >= ' ' and <= '~' and not ('"' or '\\' or '%' or ';') ? (char)rune.Value : '_');
        var encoded = new StringBuilder(name.Length);
        foreach (byte b in Encoding.UTF8.GetBytes(name))
        {
            if (char.IsAsciiLetterOrDigit((char)b) || (char)b is '-' or '.' or '_' or '~') encoded.Append((char)b);
            else encoded.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return $"{(open ? "inline" : "attachment")}; filename=\"{plain}\"; filename*=UTF-8''{encoded}";
    }

    /// <summary>
    /// Control characters, and those that show nothing but set the direction of what follows (the bidirectional controls)
    /// or end the line; a stray byte order mark too.
    /// </summary>
    static bool ShowsNothing(Rune rune) => Rune.IsControl(rune)
        || rune.Value is 0x061C or 0x200E or 0x200F or (>= 0x2028 and <= 0x202E) or (>= 0x2066 and <= 0x2069) or 0xFEFF;

    /// <summary>Accents joined to their letters, as Windows writes them: an iPhone can send them apart, and a search for the name would miss it.</summary>
    static string Composed(string name)
    {
        try { return name.Normalize(NormalizationForm.FormC); }
        catch (ArgumentException) { return name; } // half a character somewhere
    }

    /// <summary>Without spaces around it or dots at its end, which Windows drops by itself: "a.exe." would become "a.exe".</summary>
    static string Trimmed(string name)
    {
        int end = name.Length;
        while (end > 0 && (name[end - 1] == '.' || char.IsWhiteSpace(name[end - 1]))) end--;
        return name[..end].TrimStart();
    }

    /// <summary>At most <paramref name="max"/> characters, taken off the end of the name before its extension.</summary>
    static string Shortened(string name, int max)
    {
        if (name.Length <= max) return name;
        string extension = Extension(name);
        int length = max - extension.Length;
        if (char.IsHighSurrogate(name[length - 1])) length--; // never half a character
        return Trimmed(name[..length]) + extension;
    }

    /// <summary>The extension with its dot, or "": there is none, the name is nothing else, or it is no extension's length.</summary>
    static string Extension(string name)
    {
        int dot = name.LastIndexOf('.');
        return dot > 0 && name.Length - dot <= LongestExtension ? name[dot..] : "";
    }

    /// <summary>
    /// Whether Windows takes the name for a device, with any extension: CON, NUL, COM1 (and with the superscript digits
    /// it counts as digits), "aux.txt", "con .txt".
    /// </summary>
    static bool IsDevice(string name)
    {
        int dot = name.IndexOf('.');
        string stem = (dot < 0 ? name : name[..dot]).TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") return true;
        return stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
            && (char.IsAsciiDigit(stem[3]) || stem[3] is '\u00B9' or '\u00B2' or '\u00B3');
    }

    /// <summary>
    /// Windows acts on some files just because their folder is shown, with nobody opening them: it reads the icon or the
    /// place they name, which can be on somebody else's server. As browsers do, such a file is saved under an extension
    /// that means nothing: "desktop.ini_", "site.url_".
    /// </summary>
    static string Harmless(string name, int max)
    {
        string extension = Path.GetExtension(name).ToLowerInvariant();
        if (extension.StartsWith(".{", StringComparison.Ordinal)) // a class of the shell's: "photos.{...}"
            return string.Concat(name.AsSpan(0, name.Length - extension.Length), "._", name.AsSpan(name.Length - extension.Length + 2));
        bool acts = name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)
            || extension is ".lnk" or ".url" or ".scf" or ".local" or ".library-ms" or ".searchconnector-ms" or ".search-ms";
        return acts ? Shortened(name + "_", max) : name;
    }
}
