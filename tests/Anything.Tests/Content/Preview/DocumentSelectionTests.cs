using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Anything.Preview;
using Anything.Preview.UI;
using static Anything.Tests.Content.Preview.LongDocumentTests;

namespace Anything.Tests.Content.Preview;

/// <summary>
/// What the user has selected in a document stays selected: when matches are coloured, when the view goes to the next one, and when
/// another word is searched for, although the document may be loaded again for that.
/// </summary>
public sealed class DocumentSelectionTests
{
    const string RtfFile = "an RTF file", Built = "built here"; // the text of a Word file, say
    const int Lines = 400;

    [Theory]
    [InlineData(RtfFile)] // its matches are coloured one by one
    [InlineData(Built)] // loaded again with others coloured
    public void What_is_selected_stays_selected(string kind) => Run((window, view) =>
    {
        view.SetDocument(Document(kind));
        view.Select(700, 40);
        string selected = view.SelectedText;
        Assert.Equal(40, selected.Length);
        After("a search", () => view.Highlight(s => Every(s, "word")));
        After("F3", () => view.FindNext(false));
        After("Shift+F3", () => view.FindNext(true));
        After("another search", () => view.Highlight(s => Every(s, "line 3")));
        After("a search that finds nothing", () => view.Highlight(s => Every(s, "nowhere in it")));
        After("one more", () => view.Highlight(s => Every(s, "word")));
        After("another width", () => window.Width -= 100);
        After("no search", () => view.Highlight(null));

        void After(string what, Action step)
        {
            step();
            Settle(view);
            Assert.True((view.SelectionStart, view.SelectedText) == (700, selected),
                $"after {what}: {view.SelectionLength} characters from {view.SelectionStart} on are selected");
        }
    });

    [Theory]
    [InlineData(RtfFile)]
    [InlineData(Built)]
    public void All_of_a_document_stays_selected(string kind) => Run((window, view) =>
    {
        view.SetDocument(Document(kind));
        SendMessageW(view.Handle, 0x00B1, 0, -1); // EM_SETSEL, as Ctrl+A
        int all = view.SelectionLength;
        Assert.InRange(all, view.TextLength, view.TextLength + 1); // with the end of the last paragraph
        view.Highlight(s => Every(s, "word"));
        Selects(view, 0, all);
        view.Highlight(null);
        Selects(view, 0, all);
    });

    [Theory]
    [InlineData("nothing", true)]
    [InlineData("scrolling", true)]
    [InlineData("another search", true)]
    [InlineData("the way to a match further down", true)]
    [InlineData("a click", false)]
    [InlineData("a key", false)]
    [InlineData("another document", false)]
    public void In_a_long_document_what_is_far_down_is_selected_again_when_the_text_before_it_is_laid_out(string meanwhile, bool again) => Run((window, view) =>
    {
        const int Long = 5000;
        view.SetDocument(Document(Built, Long));
        int from = view.TextLength - 1000;
        view.Select(from, 40);
        view.Highlight(s => Every(s, "line 001 "));
        Assert.Equal((0, 0), (view.SelectionStart, view.SelectionLength)); // the window doesn't wait for it
        switch (meanwhile)
        {
            case "scrolling": PageDown(view); break;
            case "another search": view.Highlight(s => Every(s, "line 002 ")); break;
            case "the way to a match further down": view.Highlight(s => Every(s, "line 4999 ")); break;
            case "a click": Mouse(view, Down, 100); Mouse(view, Up, 100); break;
            case "a key": Type(view, Keys.Down, shift: false); break;
            case "another document": view.SetDocument(Document(Built, Long)); break;
        }
        int line = FirstLine(view);
        if (again) Selects(view, from, 40);
        else
        {
            Pump(500);
            Assert.Equal(0, view.SelectionLength);
        }
        if (meanwhile.StartsWith("the way")) Shows(view, "line 4999 ");
        else Assert.Equal(line, FirstLine(view));
    });

