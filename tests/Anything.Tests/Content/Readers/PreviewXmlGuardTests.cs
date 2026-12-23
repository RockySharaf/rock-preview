using System.Text;
using Anything.Core.Content.Extract;
using Anything.Preview;

namespace Anything.Tests.Content.Readers;

/// <summary>
/// The preview's Office renderers (OfficePreview) read parts through the indexer's XML guards: a part nested deeper than
/// the guard allows is refused before any tree walk (XElement.Value recurses once per level and would overflow the stack),
/// while real parts read as XDocument.Load reads them (whitespace between elements left out).
/// </summary>
public sealed class PreviewXmlGuardTests : IDisposable
{
    readonly Preview.TempFolder _dir = new();

    public void Dispose() => _dir.Dispose();

    List<string> Paragraphs(string body)
    {
        string path = _dir.File("letter.docx", OfficeFixtures.Docx(body: $"<w:document xmlns:w=\"{OfficeFixtures.W}\">{body}</w:document>"));
        using var r = OfficePreview.RenderDocx(path, CancellationToken.None);
        return r!.Document!.Select(b => b.Text).ToList();
    }

    static string Nested(string element, int levels, string inside)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < levels; i++) sb.Append('<').Append(element).Append('>');
        sb.Append(inside);
        for (int i = 0; i < levels; i++) sb.Append("</").Append(element).Append('>');
        return sb.ToString();
    }

    [Fact]
    public void A_part_nested_fifty_thousand_deep_is_refused_before_it_is_walked()
        => Assert.Throws<InvalidDataException>(() => Paragraphs($"<w:p><w:r>{Nested("w:t", 50_000, "x")}</w:r></w:p>"));

    [Fact]
    public void A_part_at_the_depth_limit_still_loads()
        => Assert.Equal(["deep"], Paragraphs($"<w:p><w:r>{Nested("w:sdt", OfficeXml.MaxDepth - 5, "<w:t>deep</w:t>")}</w:r></w:p>"));

    [Fact]
    public void Whitespace_between_elements_is_left_out_as_XDocument_Load_leaves_it()
        => Assert.Equal(["One two "], Paragraphs("\n  <w:p>\n    <w:t>One</w:t>\n    <w:t xml:space=\"preserve\"> two </w:t>\n  </w:p>\n"));

    [Fact]
    public void A_part_past_the_indexers_64M_characters_is_still_read_by_the_preview()
    {
        // Shared strings of a large data export: one string past 64M characters (the indexer's cap) before the one shown.
        const string names = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        string path = _dir.File("export.xlsx", Preview.PreviewFixtures.Zip(
            ("xl/workbook.xml", w => w.Write($"<workbook xmlns=\"{names}\"><sheets><sheet name=\"S\"/></sheets></workbook>")),
            ("xl/worksheets/sheet1.xml", w => w.Write($"<worksheet xmlns=\"{names}\"><sheetData><row r=\"1\"><c r=\"A1\" t=\"s\"><v>1</v></c></row></sheetData></worksheet>")),
            ("xl/sharedStrings.xml", w =>
            {
                w.Write($"<sst xmlns=\"{names}\"><si><t>");
                for (int i = 0; i <= 64 << 10; i++) w.Write(new string('x', 1024));
                w.Write("</t></si><si><t>last</t></si></sst>");
            })));
        using var r = OfficePreview.RenderXlsx(path, CancellationToken.None);
        Assert.Equal(["last"], Assert.Single(r!.Table!.Rows));
    }
}
