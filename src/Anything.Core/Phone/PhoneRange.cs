using System.Globalization;

namespace Anything.Core.Phone;

/// <summary>
/// The part of a file a phone asks for: Safari plays a video only from a server that sends parts, and a download broken
/// off goes on from where it was.
/// </summary>
internal static class PhoneRange
{
    /// <summary>
    /// What to send of a file <paramref name="length"/> bytes long for a Range header: the status (206 for a part, 200 for
    /// all of it, 416 when the part isn't there), where it starts and how long it is. A header that isn't one simple range
    /// of bytes counts as none, as the standard has it.
    /// </summary>
    public static (int Status, long Start, long Count) Read(string? range, long length)
    {
        var all = (200, 0L, length);
        if (range is null || !range.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return all;
        string part = range["bytes=".Length..];
        int dash = part.IndexOf('-');
        if (dash < 0 || !TryNumber(part[..dash], out long? first) || !TryNumber(part[(dash + 1)..], out long? last)) return all;
        if (first is { } start)
        {
            if (last < start) return all;
            if (start >= length) return (416, 0, 0);
            return (206, start, Math.Min(last ?? long.MaxValue, length - 1) - start + 1);
        }
        if (last is not { } fromEnd) return all; // "-" alone
        fromEnd = Math.Min(fromEnd, length);
        return fromEnd == 0 ? (416, 0, 0) : (206, length - fromEnd, fromEnd);
    }

    /// <summary>A number of digits only, or nothing at all (null).</summary>
    static bool TryNumber(string s, out long? value)
    {
        value = null;
        if (s.Length == 0) return true;
        if (s.Length > 18 || !s.All(char.IsAsciiDigit)) return false;
        value = long.Parse(s, CultureInfo.InvariantCulture);
        return true;
    }

    /// <summary>
    /// Adds a part that arrived to those that did, kept in order and joined where they meet. A download can come in many
    /// parts, some at the same time; the file has arrived once they make one from its start to its end.
    /// </summary>
    public static void Join(List<(long Start, long End)> parts, long start, long end)
    {
        int at = 0;
        while (at < parts.Count && parts[at].End < start) at++;
        while (at < parts.Count && parts[at].Start <= end)
        {
            (start, end) = (Math.Min(start, parts[at].Start), Math.Max(end, parts[at].End));
            parts.RemoveAt(at);
        }
        parts.Insert(at, (start, end));
    }
}
