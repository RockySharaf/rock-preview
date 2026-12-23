using System.Globalization;
using System.Text;

namespace Anything.Core.Phone;

/// <summary>
/// The head of an HTTP/1.1 request, read strictly. Whatever two programs could read in two ways (a second length, a line
/// ended by half a line break, a folded header) is refused, never guessed at: that is what request smuggling lives on.
/// </summary>
internal sealed class PhoneRequest
{
    /// <summary>The most a head may be, in bytes and in headers.</summary>
    public const int MaxHead = 16 * 1024, MaxHeaders = 64;

    readonly Dictionary<string, string> _headers = new(StringComparer.OrdinalIgnoreCase);

    PhoneRequest(string method, string target)
    {
        Method = method;
        int query = target.IndexOf('?');
        (string path, Query) = query < 0 ? (target, "") : (target[..query], target[(query + 1)..]);
        int next = path.IndexOf('/', 1);
        (Code, Rest) = next < 0 ? (path[1..], "") : (path[1..next], path[next..]);
    }

    public string Method { get; }

    /// <summary>The address's first part, where the code belongs: "abc" of "/abc/list?v=2".</summary>
    public string Code { get; }

    /// <summary>What follows it: "/list" of "/abc/list?v=2". As it came: nothing in our addresses needs decoding.</summary>
    public string Rest { get; }

    /// <summary>What follows the question mark, or "".</summary>
    public string Query { get; }

    /// <summary>How much follows the head; null when it doesn't say.</summary>
    public long? ContentLength { get; private set; }

    /// <summary>A header's value, or null.</summary>
    public string? this[string name] => _headers.GetValueOrDefault(name);

    /// <summary>
    /// How long the head at the start of <paramref name="bytes"/> is, its blank line included; 0 while it isn't whole, and
    /// -1 when it can't become one: a line break that is only half there, or a NUL. What came before
    /// <paramref name="looked"/> was looked at already.
    /// </summary>
    public static int HeadLength(ReadOnlySpan<byte> bytes, int looked)
    {
        for (int i = Math.Max(0, looked - 1); i < bytes.Length; i++) // the last one looked at may have been a CR
        {
            byte b = bytes[i];
            if (b == 0) return -1;
            if (b == '\r' && i + 1 < bytes.Length && bytes[i + 1] != '\n') return -1;
            if (b != '\n') continue;
            if (i == 0 || bytes[i - 1] != '\r') return -1;
            if (i >= 3 && bytes[i - 2] == '\n') return i + 1;
        }
        return 0;
    }

    /// <summary>The request a whole head is; null when it isn't a proper one, and the status to say so with.</summary>
    public static PhoneRequest? Parse(ReadOnlySpan<byte> head, out int refusal)
    {
        refusal = 400;
        string[] lines = Encoding.Latin1.GetString(head[..^4]).Split("\r\n");
        string[] first = lines[0].Split(' ');
        if (first.Length != 3 || !IsToken(first[0]) || !first[1].StartsWith('/') || first[1].Any(c => c is <= ' ' or > '~')) return null;
        if (first[2] != "HTTP/1.1")
        {
            if (first[2].StartsWith("HTTP/", StringComparison.Ordinal)) refusal = 505;
            return null;
        }
        if (lines.Length - 1 > MaxHeaders)
        {
            refusal = 431;
            return null;
        }
        var request = new PhoneRequest(first[0], first[1]);
        foreach (string line in lines.AsSpan(1))
        {
            int colon = line.IndexOf(':');
            if (colon < 0) return null;
            string name = line[..colon], value = line[(colon + 1)..].Trim(' ', '\t');
            if (!IsToken(name)) return null; // also a folded line, and a space before the colon
            if (value.Any(c => c < ' ' && c != '\t' || c == '\x7f')) return null;
            if (request._headers.TryAdd(name, value)) continue;
            if (name.ToLowerInvariant() is "host" or "content-length" or "origin") return null; // which of the two?
            request._headers[name] += ", " + value;
        }
        if (request["Host"] is null || request["Transfer-Encoding"] is not null) return null;
        if (request["Content-Length"] is { } length)
        {
            if (length.Length is 0 or > 18 || !length.All(char.IsAsciiDigit)) return null;
            request.ContentLength = long.Parse(length, CultureInfo.InvariantCulture);
        }
        return request;
    }

    /// <summary>A name of HTTP's own: a method, a header's name.</summary>
    static bool IsToken(string s) => s.Length > 0 && s.All(c => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c));
}
