using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Anything.Preview.UI;

namespace Anything.Tests.Content.Preview;

/// <summary>The text view: every wheel and touchpad moves it, and the end of every line can be reached.</summary>
public sealed class TextViewTests
{
    [Fact]
    public void Small_wheel_steps_add_up_to_whole_ones()
    {
        var wheel = new WheelSteps();
        Assert.Equal(3, wheel.Add(120, 3)); // a notch at once
        Assert.Equal(3, Enumerable.Range(0, 12).Sum(_ => wheel.Add(10, 3)));
        Assert.Equal(-3, Enumerable.Range(0, 40).Sum(_ => wheel.Add(-3, 3)));
        Assert.Equal(-40, wheel.Add(-120, 40));
        Assert.Equal(0, wheel.Add(120, 0)); // Windows is set to scroll no lines
    }

    [Fact]
    public void A_new_direction_starts_over()
    {
        var wheel = new WheelSteps();
        Assert.Equal(0, wheel.Add(110, 1));
        Assert.Equal(0, wheel.Add(-20, 1)); // not 90 up
        Assert.Equal(-1, wheel.Add(-100, 1));
        Assert.Equal(0, wheel.Add(110, 1));
        Assert.Equal(1, wheel.Add(10, 1));
    }

    [Fact]
    public void One_screen_at_a_time_is_a_page_in_the_wheels_direction()
    {
        Assert.Equal(40, TextView.LinesPerNotch(-1, page: 40));
        Assert.Equal(3, TextView.LinesPerNotch(3, page: 40));
        Assert.Equal(0, TextView.LinesPerNotch(0, page: 40));
    }

    [Fact]
    public void A_touchpad_scrolls_the_view()
    {
        PreviewFixtures.OnWindowThread(() =>
        {
            using var view = New(400, 300, string.Join('\n', Enumerable.Range(1, 500)));
            int notch = Math.Max(0, SystemInformation.MouseWheelScrollLines);
            for (int i = 0; i < 24; i++) Wheel(view, -10); // two notches in small steps
            int byTouchpad = view.TopLine;
            for (int i = 0; i < 2; i++) Wheel(view, 120);
            Assert.Equal(1, view.TopLine);
            for (int i = 0; i < 2; i++) Wheel(view, -120);
            Assert.Equal(view.TopLine, byTouchpad);
            if (SystemInformation.MouseWheelScrollLines >= 0) Assert.Equal(1 + 2 * notch, byTouchpad);
        });
    }

    [Theory]
    [InlineData("漢")]    // Chinese
    [InlineData("か")]    // Japanese
    [InlineData("한")]    // Korean
    [InlineData("Ａ")]    // full width
    [InlineData("😀")]
    [InlineData("é")]
    [InlineData("x")]
    public void The_end_of_a_long_line_can_be_scrolled_to(string character)
    {
        PreviewFixtures.OnWindowThread(() =>
        {
            // Fewer characters than the view has columns, and more: both reach past its right edge when they are wide.
            foreach (int count in new[] { 80, 400 })
            {
                using var view = New(900, 120, string.Concat(Enumerable.Repeat(character, count)) + "END");
                view.SetHighlights(line => [.. Regex.Matches(line, "END").Select(m => (m.Index, m.Length))]);
                view.ScrollToFirstMatch();
                Assert.InRange(WidthOf(view, PreviewColors.CurrentMatch), 15, 60); // all three letters, not a sliver
            }
        });
    }

    [Theory]
    [InlineData("ab漢字cd", 0, 0)]
    [InlineData("ab漢字cd", 2, 2)]
    [InlineData("ab漢字cd", 3, 4)]
    [InlineData("ab漢字cd", 6, 8)]
    [InlineData("e\u0301t\u200de", 5, 3)] // marks and joiners take no room of their own
    [InlineData("a😀b", 4, 4)]
    public void Wide_characters_take_two_cells(string line, int index, int cells) => Assert.Equal(cells, TextCells.At(line, index));

    [Theory]
    [InlineData("abcdef", 2, 3, 2, 5, 0)]
    [InlineData("abcdef", 9, 3, 6, 6, 0)]
    [InlineData("ab漢字cd", 3, 1, 3, 4, 1)] // half of 漢 is scrolled out: a cell is left empty and 字 comes next
    [InlineData("a😀b", 2, 1, 3, 4, 1)]     // never the second half of a pair
    [InlineData("e\u0301x", 1, 1, 2, 3, 0)] // nor a mark without its letter
    public void What_is_shown_starts_at_a_whole_character(string line, int left, int cols, int from, int to, int gap) =>
        Assert.Equal((from, to, gap), TextCells.Shown(line, left, cols));

    static TextView New(int width, int height, string text)
    {
        var view = new TextView { Size = new Size(width, height) };
        _ = view.Handle;
        view.SetText(text);
        return view;
    }

    static void Wheel(Control c, int delta) => SendMessageW(c.Handle, 0x020A, delta << 16, 0); // WM_MOUSEWHEEL

    /// <summary>How many columns of the view, drawn off the screen, have the colour.</summary>
    static int WidthOf(Control view, Color color)
    {
        using var bmp = new Bitmap(view.Width, view.Height);
        view.DrawToBitmap(bmp, new Rectangle(Point.Empty, view.Size));
        int n = 0;
        for (int x = 0; x < bmp.Width; x++)
            for (int y = 0; y < bmp.Height; y++)
                if (bmp.GetPixel(x, y).ToArgb() == color.ToArgb()) { n++; break; }
        return n;
    }

    [DllImport("user32.dll")] static extern IntPtr SendMessageW(IntPtr hwnd, int msg, nint w, nint l);
}
