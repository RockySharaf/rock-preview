using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Anything.Preview;
using Anything.Preview.Interop;
using Anything.Preview.UI;

namespace Anything.Tests.Content.Preview;

/// <summary>
/// An RTF file can carry objects: pieces of other programs' files, which Windows loads with those programs' components.
/// The preview shows the picture or text saved with an object and never lets RichEdit, or a previewer inside Rock
/// Preview, load one.
/// </summary>
public sealed class RtfObjectTests
{
    [Theory]
    [InlineData(@"{\rtf1\ansi one {\b two}\par \'e9 \u233? {\pict\pngblip 89504E47} three\par}")]
    [InlineData(@"{\rtf1 \{\\object\\objdata\} \\result}")] // only text that looks like it
    [InlineData("{\\rtf1 one\r\n{\\*\\generator Word;}two}\r\n")]
    public void Rtf_without_objects_stays_as_it_is(string rtf)
    {
        string clean = RtfObjects.Remove(rtf);
        Assert.Equal(rtf.TrimEnd(), clean);
        if (rtf.EndsWith('}')) Assert.Same(rtf, clean);
    }

    [Theory]
    // The picture or text saved with an object stays, its data and names go.
    [InlineData(@"{\rtf1 a {\object\objemb\objw90{\*\objclass X}{\*\objdata 01}{\result {\b shown}}} b}", @"{\rtf1 a {{{\b shown}}} b}")]
    [InlineData(@"{\rtf1 a {\object\objautlink{\*\objdata 01}} b}", @"{\rtf1 a {} b}")]
    [InlineData(@"{\rtf1 a {\OBJECT{\*\OBJDATA 01}{\RESULT c}} b}", @"{\rtf1 a {{c}} b}")]
    [InlineData("{\\rtf1 a {\\object\r\n{\\*\r\n\\objdata 01}\r\n{\r\n\\result c}} b}", @"{\rtf1 a {{c}} b}")]
    // Data without an object around it, and an object inside another's result.
    [InlineData(@"{\rtf1 a {\*\objdata 01} b}", @"{\rtf1 a {} b}")]
    [InlineData(@"{\rtf1 {\object{\*\objdata 01}{\result c{\object{\*\objdata 02}{\result d}}}}}", @"{\rtf1 {{c{{d}}}}}")]
    // Raw bytes may hold braces: they go, whatever they are.
    [InlineData(@"{\rtf1 a {\pict\pngblip\bin3 }{\} b}", @"{\rtf1 a {\pict\pngblip } b}")]
    [InlineData(@"{\rtf1 a \bin9 {\object }{\*\objdata 01} b}", @"{\rtf1 a }")]
    // What is left out must not join two pieces into a new word.
    [InlineData(@"{\rtf1 {\ob\objw5ject{\*\objdata 01}} b}", @"{\rtf1 {\ob ject{}} b}")]
    [InlineData(@"{\rtf1 {\ob\bin1 xject{\*\objdata 01}} b}", @"{\rtf1 {\ob ject{}} b}")]
    // Words that belong to an object, without one.
    [InlineData(@"{\rtf1 a\result b\objattph  c}", @"{\rtf1 ab c}")]
    // After the last brace there is nothing to show.
    [InlineData(@"{\rtf1 a}{\object{\*\objdata 01}}", @"{\rtf1 a}")]
    public void Objects_go_and_what_they_show_stays(string rtf, string expected) => Assert.Equal(expected, RtfObjects.Remove(rtf));

