using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Text;
using Anything.Preview;
using Xunit.Abstractions;

namespace Anything.Tests.Content.Preview;

/// <summary>
/// AutoCAD's text drawings: the model is drawn without the layout sheet on top of it, curves come out right, and no
/// number in a file can keep the reader busy for ever.
/// </summary>
public sealed class DxfPreviewTests(ITestOutputHelper output) : IDisposable
{
    readonly TempFolder _dir = new();

    public void Dispose() => _dir.Dispose();

    /// <summary>One entity: its type, then code and value in turn.</summary>
    static string Ent(string type, params object[] pairs)
    {
        var sb = new StringBuilder("0\n" + type + "\n");
        for (int i = 0; i < pairs.Length; i += 2) sb.Append(pairs[i]).Append('\n').Append(Convert.ToString(pairs[i + 1], CultureInfo.InvariantCulture)).Append('\n');
        return sb.ToString();
    }

    static string Drawing(string entities, string blocks = "") =>
        "0\nSECTION\n2\nBLOCKS\n" + blocks + "0\nENDSEC\n0\nSECTION\n2\nENTITIES\n" + entities + "0\nENDSEC\n0\nEOF\n";

    static string Block(string name, string entities) => Ent("BLOCK", 2, name, 10, 0, 20, 0) + entities + "0\nENDBLK\n";

    /// <summary>A filled square (62: 1 = red, 3 = green), on the layout sheet when <paramref name="paper"/>.</summary>
    static string Square(double x, double y, double size, int color, bool paper = false)
    {
        string s = Ent("SOLID", 62, color, 10, x, 20, y, 11, x + size, 21, y, 12, x, 22, y + size, 13, x + size, 23, y + size);
        return paper ? s + "67\n1\n" : s;
    }

    PreviewResult? Render(string text, int maxDrawMs = 15_000) =>
        DxfRenderer.Render(_dir.File(Guid.NewGuid().ToString("N") + ".dxf", Encoding.Latin1.GetBytes(text)), new Size(400, 300), CancellationToken.None, maxDrawMs);

    /// <summary>The picture, within seconds: some of these files once kept the reader busy for ever.</summary>
    PreviewResult? Soon(string text, int maxDrawMs = 15_000)
    {
        var sw = Stopwatch.StartNew();
        var t = Task.Run(() => Render(text, maxDrawMs));
        Assert.True(t.Wait(TimeSpan.FromSeconds(30)), "still drawing after 30 seconds");
        output.WriteLine($"{sw.ElapsedMilliseconds} ms");
        return t.Result;
    }

    static (int Red, int Green, int All) Count(Bitmap b)
    {
        int red = 0, green = 0;
        for (int y = 0; y < b.Height; y++)
            for (int x = 0; x < b.Width; x++)
            {
                var c = b.GetPixel(x, y);
                if (c is { R: > 200, G: < 60 }) red++;
                if (c is { G: > 200, R: < 60 }) green++;
            }
        return (red, green, b.Width * b.Height);
    }

    // ---------------------------------------------------------------- model and layout sheet

    [Fact]
    public void The_layout_sheet_is_not_drawn_over_the_model()
    {
        using var r = Render(Drawing(Square(0, 0, 10, color: 1) + Square(500, 500, 1000, color: 3, paper: true)));
        var (red, green, all) = Count(r!.Image!);
        Assert.Equal(0, green);
        Assert.InRange(red, all * 6 / 10, all); // the model fills the picture
    }

    [Fact]
    public void A_drawing_with_nothing_but_a_layout_sheet_shows_the_sheet()
    {
        using var r = Render(Drawing(Square(500, 500, 1000, color: 3, paper: true)));
        var (_, green, all) = Count(r!.Image!);
        Assert.InRange(green, all * 6 / 10, all);
    }

    // ---------------------------------------------------------------- curves

