using System.Drawing;
using Anything.Preview;
using static Anything.Tests.Content.Preview.PreviewFixtures;

namespace Anything.Tests.Content.Preview;

/// <summary>
/// Office and OpenDocument files whose parts are far larger than what is shown of them: a zip of a few kilobytes can
/// unpack to gigabytes. Reading ends with what is shown, or at a limit, and what was found until then is shown.
/// </summary>
public sealed class OfficeLimitsTests : IDisposable
{
    const string W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    const string S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    const string R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    const string Pkg = "http://schemas.openxmlformats.org/package/2006/relationships";
    const string OdfNames = "xmlns:o=\"urn:oasis:names:tc:opendocument:xmlns:office:1.0\" xmlns:text=\"urn:oasis:names:tc:opendocument:xmlns:text:1.0\" xmlns:table=\"urn:oasis:names:tc:opendocument:xmlns:table:1.0\"";
    /// <summary>No XML at all: a reader that gets here fails.</summary>
    const string Broken = "<<< & <";

    readonly TempFolder _dir = new();

    public void Dispose() => _dir.Dispose();

    string Save(string ext, params (string Name, Action<StreamWriter> Write)[] parts) => _dir.File(Guid.NewGuid().ToString("N") + ext, Zip(parts));

    // ---------------------------------------------------------------- Word

    static PreviewResult? Docx(string path, long maxXmlBytes = OfficePreview.MaxXmlBytes) => OfficePreview.RenderDocx(path, CancellationToken.None, maxXmlBytes);

    string Word(Action<StreamWriter> body) => Save(".docx", ("word/document.xml", w =>
    {
        w.Write($"<w:document xmlns:w=\"{W}\"><w:body>");
        body(w);
        w.Write("</w:body></w:document>");
    }));

    [Fact]
    public void A_word_document_is_read_as_far_as_it_is_shown()
    {
        string path = Word(w =>
        {
            for (int i = 1; i <= OfficePreview.MaxParagraphs + 2; i++) w.Write($"<w:p><w:r><w:t>Line {i}</w:t></w:r></w:p>");
            w.Write(Broken);
        });
        using var r = Docx(path);
        Assert.Equal(OfficePreview.MaxParagraphs, r!.Document!.Count);
        Assert.Equal("Line 5000", r.Document[^1].Text);
        Assert.Equal("5000+", r.GetMeta("Paragraphs"));
        Assert.Equal("10,000+", r.GetMeta("Words"));
    }

    [Fact]
    public void A_word_document_past_the_size_limit_shows_its_beginning()
    {
        string path = Word(w => { for (int i = 1; i <= 2000; i++) w.Write($"<w:p><w:r><w:t>Line {i}</w:t></w:r></w:p>"); });
        using var all = Docx(path);
        Assert.Equal("2000", all!.GetMeta("Paragraphs"));
        using var part = Docx(path, maxXmlBytes: 40_000);
        Assert.InRange(part!.Document!.Count, 500, 1500);
        Assert.Equal("Line 500", part.Document[499].Text);
        Assert.EndsWith("+", part.GetMeta("Paragraphs"));
    }

    [Fact]
    public void Paragraphs_within_paragraphs_dont_multiply_the_text()
    {
        // 100 paragraphs in each other: each shows the text of all inside it, here a hundred times a megabyte.
        string path = Word(w =>
        {
            for (int i = 0; i < 100; i++) w.Write("<w:p>");
            w.Write("<w:r><w:t>");
            for (int i = 0; i < 1024; i++) w.Write(new string('x', 1024));
            w.Write("</w:t></w:r>");
            for (int i = 0; i < 100; i++) w.Write("</w:p>");
        });
        using var r = Frugal(() => Docx(path), maxBytes: 120 << 20);
        Assert.Equal(1 << 20, r!.Document![0].Text.Length);
        Assert.InRange(r.Document.Sum(b => (long)b.Text.Length), 1 << 20, OfficePreview.MaxTextChars);
    }

