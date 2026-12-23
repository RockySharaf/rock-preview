using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace Anything.Preview;

/// <summary>
/// RTF as RichEdit reads it, piece by piece. It reads on the window's thread, and some files keep it busy for minutes: each
/// field or nested table row can take longer than the one before. Past a time limit, or past the length wanted, the rest is
/// left out and the open groups are closed, as for a file that ends early (<see cref="RtfObjects.Remove"/>, whose result
/// this expects).
/// </summary>
internal sealed class RtfStream(string rtf, int limitMs, int length = int.MaxValue) : Stream
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private int _at, _open;

    /// <summary>What was handed out, when that wasn't all of it; otherwise null.</summary>
    public string? Cut { get; private set; }

    /// <summary>It was cut because the time was up.</summary>
    public bool OutOfTime { get; private set; }

    public override int Read(byte[] buffer, int offset, int count)
    {
        // The first piece always goes out: without it there is no document. RichTextBox looks at the first five bytes before.
        if (Cut == null && _at > 5 && _at < rtf.Length)
        {
            OutOfTime = _clock.ElapsedMilliseconds >= limitMs;
            if (OutOfTime || _at >= length) Cut = rtf[.._at] + new string('}', _open);
        }
        string from = Cut ?? rtf;
        int end = _at;
        // Whole words and symbols only, so that it can stop after any piece; a "word" longer than the piece is no RTF.
        while (end < from.Length && end - _at < count)
        {
            int next = After(from, end);
            if (next - _at > count)
            {
                if (end == _at) end = _at + count;
                break;
            }
            if (from[end] == '{') _open++;
            else if (from[end] == '}') _open--;
            end = next;
        }
        int n = Encoding.Latin1.GetBytes(from, _at, end - _at, buffer, offset);
        _at = end;
        return n;
    }

    /// <summary>Where the brace, character, word or symbol at <paramref name="i"/> ends.</summary>
    private static int After(string s, int i)
    {
        if (s[i++] != '\\' || i == s.Length) return i;
        if (!char.IsAsciiLetter(s[i])) return Math.Min(s.Length, s[i] == '\'' ? i + 3 : i + 1);
        while (i < s.Length && (char.IsAsciiLetterOrDigit(s[i]) || s[i] == '-')) i++;
        return i;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();

    /// <summary>RichTextBox reads the first few bytes, to see that they are RTF, and starts again.</summary>
    public override long Position
    {
        get => _at;
        set
        {
            if (value != 0) throw new NotSupportedException();
            _at = _open = 0;
            _clock.Restart();
        }
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