    [Fact]
    public void Arcs_run_from_their_start_to_their_end_angle()
    {
        // From 270 to 90 degrees, through 0: the right half of a circle, half as wide as it is high.
        using var r = Render(Drawing(Ent("ARC", 10, 0, 20, 0, 40, 100, 50, 270, 51, 90)));
        Assert.InRange((double)r!.Image!.Width / r.Image.Height, 0.45, 0.56);
        // The same half as an ellipse of ratio 1, whose angles are in radians.
        using var e = Render(Drawing(Ent("ELLIPSE", 10, 0, 20, 0, 11, 100, 21, 0, 40, 1, 41, 1.5 * Math.PI, 42, 0.5 * Math.PI)));
        Assert.Equal(r.Image.Size, e!.Image!.Size);
    }

    [Fact]
    public void A_spline_follows_its_knots()
    {
        // One arch through (0,0), pulled up by (1,2) to a height of 1, down to (2,0): twice as wide as it is high.
        string arch = Ent("SPLINE", 71, 2, 40, 0, 40, 0, 40, 0, 40, 1, 40, 1, 40, 1, 10, 0, 20, 0, 10, 1, 20, 2, 10, 2, 20, 0);
        using var r = Render(Drawing(arch));
        Assert.InRange((double)r!.Image!.Width / r.Image.Height, 1.9, 2.1);
        // Two arches in one spline of two spans: 4 wide, and as high.
        string two = Ent("SPLINE", 71, 2, 40, 0, 40, 0, 40, 0, 40, 1, 40, 1, 40, 2, 40, 2, 40, 2,
            10, 0, 20, 0, 10, 1, 20, 2, 10, 2, 20, 0, 10, 3, 20, 2, 10, 4, 20, 0);
        using var r2 = Render(Drawing(two));
        Assert.InRange((double)r2!.Image!.Width / r2.Image.Height, 3.7, 4.3);
    }

    // ---------------------------------------------------------------- numbers that make no sense

    public static TheoryData<string, string> Hostile() => new()
    {
        { "an arc from a huge angle", Ent("ARC", 10, 0, 20, 0, 40, 5, 50, 1e300, 51, 0) },
        { "an arc to a huge angle", Ent("ARC", 10, 0, 20, 0, 40, 5, 50, 0, 51, -1e300) },
        { "an arc from no number", Ent("ARC", 10, 0, 20, 0, 40, 5, 50, "NaN", 51, "NaN") },
        { "an ellipse from a huge angle", Ent("ELLIPSE", 10, 0, 20, 0, 11, 5, 21, 0, 40, 0.5, 41, 1e18, 42, 1) },
        { "a hatch edge from a huge angle", Ent("HATCH", 70, 1, 91, 1, 92, 1, 93, 1, 72, 3, 10, 0, 20, 0, 11, 5, 21, 0, 40, 0.5, 50, 1e300, 51, 0, 97, 0) },
        { "a hatch arc from a huge angle", Ent("HATCH", 70, 1, 91, 1, 92, 1, 93, 1, 72, 2, 10, 0, 20, 0, 40, 5, 50, 1e300, 51, 0, 73, 1, 97, 0) },
        { "a hatch of two billion points that aren't there", Ent("HATCH", 70, 1, 91, 1, 92, 2, 72, 0, 73, 1, 93, 2_000_000_000, 97, 0) },
        { "a circle at infinity", Ent("CIRCLE", 10, "Infinity", 20, 0, 40, 5) },
        { "a line to the end of all numbers", Ent("LINE", 10, 0, 20, 0, 11, 1e308, 21, -1e308) },
        { "a spline of a negative degree", Ent("SPLINE", 71, -1, 40, 0, 40, 1, 40, 2, 10, 0, 20, 0, 10, 1, 20, 2, 10, 2, 20, 0) },
        { "a spline whose knots go back", Ent("SPLINE", 71, 1, 40, 5, 40, 1, 40, 9, 40, 2, 40, 0, 10, 0, 20, 0, 10, 1, 20, 2, 10, 2, 20, 0) },
        { "a text of no size", Ent("TEXT", 10, 0, 20, 0, 40, "NaN", 50, "Infinity", 1, "Hall") },
    };