    [Fact]
    public void A_text_in_very_many_pieces_is_read_in_a_moment()
    {
        string path = Word(w =>
        {
            w.Write("<w:p><w:r><w:t>");
            for (int i = 0; i < 400_000; i++) w.Write("a<!-- -->");
            w.Write("</w:t></w:r></w:p>");
        });
        using var r = Soon(() => Docx(path));
        Assert.Equal(new string('a', 400_000), Assert.Single(r!.Document!).Text);
    }

    [Fact]
    public void A_page_for_a_thumbnail_is_made_from_the_first_lines_only()
    {
        string path = Word(w =>
        {
            for (int i = 1; i <= 50; i++) w.Write($"<w:p><w:r><w:t>Line {i}</w:t></w:r></w:p>");
            w.Write(Broken);
        });
        Assert.StartsWith("Line 1\nLine 2\n", OfficePreview.DocxFirstLines(path, 40, CancellationToken.None));
        // Paragraphs in a paragraph that never ends: none of them can be shown, and none is kept.
        string open = Word(w =>
        {
            w.Write("<w:p>");
            for (int i = 0; i < 200_000; i++) w.Write("<w:p><w:r><w:t>x</w:t></w:r></w:p>");
        });
        Assert.Null(Frugal(() => OfficePreview.DocxFirstLines(open, 40, CancellationToken.None), maxBytes: 8 << 20));
    }

    // ---------------------------------------------------------------- Excel

    string Excel(Action<StreamWriter> rows, params (string Name, Action<StreamWriter> Write)[] more) => Save(".xlsx",
    [
        ("xl/workbook.xml", w => w.Write($"<workbook xmlns=\"{S}\" xmlns:r=\"{R}\"><sheets><sheet name=\"Data\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>")),
        ("xl/_rels/workbook.xml.rels", w => w.Write($"<Relationships xmlns=\"{Pkg}\"><Relationship Id=\"rId1\" Type=\"worksheet\" Target=\"worksheets/sheet1.xml\"/></Relationships>")),
        ("xl/worksheets/sheet1.xml", w =>
        {
            w.Write($"<worksheet xmlns=\"{S}\"><sheetData>");
            rows(w);
            w.Write("</sheetData></worksheet>");
        }),
        .. more,
    ]);

    static PreviewResult? Xlsx(string path, long maxXmlBytes = OfficePreview.MaxXmlBytes) => OfficePreview.RenderXlsx(path, CancellationToken.None, null, maxXmlBytes);

    [Fact]
    public void Only_the_strings_a_sheet_shows_are_read()
    {
        string path = Excel(
            w =>
            {
                w.Write("<row r=\"1\"><c r=\"A1\" t=\"s\"><v>0</v></c><c r=\"B1\" t=\"s\"><v>2</v></c></row>");
                w.Write($"<row r=\"{OfficePreview.MaxRows + 1}\"><c r=\"A{OfficePreview.MaxRows + 1}\" t=\"s\"><v>3</v></c></row>{Broken}");
            },
            ("xl/sharedStrings.xml", w =>
            {
                w.Write($"<sst xmlns=\"{S}\"><si><t>first</t></si><si><t>");
                for (int i = 0; i < 20_000; i++) w.Write(new string('x', 1024)); // 20 MB that no cell here needs
                w.Write("</t></si><si><r><t>thi</t></r><r><t>rd</t></r></si><si><t>fourth</t></si>" + Broken);
            }));
        using var r = Frugal(() => Xlsx(path), maxBytes: 4 << 20);
        Assert.Equal(["first", "third"], Assert.Single(r!.Table!.Rows));
        Assert.True(r.Table.Truncated);
    }

