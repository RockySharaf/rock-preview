using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Anything.Preview;
using Anything.Preview.UI;

namespace Anything.Tests.Content.Preview;

/// <summary>
/// RichEdit can only show a match far down when the text before it is laid out: a second for half a million Hebrew letters. The
/// window doesn't wait for that. The beginning shows, and the view goes to the match when it can.
/// </summary>
public sealed class LongDocumentTests
{
    const int Words = 9000;
    static readonly string First = Word(3), Last = Word(Words - 1);

    [Theory]
    [InlineData("shown")]
    [InlineData("with a match")]
    [InlineData("without it again")]
    [InlineData("in a narrower window")]
    public void Only_what_is_seen_of_a_long_document_is_laid_out_at_once(string how) => Run((window, view) =>
    {
        view.SetDocument(Book());
        if (how.Contains("match") || how.Contains("without")) view.Highlight(s => Every(s, First));
        if (how.Contains("without")) view.Highlight(null);
        if (how.Contains("narrower"))
        {
            LayOutAll();
            window.Width -= 100;
        }
        int height = Height(view);
        LayOutAll();
        Assert.True(height * 3 < Height(view), $"{height} of {Height(view)}");

        void LayOutAll() => view.GetPositionFromCharIndex(view.TextLength - 1);
    });

    [Fact]
    public void A_match_far_down_shows_when_the_text_before_it_is_laid_out() => Run((window, view) =>
    {
        view.SetDocument(Book());
        view.Highlight(s => Every(s, Last));
        Assert.True(view.Seeking);
        Assert.Equal(0, FirstLine(view));
        Arrives(view, Last);

        // Laid out once more, for another width.
        window.Width -= 100;
        Assert.True(view.Seeking);
        Arrives(view, Last);
        // It is known now where that is.
        window.Height -= 100;
        Assert.False(view.Seeking);
        view.Highlight(s => Every(s, Last));
        Assert.False(view.Seeking);
        Shows(view, Last);
    });

    [Fact]
    public void A_match_after_many_tables_shows() => Run((window, view) =>
    {
        // What ends their cells and rows isn't in the Text of a RichTextBox: the match is beyond its end.
        var rtf = new StringBuilder(@"{\rtf1\ansi ");
        for (int i = 0; i < 1000; i++) rtf.Append(@"\trowd\cellx2000\cellx4000\pard\intbl ").Append(i).Append(@"\cell x\cell\row ");
        view.SetDocument(new PreviewResult("a.rtf", PreviewKind.Document, "RTF") { Rtf = rtf.Append(@"\pard here it is\par}").ToString() });
        view.Highlight(s => Every(s, "here"));
        Arrives(view, "here");
        Assert.InRange(FirstLine(view), 900, 1000);
    });

