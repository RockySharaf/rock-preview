using System.Globalization;

namespace Anything.Core.Phone;

/// <summary>A file or folder offered to the phone, which knows it by <see cref="Id"/> only, never by its path. A folder's size is -1.</summary>
public sealed record PhoneOffer(string Id, string Path, string Name, bool IsFolder, long Size)
{
    /// <summary>It is no longer where it was.</summary>
    public bool Gone { get; init; }

    /// <summary>The phone has had all of it.</summary>
    public bool Sent { get; init; }
}

/// <summary>A file that came from the phone, and where it is now.</summary>
public sealed record PhoneArrival(string Path, long Size)
{
    public string Name => System.IO.Path.GetFileName(Path);
}

/// <summary>What the window shows of the phone's server at one moment.</summary>
/// <param name="Url">The address in the QR code; null while nothing is listening.</param>
/// <param name="State">One line saying what goes on.</param>
/// <param name="Connected">Whether a phone has used the code.</param>
/// <param name="Offers">Replaced, never changed: another list means another content. So is <paramref name="Arrivals"/>.</param>
public sealed record PhoneView(string? Url, string State, bool Connected, IReadOnlyList<PhoneOffer> Offers, IReadOnlyList<PhoneArrival> Arrivals);

/// <summary>
/// A file on its way, for the line that says so. <paramref name="offer"/>: the id of the one that goes to the phone, null
/// for one that comes from it. A folder's .zip has no known size: -1.
/// </summary>
internal sealed class PhoneTransfer(Action cut, string? offer, string name, long total)
{
    long _done;

    public string? Offer { get; } = offer;
    public bool ToPc => Offer is null;
    public string Name { get; } = name;
    public long Total { get; } = total;

    /// <summary>How far into the file it is.</summary>
    public long Done { get => Volatile.Read(ref _done); set => Volatile.Write(ref _done, value); }

    /// <summary>Ends it now.</summary>
    public void Cut() => cut();
}

/// <summary>The words of the line that says what goes on.</summary>
internal static class PhoneStatus
{
    public const string Waiting = "Waiting for a phone";

    /// <summary>"Getting IMG_2041.HEIC, 45%"; what the phone sends first, as nothing else shows it on this PC yet.</summary>
    public static string Moving(IReadOnlyList<PhoneTransfer> transfers)
    {
        var t = transfers.FirstOrDefault(t => t.ToPc) ?? transfers[0];
        string far = t.Total < 0 ? Megabytes(t.Done) : t.Total == 0 ? "100%" : t.Done * 100 / t.Total + "%";
        return $"{(t.ToPc ? "Getting" : "Sending")} {t.Name}, {far}" + (transfers.Count > 1 ? $" (and {transfers.Count - 1} more)" : "");
    }

    static string Megabytes(long bytes) => (bytes / 1048576.0).ToString("0.0", CultureInfo.CurrentCulture) + " MB";

    /// <summary>"Sent Photos.zip, without a.txt, b.txt and 3 more: links, or files that couldn't be read".</summary>
    public static string Sent(string name, IReadOnlyList<string> leftOut)
    {
        if (leftOut.Count == 0) return "Sent " + name;
        const int named = 3;
        string names = string.Join(", ", leftOut.Take(named).Select(n => PhoneNames.ForShowing(n[(n.LastIndexOf('/') + 1)..])));
        if (leftOut.Count > named) names += $" and {leftOut.Count - named} more";
        return $"Sent {name}, without {names}: links, or files that couldn't be read";
    }

    /// <summary>
    /// What to call the phone, from what its browser says of itself. Only ever one of these words, never the browser's
    /// own: that text is the phone's to choose.
    /// </summary>
    public static string Device(string? userAgent)
    {
        bool Has(string word) => userAgent is not null && userAgent.Contains(word, StringComparison.Ordinal);
        if (Has("iPhone")) return "iPhone";
        if (Has("iPad")) return "iPad";
        if (Has("Android")) return Has("Mobile") ? "Android phone" : "Android tablet";
        if (Has("Macintosh")) return "iPad or Mac"; // an iPad says it is a Mac
        return Has("Windows") || Has("Linux") || Has("CrOS") ? "a computer" : "a phone";
    }
}