    [Fact]
    public void A_workbook_past_the_size_limit_shows_its_first_rows()
    {
        string path = Excel(
            w => { for (int i = 1; i <= 1000; i++) w.Write($"<row r=\"{i}\"><c r=\"A{i}\"><v>{i}</v></c><c r=\"B{i}\" t=\"s\"><v>0</v></c></row>"); },
            ("xl/sharedStrings.xml", w => w.Write($"<sst xmlns=\"{S}\"><si><t>name</t></si></sst>")));
        using var all = Xlsx(path);
        Assert.Equal(1000, all!.Table!.Rows.Count);
        Assert.False(all.Table.Truncated);
        Assert.Equal(["1000", "name"], all.Table.Rows[999]);
        using var part = Xlsx(path, maxXmlBytes: 20_000);
        Assert.InRange(part!.Table!.Rows.Count, 100, 900);
        Assert.True(part.Table.Truncated);
        Assert.Equal(["100", "…"], part.Table.Rows[99]); // the strings were past the limit
    }

    [Fact]
    public void Cells_at_places_that_dont_exist_are_left_out()
    {
        string path = Excel(w => w.Write(
            "<row r=\"-5\"><c r=\"A1\"><v>1</v></c></row><row r=\"0\"><c><v>2</v></c></row>" +
            "<row r=\"2\"><c r=\"ZZZZZZZZZZZZZZZZ2\"><v>3</v></c><c r=\"B2\"><v>4</v></c><c r=\"2\"><v>5</v></c></row>"));
        using var r = Xlsx(path);
        Assert.Equal(2, r!.Table!.Rows.Count);
        Assert.Equal(["5", "4"], r.Table.Rows[1]);
    }

    [Fact]
    public void A_cell_holds_no_more_text_than_excel_allows()
    {
        // 200 texts in each other, each showing the half megabyte inside it again.
        string cell = string.Concat(Enumerable.Repeat("<t>", 200)) + new string('x', 500_000) + string.Concat(Enumerable.Repeat("</t>", 200));
        string path = Excel(w => w.Write($"<row r=\"1\"><c r=\"A1\" t=\"inlineStr\"><is>{cell}</is></c><c r=\"B1\" t=\"str\"><v>{new string('y', 100_000)}</v></c></row>"));
        using var r = Frugal(() => Xlsx(path), maxBytes: 20 << 20);
        Assert.Equal([OfficePreview.MaxCellChars, OfficePreview.MaxCellChars], Assert.Single(r!.Table!.Rows).Select(c => c.Length));
        Assert.NotNull(Frugal(() => OfficePreview.XlsxFirstRows(path, 40, 12, CancellationToken.None), maxBytes: 20 << 20));
    }

    [Fact]
    public void Dates_are_found_among_very_many_styles()
    {
        // As in old workbooks: tens of thousands of named styles (not the cells' own), of formats that would show dates.
        string path = Excel(
            w => w.Write("<row r=\"1\"><c r=\"A1\" s=\"0\"><v>45000</v></c><c r=\"B1\" s=\"1\"><v>45000</v></c><c r=\"C1\" s=\"2\"><v>45000</v></c><c r=\"D1\" s=\"3\"><v>45000</v></c></row>"),
            ("xl/styles.xml", w =>
            {
                w.Write($"<styleSheet xmlns=\"{S}\"><numFmts count=\"2\"><numFmt numFmtId=\"170\" formatCode=\"[$-409]d mmm yyyy\"/><numFmt numFmtId=\"171\" formatCode=\"0.00 &quot;days&quot;\"/></numFmts><cellStyleXfs>");
                for (int i = 0; i < 64_000; i++) w.Write("<xf numFmtId=\"14\" fontId=\"0\" fillId=\"0\" borderId=\"0\" applyNumberFormat=\"1\" applyAlignment=\"1\"><alignment vertical=\"top\"/><protection locked=\"0\"/></xf>");
                w.Write("</cellStyleXfs><cellXfs><xf numFmtId=\"0\"/><xf numFmtId=\"14\"/><xf numFmtId=\"170\"/><xf numFmtId=\"171\"/></cellXfs>");
                w.Write("<dxfs><dxf><numFmt numFmtId=\"171\" formatCode=\"yyyy\"/></dxf></dxfs></styleSheet>");
            }));
        using var r = Xlsx(path);
        Assert.Equal(["45000", "2023-03-15", "2023-03-15", "45000"], Assert.Single(r!.Table!.Rows));
    }