    [Fact]
    public void The_way_to_a_match_takes_no_copies_of_the_text() => Run((window, view) =>
    {
        view.SetDocument(Book());
        view.Highlight(s => Every(s, Last));
        long before = GC.GetAllocatedBytesForCurrentThread();
        Arrives(view, Last);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 2 * view.TextLength);
    });

    [Fact]
    public void A_view_that_has_no_room_yet_goes_to_the_match_later() => Run((window, view) =>
    {
        view.Hide();
        view.SetDocument(Book());
        view.Highlight(s => Every(s, Last));
        Assert.False(view.Seeking);
        view.Show();
        Assert.True(view.Seeking);
        view.Hide();
        Pump(50);
        Assert.False(view.Seeking);
        view.Show();
        Arrives(view, Last);
    });

    [Theory]
    [InlineData(0x0115, 1)] // WM_VSCROLL, a line down
    [InlineData(0x0100, 0x10)] // WM_KEYDOWN
    public void A_view_the_user_moves_meanwhile_stays_where_they_put_it(int message, int what) => Run((window, view) =>
    {
        view.SetDocument(Book());
        view.Highlight(s => Every(s, Last));
        Assert.True(view.Seeking);
        SendMessageW(view.Handle, message, what, 0);
        Assert.False(view.Seeking);
        int line = FirstLine(view);
        Assert.InRange(line, 0, 1);
        Pump(300);
        Assert.Equal(line, FirstLine(view));
        // F3 goes there again, at once when Windows has had the time to lay out the text.
        view.FindNext(false);
        if (view.Seeking) Arrives(view, Last); else Shows(view, Last);
    });

    [Fact]
    public void The_next_match_goes_before_the_one_the_view_is_on_its_way_to() => Run((window, view) =>
    {
        view.SetDocument(Book());
        view.Highlight(s => [.. Every(s, First), .. Every(s, Last)]);
        Assert.False(view.Seeking);
        Shows(view, First);
        view.FindNext(true); // the last one
        Assert.True(view.Seeking);
        view.FindNext(false); // and back
        Assert.False(view.Seeking);
        window.Width -= 100; // which leaves the view there
        Assert.False(view.Seeking);
        Pump(300);
        Shows(view, First);
        Assert.Equal(0, FirstLine(view));
        view.FindNext(false);
        Arrives(view, Last);
        view.FindNext(false);
        Assert.False(view.Seeking);
        Shows(view, First);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Another_document_starts_at_its_beginning(bool another) => Run((window, view) =>
    {
        view.SetDocument(Book());
        view.Highlight(s => Every(s, Last));
        Assert.True(view.Seeking);
        if (another) view.SetDocument(Book()); else view.Reset();
        Assert.False(view.Seeking);
        Pump(300);
        Assert.Equal(0, FirstLine(view));
        view.SetDocument(Book());
        view.Highlight(s => Every(s, Last));
        Arrives(view, Last);
    });

    static string Word(int i) => "שלום" + i.ToString("00000");

    static PreviewResult Book()
    {
        var rtf = new StringBuilder(@"{\rtf1\ansi\pard\rtlpar\rtlch ");
        for (int i = 0; i < Words; i++)
            rtf.Append(string.Concat(Word(i).Select(c => c < 0x80 ? c.ToString() : $@"\u{(int)c}?"))).Append(i % 60 == 59 ? @"\par " : " ");
        return new PreviewResult("a.rtf", PreviewKind.Document, "RTF") { Rtf = rtf.Append('}').ToString() };
    }

    internal static IReadOnlyList<(int, int)> Every(string s, string what)
    {
        var found = new List<(int, int)>();
        for (int at = 0; (at = s.IndexOf(what, at, StringComparison.Ordinal)) >= 0; at += what.Length) found.Add((at, what.Length));
        return found;
    }

    static void Arrives(DocumentView view, string word)
    {
        Assert.True(view.Seeking);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (view.Seeking && clock.ElapsedMilliseconds < 20_000)
        {
            Application.DoEvents();
            Thread.Sleep(1);
        }
        Assert.False(view.Seeking);
        Shows(view, word);
        Pump(50);
        Shows(view, word);
    }

    internal static void Shows(DocumentView view, string word)
    {
        Assert.Equal(word, view.CurrentHitText);
        var (_, _, _, _, y, height) = view.MatchState;
        Assert.InRange(y, 0, height - 20);
    }

    internal static void Pump(int ms)
    {
        for (var clock = System.Diagnostics.Stopwatch.StartNew(); clock.ElapsedMilliseconds < ms; Thread.Sleep(1)) Application.DoEvents();
    }

    internal static int FirstLine(DocumentView view) => (int)SendMessageW(view.Handle, 0x00CE, 0, 0); // EM_GETFIRSTVISIBLELINE

    /// <summary>How high the text is as far as RichEdit knows it.</summary>
    static int Height(DocumentView view)
    {
        var info = new SCROLLINFO { cbSize = Marshal.SizeOf<SCROLLINFO>(), fMask = 1 }; // SIF_RANGE
        Assert.True(GetScrollInfo(view.Handle, 1, ref info));
        return info.nMax;
    }

    internal static void Run(Action<Form, DocumentView> test) => PreviewFixtures.OnWindowThread(() =>
    {
        using var window = new Away { Bounds = new Rectangle(-30_000, -30_000, 700, 600) };
        var view = new DocumentView { Dock = DockStyle.Fill, LayOutMs = 0, MaxWaitMs = 60_000 }; // the window gets its turn after every step
        window.Controls.Add(view);
        window.Show();
        test(window, view);
    });

    /// <summary>For Windows it is on the screen; nobody sees it, and it takes the keyboard from no other program.</summary>
    sealed class Away : Form
    {
        public Away() => (StartPosition, FormBorderStyle, ShowInTaskbar) = (FormStartPosition.Manual, FormBorderStyle.None, false);

        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams
        {
            get
            {
                var p = base.CreateParams;
                p.ExStyle |= 0x08000080; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
                return p;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SCROLLINFO { public int cbSize, fMask, nMin, nMax, nPage, nPos, nTrackPos; }

    [DllImport("user32.dll")]
    static extern bool GetScrollInfo(IntPtr window, int bar, ref SCROLLINFO info);

    [DllImport("user32.dll")]
    static extern IntPtr SendMessageW(IntPtr window, int message, IntPtr w, IntPtr l);
}
