using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Xml;
using System.Xml.Linq;
using Anything.Core.Content.Extract;
using Anything.Preview.Util;
using LegacyExcel = Anything.Core.Content.Extract.Office.LegacyExcel;

namespace Anything.Preview;

/// <summary>Built-in Office Open XML / OpenDocument / CSV renderers (used when no shell preview handler is registered).</summary>
internal static class OfficePreview
{
    public const int MaxRows = 2000, MaxCols = 200, MaxParagraphs = 5000;
    /// <summary>Most characters kept of one cell (as many as Excel allows in one).</summary>
    internal const int MaxCellChars = 32_767;
    /// <summary>Most spaces one OpenDocument text:s element gives.</summary>
    private const int MaxSpaces = 256;
    /// <summary>Most unpacked XML read from one document, all its parts together.</summary>
    internal const long MaxXmlBytes = 256L << 20;
    /// <summary>Most elements, attributes and texts held in memory as one tree (a paragraph, a row, or a small part).</summary>
    internal const int MaxTreeNodes = 2_000_000;
    /// <summary>Most characters of text kept of one document.</summary>
    internal const int MaxTextChars = 8 << 20;

    public static readonly HashSet<string> WordExt = new(StringComparer.OrdinalIgnoreCase) { ".docx", ".docm", ".dotx", ".dotm" };
    public static readonly HashSet<string> ExcelExt = new(StringComparer.OrdinalIgnoreCase) { ".xlsx", ".xlsm", ".xltx", ".xltm" };
    public static readonly HashSet<string> PowerPointExt = new(StringComparer.OrdinalIgnoreCase) { ".pptx", ".pptm", ".ppsx", ".ppsm", ".potx", ".potm" };
    public static readonly HashSet<string> OdfExt = new(StringComparer.OrdinalIgnoreCase) { ".odt", ".ott", ".ods", ".ots", ".odp", ".otp", ".odg" };

    private static ZipArchive OpenZip(string path, out FileStream fs)
    {
        fs = FileUtil.OpenShared(path);
        try { return new ZipArchive(fs, ZipArchiveMode.Read); }
        catch { fs.Dispose(); throw; }
    }