    [Theory]
    [InlineData("yyyy-mm-dd", true)]
    [InlineData("[h]:mm", true)]
    [InlineData("\"day\" d", true)]
    [InlineData("h:mm\" o'clock", true)]
    [InlineData("General", false)]
    [InlineData("[Red]\"dd\" 0.00", false)]
    [InlineData("[Blue]\"yes\";[Red]\"no\"", false)]
    [InlineData("#,##0\"h\"", false)]
    [InlineData("", false)]
    public void A_number_format_is_a_date_by_its_letters(string code, bool date) => Assert.Equal(date, OfficePreview.IsDateFormat(code));

    [Fact]
    public void A_number_format_of_megabytes_is_judged_in_a_moment()
    {
        Assert.False(Soon(() => OfficePreview.IsDateFormat(new string('[', 3_000_000))));
        Assert.False(Soon(() => OfficePreview.IsDateFormat(string.Concat(Enumerable.Repeat("[\"", 1_500_000)))));
    }

    // ---------------------------------------------------------------- PowerPoint

    const string DrawingNames = "xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\" xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\"";

    static Action<StreamWriter> Slide(string text) => w => w.Write($"<p:sld {DrawingNames}><p:cSld><a:p><a:r><a:t>{text}</a:t></a:r></a:p></p:cSld></p:sld>");

    [Fact]
    public void Slides_with_odd_names_dont_hide_the_others()
    {
        string path = Save(".pptx", ("ppt/slides/slides/x.xml", w => w.Write(Broken)), ("ppt/slides/slide10.xml", Slide("tenth")), ("ppt/slides/slide2.xml", Slide("second")));
        using var r = OfficePreview.RenderPptxText(path, CancellationToken.None);
        Assert.Equal(["Slide 2", "second", "Slide 10", "tenth"], r!.Document!.Select(b => b.Text));
        Assert.Equal("2", r.GetMeta("Slides"));
    }

    [Fact]
    public void Speaker_notes_within_each_other_dont_multiply()
    {
        // 80 shapes in each other, 80 paragraphs in each other in the last, around 200,000 empty elements.
        string body = "<p:sp><p:nvSpPr><p:nvPr><p:ph type=\"body\"/></p:nvPr></p:nvSpPr>";
        string path = Save(".pptx",
            ("ppt/presentation.xml", w => w.Write($"<p:presentation {DrawingNames} xmlns:r=\"{R}\"><p:sldIdLst><p:sldId r:id=\"rId1\"/></p:sldIdLst></p:presentation>")),
            ("ppt/_rels/presentation.xml.rels", w => w.Write($"<Relationships xmlns=\"{Pkg}\"><Relationship Id=\"rId1\" Type=\"{R}/slide\" Target=\"slides/slide1.xml\"/></Relationships>")),
            ("ppt/slides/slide1.xml", Slide("shown")),
            ("ppt/slides/_rels/slide1.xml.rels", w => w.Write($"<Relationships xmlns=\"{Pkg}\"><Relationship Id=\"rId1\" Type=\"{R}/notesSlide\" Target=\"../notesSlides/notesSlide1.xml\"/></Relationships>")),
            ("ppt/notesSlides/notesSlide1.xml", w =>
            {
                w.Write($"<p:notes {DrawingNames}>");
                for (int i = 0; i < 80; i++) w.Write(body);
                for (int i = 0; i < 80; i++) w.Write("<a:p>");
                for (int i = 0; i < 200_000; i++) w.Write("<a:r/>");
                w.Write("<a:t>note</a:t>");
                for (int i = 0; i < 80; i++) w.Write("</a:p>");
                for (int i = 0; i < 80; i++) w.Write("</p:sp>");
                w.Write("</p:notes>");
            }));
        using var r = Soon(() => OfficePreview.RenderPptxText(path, CancellationToken.None, presentationOrder: true));
        Assert.Equal(["Slide 1", "shown", "note"], r!.Document!.Take(3).Select(b => b.Text));
    }

