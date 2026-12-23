using System.Drawing;
using System.Text;
using Anything.Core.Content.Extract;
using Anything.Preview;

namespace Anything.Tests.Content.Preview;

/// <summary>
/// What the pane shows for plain text and for tables of text: the encoding is told from all the text shown, a name
/// shared by TypeScript and video recordings goes by the first bytes, and a table stays within its limits.
/// </summary>
public sealed class TextAndCsvPreviewTests : IDisposable
{
    readonly TempFolder _dir = new();

    public void Dispose() => _dir.Dispose();

    static PreviewResult Render(string path)
    {
        var options = new PreviewOptions { AllowHostedHandler = false };
        return PreviewRenderer.RenderAsync(path, new Size(400, 300), options, CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <summary>Lines of plain ASCII, at least <paramref name="bytes"/> long.</summary>
    static byte[] Ascii(int bytes)
    {
        var sb = new StringBuilder(bytes + 80);
        for (int i = 0; sb.Length < bytes; i++) sb.Append("row ").Append(i).Append(" of a long file with nothing but plain letters\r\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    // ---------------------------------------------------------------- JSON

    [Fact]
    public void Json_on_one_line_is_set_out_unless_that_makes_it_enormous()
    {
        string small = "{\"a\":[" + string.Join(',', Enumerable.Range(1, 200)) + "]}";
        using var r = Render(_dir.File("small.json", Encoding.UTF8.GetBytes(small)));
        Assert.Equal("JSON (pretty-printed)", r.FormatName);
        Assert.StartsWith("{\r\n  \"a\": [\r\n    1,\r\n", r.Text);

        // Sixty brackets deep every number gets a line of 120 blanks: 700 KB would become 50 MB.
        string deep = new string('[', 60) + string.Join(',', Enumerable.Repeat("1", 350_000)) + new string(']', 60);
        using var whole = Render(_dir.File("deep.json", Encoding.UTF8.GetBytes(deep)));
        Assert.Equal(deep, whole.Text);
        Assert.Equal("JSON text", whole.FormatName);
    }

    // ---------------------------------------------------------------- encoding

    [Fact]
    public void Old_8_bit_text_whose_first_accented_letter_comes_late_is_not_taken_for_utf8()
    {
        byte[] bytes = [.. Ascii(100_000), .. "caf"u8, 0xE9, .. " cr"u8, 0xE8, .. "me\r\nthe end\r\n"u8];
        using var r = Render(_dir.File("late.txt", bytes));
        Assert.Equal(PreviewKind.Text, r.Kind);
        Assert.Equal(TextDecoding.Ansi().GetString(bytes), r.Text);
        Assert.DoesNotContain('�', r.Text!);
        Assert.Equal(TextDecoding.Ansi().WebName, r.TextEncoding);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void A_character_that_lies_across_the_first_64_KB_leaves_the_text_utf8(int before)
    {
        // Four bytes of an emoji, `before` of them in the first 64 KB.
        string text = new string('a', 64 * 1024 - before) + "\U0001F600 and more";
        using var r = Render(_dir.File("edge.txt", Encoding.UTF8.GetBytes(text)));
        Assert.Equal(text, r.Text);
        Assert.Equal("UTF-8", r.TextEncoding);
    }

    [Fact]
    public void One_damaged_byte_late_in_utf8_text_costs_only_that_character()
    {
        byte[] bytes = [.. Encoding.UTF8.GetBytes("prix: 5 €, été, naïve\r\n"), .. Ascii(100_000), 0xFF, .. Encoding.UTF8.GetBytes(" fin été")];
        var (text, encoding) = TextPreview.Decode(bytes, whole: true);
        Assert.Equal("UTF-8", encoding);
        Assert.StartsWith("prix: 5 €, été, naïve", text);
        Assert.EndsWith("� fin été", text);
    }

    [Fact]
    public void A_short_8_bit_file_that_ends_in_an_accented_letter_keeps_it()
    {
        // The last byte looks like the start of a longer UTF-8 character, but nothing was cut off: the file ends there.
        byte[] bytes = [.. "caf"u8, 0xE9];
        using var r = Render(_dir.File("short.txt", bytes));
        Assert.Equal(TextDecoding.Ansi().GetString(bytes), r.Text);
    }

    [Fact]
    public void Text_cut_at_the_reading_limit_stays_utf8()
    {
        // More than is read (PreviewOptions.MaxTextBytes), with the limit in the middle of a character.
        int max = new PreviewOptions().MaxTextBytes;
        string text = new string('a', max - 1) + "é" + new string('b', 100);
        using var r = Render(_dir.File("cut.txt", Encoding.UTF8.GetBytes(text)));
        Assert.True(r.TextTruncated);
        Assert.Equal("UTF-8", r.TextEncoding);
        Assert.Equal(new string('a', max - 1), r.Text);
    }

    // ---------------------------------------------------------------- .ts and .mts

    /// <summary>Packets of an MPEG transport stream: a byte 0x47 at the start of each (after 4 bytes of time code when they are 192 long).</summary>
    static byte[] Packets(int size, int count)
    {
        var b = new byte[size * count];
        new Random(5).NextBytes(b);
        for (int i = size - 188; i < b.Length; i += size) b[i] = 0x47;
        return b;
    }

    [Theory]
    [InlineData("app.ts")]
    [InlineData("module.mts")]
    public void Typescript_shows_as_text(string name)
    {
        const string source = "export interface Item {\n  id: number;\n  name: string;\n}\n";
        using var r = Render(_dir.File(name, Encoding.UTF8.GetBytes(source)));
        Assert.Equal(PreviewKind.Text, r.Kind);
        Assert.Equal(source, r.Text);
    }

    [Fact]
    public void Recordings_with_the_same_names_still_go_to_the_player()
    {
        foreach (var ext in new[] { ".ts", ".mts", ".m2ts" })
        {
            Assert.True(MediaPreview.IsMedia(ext, Packets(188, 20)), ext);
            Assert.True(MediaPreview.IsMedia(ext, Packets(192, 20)), ext);
            // Cut in the middle of a packet: not recognised as packets, but not text either.
            Assert.True(MediaPreview.IsMedia(ext, Packets(188, 20)[50..]), ext);
            Assert.Equal(ext == ".m2ts", MediaPreview.IsMedia(ext, "const a = 1;\n"u8.ToArray()));
        }
        Assert.True(MediaPreview.IsMedia(".mp4", "const a = 1;\n"u8.ToArray()));
        Assert.False(MediaPreview.IsMedia(".txt", Packets(188, 20)));
        Assert.True(MediaPreview.IsTransportStream(Packets(188, 5)));
        Assert.True(MediaPreview.IsTransportStream(Packets(192, 5)));
        Assert.False(MediaPreview.IsTransportStream(Packets(188, 4)));
        Assert.False(MediaPreview.IsTransportStream("Get, Go, Give"u8));
        Assert.False(MediaPreview.IsTransportStream([]));
    }

    // ---------------------------------------------------------------- CSV

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Columns_past_the_limit_are_left_out_of_every_line(bool lastLineEnds)
    {
        string row = string.Join(',', Enumerable.Range(1, 250).Select(i => "c" + i));
        string text = row + "\r\n" + row + (lastLineEnds ? "\r\n" : "");
        using var r = Render(_dir.File("wide.csv", Encoding.ASCII.GetBytes(text)));
        Assert.Equal(PreviewKind.Table, r.Kind);
        Assert.Equal(OfficePreview.MaxCols, r.Table!.Columns.Count);
        Assert.All(r.Table.Rows, x => Assert.Equal(OfficePreview.MaxCols, x.Length));
        Assert.True(r.Table.Truncated);
        Assert.Equal("200+", r.GetMeta("Columns"));
    }

    [Fact]
    public void A_table_within_the_limits_is_not_marked_as_cut()
    {
        using var r = Render(_dir.File("small.csv", "name,amount\r\nPaint,12.5\r\nTape,3"u8.ToArray()));
        Assert.False(r.Table!.Truncated);
        Assert.Equal("2", r.GetMeta("Columns"));
        Assert.Equal(["Paint", "12.5"], r.Table.Rows[0]);
        Assert.Equal(["Tape", "3"], r.Table.Rows[1]);
    }

    [Fact]
    public void A_quote_that_is_never_closed_does_not_make_one_huge_cell()
    {
        string text = "a,b\r\n\"" + new string('x', 3_000_000);
        using var r = Render(_dir.File("quote.csv", Encoding.ASCII.GetBytes(text)));
        Assert.All(r.Table!.Rows.SelectMany(x => x), c => Assert.True(c.Length <= OfficePreview.MaxCellChars));
    }

    [Fact]
    public void Half_a_line_where_the_reading_stopped_is_not_shown_as_a_row()
    {
        // About 1,000 characters a line, so the 4 MB read end inside line 4,1xx, well before the limit on rows.
        var sb = new StringBuilder();
        for (int i = 0; sb.Length < 5_000_000; i++) sb.Append(i).Append(',').Append('x', 1000).Append(",END\r\n");
        using var r = Render(_dir.File("long.csv", Encoding.ASCII.GetBytes(sb.ToString())));
        Assert.True(r.Table!.Truncated);
        Assert.InRange(r.Table.Rows.Count, 4_000, 4_200);
        Assert.All(r.Table.Rows, x => Assert.Equal("END", x[^1]));
    }
}