    [Theory]
    [InlineData(RtfFile)]
    [InlineData(Built)]
    public void Another_document_has_nothing_selected(string kind) => Run((window, view) =>
    {
        view.SetDocument(Document(kind));
        view.Select(700, 40);
        view.SetDocument(Document(kind));
        view.Highlight(s => Every(s, "word"));
        Settle(view);
        Assert.Equal((0, 0), (view.SelectionStart, view.SelectionLength));
    });

    [Theory]
    [InlineData(RtfFile, 700, "line 399")]
    [InlineData(Built, 700, "line 399")]
    [InlineData(RtfFile, 12_000, "line 001")]
    [InlineData(Built, 12_000, "line 001")]
    public void The_view_goes_to_the_match_and_not_to_what_is_selected(string kind, int selected, string word) => Run((window, view) =>
    {
        view.SetDocument(Document(kind));
        view.Focus();
        view.Select(selected, 10);
        view.Highlight(s => Every(s, word));
        Settle(view);
        Shows(view, word);
        view.Highlight(s => [.. Every(s, "line 200"), .. Every(s, word)]);
        foreach (string next in word == "line 001" ? new[] { "line 200", word } : [word, "line 200"])
        {
            view.FindNext(false);
            Settle(view);
            Shows(view, next);
        }
        Selects(view, selected, 10);
    });

    [Fact]
    public void Scrolling_that_brings_more_matches_leaves_what_is_selected() => Run((window, view) =>
    {
        view.SetDocument(Document(RtfFile));
        view.Highlight(s => Every(s, "word"));
        view.Select(700, 40);
        PageDown(view);
        int line = FirstLine(view);
        Settle(view);
        Assert.Equal((700, 40), (view.SelectionStart, view.SelectionLength));
        Assert.Equal(line, FirstLine(view));
        Assert.True(line > 20, $"line {line}");
        Assert.True(Coloured(view), "the matches that came on screen aren't coloured");
    });

    [Theory]
    [InlineData(RtfFile, Keys.Left)]
    [InlineData(RtfFile, Keys.Right)]
    [InlineData(Built, Keys.Right)] // where it began doesn't outlast another load
    public void Shift_and_the_arrows_go_on_from_the_same_end(string kind, Keys arrow) => Run((window, view) =>
    {
        view.SetDocument(Document(kind));
        view.Select(700, 0);
        for (int i = 0; i < 5; i++) Type(view, arrow, shift: true);
        Assert.Equal((arrow == Keys.Left ? 695 : 700, 5), (view.SelectionStart, view.SelectionLength));
        view.Highlight(s => Every(s, "word"));
        Settle(view);
        Type(view, arrow, shift: true);
        Assert.Equal((arrow == Keys.Left ? 694 : 700, 6), (view.SelectionStart, view.SelectionLength));
        view.FindNext(false);
        Type(view, arrow, shift: true);
        Assert.Equal((arrow == Keys.Left ? 693 : 700, 7), (view.SelectionStart, view.SelectionLength));
    });