    // ---------------------------------------------------------------- OpenDocument

    [Fact]
    public void An_opendocument_sheet_is_read_as_far_as_it_is_shown()
    {
        string path = Save(".ods", ("content.xml", w =>
        {
            w.Write($"<o:document-content {OdfNames}><o:body><o:spreadsheet><table:table table:name=\"One\"><table:table-row><table:table-cell><text:p>first</text:p></table:table-cell></table:table-row></table:table>");
            w.Write("<table:table table:name=\"Two\">");
            for (int i = 1; i <= OfficePreview.MaxRows; i++) w.Write($"<table:table-row><table:table-cell><text:p>{i}</text:p></table:table-cell></table:table-row>");
            w.Write("</table:table><table:table table:name=\"Three\"/></o:spreadsheet></o:body></o:document-content>");
        }));
        using var one = OfficePreview.RenderOdf(path, ".ods", CancellationToken.None);
        Assert.Equal(["first"], Assert.Single(one!.Table!.Rows));
        Assert.Equal(("One", "One", false), (one.Table.Caption, one.Sheet, one.SheetFromOptions));
        using var two = OfficePreview.RenderOdf(path, ".ods", CancellationToken.None, "two");
        Assert.Equal(OfficePreview.MaxRows, two!.Table!.Rows.Count);
        Assert.Equal(["2000"], two.Table.Rows[^1]);
        Assert.Equal(("Two", "Two", true), (two.Table.Caption, two.Sheet, two.SheetFromOptions));
        using var three = OfficePreview.RenderOdf(path, ".ods", CancellationToken.None, "Three");
        Assert.Empty(three!.Table!.Rows);
        Assert.Equal("Three", three.Sheet);
        using var none = OfficePreview.RenderOdf(path, ".ods", CancellationToken.None, "Four");
        Assert.Equal(("One", false), (none!.Sheet, none.SheetFromOptions));
    }

    [Fact]
    public void Spaces_written_as_numbers_dont_fill_the_memory()
    {
        string path = Save(".odt", ("content.xml", w =>
        {
            w.Write($"<o:document-content {OdfNames}><o:body><o:text><text:p>");
            for (int i = 0; i < 200_000; i++) w.Write("<text:s text:c=\"2000000000\"/>"); // 51 million, at 256 each
            w.Write("</text:p></o:text></o:body></o:document-content>");
        }));
        using var r = Frugal(() => OfficePreview.RenderOdf(path, ".odt", CancellationToken.None), maxBytes: 200 << 20);
        Assert.Equal(OfficePreview.MaxTextChars, Assert.Single(r!.Document!).Text.Length);
    }

    [Fact]
    public void Reading_stops_when_another_file_is_selected()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        string docx = Word(w => { for (int i = 1; i <= 3000; i++) w.Write($"<w:p><w:r><w:t>Line {i}</w:t></w:r></w:p>"); });
        Assert.Throws<OperationCanceledException>(() => OfficePreview.RenderDocx(docx, cts.Token));
        // One row of very many cells, all in one place.
        string xlsx = Excel(w => { w.Write("<row r=\"1\">"); for (int i = 0; i < 5000; i++) w.Write("<c r=\"A1\"><v>1</v></c>"); w.Write("</row>"); });
        Assert.Throws<OperationCanceledException>(() => OfficePreview.RenderXlsx(xlsx, cts.Token));
    }
}
