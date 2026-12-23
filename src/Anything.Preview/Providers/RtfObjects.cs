using System;
using System.Collections.Generic;
using System.Text;

namespace Anything.Preview;

/// <summary>
/// Takes embedded and linked objects out of RTF before RichEdit gets it. An object is a piece of another program's file,
/// and to load one Windows starts that program's component inside Rock Preview: a downloaded .rtf could choose which. The
/// picture or text saved with an object (its \result) stays, so the document still looks as it should.
/// </summary>
internal static class RtfObjects
{
    /// <summary>What is kept of the rest of a group.</summary>
    private enum Keep : byte
    {
        All,
        /// <summary>After \object: only a group that starts with \result.</summary>
        Result,
        /// <summary>A group inside an object, before its first word: everything if that is \result, else nothing.</summary>
        IfResult,
        Nothing,
    }

    /// <summary>
    /// The RTF without its objects, and without what follows its last brace. One that ends early (a large file is cut) has
    /// its groups closed, since RichEdit refuses it otherwise.
    /// </summary>
    internal static string Remove(string rtf)
    {
        StringBuilder? clean = null; // made for the first piece left out: most files have none
        int from = 0;                // while all is kept: where the text not yet in "clean" starts
        var outer = new Stack<(Keep Keep, bool Opened)>(); // the groups around this one
        var keep = Keep.All;
        bool opened = false;         // this group's opening brace was kept, so its closing one is too
        int star = -1;               // a \* right before this word: it belongs to the word
        int half = -1;               // a word or symbol the text ends with: it may be cut
        bool unended = false;        // the last thing kept is a word that no space ends

        void Take(int to) => (clean ??= new StringBuilder()).Append(rtf, from, to - from);

        // Leaves out a piece of a group that goes on; the word before it must not run into the text after it.
        void Skip(int start, int next)
        {
            Take(start);
            if (unended) clean!.Append(' ');
            unended = false;
            from = next;
        }

        int i = 0;
        while (i < rtf.Length)
        {
            char c = rtf[i];
            if (c is '\r' or '\n') { i++; continue; } // they mean nothing in RTF
            if (c == '{')
            {
                if (keep == Keep.IfResult) keep = Keep.Nothing;
                outer.Push((keep, opened));
                opened = keep == Keep.All;
                if (keep == Keep.Result) keep = Keep.IfResult;
                star = -1;
                unended = false;
                i++;
                continue;
            }
            if (c == '}')
            {
                bool closing = opened;
                if (closing && keep != Keep.All) from = i; // the brace itself, after what was left out
                i++;
                if (outer.Count == 0) break;
                (keep, opened) = outer.Pop();
                if (closing && keep != Keep.All) Take(i); // an object's result ends, the object goes on
                star = -1;
                unended = false;
                if (outer.Count == 0) break;
                continue;
            }

            int start = i++;
            if (c != '\\')
            {
                if (keep == Keep.IfResult) keep = Keep.Nothing;
                star = -1;
                unended = false;
                continue;
            }
            int letters = i;
            while (i < rtf.Length && char.IsAsciiLetter(rtf[i])) i++;
            var word = rtf.AsSpan(letters, i - letters);
            if (word.IsEmpty)
            {
                // A symbol: the backslash and one character, and the two digits of \'hh.
                char symbol = i < rtf.Length ? rtf[i++] : '\0';
                for (int n = 0; symbol == '\'' && n < 2 && i < rtf.Length && char.IsAsciiHexDigit(rtf[i]); n++) i++;
                if (i == rtf.Length) half = start;
                if (keep == Keep.IfResult && symbol != '*') keep = Keep.Nothing;
                star = symbol == '*' ? start : -1;
                unended = false;
                continue;
            }
            int digits = i;
            if (i < rtf.Length && rtf[i] == '-') i++;
            while (i < rtf.Length && char.IsAsciiDigit(rtf[i])) i++;
            var number = rtf.AsSpan(digits, i - digits);
            if (i == rtf.Length) half = start;
            bool space = i < rtf.Length && rtf[i] == ' ';
            if (space) i++;

            if (Is(word, "bin"))
            {
                // Raw bytes, where a brace is no brace: left out, so that RichEdit cannot read them another way.
                if (long.TryParse(number, out long bytes) && bytes > 0) i += (int)Math.Min(bytes, rtf.Length - i);
                if (keep == Keep.All) Skip(start, i);
                else if (keep == Keep.IfResult) keep = Keep.Nothing;
            }
            else if (keep == Keep.IfResult)
            {
                keep = Is(word, "result") ? Keep.All : Keep.Nothing;
                if (keep == Keep.All)
                {
                    clean!.Append('{');
                    from = i;
                    opened = true;
                }
            }
            else if (keep == Keep.All)
            {
                if (IsObject(word))
                {
                    Take(star >= 0 ? star : start);
                    keep = Is(word, "object") ? Keep.Result : Keep.Nothing;
                }
                // An object's size and the like. RichEdit also refuses a file with a \result that belongs to no object.
                else if (word.StartsWith("obj", StringComparison.OrdinalIgnoreCase) || Is(word, "result")) Skip(start, i);
                else unended = !space;
            }
            star = -1;
        }
        if (outer.Count > 0)
        {
            if (keep == Keep.All) Take(half >= from ? half : i);
            for (; outer.Count > 0; (keep, opened) = outer.Pop())
                if (opened) (clean ??= new StringBuilder()).Append('}');
            return clean!.ToString();
        }
        if (clean == null) return i < rtf.Length ? rtf[..i] : rtf;
        if (keep == Keep.All) Take(i);
        return clean.ToString();
    }

    private static bool Is(ReadOnlySpan<char> word, string name) => word.Equals(name, StringComparison.OrdinalIgnoreCase);

    /// <summary>The words that start an object or one of its parts: the rest of their group belongs to them.</summary>
    private static bool IsObject(ReadOnlySpan<char> word) =>
        Is(word, "object") || Is(word, "objdata") || Is(word, "objclass") || Is(word, "objname") || Is(word, "objalias")
        || Is(word, "objsect") || Is(word, "objtime") || Is(word, "oleclsid");
}