    [Theory]
    [MemberData(nameof(Hostile))]
    public void Numbers_that_make_no_sense_cost_only_that_part_of_the_drawing(string what, string entity)
    {
        output.WriteLine(what);
        using var r = Soon(Drawing(Square(0, 0, 10, color: 1) + entity));
        Assert.True(Count(r!.Image!).Red > 0);
    }

    [Theory]
    [InlineData("\\H")]   // a code that needs a ';', which never comes
    [InlineData("a\\P")]  // one line after the other
    public void A_text_of_megabytes_is_read_in_a_moment(string piece)
    {
        var text = Ent("MTEXT", 10, 0, 20, 0, 40, 1, 1, string.Concat(Enumerable.Repeat(piece, 1_000_000)));
        using var r = Soon(Drawing(string.Concat(Enumerable.Repeat(text, 3))));
        Assert.NotNull(r!.Image);
    }

    [Theory]
    [InlineData(19_999, true)]
    [InlineData(200_000, true)]
    [InlineData(500_000, false)]
    public void What_takes_too_long_to_draw_is_shown_in_part(int points, bool fill)
    {
        // Up and down over the whole height of the picture, again and again: minutes, for the largest.
        var sb = new StringBuilder(fill ? Ent("HATCH", 70, 1, 91, 1, 92, 2, 72, 0, 73, 1, 93, points) : Ent("LWPOLYLINE", 90, points, 70, 0));
        for (int i = 0; i < points; i++) sb.Append("10\n").Append(i % 1000).Append("\n20\n").Append(i % 2 * 500).Append('\n');
        using var r = Soon(Drawing(sb.ToString()), maxDrawMs: 300);
        Assert.NotNull(r!.Image);
        if (points > 100_000) Assert.Equal("part of the drawing (it is very large)", r.GetMeta("Preview"));
    }

    [Fact]
    public void A_drawing_shown_whole_does_not_say_otherwise()
    {
        using var r = Render(Drawing(Square(0, 0, 10, color: 1)));
        Assert.Null(r!.GetMeta("Preview"));
    }

    /// <summary>Six blocks, each holding 100 x 100 of the next, and in the last one a text without letters: nothing is ever drawn.</summary>
    static string Nested()
    {
        var blocks = new StringBuilder(Block("B0", Ent("TEXT", 10, 0, 20, 0, 1, " ")));
        for (int i = 1; i <= 6; i++) blocks.Append(Block("B" + i, Ent("INSERT", 2, "B" + (i - 1), 10, 0, 20, 0, 70, 100, 71, 100, 44, 1, 45, 1)));
        return Drawing(Square(0, 0, 10, color: 1) + Ent("INSERT", 2, "B6", 10, 0, 20, 0), blocks.ToString());
    }

    [Fact]
    public void Blocks_within_blocks_within_blocks_end()
    {
        using var r = Soon(Nested());
        Assert.True(Count(r!.Image!).Red > 0);
    }

    [Fact]
    public void Drawing_stops_when_another_file_is_selected()
    {
        string path = _dir.File("nested.dxf", Encoding.Latin1.GetBytes(Nested()));
        using var cts = new CancellationTokenSource();
        var t = Task.Run(() => DxfRenderer.Render(path, new Size(400, 300), cts.Token));
        Thread.Sleep(100);
        var sw = Stopwatch.StartNew();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => t.GetAwaiter().GetResult());
        Assert.InRange(sw.ElapsedMilliseconds, 0, 2000);
    }

    [Fact]
    public void An_array_of_blocks_is_drawn_in_full()
    {
        // 20 x 10 squares side by side make a rectangle twice as wide as it is high.
        string blocks = Block("SQ", Square(0, 0, 10, color: 1));
        using var r = Render(Drawing(Ent("INSERT", 2, "SQ", 10, 0, 20, 0, 70, 20, 71, 10, 44, 10, 45, 10), blocks));
        Assert.InRange((double)r!.Image!.Width / r.Image.Height, 1.9, 2.1);
        var (red, _, all) = Count(r.Image);
        Assert.InRange(red, all * 6 / 10, all);
    }
}