    [Theory]
    [InlineData(@"{\rtf1 a {\b b", @"{\rtf1 a {\b b}}")]
    [InlineData(@"{\rtf1 a {\object{\*\objdata 01", @"{\rtf1 a {}}")]
    [InlineData(@"{\rtf1 a {\object{\*\objdata 01}{\result c", @"{\rtf1 a {{c}}}")]
    [InlineData(@"{\rtf1 a\pa", @"{\rtf1 a}")] // the cut may have gone through the word: \par or \page, not \pa
    [InlineData(@"{\rtf1 a\", @"{\rtf1 a}")]
    [InlineData(@"{\rtf1 a\'4", @"{\rtf1 a}")]
    [InlineData(@"{\rtf1 a {\pict\bin99 12", @"{\rtf1 a {\pict }}")]
    public void A_file_that_ends_early_is_closed(string rtf, string expected) => Assert.Equal(expected, RtfObjects.Remove(rtf));

    [Fact]
    public void Groups_as_deep_as_a_file_can_be_are_no_trouble()
    {
        const int Deep = 1_000_000;
        string rtf = @"{\rtf1 " + new string('{', Deep) + @"\object{\*\objdata 01}";
        string clean = PreviewFixtures.Soon(() => RtfObjects.Remove(rtf));
        Assert.Equal(@"{\rtf1 " + new string('{', Deep) + new string('}', Deep + 1), clean);
    }

    [Fact]
    public void The_view_itself_refuses_objects_and_takes_pictures()
    {
        // Given to it as it is, without Remove: the view holds even if RTF ever reaches it another way.
        string made = Convert.ToHexString(OleObject(new Guid("5B0F2A11-7C1D-4E57-9B7E-0A1B2C3D4E5F"))); // no such class
        string raw = @"{\rtf1\ansi before {\object\objemb\objw500\objh500{\*\objclass Made.Up.1}{\*\objdata " + made + @"}{\result shown}} after\par}";
        string picture = @"{\rtf1\ansi before {\pict\dibitmap\picw1\pich1\picwgoal300\pichgoal300 " + Convert.ToHexString(OnePixel()) + @"} after\par}";
        PreviewFixtures.OnWindowThread(() =>
        {
            Assert.Equal(1, Objects(new RichTextBox { Rtf = raw })); // what an ordinary box does with this file
            Assert.Equal(0, Objects(Show(raw)));
            Assert.Equal(1, Objects(Show(picture)));
            var cleaned = Show(RtfObjects.Remove(raw));
            Assert.Equal("before shown after", cleaned.Text.Trim());
            Assert.Equal(0, Objects(cleaned));
        });
    }

    [Fact]
    public void A_file_too_large_to_read_whole_shows_its_beginning_not_its_code()
    {
        using var folder = new TempFolder();
        string path = folder.File("large.rtf", Encoding.ASCII.GetBytes(@"{\rtf1\ansi The beginning. {\object{\*\objdata " + new string('0', 9 << 20) + @"}{\result shown}} The end.}"));
        using var r = Render(path, handlers: false);
        Assert.Equal("RTF", r.Provider);
        Assert.Contains(r.Metadata, kv => kv.Key == "Shown" && kv.Value.StartsWith("first 8 MB of ", StringComparison.Ordinal));
        PreviewFixtures.OnWindowThread(() => Assert.Equal("The beginning.", Show(r.Rtf!).Text.Trim()));
    }

    [Theory]
    [InlineData(4096)]
    [InlineData(9)]
    [InlineData(17)]
    public void RichEdit_gets_whole_words_and_a_closed_document_when_time_is_up(int size)
    {
        string[] words = ["{", "\\b0", " ", "o", "n", "e", "\\'e9", "\\{", "\\par", "\r", "\n", "\\u-10179", "?", "}"];
        var stops = new Dictionary<int, int>(); // where a piece may end, and the groups open there
        var sb = new StringBuilder(@"{\rtf1");
        for (int i = 0, open = 1; i < 1000 * words.Length; i++)
        {
            string word = words[i % words.Length];
            open += word == "{" ? 1 : word == "}" ? -1 : 0;
            stops[sb.Append(word).Length] = open;
        }
        string rtf = sb.Append('}').ToString();
        var whole = new RtfStream(rtf, int.MaxValue);
        Assert.Equal(rtf, string.Concat(Pieces(whole)));
        Assert.Null(whole.Cut);
        whole.Position = 0; // RichTextBox looks at the first bytes, then starts again
        Assert.Equal(rtf, string.Concat(Pieces(whole)));

        var late = new RtfStream(rtf, 0);
        var got = Pieces(late);
        int first = got[0].Length;
        Assert.True(stops.TryGetValue(first, out int groups), got[0]);
        Assert.Equal(rtf[..first] + new string('}', groups), string.Concat(got));
        Assert.Equal(late.Cut, string.Concat(got));

        List<string> Pieces(RtfStream s)
        {
            var pieces = new List<string>();
            var buffer = new byte[size];
            for (int n; (n = s.Read(buffer, 0, size)) > 0;) pieces.Add(Encoding.Latin1.GetString(buffer, 0, n));
            return pieces;
        }
    }

    [Theory]
    [InlineData(@"\u1078?")]
    [InlineData(@"\u1078 ?")]
    [InlineData(@"\u-10179?\u-8704?")]
    [InlineData(@"\'82\'a0")]
    [InlineData("\\'82\u00a0")]
    [InlineData("\u0082\u00a0")]
    [InlineData(@"\uc2\u26085\'93\'fa")]
    public void RichEdit_takes_a_document_that_was_cut_in_the_middle_of_a_letter(string letter)
    {
        PreviewFixtures.OnWindowThread(() =>
        {
            using var box = new RichTextBox();
            for (int shift = 0; shift < letter.Length + 6; shift++)
            {
                string rtf = @"{\rtf1\ansi\ansicpg932\deff0{\fonttbl{\f0\fcharset128 MS Gothic;}}\f0 " + new string('x', shift) + ' ' + Many(i => $"{letter}{letter}{i} ", 40_000) + "}";
                using var stream = new RtfStream(rtf, 0);
                box.LoadFile(stream, RichTextBoxStreamType.RichText); // throws when RichEdit refuses it
                Assert.NotNull(stream.Cut);
                Assert.InRange(stream.Cut!.Length, 1000, 30_000);
                Assert.StartsWith(new string('x', shift) + ' ', box.Text);
            }
        });
    }

    [Theory]
    [InlineData("Съешь ещё этих мягких булок, номер ")]
    [InlineData("שלום עולם, זה עמוד מספר ")]
    [InlineData("Ελληνικά και 日本語 и 😀 ")]
    public void The_beginning_of_a_long_document_is_formatted_in_every_script(string text)
    {
        PreviewFixtures.OnWindowThread(() =>
        {
            for (int shift = 0; shift < 9; shift++)
            {
                using var view = new DocumentView { MaxWaitMs = -1 }; // everything is too slow
                view.SetDocument(new PreviewResult("a.docx", PreviewKind.Document, "test")
                {
                    Document = [new DocBlock(new string('x', shift)), .. Enumerable.Range(0, 4000).Select(i => new DocBlock($"{text}{i}"))],
                });
                Assert.True(view.CutShort);
                Assert.StartsWith($"{new string('x', shift)}\n{text}0\n{text}1\n", view.Text);
                Assert.DoesNotContain("\\", view.Text); // not its code
            }
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Another_search_shows_as_much_of_a_long_document_as_before(bool cut)
    {
        // Many matches at first and none further down: the colours take room in the part that is loaded.
        static IReadOnlyList<(int, int)> Every(string s, string what)
        {
            var found = new List<(int, int)>();
            for (int at = 0; (at = s.IndexOf(what, at, StringComparison.Ordinal)) >= 0; at += what.Length) found.Add((at, what.Length));
            return found;
        }
        PreviewFixtures.OnWindowThread(() =>
        {
            using var view = new DocumentView { MaxWaitMs = cut ? 0 : 60_000 };
            view.SetDocument(new PreviewResult("a.docx", PreviewKind.Document, "test")
            {
                Document = [.. Enumerable.Range(0, 30_000).Select(i => new DocBlock(i < 1000 ? $"oh no {i}" : $"{i} - {i}"))],
            });
            Assert.Equal(cut, view.CutShort);
            string shown = view.Text.TrimEnd();
            Assert.Equal(!cut, shown.EndsWith("29999 - 29999"));
            view.MaxWaitMs = cut ? 60_000 : 0; // the PC is less busy now, or busier
            foreach (string what in new[] { "o", "no 5", "", "9", "nowhere in it" })
            {
                view.Highlight(what == "" ? null : s => Every(s, what));
                Assert.Equal(cut, view.CutShort);
                Assert.StartsWith(shown, view.Text);
                Assert.InRange(view.Text.TrimEnd().Length, shown.Length, shown.Length + 20);
            }
        });
    }

    [Fact]
    public void The_same_text_reaches_as_far_whatever_is_coloured()
    {
        var blocks = Enumerable.Range(0, 300).Select(i => new DocBlock($@"x{{\highlight4 {i}}} \viewkind4 y")).ToArray();
        string plain = DocumentView.BuildRtf(blocks), coloured = DocumentView.BuildRtf(blocks, s => [(0, 1), (s.Length - 1, 1)]);
        Assert.True(coloured.Length > plain.Length + 300 * 28);
        for (int block = 0; block < 300; block += 7)
        {
            string End(string rtf) => rtf[..rtf.IndexOf($" {block}\\}}", StringComparison.Ordinal)] + "}";
            Assert.Equal(End(coloured).Length - 1, DocumentView.SameText(End(plain), coloured));
            Assert.Equal(End(plain).Length - 1, DocumentView.SameText(End(coloured), plain));
        }
    }

    [Fact]
    public void A_document_that_keeps_RichEdit_busy_is_cut()
    {
        // Each of these takes RichEdit a little longer than the one before: all of them, 13 seconds on a fast PC.
        string rtf = @"{\rtf1\ansi start " + string.Concat(Enumerable.Repeat(@"{\field{\fldrslt x}}", 50_000)) + "}";
        PreviewFixtures.OnWindowThread(() =>
        {
            using var box = new RichTextBox();
            using var stream = new RtfStream(rtf, 300);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            box.LoadFile(stream, RichTextBoxStreamType.RichText);
            Assert.InRange(clock.ElapsedMilliseconds, 0, 5000);
            Assert.NotNull(stream.Cut);
            Assert.StartsWith("start x", box.Text);
        });
    }

    [Fact]
    public void A_book_in_a_right_to_left_script_does_not_stop_the_window()
    {
        // RichEdit takes about 9 ms for a thousand of these letters, and again at every change of width: a million of them
        // kept the window waiting for half a minute.
        string word = string.Concat("שלום".Select(c => $@"\u{(int)c}?"));
        string rtf = @"{\rtf1\ansi\rtlpar\rtlch first " + Many(i => $"{word}{i} ", 6_000_000) + @"last\par}";
        PreviewFixtures.OnWindowThread(() =>
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            using var view = Show(rtf);
            Assert.InRange(clock.ElapsedMilliseconds, 0, 15_000); // about 1.5 s on a fast PC
            Assert.True(view.CutShort);
            Assert.StartsWith("first שלום0 שלום1 שלום2", view.Text);
            Assert.DoesNotContain("last", view.Text);
            Assert.InRange(view.TextLength, 5_000, 500_000);
        });
    }

    [Theory]
    [InlineData(100_000)] // goes in at once
    [InlineData(600_000)] // tried with its beginning first
    public void A_document_that_loads_quickly_is_shown_whole(int length)
    {
        string rtf = @"{\rtf1\ansi first " + new StringBuilder().Insert(0, @"words {\b and} more\par ", length / 23) + "last}";
        PreviewFixtures.OnWindowThread(() =>
        {
            using var view = new DocumentView { MaxWaitMs = 60_000 };
            view.SetDocument(new PreviewResult("test.rtf", PreviewKind.Document, "test") { Rtf = rtf });
            Assert.False(view.CutShort);
            Assert.EndsWith("last", view.Text);
        });
    }

    [Fact]
    public void The_next_document_is_whole_again_after_one_that_was_cut()
    {
        string rtf = @"{\rtf1\ansi " + new StringBuilder().Insert(0, @"words\par ", 60_000) + "last}";
        PreviewFixtures.OnWindowThread(() =>
        {
            using var view = new DocumentView { MaxWaitMs = -1 }; // everything is too slow
            view.SetDocument(new PreviewResult("a.rtf", PreviewKind.Document, "test") { Rtf = rtf });
            Assert.True(view.CutShort);
            Assert.StartsWith("words\nwords", view.Text);
            Assert.DoesNotContain("last", view.Text);
            view.SetDocument(new PreviewResult("b.rtf", PreviewKind.Document, "test") { Rtf = @"{\rtf1\ansi short}" });
            Assert.False(view.CutShort);
            Assert.Equal("short", view.Text);
        });
    }

    [Fact]
    public void A_paragraph_of_megabytes_is_cut()
    {
        string rtf = DocumentView.BuildRtf([new DocBlock(new string('a', 20 << 20)), new DocBlock("last")]);
        Assert.InRange(rtf.Length, 400_000, 401_000);
        Assert.Contains("(truncated)", rtf);
        Assert.DoesNotContain("last", rtf);
        rtf = DocumentView.BuildRtf([new DocBlock(new string('a', 400_000)), new DocBlock("")]);
        Assert.DoesNotContain("(truncated)", rtf);
    }

    [Theory]
    [InlineData(".rtf")]
    [InlineData(".doc")] // Word saves RTF under this name too
    public void Rtf_goes_to_a_previewer_in_a_process_of_its_own_or_to_none(string ext)
    {
        using var folder = new TempFolder();
        string path = folder.File("text" + ext, Encoding.ASCII.GetBytes(@"{\rtf1\ansi Hello.\par}"));
        using var r = Render(path, handlers: true);
        if (r.Kind == PreviewKind.HostedHandler) Assert.True(r.HandlerOutOfProcess); // depends on what this PC has
        else Assert.Equal("RTF", r.Provider);

        // Windows' XML document: every PC has it, and it only ever runs inside the program that asks for it.
        var inside = new Guid("2933BF90-7B36-11D2-B20E-00C04F983E60");
        PreviewFixtures.OnWindowThread(() =>
        {
            using var host = new PreviewHandlerHost();
            Assert.False(host.Load(path, inside));
            Assert.True(host.Started);
            Assert.False(host.Load(path, inside, outOfProcess: true));
            Assert.False(host.Started);
        });
    }

    static PreviewResult Render(string path, bool handlers) =>
        PreviewRenderer.RenderAsync(path, new Size(400, 300), new PreviewOptions { AllowHostedHandler = handlers }, CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>Pieces that differ, so that they fall differently everywhere a document can be cut.</summary>
    static string Many(Func<int, string> piece, int length)
    {
        var b = new StringBuilder();
        for (int i = 0; b.Length < length; i++) b.Append(piece(i));
        return b.ToString();
    }

    static DocumentView Show(string rtf)
    {
        var view = new DocumentView();
        view.SetDocument(new PreviewResult("a.rtf", PreviewKind.Document, "RTF") { Rtf = rtf });
        return view;
    }

    /// <summary>How many objects (pictures too) the box holds.</summary>
    static int Objects(RichTextBox box)
    {
        using (box)
        {
            SendMessageW(box.Handle, 0x400 + 60, 0, out IntPtr ole); // EM_GETOLEINTERFACE
            Assert.NotEqual(IntPtr.Zero, ole);
            try { return ((IRichEditOle)Marshal.GetObjectForIUnknown(ole)).GetObjectCount(); }
            finally { Marshal.Release(ole); }
        }
    }

    /// <summary>A bitmap of one pixel without its file header, as RTF holds it.</summary>
    static byte[] OnePixel()
    {
        var b = new byte[44];
        b[0] = 40; b[4] = 1; b[8] = 1; b[12] = 1; b[14] = 24;
        return b;
    }

    /// <summary>An embedded object of a class, as \objdata holds it: a compound file with the class in it.</summary>
    static byte[] OleObject(Guid cls)
    {
        Marshal.ThrowExceptionForHR(CreateILockBytesOnHGlobal(0, false, out IntPtr memory));
        Marshal.ThrowExceptionForHR(StgCreateDocfileOnILockBytes(memory, 0x1012, 0, out IntPtr storage));
        Marshal.ThrowExceptionForHR(WriteClassStg(storage, ref cls));
        Marshal.Release(storage);
        Marshal.ThrowExceptionForHR(GetHGlobalFromILockBytes(memory, out IntPtr h));
        var file = new byte[(int)GlobalSize(h)];
        Marshal.Copy(GlobalLock(h), file, 0, file.Length);
        GlobalUnlock(h);
        Marshal.Release(memory);
        GlobalFree(h);

        const string Name = "Made.Up.1\0";
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        foreach (int n in new[] { 0x501, 2, Name.Length }) w.Write(n);
        w.Write(Encoding.ASCII.GetBytes(Name));
        foreach (int n in new[] { 0, 0, file.Length }) w.Write(n);
        w.Write(file);
        foreach (int n in new[] { 0x501, 0 }) w.Write(n);
        return ms.ToArray();
    }

    [ComImport, Guid("00020D00-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IRichEditOle
    {
        [PreserveSig] int GetClientSite(out IntPtr site);
        [PreserveSig] int GetObjectCount();
    }

    [DllImport("user32.dll")] static extern IntPtr SendMessageW(IntPtr hwnd, int msg, IntPtr w, out IntPtr l);
    [DllImport("ole32.dll")] static extern int WriteClassStg(IntPtr storage, ref Guid cls);
    [DllImport("ole32.dll")] static extern int CreateILockBytesOnHGlobal(IntPtr memory, [MarshalAs(UnmanagedType.Bool)] bool deleteOnRelease, out IntPtr lockBytes);
    [DllImport("ole32.dll")] static extern int StgCreateDocfileOnILockBytes(IntPtr lockBytes, uint mode, uint reserved, out IntPtr storage);
    [DllImport("ole32.dll")] static extern int GetHGlobalFromILockBytes(IntPtr lockBytes, out IntPtr memory);
    [DllImport("kernel32.dll")] static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32.dll")] static extern bool GlobalUnlock(IntPtr memory);
    [DllImport("kernel32.dll")] static extern IntPtr GlobalSize(IntPtr memory);
    [DllImport("kernel32.dll")] static extern IntPtr GlobalFree(IntPtr memory);
}