    private static ZipArchiveEntry? Entry(ZipArchive z, string name) =>
        z.GetEntry(name) ?? z.Entries.FirstOrDefault(e => e.FullName.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// How much of one document may still be read. A zip of a few kilobytes can unpack to gigabytes, and a tree in memory
    /// takes many times the size of its XML, so all parts are read through this. At a limit (Met) the reading ends, and
    /// what was found until then is shown.
    /// </summary>
    private sealed class XmlBudget(CancellationToken ct, long bytes = MaxXmlBytes) : ReadLimit(bytes)
    {
        public readonly CancellationToken Ct = ct;
        /// <summary>Characters that may still be read into trees.</summary>
        public int Chars = MaxTextChars;
        public readonly char[] Chunk = new char[4096];
        /// <summary>Characters that may still be shown: elements within each other show the text of the inner ones again.</summary>
        public int Shown = MaxTextChars;

        /// <summary>Adds a text that is shown, or as much of it as may be.</summary>
        public void Show(StringBuilder sb, string text)
        {
            int n = Math.Min(text.Length, Shown);
            sb.Append(text, 0, n);
            Shown -= n;
            if (n < text.Length) Met = true;
        }
    }

    /// <summary>
    /// A part's XML, read forwards only: its repeating elements (paragraphs, rows) come one at a time as small trees. The
    /// bytes pass the indexer's guards (nesting past 256 levels, tags too long, too many names throw InvalidDataException):
    /// XElement.Value and OdfText walk a tree once per level, and a crafted part nested tens of thousands deep would
    /// overflow the stack, which ends the app. A refused part fails its renderer like a broken one.
    /// </summary>
    private sealed class PartReader : IDisposable
    {
        private readonly XmlBudget _budget;
        private readonly (string Local, string Ns)[] _open = new (string, string)[OfficeXml.MaxDepth + 2];
        private int _steps;

        public PartReader(ZipArchiveEntry part, XmlBudget budget)
        {
            _budget = budget;
            Xml = OfficeXml.Create(new CappedStream(part.Open(), budget), ignoreWhitespace: true, maxCharacters: 0);
        }

        public XmlReader Xml { get; }

        /// <summary>The element the last one found by <see cref="Next"/> stands in.</summary>
        public XName? Parent { get; private set; }

        /// <summary>The next element of either name, with everything in it (elements of these names too); null at the end of the part or of the budget.</summary>
        public XElement? Next(XName name, XName? or = null)
        {
            try
            {
                while (!_budget.Met && !Xml.EOF)
                {
                    if (Xml.NodeType == XmlNodeType.Element)
                    {
                        if (Is(name) || or != null && Is(or))
                        {
                            Parent = Xml.Depth > 0 ? XName.Get(_open[Xml.Depth - 1].Local, _open[Xml.Depth - 1].Ns) : null;
                            return ReadElement(Xml, _budget);
                        }
                        _open[Xml.Depth] = (Xml.LocalName, Xml.NamespaceURI);
                    }
                    if ((++_steps & 4095) == 0) _budget.Ct.ThrowIfCancellationRequested();
                    Xml.Read();
                }
            }
            catch (XmlException) when (_budget.Met) { }
            return null;
        }

        private bool Is(XName n) => Xml.LocalName == n.LocalName && Xml.NamespaceURI == n.NamespaceName;

        public void Dispose() => Xml.Dispose();
    }

    /// <summary>
    /// The element the reader is on as a tree, as XNode.ReadFrom makes one (without the namespace declarations), leaving
    /// the reader on the node after it. Where the budget ends, the tree ends.
    /// </summary>
    private static XElement ReadElement(XmlReader r, XmlBudget budget)
    {
        XElement? root = null, at = null;
        int nodes = 0, steps = 0;
        // Texts with a comment or CDATA between them come one by one; joined here, as adding each to the tree copies all before it.
        var text = new StringBuilder();
        void EndText()
        {
            if (text.Length == 0) return;
            at!.Add(text.ToString());
            text.Clear();
        }
        do
        {
            switch (r.NodeType)
            {
                case XmlNodeType.Element:
                    EndText();
                    var e = new XElement(XName.Get(r.LocalName, r.NamespaceURI));
                    bool empty = r.IsEmptyElement;
                    nodes += 1 + r.AttributeCount;
                    while (r.MoveToNextAttribute())
                    {
                        if (r.NamespaceURI == XNamespace.Xmlns.NamespaceName) continue;
                        budget.Chars -= r.Value.Length;
                        e.Add(new XAttribute(XName.Get(r.LocalName, r.NamespaceURI), r.Value));
                    }
                    at?.Add(e);
                    root ??= e;
                    if (!empty) at = e;
                    else if (at == null) { r.Read(); return root; }
                    break;
                case XmlNodeType.EndElement when at != null:
                    EndText();
                    if (at == root) { r.Read(); return root; }
                    at = at.Parent;
                    break;
                case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace when at != null:
                    nodes++;
                    int before = text.Length;
                    if (!AppendText(r, text, budget.Chars, budget.Chunk)) budget.Met = true;
                    budget.Chars -= text.Length - before;
                    break;
            }
            if (nodes > MaxTreeNodes || budget.Chars < 0) budget.Met = true;
            if ((++steps & 4095) == 0) budget.Ct.ThrowIfCancellationRequested();
        }
        while (!budget.Met && r.Read());
        EndText();
        return root!;
    }

    /// <summary>Appends the text node the reader is on, in pieces; false when it is longer than <paramref name="max"/> characters (the rest is left out).</summary>
    private static bool AppendText(XmlReader r, StringBuilder into, int max, char[] chunk)
    {
        if (!r.CanReadValueChunk)
        {
            string v = r.Value;
            into.Append(v, 0, Math.Clamp(max, 0, v.Length));
            return v.Length <= max;
        }
        for (int n; (n = r.ReadValueChunk(chunk, 0, chunk.Length)) > 0; max -= n)
        {
            if (n > max) { into.Append(chunk, 0, Math.Max(0, max)); return false; }
            into.Append(chunk, 0, n);
        }
        return true;
    }

    /// <summary>A small part as a whole tree; null when there is no such part, or when it is larger than the budget.</summary>
    private static XDocument? LoadXml(ZipArchive z, string name, XmlBudget budget)
    {
        var e = Entry(z, name);
        if (e == null) return null;
        using var part = new PartReader(e, budget);
        try
        {
            part.Xml.MoveToContent();
            if (part.Xml.NodeType != XmlNodeType.Element) return null;
            var root = ReadElement(part.Xml, budget);
            return budget.Met ? null : new XDocument(root);
        }
        catch (XmlException) when (budget.Met)
        {
            return null;
        }
    }

    /// <summary>The text of the elements of a name inside another, one after the other.</summary>
    private static string TextOf(XElement e, XName name, XmlBudget budget)
    {
        budget.Ct.ThrowIfCancellationRequested();
        var sb = new StringBuilder();
        foreach (var t in e.Descendants(name))
        {
            if (budget.Shown == 0) break;
            budget.Show(sb, t.Value);
        }
        return sb.ToString();
    }

    private static byte[]? ReadEntry(ZipArchive z, string name, long max = 64 << 20)
    {
        var e = Entry(z, name);
        if (e == null || e.Length > max) return null;
        using var s = e.Open();
        return FileUtil.ReadUpTo(s, (int)e.Length);
    }

    private static bool IsThumbnailEntry(ZipArchiveEntry x) =>
        x.FullName.StartsWith("docProps/thumbnail", StringComparison.OrdinalIgnoreCase) ||
        x.FullName.Equals("Thumbnails/thumbnail.png", StringComparison.OrdinalIgnoreCase);

    /// <summary>The document carries a saved thumbnail (what its preview shows when no preview handler is registered).</summary>
    public static bool HasEmbeddedThumbnail(string path)
    {
        try
        {
            using var z = OpenZip(path, out var fs);
            using (fs) return z.Entries.Any(IsThumbnailEntry);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>docProps/thumbnail.* (OOXML) or Thumbnails/thumbnail.png (ODF), if the author saved one.</summary>
    public static Bitmap? EmbeddedThumbnail(string path, Size box)
    {
        using var z = OpenZip(path, out var fs);
        using (fs)
        {
            var e = z.Entries.FirstOrDefault(IsThumbnailEntry);
            if (e == null) return null;
            var bytes = ReadEntry(z, e.FullName);
            if (bytes == null) return null;
            // docProps/thumbnail.wmf/emf exist too
            if (e.FullName.EndsWith(".wmf", StringComparison.OrdinalIgnoreCase) || e.FullName.EndsWith(".emf", StringComparison.OrdinalIgnoreCase))
                return MetafileRenderer.RenderBytes(bytes, box, out _, out _);
            return BitmapUtil.Decode(bytes, box);
        }
    }

    // ------------------------------------------------------------------ Word

    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    public static PreviewResult? RenderDocx(string path, CancellationToken ct, long maxXmlBytes = MaxXmlBytes)
    {
        using var z = OpenZip(path, out var fs);
        using (fs)
        {
            var main = Entry(z, "word/document.xml");
            if (main == null) return null;
            var budget = new XmlBudget(ct, maxXmlBytes);
            using var part = new PartReader(main, budget);
            var blocks = new List<DocBlock>();
            int words = 0;
            bool more = false;
            while (!more && part.Next(W + "p") is { } outer)
            {
                foreach (var p in outer.DescendantsAndSelf(W + "p"))
                {
                    if (more = blocks.Count >= MaxParagraphs || budget.Shown == 0) break;
                    ct.ThrowIfCancellationRequested();
                    var sb = new StringBuilder();
                    foreach (var node in p.Descendants())
                    {
                        if (budget.Shown == 0) break;
                        if (node.Name == W + "t") budget.Show(sb, node.Value);
                        else if (node.Name == W + "tab") budget.Show(sb, "\t");
                        else if (node.Name == W + "br" || node.Name == W + "cr") budget.Show(sb, "\n");
                    }
                    string style = p.Element(W + "pPr")?.Element(W + "pStyle")?.Attribute(W + "val")?.Value ?? "";
                    bool list = p.Element(W + "pPr")?.Element(W + "numPr") != null;
                    var st = StyleFromName(style, list);
                    // Paragraphs nested in table cells come out one per cell: fine for a preview.
                    string text = sb.ToString();
                    words += CountWords(text);
                    blocks.Add(new DocBlock(text, st));
                }
            }
            string plus = more || budget.Met ? "+" : "";
            // drop leading/trailing empties
            while (blocks.Count > 0 && blocks[^1].Text.Length == 0) blocks.RemoveAt(blocks.Count - 1);
            var res = new PreviewResult(path, PreviewKind.Document, LegacyOfficePreview.BuiltInReader) { FormatName = "Word document", Document = blocks };
            res.AddMeta("Paragraphs", blocks.Count.ToString(CultureInfo.InvariantCulture) + plus);
            res.AddMeta("Words", words.ToString("N0", CultureInfo.InvariantCulture) + plus);
            AddCoreProps(z, res, ct);
            return res;
        }
    }

    private static int CountWords(string text)
    {
        int n = 0;
        bool inWord = false;
        foreach (char c in text)
        {
            bool letter = !char.IsWhiteSpace(c);
            if (letter && !inWord) n++;
            inWord = letter;
        }
        return n;
    }

    /// <summary>
    /// The text of a Word document's first paragraphs, as <see cref="RenderDocx"/> gives it joined line by line, but read
    /// as a stream and only as far as <paramref name="lines"/> lines: a thumbnail's page shows about 40 lines of at most
    /// 200 characters, and building the whole document took up to 220 ms for a big one. The same rules as RenderDocx
    /// (every w:p in document order with the w:t, w:tab, w:br and w:cr inside it, nested paragraphs in their own place
    /// too, empty paragraphs at the end dropped), with each line kept to its first 200 characters (more are never drawn).
    /// Null when the document has no word/document.xml or it can't be read before enough lines were found (in the part's
    /// first 32 MB).
    /// </summary>
    public static string? DocxFirstLines(string path, int lines, CancellationToken ct)
    {
        const int MaxLine = 200;
        using var z = OpenZip(path, out var fs);
        using (fs)
        {
            var e = Entry(z, "word/document.xml");
            if (e == null) return null;
            // A paragraph is a line at least, so no more of them than lines are kept (null in the stack for the others).
            var blocks = new List<LineBlock>();
            var open = new Stack<LineBlock?>();
            var chunk = new char[4096];
            int inText = 0, ready = 0, readyLines = 0;
            string w = W.NamespaceName;
            void Append(ReadOnlySpan<char> s)
            {
                foreach (var b in open)
                    foreach (char c in s)
                    {
                        if (b == null || b.Breaks >= lines) break;
                        if (c == '\n') { b.Text.Append(c); b.Breaks++; b.LineLength = 0; }
                        else if (b.LineLength < MaxLine) { b.Text.Append(c); b.LineLength++; }
                    }
            }
            try
            {
                using var s = new CappedStream(e.Open(), 32L << 20);
                using var r = OfficeXml.Create(s, ignoreWhitespace: true, maxCharacters: 0);
                int steps = 0;
                while (r.Read())
                {
                    if ((++steps & 4095) == 0) ct.ThrowIfCancellationRequested();
                    switch (r.NodeType)
                    {
                        case XmlNodeType.Element when r.NamespaceURI == w:
                            switch (r.LocalName)
                            {
                                case "p":
                                    var block = blocks.Count < lines ? new LineBlock() : null;
                                    if (block != null) blocks.Add(block);
                                    if (!r.IsEmptyElement) open.Push(block);
                                    else if (block != null) block.Done = true;
                                    break;
                                case "t":
                                    if (!r.IsEmptyElement) inText++;
                                    break;
                                case "tab":
                                    Append("\t");
                                    break;
                                case "br" or "cr":
                                    Append("\n");
                                    break;
                            }
                            break;
                        case XmlNodeType.EndElement when r.NamespaceURI == w:
                            if (r.LocalName == "p" && open.Count > 0) { if (open.Pop() is { } done) done.Done = true; }
                            else if (r.LocalName == "t" && inText > 0) inText--;
                            break;
                        case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace when inText > 0:
                            for (int n; (n = r.ReadValueChunk(chunk, 0, chunk.Length)) > 0;)
                            {
                                ct.ThrowIfCancellationRequested();
                                Append(chunk.AsSpan(0, n));
                            }
                            break;
                    }
                    // Enough lines once every paragraph begun before them has ended: the rest can't come before them.
                    while (ready < blocks.Count && blocks[ready].Done) readyLines += blocks[ready++].Breaks + 1;
                    if (readyLines >= lines) return string.Join("\n", blocks.Take(ready).Select(b => b.Text.ToString()));
                }
            }
            catch (Exception x) when (x is XmlException or InvalidDataException)
            {
                // A part that can't be read (broken, or refused by the guards): no page, as RenderDocx gives none.
                return null;
            }
            int end = blocks.Count;
            while (end > 0 && blocks[end - 1].Text.Length == 0) end--;
            return string.Join("\n", blocks.Take(end).Select(b => b.Text.ToString()));
        }
    }

    private sealed class LineBlock
    {
        public readonly StringBuilder Text = new();
        public int Breaks, LineLength;
        public bool Done;
    }

    private static DocBlockStyle StyleFromName(string style, bool list)
    {
        string s = style.Replace(" ", "").ToLowerInvariant();
        if (s is "title") return DocBlockStyle.Title;
        if (s.StartsWith("heading1") || s == "berschrift1" || s == "titre1") return DocBlockStyle.Heading1;
        if (s.StartsWith("heading2")) return DocBlockStyle.Heading2;
        if (s.StartsWith("heading")) return DocBlockStyle.Heading3;
        if (s.StartsWith("subtitle")) return DocBlockStyle.Heading2;
        if (s.StartsWith("caption")) return DocBlockStyle.Caption;
        if (list || s.StartsWith("list")) return DocBlockStyle.ListItem;
        return DocBlockStyle.Normal;
    }

    private static void AddCoreProps(ZipArchive z, PreviewResult res, CancellationToken ct)
    {
        try
        {
            var core = LoadXml(z, "docProps/core.xml", new XmlBudget(ct, 1 << 20));
            if (core?.Root == null) return;
            string? Get(string local) => core.Root.Elements().FirstOrDefault(e => e.Name.LocalName == local)?.Value;
            res.AddMeta("Title", Get("title"));
            res.AddMeta("Author", Get("creator"));
            res.AddMeta("Last modified by", Get("lastModifiedBy"));
        }
        catch { }
    }

    // ------------------------------------------------------------------ Excel

    private static readonly XNamespace S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace PR = "http://schemas.openxmlformats.org/package/2006/relationships";

    /// <param name="sheet">The sheet to show, by name (a search matched there); null or unknown = the first visible one.</param>
    public static PreviewResult? RenderXlsx(string path, CancellationToken ct, string? sheet = null, long maxXmlBytes = MaxXmlBytes)
    {
        using var z = OpenZip(path, out var fs);
        using (fs)
        {
            var budget = new XmlBudget(ct, maxXmlBytes);
            var wb = LoadXml(z, "xl/workbook.xml", budget);
            if (wb?.Root == null) return null;
            var sheets = wb.Root.Element(S + "sheets")?.Elements(S + "sheet").ToList() ?? new();
            if (sheets.Count == 0) return null;
            var visible = sheets.FirstOrDefault(sh => (string?)sh.Attribute("state") is null or "visible") ?? sheets[0];
            var named = ByName(sheets, sheet, sh => (string?)sh.Attribute("name"));
            var first = named ?? visible;
            string sheetName = (string?)first.Attribute("name") ?? "Sheet1";
            string? rid = (string?)first.Attribute(R + "id");
            string target = "xl/worksheets/sheet1.xml";
            var rels = LoadXml(z, "xl/_rels/workbook.xml.rels", budget);
            var rel = rels?.Root?.Elements(PR + "Relationship").FirstOrDefault(r => (string?)r.Attribute("Id") == rid);
            if (rel != null)
            {
                string t = (string?)rel.Attribute("Target") ?? "";
                target = t.StartsWith('/') ? t.TrimStart('/') : "xl/" + t;
            }
            var dateStyles = ReadDateStyles(z, ct);
            ct.ThrowIfCancellationRequested();

            var se = Entry(z, target);
            if (se == null) return null;
            var rows = new SortedDictionary<int, Dictionary<int, string>>();
            // Cells of shared strings: read afterwards, only those shown here (an export can have hundreds of megabytes of them).
            var sharedCells = new List<(int Row, int Col, int Index)>();
            int maxCol = 0;
            bool truncated = false;
            void Put(int row, int col, string text)
            {
                if (text.Length == 0) return;
                if (text.Length > MaxCellChars) text = text[..MaxCellChars];
                if (!rows.TryGetValue(row, out var cells)) rows[row] = cells = new Dictionary<int, string>();
                cells[col] = text;
                if (col > maxCol) maxCol = col;
            }
            void ReadCells(XmlReader xr)
            {
                int curRow = 0, nextCol = 0, steps = 0;
                xr.MoveToContent();
                while (!xr.EOF && !budget.Met)
                {
                    if ((++steps & 1023) == 0) ct.ThrowIfCancellationRequested();
                    if (xr.NodeType != XmlNodeType.Element) { xr.Read(); continue; }
                    if (xr.LocalName == "row")
                    {
                        curRow = int.TryParse(xr.GetAttribute("r"), out int rr) ? rr : curRow + 1;
                        nextCol = 1;
                        if (curRow > MaxRows) { truncated = true; break; }
                        xr.Read();
                        continue;
                    }
                    if (xr.LocalName != "c" || curRow < 1) { xr.Read(); continue; }
                    // ReadElement consumes exactly this element and leaves the reader on the next node: don't Read() again.
                    var c = ReadElement(xr, budget);
                    string? refAttr = (string?)c.Attribute("r");
                    int col = refAttr != null ? ColumnIndex(refAttr) : nextCol;
                    nextCol = col + 1;
                    if (col > MaxCols) { truncated = true; continue; }
                    string? type = (string?)c.Attribute("t");
                    string? v = c.Element(S + "v")?.Value;
                    string text;
                    switch (type)
                    {
                        case "s":
                            if (int.TryParse(v, out int si) && si >= 0) sharedCells.Add((curRow, col, si));
                            continue;
                        case "inlineStr":
                            text = InlineText(c);
                            break;
                        case "b":
                            text = v == "1" ? "TRUE" : "FALSE";
                            break;
                        case "str":
                        case "e":
                            text = v ?? "";
                            break;
                        default:
                            text = FormatNumber(v, (int?)c.Attribute("s") is int st && dateStyles.Contains(st));
                            break;
                    }
                    Put(curRow, col, text);
                }
            }
            using (var part = new PartReader(se, budget))
            {
                try { ReadCells(part.Xml); }
                catch (XmlException) when (budget.Met) { } // the cells read by then are shown
            }
            if (sharedCells.Count > 0)
            {
                bool all = SharedStrings(z, sharedCells.Select(x => x.Index).ToHashSet(), budget, ct, out var shared);
                // Where the budget ended before a cell's string, the cell says that something is there.
                foreach (var (row, col, index) in sharedCells) Put(row, col, shared.GetValueOrDefault(index, all ? "" : "…"));
            }
            truncated |= budget.Met;
            int lastRow = rows.Count == 0 ? 0 : rows.Keys.Max();
            var columns = Enumerable.Range(1, Math.Max(1, maxCol)).Select(ColumnName).ToList();
            var outRows = new List<string[]>(lastRow);
            for (int r = 1; r <= lastRow; r++)
            {
                var arr = new string[columns.Count];
                if (rows.TryGetValue(r, out var cells))
                    foreach (var kv in cells) arr[kv.Key - 1] = kv.Value;
                for (int i = 0; i < arr.Length; i++) arr[i] ??= "";
                outRows.Add(arr);
            }
            var res = new PreviewResult(path, PreviewKind.Table, LegacyOfficePreview.BuiltInReader)
            {
                FormatName = "Excel workbook",
                Table = new TableData
                {
                    Columns = columns, Rows = outRows, ShowRowNumbers = true, Truncated = truncated,
                    Caption = sheets.Count <= 1 ? sheetName
                        : named != null ? $"{sheetName}  (sheet {sheets.IndexOf(first) + 1} of {sheets.Count})"
                        : $"{sheetName}  (sheet 1 of {sheets.Count})",
                },
                Sheet = sheetName,
                SheetFromOptions = named != null && !ReferenceEquals(named, visible),
            };
            res.AddMeta("Sheets", string.Join(", ", sheets.Select(sh => (string?)sh.Attribute("name")).Take(12)) + (sheets.Count > 12 ? ", …" : ""));
            res.AddMeta("Shown", $"{outRows.Count} rows × {columns.Count} columns" + (truncated ? " (truncated)" : ""));
            AddCoreProps(z, res, ct);
            return res;
        }
    }

    /// <summary>The text of a cell that holds its string itself (an is element), phonetic runs left out.</summary>
    private static string InlineText(XElement cell)
    {
        var sb = new StringBuilder();
        foreach (var t in cell.Element(S + "is")?.Descendants(S + "t") ?? Enumerable.Empty<XElement>())
        {
            if (sb.Length > MaxCellChars) break; // enough for any cell
            if (t.Parent?.Name != S + "rPh") sb.Append(t.Value);
        }
        return sb.ToString();
    }

    /// <summary>Most uncompressed XML read from the sheet for <see cref="XlsxFirstRows"/>; the rows found by then are kept.</summary>
    internal const long FirstRowsMaxSheetBytes = 4L << 20;
    /// <summary>Most uncompressed XML read from the shared strings for <see cref="XlsxFirstRows"/>; past it, no rows.</summary>
    internal const long FirstRowsMaxSharedBytes = 8L << 20;
    /// <summary>Highest shared-string index <see cref="XlsxFirstRows"/> reads up to; a cell needing a later one gives no rows.</summary>
    internal const int FirstRowsMaxSharedIndex = 200_000;
    // workbook.xml and its relationships are small in real files; a larger part is not read further.
    private const long FirstRowsMaxPartBytes = 4L << 20;
    /// <summary>Most uncompressed XML read from xl/styles.xml for <see cref="XlsxFirstRows"/>' dates; a larger part leaves numbers as numbers.</summary>
    internal const long FirstRowsMaxStylesBytes = 2L << 20;

    /// <summary>
    /// The first rows of a workbook's first visible sheet (as <see cref="RenderXlsx"/> picks it with no sheet named), for a
    /// thumbnail: read as streams and only as far as needed, as <see cref="DocxFirstLines"/> reads a Word document. Rows by
    /// row number from row 1 up to <paramref name="maxRows"/>, columns from A up to <paramref name="maxColumns"/>; a null
    /// for an empty cell, trailing empty cells and trailing empty rows cut (an empty list: nothing to show). The sheet's
    /// XML is read up to row <paramref name="maxRows"/> or <see cref="FirstRowsMaxSheetBytes"/>, whichever comes first
    /// (the rows found by then are kept); the shared strings only up to the highest index those cells use. Cell text
    /// follows RenderXlsx (shared and inline strings, numbers, booleans, errors, formula strings), except that a number whose
    /// cell style is a date, a time, both or an elapsed time shows as the old-format reader shows it (LegacyExcel's kinds
    /// and text, in the workbook's 1900 or 1904 system): the styles' number formats are read only when a sheet has numbers,
    /// and not at all past <see cref="FirstRowsMaxStylesBytes"/> or when broken (numbers then show as numbers, as before).
    /// Null when the workbook can't be read (not a zip, no workbook part, no sheet part, broken XML), or when a cell needs
    /// a shared string past <see cref="FirstRowsMaxSharedIndex"/> or past <see cref="FirstRowsMaxSharedBytes"/> of shared
    /// strings. May throw IOException or UnauthorizedAccessException for a file that can't be opened, and
    /// OperationCanceledException.
    /// </summary>
    public static List<string?[]>? XlsxFirstRows(string path, int maxRows, int maxColumns, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (maxRows <= 0 || maxColumns <= 0) return new List<string?[]>();
        ZipArchive z;
        FileStream fs;
        try { z = OpenZip(path, out fs); }
        catch (InvalidDataException) { return null; }
        using (fs)
        using (z)
        {
            try
            {
                string? target = FirstVisibleSheetPart(z, out bool date1904);
                if (target == null) return null;
                var se = Entry(z, target);
                if (se == null) return null;
                ct.ThrowIfCancellationRequested();

                // Cells by row number, then column; shared-string cells hold their index until the strings are read.
                var rows = new SortedDictionary<int, Dictionary<int, string>>();
                var sharedCells = new List<(int Row, int Col, int Index)>();
                // Number cells with their style, shown as dates afterwards when their style says so.
                var numberCells = new List<(int Row, int Col, string Value, int Style)>();
                using (var s = new CappedStream(se.Open(), FirstRowsMaxSheetBytes))
                {
                    try
                    {
                        using var xr = OfficeXml.Create(s, ignoreWhitespace: true, maxCharacters: 0);
                        int curRow = 0, nextCol = 1;
                        xr.MoveToContent();
                        while (!xr.EOF)
                        {
                            if (xr.NodeType != XmlNodeType.Element) { xr.Read(); continue; }
                            if (xr.LocalName == "row")
                            {
                                curRow = int.TryParse(xr.GetAttribute("r"), out int rr) ? rr : curRow + 1;
                                nextCol = 1;
                                if (curRow > maxRows) break;
                                if ((curRow & 127) == 0) ct.ThrowIfCancellationRequested();
                                xr.Read();
                                continue;
                            }
                            if (xr.LocalName != "c" || curRow < 1) { xr.Read(); continue; }
                            // ReadFrom consumes exactly this element and leaves the reader on the next node.
                            var c = (XElement)XNode.ReadFrom(xr);
                            string? refAttr = (string?)c.Attribute("r");
                            int col = refAttr != null ? ColumnIndex(refAttr) : nextCol;
                            nextCol = col + 1;
                            if (col > maxColumns) continue;
                            string? type = (string?)c.Attribute("t");
                            string? v = c.Element(S + "v")?.Value;
                            string text;
                            switch (type)
                            {
                                case "s":
                                    if (int.TryParse(v, out int si) && si >= 0)
                                    {
                                        if (si > FirstRowsMaxSharedIndex) return null;
                                        sharedCells.Add((curRow, col, si));
                                    }
                                    continue;
                                case "inlineStr":
                                    text = InlineText(c);
                                    break;
                                case "b":
                                    text = v == "1" ? "TRUE" : "FALSE";
                                    break;
                                case "str":
                                case "e":
                                    text = v ?? "";
                                    break;
                                default:
                                    text = FormatNumber(v, false);
                                    if (text.Length > 0 && type is null or "n")
                                        numberCells.Add((curRow, col, v!, int.TryParse((string?)c.Attribute("s"), out int style) ? style : 0));
                                    break;
                            }
                            if (text.Length == 0) continue;
                            if (!rows.TryGetValue(curRow, out var cells)) rows[curRow] = cells = new Dictionary<int, string>();
                            cells[col] = text;
                        }
                    }
                    catch (XmlException) when (s.Capped)
                    {
                        // The sheet's XML ended at the cap mid-way: the rows found before it are kept.
                    }
                }

                if (numberCells.Count > 0 && CellDateKinds(z) is { } kinds)
                {
                    foreach (var (row, col, value, style) in numberCells)
                    {
                        if (style < 0 || style >= kinds.Length || kinds[style] == LegacyExcel.DateKind.None) continue;
                        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double serial)) continue;
                        if (LegacyExcel.DateText(serial, kinds[style], date1904) is { } date) rows[row][col] = date;
                    }
                }

                if (sharedCells.Count > 0)
                {
                    if (!SharedStrings(z, sharedCells.Select(x => x.Index).ToHashSet(), new ReadLimit(FirstRowsMaxSharedBytes), ct, out var shared)) return null;
                    foreach (var (row, col, index) in sharedCells)
                    {
                        string text = shared.GetValueOrDefault(index, "");
                        if (text.Length == 0) continue;
                        if (!rows.TryGetValue(row, out var cells)) rows[row] = cells = new Dictionary<int, string>();
                        cells[col] = text;
                    }
                }

                var result = new List<string?[]>();
                if (rows.Count == 0) return result;
                int lastRow = rows.Keys.Max();
                for (int r = 1; r <= lastRow; r++)
                {
                    if (!rows.TryGetValue(r, out var cells)) { result.Add(Array.Empty<string?>()); continue; }
                    var arr = new string?[cells.Keys.Max()];
                    foreach (var kv in cells) arr[kv.Key - 1] = kv.Value;
                    result.Add(arr);
                }
                return result;
            }
            catch (Exception e) when (e is XmlException or InvalidDataException)
            {
                // A part that can't be read (broken, or refused by the guards): no rows, as RenderXlsx gives none.
                return null;
            }
        }
    }

    /// <summary>
    /// The part of the first visible sheet (as RenderXlsx picks it), from xl/workbook.xml and its relationships read as
    /// streams; null when the workbook lists no sheet. <paramref name="date1904"/>: the workbook counts dates from 1904
    /// (workbookPr, which comes before the sheets).
    /// </summary>
    private static string? FirstVisibleSheetPart(ZipArchive z, out bool date1904)
    {
        date1904 = false;
        var wb = Entry(z, "xl/workbook.xml");
        if (wb == null) return null;
        string? firstId = null, visibleId = null;
        bool any = false, visibleFound = false;
        using (var s = new CappedStream(wb.Open(), FirstRowsMaxPartBytes))
        using (var xr = OfficeXml.Create(s, ignoreWhitespace: true, maxCharacters: 0))
        {
            while (xr.Read())
            {
                if (xr.NodeType != XmlNodeType.Element || xr.NamespaceURI != S.NamespaceName) continue;
                if (xr.LocalName == "workbookPr")
                {
                    date1904 = xr.GetAttribute("date1904") is "1" or "true";
                    continue;
                }
                if (xr.LocalName != "sheet") continue;
                string? state = xr.GetAttribute("state");
                string? rid = xr.GetAttribute("id", R.NamespaceName);
                if (!any) { any = true; firstId = rid; }
                if (state is null or "visible") { visibleFound = true; visibleId = rid; break; }
            }
        }
        if (!any) return null;
        string? id = visibleFound ? visibleId : firstId;
        string target = "xl/worksheets/sheet1.xml";
        var re = Entry(z, "xl/_rels/workbook.xml.rels");
        if (re != null && id != null)
        {
            using var s = new CappedStream(re.Open(), FirstRowsMaxPartBytes);
            using var xr = OfficeXml.Create(s, ignoreWhitespace: true, maxCharacters: 0);
            while (xr.Read())
            {
                if (xr.NodeType != XmlNodeType.Element || xr.LocalName != "Relationship" || xr.NamespaceURI != PR.NamespaceName) continue;
                if (xr.GetAttribute("Id") != id) continue;
                target = PartPath("xl/", xr.GetAttribute("Target") ?? "");
                break;
            }
        }
        return target;
    }

    /// <summary>
    /// The shared strings of the indexes <paramref name="wanted"/>, by index (an si is a plain t, or runs whose t follow one
    /// another; phonetic runs are left out), read as a stream that stops once the last one needed is read. None when there
    /// is no such part. False when <paramref name="limit"/> was met before that, or the strings became too long to hold:
    /// then there are only those found until then.
    /// </summary>
    private static bool SharedStrings(ZipArchive z, HashSet<int> wanted, ReadLimit limit, CancellationToken ct, out Dictionary<int, string> strings)
    {
        var found = strings = new Dictionary<int, string>();
        var e = Entry(z, "xl/sharedStrings.xml");
        if (e == null) return true;
        string ns = S.NamespaceName;
        int index = 0, last = wanted.Max(), chars = 0, steps = 0;
        var chunk = new char[4096];
        using var s = new CappedStream(e.Open(), limit);
        void Add(string text)
        {
            if (!wanted.Contains(index++)) return;
            found[index - 1] = text;
            chars += text.Length;
        }
        try
        {
            using var xr = OfficeXml.Create(s, ignoreWhitespace: true, maxCharacters: 0);
            StringBuilder? direct = null, runs = null, into = null;
            string? child = null; // the element straight in the si that the reader is in (r, rPh...)
            int siDepth = -1, tDepth = -1;
            while (xr.Read())
            {
                switch (xr.NodeType)
                {
                    case XmlNodeType.Element when xr.NamespaceURI == ns:
                        if (siDepth < 0)
                        {
                            if (xr.LocalName != "si") break;
                            if (xr.IsEmptyElement) Add("");
                            else { siDepth = xr.Depth; direct = null; runs = null; child = null; }
                        }
                        else if (xr.LocalName == "t" && !xr.IsEmptyElement && into == null)
                        {
                            // A t straight in the si is the plain string; one in an r (straight in the si) is a run; any
                            // other t (in a phonetic rPh) is left out.
                            if (xr.Depth == siDepth + 1) into = direct ??= new StringBuilder();
                            else if (xr.Depth == siDepth + 2 && child == "r") into = runs ??= new StringBuilder();
                            if (into != null) tDepth = xr.Depth;
                        }
                        else if (xr.Depth == siDepth + 1) child = xr.LocalName;
                        break;
                    case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace when into != null:
                        if (wanted.Contains(index)) AppendText(xr, into, MaxCellChars - into.Length, chunk);
                        break;
                    case XmlNodeType.EndElement when siDepth >= 0:
                        if (into != null && xr.Depth == tDepth) into = null;
                        else if (xr.Depth == siDepth + 1) child = null;
                        else if (xr.Depth == siDepth)
                        {
                            Add(runs is { Length: > 0 } ? runs.ToString() : direct?.ToString() ?? "");
                            siDepth = -1;
                        }
                        break;
                }
                if (index > last) return true;
                if (chars > MaxTextChars) return false;
                if ((++steps & 4095) == 0) ct.ThrowIfCancellationRequested();
            }
            return true;
        }
        catch (XmlException) when (s.Capped)
        {
            return false;
        }
    }

    /// <summary>
    /// What each cell style (by its index in cellXfs, the s of a cell) shows of a serial date, by the old-format reader's
    /// rules (LegacyExcel: a custom format of the workbook by its letters, else the built-in format's kind), from
    /// xl/styles.xml read as a stream up to the end of cellXfs. Null when there is no styles part, or when it is larger
    /// than <see cref="FirstRowsMaxStylesBytes"/> uncompressed, or broken: the numbers then show as numbers.
    /// </summary>
    private static LegacyExcel.DateKind[]? CellDateKinds(ZipArchive z)
    {
        var e = Entry(z, "xl/styles.xml");
        if (e == null || e.Length > FirstRowsMaxStylesBytes) return null;
        var custom = new Dictionary<int, LegacyExcel.DateKind>();
        var formats = new List<int>();
        string ns = S.NamespaceName;
        CappedStream? s = null;
        try
        {
            // Opened inside the try: a damaged entry (bad header, unknown compression) costs the dates, not the page.
            // One byte over the cap is let through: a part of exactly the cap reads to its end without counting as cut.
            s = new CappedStream(e.Open(), FirstRowsMaxStylesBytes + 1);
            using var xr = OfficeXml.Create(s, ignoreWhitespace: true, maxCharacters: 0);
            // Only the numFmts and cellXfs straight under the root: a dxf and cellStyleXfs have numFmt and xf elements too.
            bool inFormats = false, inCellXfs = false;
            while (xr.Read())
            {
                if (xr.NodeType == XmlNodeType.EndElement && xr.Depth == 1)
                {
                    if (inCellXfs) break; // the styles after it are not needed
                    inFormats = false;
                    continue;
                }
                if (xr.NodeType != XmlNodeType.Element || xr.NamespaceURI != ns) continue;
                if (xr.Depth == 1)
                {
                    inFormats = xr.LocalName == "numFmts" && !xr.IsEmptyElement;
                    inCellXfs = xr.LocalName == "cellXfs" && !xr.IsEmptyElement;
                }
                else if (xr.Depth == 2 && inFormats && xr.LocalName == "numFmt")
                {
                    if (int.TryParse(xr.GetAttribute("numFmtId"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int id))
                        custom[id] = LegacyExcel.FormatKind(xr.GetAttribute("formatCode") ?? "");
                }
                else if (xr.Depth == 2 && inCellXfs && xr.LocalName == "xf")
                    formats.Add(int.TryParse(xr.GetAttribute("numFmtId"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) ? id : 0);
            }
            if (s.Capped) return null; // more than the cap after all (the size the zip gave was wrong)
        }
        catch (Exception ex) when (ex is XmlException or InvalidDataException or IOException)
        {
            return null; // damaged, broken, refused by the guards, or cut at the cap
        }
        finally
        {
            s?.Dispose();
        }
        var kinds = new LegacyExcel.DateKind[formats.Count];
        for (int i = 0; i < kinds.Length; i++)
            kinds[i] = custom.TryGetValue(formats[i], out var kind) ? kind : LegacyExcel.BuiltInKind(formats[i]);
        return kinds;
    }

    /// <summary>The bytes that may still be read, by all streams that share it. Met: there was more.</summary>
    private class ReadLimit(long bytes)
    {
        public long Left = bytes;
        public bool Met;
    }

    /// <summary>A read-only stream that ends after <c>limit</c> bytes of the one it wraps (and owns); Capped says it did.</summary>
    private sealed class CappedStream(Stream inner, ReadLimit limit) : Stream
    {
        public CappedStream(Stream inner, long bytes) : this(inner, new ReadLimit(bytes)) { }
        public bool Capped => limit.Met;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (limit.Left <= 0)
            {
                if (buffer.Length > 0) limit.Met = true;
                return 0;
            }
            int n = inner.Read(buffer[..(int)Math.Min(buffer.Length, limit.Left)]);
            limit.Left -= n;
            return n;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>The item whose name is <paramref name="name"/> (exactly, else ignoring case, as Excel compares sheet names); null when none.</summary>
    internal static T? ByName<T>(IReadOnlyList<T> items, string? name, Func<T, string?> nameOf) where T : class
    {
        if (string.IsNullOrEmpty(name)) return null;
        return items.FirstOrDefault(i => string.Equals(nameOf(i), name, StringComparison.Ordinal))
            ?? items.FirstOrDefault(i => string.Equals(nameOf(i), name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The cell styles that show dates or times. Read on its own budget: a sheet is shown whatever its styles are.</summary>
    private static HashSet<int> ReadDateStyles(ZipArchive z, CancellationToken ct)
    {
        var set = new HashSet<int>();
        try
        {
            var st = Entry(z, "xl/styles.xml");
            if (st == null) return set;
            using var part = new PartReader(st, new XmlBudget(ct, 64L << 20));
            var custom = new Dictionary<int, bool>(); // the workbook's own formats: whether they are dates
            int i = 0;
            // One small element at a time: an old workbook can have 64,000 styles, and as many of the other kinds of xf.
            while (part.Next(S + "numFmt", S + "xf") is { } e)
            {
                if (e.Name == S + "numFmt")
                {
                    if (part.Parent == S + "numFmts" && int.TryParse((string?)e.Attribute("numFmtId"), out int own))
                        custom[own] = IsDateFormat((string?)e.Attribute("formatCode") ?? "");
                    continue;
                }
                if (part.Parent != S + "cellXfs") continue;
                int id = int.TryParse((string?)e.Attribute("numFmtId"), out int n) ? n : 0;
                bool isDate = id is >= 14 and <= 22 or >= 45 and <= 47;
                if (!isDate && custom.TryGetValue(id, out bool ownDate)) isDate = ownDate;
                if (isDate) set.Add(i);
                i++;
            }
        }
        catch (Exception e) when (e is not OperationCanceledException) { }
        return set;
    }

    /// <summary>A number format that shows a date or a time, by its letters outside of "text" and [conditions].</summary>
    internal static bool IsDateFormat(string code)
    {
        var sb = new StringBuilder(code.Length);
        int lastBracket = code.LastIndexOf(']'), lastQuote = code.LastIndexOf('"'); // no search past the last one there is
        for (int i = 0; i < code.Length; i++)
        {
            if (code[i] == '[' && i < lastBracket) i = code.IndexOf(']', i);
            else if (code[i] == '"' && i < lastQuote) i = code.IndexOf('"', i + 1);
            else sb.Append(code[i]);
        }
        string c = sb.ToString().ToLowerInvariant();
        return (c.Contains('y') || c.Contains('d') || c.Contains("mm") || c.Contains('h')) && !c.Contains('0') && !c.Contains('#');
    }

    private static string FormatNumber(string? v, bool isDate)
    {
        if (string.IsNullOrEmpty(v)) return "";
        if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) return v;
        if (isDate && d > 0 && d < 2958466)
        {
            var dt = DateTime.FromOADate(d);
            return dt.TimeOfDay == TimeSpan.Zero ? dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : d < 1 ? dt.ToString("HH:mm:ss", CultureInfo.InvariantCulture) : dt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        }
        return d.ToString("G15", CultureInfo.CurrentCulture);
    }

    private static int ColumnIndex(string cellRef)
    {
        int col = 0;
        foreach (char ch in cellRef)
        {
            if (ch is >= 'A' and <= 'Z') col = col * 26 + (ch - 'A' + 1);
            else if (ch is >= 'a' and <= 'z') col = col * 26 + (ch - 'a' + 1);
            else break;
            if (col > 1 << 20) break; // far past the last column there is (XFD)
        }
        return Math.Max(1, col);
    }

    internal static string ColumnName(int col)
    {
        var sb = new StringBuilder();
        while (col > 0) { col--; sb.Insert(0, (char)('A' + col % 26)); col /= 26; }
        return sb.ToString();
    }

    // ------------------------------------------------------------------ PowerPoint (text outline)

    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";

    /// <param name="presentationOrder">
    /// As the index reads the deck (a search match points at a slide): slides in the presentation's own order
    /// (sldIdLst), numbered by position, each followed by its speaker notes. Otherwise slides by part number, no notes.
    /// </param>
    public static PreviewResult? RenderPptxText(string path, CancellationToken ct, bool presentationOrder = false)
    {
        using var z = OpenZip(path, out var fs);
        using (fs)
        {
            var slides = z.Entries
                .Where(e => e.FullName.StartsWith("ppt/slides/slide", StringComparison.OrdinalIgnoreCase) && e.Name.StartsWith("slide", StringComparison.OrdinalIgnoreCase)
                    && e.Name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                .Select(e => (Entry: e, Num: int.TryParse(e.Name.AsSpan(5, e.Name.Length - 9), out int n) ? n : 0))
                .OrderBy(x => x.Num).ToList();
            if (slides.Count == 0) return null;
            var budget = new XmlBudget(ct);
            if (presentationOrder && PresentationOrder(z, budget) is { Count: > 0 } ordered)
                slides = ordered.Select((e, i) => (e, i + 1)).ToList();
            var blocks = new List<DocBlock>();
            foreach (var (e, num) in slides)
            {
                ct.ThrowIfCancellationRequested();
                blocks.Add(new DocBlock($"Slide {num}", DocBlockStyle.Heading2));
                using (var part = new PartReader(e, budget))
                {
                    while (blocks.Count <= MaxParagraphs && part.Next(A + "p") is { } p)
                    {
                        string t = TextOf(p, A + "t", budget);
                        if (t.Length > 0) blocks.Add(new DocBlock(t, DocBlockStyle.ListItem));
                    }
                }
                if (presentationOrder)
                    foreach (var note in SlideNotes(z, e, budget)) blocks.Add(new DocBlock(note, DocBlockStyle.Caption));
                if (blocks.Count > MaxParagraphs || budget.Met) break;
            }
            var res = new PreviewResult(path, PreviewKind.Document, LegacyOfficePreview.BuiltInReader) { FormatName = "PowerPoint presentation", Document = blocks, ShapedByMatch = presentationOrder };
            res.AddMeta("Slides", slides.Count.ToString(CultureInfo.InvariantCulture));
            AddCoreProps(z, res, ct);
            return res;
        }
    }

    /// <summary>The slide parts in presentation order (ppt/presentation.xml sldIdLst through its rels); null when that can't be read.</summary>
    private static List<ZipArchiveEntry>? PresentationOrder(ZipArchive z, XmlBudget budget)
    {
        try
        {
            var pres = LoadXml(z, "ppt/presentation.xml", budget);
            var rels = LoadXml(z, "ppt/_rels/presentation.xml.rels", budget);
            if (pres?.Root == null || rels?.Root == null) return null;
            var targets = rels.Root.Elements(PR + "Relationship")
                .Where(r => (string?)r.Attribute("Id") != null)
                .GroupBy(r => (string)r.Attribute("Id")!)
                .ToDictionary(g => g.Key, g => (string?)g.First().Attribute("Target") ?? "");
            var list = new List<ZipArchiveEntry>();
            // Every slide shown takes a line at least.
            foreach (var id in (pres.Root.Element(P + "sldIdLst")?.Elements(P + "sldId") ?? Enumerable.Empty<XElement>()).Take(MaxParagraphs + 1))
            {
                budget.Ct.ThrowIfCancellationRequested();
                if ((string?)id.Attribute(R + "id") is not { } rid || !targets.TryGetValue(rid, out var target)) return null;
                if (Entry(z, PartPath("ppt/", target)) is not { } e) return null;
                list.Add(e);
            }
            return list;
        }
        catch (Exception e) when (e is XmlException or IOException or InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>The speaker notes of a slide (its notesSlide's body placeholder), one string per paragraph.</summary>
    private static List<string> SlideNotes(ZipArchive z, ZipArchiveEntry slide, XmlBudget budget)
    {
        var notes = new List<string>();
        try
        {
            string dir = slide.FullName[..(slide.FullName.LastIndexOf('/') + 1)];
            var rels = LoadXml(z, dir + "_rels/" + slide.Name + ".rels", budget);
            string? target = rels?.Root?.Elements(PR + "Relationship")
                .FirstOrDefault(r => ((string?)r.Attribute("Type"))?.EndsWith("/notesSlide", StringComparison.Ordinal) == true)
                ?.Attribute("Target")?.Value;
            if (target == null || Entry(z, PartPath(dir, target)) is not { } entry) return notes;
            using var part = new PartReader(entry, budget);
            while (part.Next(P + "sp") is { } sp)
            {
                var ph = sp.Element(P + "nvSpPr")?.Element(P + "nvPr")?.Element(P + "ph");
                if ((string?)ph?.Attribute("type") != "body") continue;
                foreach (var p in sp.Descendants(A + "p"))
                {
                    string t = TextOf(p, A + "t", budget);
                    if (t.Length > 0) notes.Add(t);
                    if (notes.Count > MaxParagraphs) return notes;
                }
            }
        }
        catch (Exception e) when (e is XmlException or IOException or InvalidDataException) { }
        return notes;
    }

    /// <summary>A relationship target resolved against the folder of its source part ("../notesSlides/n.xml", "/ppt/x.xml").</summary>
    private static string PartPath(string folder, string target)
    {
        if (target.StartsWith('/')) return target.TrimStart('/');
        var parts = new List<string>(folder.Split('/', StringSplitOptions.RemoveEmptyEntries));
        foreach (var seg in target.Split('/'))
        {
            if (seg == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); }
            else if (seg is not ("" or ".")) parts.Add(seg);
        }
        return string.Join('/', parts);
    }

    // ------------------------------------------------------------------ OpenDocument

    private static readonly XNamespace OText = "urn:oasis:names:tc:opendocument:xmlns:text:1.0";
    private static readonly XNamespace OTable = "urn:oasis:names:tc:opendocument:xmlns:table:1.0";

    /// <param name="sheet">For spreadsheets: the table to show, by name (a search matched there); null or unknown = the first.</param>
    public static PreviewResult? RenderOdf(string path, string ext, CancellationToken ct, string? sheet = null)
    {
        using var z = OpenZip(path, out var fs);
        using (fs)
        {
            var part = Entry(z, "content.xml");
            if (part == null) return null;
            var budget = new XmlBudget(ct);
            bool isSheet = ext is ".ods" or ".ots";
            if (isSheet)
            {
                // The table to show, counted from the first: one that is looked for by name is found on a first way through.
                int wanted = string.IsNullOrEmpty(sheet) ? 0 : Math.Max(0, TableIndex(part, sheet, new XmlBudget(ct)));
                string? tableName = null;
                int tables = 0;
                var rows = new List<string[]>();
                int maxCols = 0;
                void AddRow(XElement row)
                {
                    int rep = Math.Min(int.TryParse((string?)row.Attribute(OTable + "number-rows-repeated"), out int rr) ? rr : 1, 50);
                    var cells = new List<string>();
                    foreach (var cell in row.Elements().Where(e => e.Name == OTable + "table-cell" || e.Name == OTable + "covered-table-cell"))
                    {
                        int crep = int.TryParse((string?)cell.Attribute(OTable + "number-columns-repeated"), out int cr) ? cr : 1;
                        string text = string.Join("\n", cell.Elements(OText + "p").Select(p => p.Value));
                        if (text.Length > MaxCellChars) text = text[..MaxCellChars];
                        int count = Math.Min(crep, MaxCols - cells.Count);
                        for (int i = 0; i < count; i++) cells.Add(text);
                        if (cells.Count >= MaxCols) break;
                    }
                    while (cells.Count > 0 && cells[^1].Length == 0) cells.RemoveAt(cells.Count - 1);
                    for (int i = 0; i < rep && rows.Count < MaxRows; i++) rows.Add(cells.ToArray());
                    maxCols = Math.Max(maxCols, cells.Count);
                }
                using (var p = new PartReader(part, budget))
                {
                    var r = p.Xml;
                    int depth = -1, steps = 0; // depth: of the table shown, once it has begun
                    try
                    {
                        r.MoveToContent();
                        while (!r.EOF && !budget.Met && rows.Count < MaxRows)
                        {
                            if ((++steps & 4095) == 0) ct.ThrowIfCancellationRequested();
                            if (depth >= 0 && r.NodeType == XmlNodeType.EndElement && r.Depth == depth) break;
                            bool own = r.NodeType == XmlNodeType.Element && r.NamespaceURI == OTable.NamespaceName;
                            if (own && depth < 0 && r.LocalName == "table" && tables++ == wanted)
                            {
                                tableName = r.GetAttribute("name", OTable.NamespaceName);
                                depth = r.Depth;
                                if (r.IsEmptyElement) break;
                            }
                            else if (own && depth >= 0 && r.LocalName == "table-row")
                            {
                                foreach (var row in ReadElement(r, budget).DescendantsAndSelf(OTable + "table-row"))
                                    if (rows.Count < MaxRows) AddRow(row);
                                continue; // the reader is on the next node already
                            }
                            r.Read();
                        }
                    }
                    catch (XmlException) when (budget.Met) { }
                    if (depth < 0) return null;
                }
                while (rows.Count > 0 && rows[^1].Length == 0) rows.RemoveAt(rows.Count - 1);
                var norm = rows.Select(r => r.Length == maxCols ? r : r.Concat(Enumerable.Repeat("", maxCols - r.Length)).ToArray()).ToList();
                return new PreviewResult(path, PreviewKind.Table, LegacyOfficePreview.BuiltInReader)
                {
                    FormatName = "OpenDocument spreadsheet",
                    Table = new TableData
                    {
                        Columns = Enumerable.Range(1, Math.Max(1, maxCols)).Select(ColumnName).ToList(), Rows = norm, ShowRowNumbers = true,
                        Caption = tableName, Truncated = budget.Met,
                    },
                    Sheet = tableName ?? "",
                    SheetFromOptions = wanted > 0,
                };
            }
            var blocks = new List<DocBlock>();
            using (var p = new PartReader(part, budget))
            {
                bool Full() => blocks.Count >= MaxParagraphs || budget.Shown == 0;
                while (!Full() && p.Next(OText + "p", OText + "h") is { } outer)
                    foreach (var el in outer.DescendantsAndSelf().Where(e => e.Name == OText + "p" || e.Name == OText + "h"))
                    {
                        if (Full()) break;
                        ct.ThrowIfCancellationRequested();
                        var st = DocBlockStyle.Normal;
                        if (el.Name == OText + "h")
                        {
                            int lvl = int.TryParse((string?)el.Attribute(OText + "outline-level"), out int l) ? l : 1;
                            st = lvl <= 1 ? DocBlockStyle.Heading1 : lvl == 2 ? DocBlockStyle.Heading2 : DocBlockStyle.Heading3;
                        }
                        else if ((el.Parent?.Name ?? p.Parent) == OText + "list-item") st = DocBlockStyle.ListItem;
                        var sb = new StringBuilder();
                        OdfText(el, sb, budget, 0);
                        blocks.Add(new DocBlock(sb.ToString(), st));
                    }
            }
            if (blocks.Count == 0) return null;
            return new PreviewResult(path, PreviewKind.Document, LegacyOfficePreview.BuiltInReader) { FormatName = "OpenDocument text", Document = blocks };
        }
    }

    /// <summary>The place of the table with this name in an OpenDocument sheet's content, counted from 0; -1 when there is none.</summary>
    private static int TableIndex(ZipArchiveEntry part, string name, XmlBudget budget)
    {
        var names = new List<string>();
        using (var p = new PartReader(part, budget))
        {
            try
            {
                for (int steps = 1; !budget.Met && p.Xml.Read(); steps++)
                {
                    if ((steps & 4095) == 0) budget.Ct.ThrowIfCancellationRequested();
                    if (p.Xml.NodeType == XmlNodeType.Element && p.Xml.LocalName == "table" && p.Xml.NamespaceURI == OTable.NamespaceName)
                        names.Add(p.Xml.GetAttribute("name", OTable.NamespaceName) ?? "");
                }
            }
            catch (XmlException) when (budget.Met) { }
        }
        return ByName(names, name, n => n) is { } found ? names.IndexOf(found) : -1;
    }

    /// <summary>A paragraph's text; elements deeper than the XML guard allows (it refuses such parts anyway) are left out.</summary>
    private static void OdfText(XElement el, StringBuilder sb, XmlBudget budget, int depth)
    {
        foreach (var n in el.Nodes())
        {
            if (budget.Shown == 0) return;
            if (n is XText t) budget.Show(sb, t.Value);
            else if (n is XElement e)
            {
                // text:c counts the spaces; a hostile file can claim two billion of them.
                if (e.Name == OText + "s") budget.Show(sb, new string(' ', int.TryParse((string?)e.Attribute(OText + "c"), out int c) ? Math.Clamp(c, 1, MaxSpaces) : 1));
                else if (e.Name == OText + "tab") budget.Show(sb, "\t");
                else if (e.Name == OText + "line-break") budget.Show(sb, "\n");
                else if (depth < OfficeXml.MaxDepth) OdfText(e, sb, budget, depth + 1);
            }
        }
    }

    // ------------------------------------------------------------------ CSV / TSV

    public static PreviewResult? RenderCsv(string path, CancellationToken ct)
    {
        var bytes = FileUtil.ReadHead(path, 4 * 1024 * 1024);
        bool cut = new FileInfo(path).Length > bytes.Length;
        var (text, enc) = TextPreview.Decode(bytes, whole: !cut);
        if (text == null) return null;
        char delim = path.EndsWith(".tsv", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".tab", StringComparison.OrdinalIgnoreCase)
            ? '\t' : DetectDelimiter(text);
        var rows = new List<string[]>();
        var row = new List<string>();
        var field = new StringBuilder();
        bool inQuotes = false;
        int maxCols = 0;
        bool truncated = cut, tooWide = false;
        void EndField()
        {
            // Columns past the last one shown are left out of every row, the last one included.
            if (row.Count < MaxCols) row.Add(field.ToString());
            else tooWide = true;
            field.Clear();
        }
        void EndRow()
        {
            EndField();
            rows.Add(row.ToArray());
            maxCols = Math.Max(maxCols, row.Count);
            row.Clear();
        }
        void Append(char c)
        {
            // A quote that is never closed makes one field of the rest of the file.
            if (field.Length < MaxCellChars) field.Append(c);
        }
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { Append('"'); i++; }
                    else inQuotes = false;
                }
                else Append(ch);
                continue;
            }
            if (ch == '"' && field.Length == 0) { inQuotes = true; continue; }
            if (ch == delim) { EndField(); continue; }
            if (ch is '\r' or '\n')
            {
                if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                EndRow();
                if (rows.Count >= MaxRows * 5) { truncated = true; break; }
                if ((rows.Count & 1023) == 0) ct.ThrowIfCancellationRequested();
                continue;
            }
            Append(ch);
        }
        // The last line has no line break after it. Where the file was read only in part it is cut off mid-line: half a
        // number would look like a whole one, so it isn't shown (unless it is all there is).
        if ((field.Length > 0 || row.Count > 0) && (!cut || rows.Count == 0)) EndRow();
        if (rows.Count == 0) return null;
        // First row as header when it looks like one (no numbers).
        bool header = rows.Count > 1 && rows[0].All(c => !double.TryParse(c, NumberStyles.Float, CultureInfo.InvariantCulture, out _));
        var cols = header ? rows[0].Concat(Enumerable.Range(rows[0].Length + 1, Math.Max(0, maxCols - rows[0].Length)).Select(ColumnName)).ToList()
                          : Enumerable.Range(1, maxCols).Select(ColumnName).ToList();
        var body = (header ? rows.Skip(1) : rows).Select(r => r.Length == maxCols ? r : r.Concat(Enumerable.Repeat("", maxCols - r.Length)).ToArray()).ToList();
        var res = new PreviewResult(path, PreviewKind.Table, "CSV")
        {
            FormatName = delim == '\t' ? "Tab-separated values" : "Comma-separated values",
            Table = new TableData { Columns = cols, Rows = body, ShowRowNumbers = true, Truncated = truncated || tooWide },
            TextEncoding = enc,
        };
        res.AddMeta("Rows", body.Count.ToString("N0", CultureInfo.InvariantCulture) + (truncated ? "+" : ""));
        res.AddMeta("Columns", maxCols.ToString(CultureInfo.InvariantCulture) + (tooWide ? "+" : ""));
        res.AddMeta("Delimiter", delim == '\t' ? "Tab" : $"'{delim}'");
        return res;
    }

    private static char DetectDelimiter(string text)
    {
        int nl = text.IndexOf('\n');
        string first = nl > 0 ? text[..nl] : text;
        var cands = new[] { ',', ';', '\t', '|' };
        return cands.OrderByDescending(c => first.Count(ch => ch == c)).First();
    }
}