    [Fact]
    public void A_click_and_one_with_Shift_further_down_select_what_is_between() => Run((window, view) =>
    {
        view.SetDocument(Document(RtfFile));
        view.Highlight(s => Every(s, "word"));
        Settle(view);
        Mouse(view, Down, 100);
        Mouse(view, Up, 100);
        int from = view.SelectionStart;
        PageDown(view);
        Settle(view);
        int to = CharacterAt(view, 200);
        Mouse(view, Down, 200, shift: true);
        Mouse(view, Up, 200, shift: true);
        Assert.InRange(from, 100, 1000);
        Assert.InRange(to, from + 1000, from + 5000);
        // RichEdit selects whole words.
        Assert.InRange(view.SelectionStart, from - 10, from);
        Assert.InRange(view.SelectionStart + view.SelectionLength, to, to + 10);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // word by word
    public void Matches_are_coloured_while_the_mouse_selects(bool twice) => Run((window, view) =>
    {
        view.SetDocument(Document(RtfFile));
        view.Highlight(s => Every(s, "word"));
        Settle(view);
        int y = twice ? 130 : 100; // a click where a double click was is a third one for RichEdit, in the next test's window, too
        Mouse(view, Down, y);
        if (twice)
        {
            Mouse(view, Up, y);
            Mouse(view, DownAgain, y);
        }
        var selected = (view.SelectionStart, view.SelectionLength);
        Assert.Equal(twice, selected.SelectionLength > 0);
        PageDown(view); // the wheel, or the pointer below the text
        Settle(view);
        Assert.True(Coloured(view), "the matches that came on screen aren't coloured");
        Assert.True(view.Capture);
        Assert.Equal(selected, (view.SelectionStart, view.SelectionLength));
        Mouse(view, Up, y);
        Assert.False(view.Capture);
        Assert.Equal(selected, (view.SelectionStart, view.SelectionLength));
    });

    static PreviewResult Document(string kind, int length = Lines)
    {
        var lines = Enumerable.Range(0, length).Select(i => $"line {i:000} has a word and one more word");
        return kind == Built
            ? new PreviewResult("a.docx", PreviewKind.Document, "test") { Document = [.. lines.Select(l => new DocBlock(l))] }
            : new PreviewResult("a.rtf", PreviewKind.Document, "test") { Rtf = @"{\rtf1\ansi " + string.Join(@"\par ", lines) + "}" };
    }

    static void Settle(DocumentView view)
    {
        Pump(30);
        for (int i = 0; view.Seeking && i < 100; i++) Pump(20);
    }

    static void Selects(DocumentView view, int from, int length)
    {
        for (int i = 0; (view.SelectionStart, view.SelectionLength) != (from, length) && i < 250; i++) Pump(20);
        Assert.Equal((from, length), (view.SelectionStart, view.SelectionLength));
    }

    /// <summary>Whether the first match on screen has its colour, asked without selecting it.</summary>
    static bool Coloured(DocumentView view)
    {
        int at = view.Text.IndexOf("word", CharacterAt(view, 40), StringComparison.Ordinal);
        SendMessageW(view.Handle, 0x043C, 0, out IntPtr ole); // EM_GETOLEINTERFACE
        dynamic document = Marshal.GetObjectForIUnknown(ole);
        Marshal.Release(ole);
        return document.Range(at, at + 4).Font.BackColor == ColorTranslator.ToWin32(PreviewColors.Match);
    }

    static void PageDown(DocumentView view)
    {
        for (int i = 0; i < 2; i++) SendMessageW(view.Handle, 0x0115, 3, 0); // WM_VSCROLL, SB_PAGEDOWN
    }

    // ---- as a person would ----

    const int Down = 0x0201, Up = 0x0202, DownAgain = 0x0203; // WM_LBUTTONDOWN and the others
    const int Column = 60;

    /// <summary>The mouse in the text, so far down.</summary>
    static void Mouse(DocumentView view, int what, int y, bool shift = false) =>
        SendMessageW(view.Handle, what, (what == Up ? 0 : 1) | (shift ? 4 : 0), y << 16 | Column);

    static int CharacterAt(DocumentView view, int y) => view.GetCharIndexFromPosition(new Point(Column, y));

    static void Type(DocumentView view, Keys key, bool shift)
    {
        var keys = new byte[256];
        if (shift) keys[(int)Keys.ShiftKey] = 0x80;
        Assert.True(SetKeyboardState(keys)); // this thread's
        SendMessageW(view.Handle, 0x0100, (int)key, 0);
        SendMessageW(view.Handle, 0x0101, (int)key, 0);
        SetKeyboardState(new byte[256]);
    }

    [DllImport("user32.dll")]
    static extern IntPtr SendMessageW(IntPtr window, int message, IntPtr w, IntPtr l);

    [DllImport("user32.dll")]
    static extern IntPtr SendMessageW(IntPtr window, int message, IntPtr w, out IntPtr l);

    [DllImport("user32.dll")]
    static extern bool SetKeyboardState(byte[] keys);
}
