using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Anything.Preview.Interop;
using Anything.Preview.Util;

namespace Anything.Preview.UI;

/// <summary>Virtual-mode, read-only grid for spreadsheets, CSV, archive and folder listings.</summary>
internal sealed class TableView : UserControl
{
    // Most matching cells kept (coloured, and visited by F3).
    private const int MaxHits = 50_000;
    // Characters of a cell, a heading or the caption that are drawn: more than fit.
    private const int MaxDrawn = 500;
    private readonly Label _caption = new() { Dock = DockStyle.Top, Height = 24, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(6, 0, 0, 0), Visible = false };
    private readonly Grid _grid = new();
    private TableData? _data;
    private Func<string, IReadOnlyList<(int Start, int Length)>>? _find;
    private List<(int Row, int Col)> _hits = new();
    private HashSet<long>? _hitSet;
    private int _current = -1;
    private (int Row, int Col)? _pendingScroll;
    private CancellationTokenSource? _scan;

    private sealed class Grid : DataGridView
    {
        public Grid()
        {
            DoubleBuffered = true;
            Dock = DockStyle.Fill;
            VirtualMode = true;
            ReadOnly = true;
            AllowUserToAddRows = false;
            AllowUserToDeleteRows = false;
            AllowUserToResizeRows = false;
            AllowUserToOrderColumns = false;
            BorderStyle = BorderStyle.None;
            BackgroundColor = SystemColors.Window;
            SelectionMode = DataGridViewSelectionMode.CellSelect;
            RowHeadersWidthSizeMode = DataGridViewRowHeadersWidthSizeMode.DisableResizing;
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
            ClipboardCopyMode = DataGridViewClipboardCopyMode.EnableWithoutHeaderText;
            EnableHeadersVisualStyles = false;
            var colors = PreviewColors.Now;
            ColumnHeadersDefaultCellStyle.BackColor = colors.GridHeaderBack;
            RowHeadersDefaultCellStyle.BackColor = colors.GridHeaderBack;
            if (colors.GridSelectionText is { } selected) DefaultCellStyle.SelectionForeColor = selected;
            DefaultCellStyle.WrapMode = DataGridViewTriState.False;
            GridColor = colors.GridLines;
            RowTemplate.Height = 20;
        }
    }

    /// <summary>
    /// Draws the start of a long text only (copying takes all of it): Windows measures every character of what it is
    /// given, however little fits, and a window full of long cells took it seconds.
    /// </summary>
    private sealed class Cell : DataGridViewTextBoxCell
    {
        protected override void Paint(Graphics graphics, Rectangle clipBounds, Rectangle cellBounds, int rowIndex, DataGridViewElementStates cellState,
            object? value, object? formattedValue, string? errorText, DataGridViewCellStyle cellStyle,
            DataGridViewAdvancedBorderStyle advancedBorderStyle, DataGridViewPaintParts paintParts) =>
            base.Paint(graphics, clipBounds, cellBounds, rowIndex, cellState, value, formattedValue is string s ? FileUtil.Shorten(s, MaxDrawn) : formattedValue,
                errorText, cellStyle, advancedBorderStyle, paintParts);
    }

    public TableView()
    {
        Controls.Add(_grid);
        Controls.Add(_caption);
        _grid.CellValueNeeded += (_, e) =>
        {
            if (_data == null || e.RowIndex < 0 || e.RowIndex >= _data.Rows.Count) return;
            var row = _data.Rows[e.RowIndex];
            e.Value = e.ColumnIndex < row.Length ? row[e.ColumnIndex] : "";
        };
        _grid.RowPostPaint += (_, e) =>
        {
            if (_data?.ShowRowNumbers != true) return;
            var r = new Rectangle(e.RowBounds.Left, e.RowBounds.Top, _grid.RowHeadersWidth - 4, e.RowBounds.Height);
            TextRenderer.DrawText(e.Graphics, (e.RowIndex + 1).ToString(), _grid.Font, r, PreviewColors.Now.GridRowNumber,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        };
        _grid.CellFormatting += (_, e) =>
        {
            if (_hitSet == null || e.RowIndex < 0 || e.ColumnIndex < 0 || e.CellStyle == null || !_hitSet.Contains(Key(e.RowIndex, e.ColumnIndex))) return;
            bool current = _current >= 0 && _hits[_current] == (e.RowIndex, e.ColumnIndex);
            e.CellStyle.BackColor = current ? PreviewColors.CurrentMatch : PreviewColors.Match;
            e.CellStyle.SelectionBackColor = current ? PreviewColors.CurrentMatchSelected : PreviewColors.MatchSelected;
            if (PreviewColors.Now.MatchText is { } onMatch) e.CellStyle.ForeColor = onMatch;
            e.CellStyle.SelectionForeColor = PreviewColors.SelectedMatchText;
        };
        _grid.SizeChanged += (_, _) => ApplyPendingScroll();
        _grid.VisibleChanged += (_, _) => ApplyPendingScroll();
    }

    public void SetData(TableData? data)
    {
        Highlight(null);
        _data = data;
        _grid.SuspendLayout();
        _grid.RowCount = 0;
        _grid.Columns.Clear();
        if (data != null)
        {
            _grid.RowHeadersVisible = data.ShowRowNumbers;
            _grid.RowHeadersWidth = Math.Max(40, TextRenderer.MeasureText(data.Rows.Count.ToString(), _grid.Font).Width + 18);
            for (int c = 0; c < data.Columns.Count; c++)
            {
                string heading = FileUtil.Shorten(data.Columns[c], MaxDrawn);
                int w = TextRenderer.MeasureText(heading, _grid.Font).Width + 16;
                for (int r = 0; r < Math.Min(60, data.Rows.Count); r++)
                {
                    var row = data.Rows[r];
                    if (c < row.Length && row[c].Length > 0)
                        w = Math.Max(w, TextRenderer.MeasureText(row[c].Length > 80 ? row[c][..80] : row[c], _grid.Font).Width + 12);
                }
                var col = new DataGridViewTextBoxColumn
                {
                    HeaderText = heading, Width = Math.Clamp(w, 40, 420), SortMode = DataGridViewColumnSortMode.NotSortable,
                    FillWeight = 1, CellTemplate = new Cell(),
                };
                _grid.Columns.Add(col);
            }
            _grid.RowCount = data.Rows.Count;
            _grid.CurrentCell = null; // no current-row glyph over the row numbers
            string cap = FileUtil.Shorten(data.Caption ?? "", MaxDrawn);
            if (data.Truncated)
                cap += (cap.Length > 0 ? "  -  " : "") + "showing the first " + data.Rows.Count.ToString("N0") + " rows"
                    + (data.Columns.Count >= OfficePreview.MaxCols ? $" and {data.Columns.Count} columns" : "");
            _caption.Text = cap;
            _caption.Visible = cap.Length > 0;
        }
        _grid.ResumeLayout();
    }

    /// <summary>
    /// Colours the cells whose text <paramref name="find"/> matches and scrolls to the first one; the cells are searched
    /// off the UI thread (a sheet can hold 400,000 cells). Null removes the colours. The current cell is never set.
    /// </summary>
    public void Highlight(Func<string, IReadOnlyList<(int Start, int Length)>>? find)
    {
        _scan?.Cancel();
        _scan = null;
        _find = find;
        _hits = new();
        _hitSet = null;
        _current = -1;
        _pendingScroll = null;
        _grid.Invalidate();
        var data = _data;
        if (find == null || data == null || data.Rows.Count == 0) return;
        var ui = SynchronizationContext.Current;
        if (ui == null) return;
        var cts = new CancellationTokenSource();
        _scan = cts;
        Task.Run(() => Scan(data, find, cts.Token), cts.Token).ContinueWith(t =>
        {
            if (t.Status != TaskStatus.RanToCompletion) return;
            ui.Post(_ =>
            {
                if (IsDisposed || cts.IsCancellationRequested || !ReferenceEquals(data, _data) || !ReferenceEquals(find, _find)) return;
                _hits = t.Result;
                _hitSet = new HashSet<long>(_hits.Count);
                foreach (var (r, c) in _hits) _hitSet.Add(Key(r, c));
                if (_hits.Count > 0)
                {
                    _current = 0;
                    ScrollTo(_hits[0]);
                }
                _grid.Invalidate();
            }, null);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>Matching cells found so far, the current one and the first row shown (diagnostics).</summary>
    internal (int Count, (int Row, int Col)? Current, int FirstRow) MatchState =>
        (_hits.Count, _current >= 0 ? _hits[_current] : null, _grid.RowCount > 0 ? _grid.FirstDisplayedScrollingRowIndex : -1);

    /// <summary>Moves to the next (or previous) matching cell, wrapping around; false when there is none.</summary>
    public bool FindNext(bool backwards)
    {
        int n = _hits.Count;
        if (n == 0) return false;
        _current = _current < 0 ? (backwards ? n - 1 : 0) : (_current + (backwards ? -1 : 1) + n) % n;
        ScrollTo(_hits[_current], onlyIfHidden: true);
        _grid.Invalidate();
        return true;
    }

    private static long Key(int row, int col) => (long)row << 32 | (uint)col;

    private static List<(int Row, int Col)> Scan(TableData data, Func<string, IReadOnlyList<(int Start, int Length)>> find, CancellationToken ct)
    {
        var hits = new List<(int Row, int Col)>();
        for (int r = 0; r < data.Rows.Count && hits.Count < MaxHits; r++)
        {
            if ((r & 255) == 0) ct.ThrowIfCancellationRequested();
            var row = data.Rows[r];
            for (int c = 0; c < row.Length && c < data.Columns.Count; c++)
            {
                string cell = row[c];
                if (string.IsNullOrEmpty(cell)) continue;
                IReadOnlyList<(int Start, int Length)>? found;
                try { found = find(cell); }
                catch (Exception e) when (e is not OutOfMemoryException) { found = null; }
                if (found is { Count: > 0 }) hits.Add((r, c));
            }
        }
        return hits;
    }

    private void ScrollTo((int Row, int Col) cell, bool onlyIfHidden = false)
    {
        if (cell.Row >= _grid.RowCount || cell.Col >= _grid.ColumnCount) return;
        if (!_grid.IsHandleCreated || _grid.ClientSize.Height <= 0 || _grid.ClientSize.Width <= 0)
        {
            _pendingScroll = cell;
            return;
        }
        _pendingScroll = null;
        try
        {
            int shown = Math.Max(1, _grid.DisplayedRowCount(false));
            int first = _grid.FirstDisplayedScrollingRowIndex;
            if (!onlyIfHidden || first < 0 || cell.Row < first || cell.Row >= first + shown)
                _grid.FirstDisplayedScrollingRowIndex = Math.Max(0, cell.Row - Math.Min(2, shown / 3));
            if (!_grid.Columns[cell.Col].Displayed) _grid.FirstDisplayedScrollingColumnIndex = cell.Col;
        }
        catch (InvalidOperationException)
        {
            // Not laid out yet (no rows displayed): try again on the next resize.
            _pendingScroll = cell;
        }
    }

    private void ApplyPendingScroll()
    {
        if (_pendingScroll is { } cell && _grid.Visible) ScrollTo(cell);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _scan?.Cancel();
        base.Dispose(disposing);
    }
}

/// <summary>Simple documents (docx/odt/pptx text, RTF) in a read-only RichTextBox.</summary>
internal sealed class DocumentView : RichTextBox
{
    private const int MaxChars = 400_000;
    // How long RichEdit may take to read a document: the window doesn't answer meanwhile.
    private const int MaxLoadMs = 5000;
    // A document longer than twice this (characters of RTF) is tried with its beginning first.
    private const int FirstPart = 128 * 1024;
    // Where a character is, RichEdit can only tell when the text before it is laid out: a second for half a million Hebrew characters.
    // So it is asked from place to place, this many characters apart, and every now and then the window gets its turn.
    private const int FirstStep = 4 * 1024, MaxStep = 64 * 1024, StepMs = 20;
    // Matches F3 can visit in one document.
    private const int MaxHits = 100_000;
    // An RTF file's matches are coloured one by one, each a format change whose cost grows with the
    // document (with UI Automation clients listening, about 18 ms each in a 5 MB file on this PC): so only the matches on
    // screen and the current one are coloured, more as the view scrolls, at most this many in all and per screen. Text
    // built here (Office files) has its matches coloured in the RTF itself, at no cost.
    private const int MaxColouredOneByOne = 300, MaxColouredPerScreen = 120;
    // The back colours a coloured match had before are kept to put them back (a word may have several runs); past
    // these, the document is loaded again instead.
    private const int MaxRunsPerHit = 16, MaxSavedRuns = 4096;
    /// <summary>How long the last batch of colour changes took (diagnostics, PreviewHarness --match).</summary>
    internal static long LastBatchMs;
    /// <summary>How long the last <see cref="Highlight"/> took on the UI thread (diagnostics, PreviewHarness --match).</summary>
    internal static long LastHighlightMs;
    private const int WM_SETREDRAW = 0x000B, EM_SETREADONLY = 0x00CF, EM_GETEVENTMASK = 0x0400 + 59, EM_SETEVENTMASK = 0x0400 + 69, ENM_REQUESTRESIZE = 0x40000, EM_GETLINECOUNT = 0x00BA, EM_POSFROMCHAR = 0x00D6, EM_CHARFROMPOS = 0x00D7, EM_GETSCROLLPOS = 0x0400 + 221, EM_SETSCROLLPOS = 0x0400 + 222;
    private const int EM_EXGETSEL = 0x0400 + 52, EM_EXSETSEL = 0x0400 + 55, EM_GETTEXTRANGE = 0x0400 + 75, EM_GETTEXTEX = 0x0400 + 94, EM_GETTEXTLENGTHEX = 0x0400 + 95;
    private const int tomAutoColor = -9999997, tomUndefined = -9999999;
    private const int GT_RAWTEXT = 4, GTL_PRECISE = 2, GTL_NUMCHARS = 8, CP_UNICODE = 1200;

    private readonly List<(int Start, int Length)> _hits = new();
    private int _current = -1;     // index in _hits of the match F3 is on; -1 = none
    private int _searchFrom;       // with no current match, F3 starts here (a slide's heading)
    private int _pendingScroll = -1;
    private int _placed = -1;      // the character a match scroll put in view, placed again on resize until the user scrolls
    private int _seeking = -1;     // the character to scroll to as soon as the text before it is laid out
    private CHARRANGE? _selectAgain; // what was selected before the document was loaded again, until it is again
    private int _laidOut, _laidOutFor; // the text is laid out up to here at least, for this width
    private int _step;
    private readonly System.Windows.Forms.Timer _goOn = new() { Interval = 10 }; // comes only when no input waits
    private string? _shownRtf;     // what SetDocument showed, to start again from a clean document
    private string? _text;         // the text as RichEdit holds it (positions = character positions); null = read it again
    private IReadOnlyList<DocBlock>? _blocks; // the paragraphs shown, when the RTF was built here (not an .rtf file)
    private Func<string, IReadOnlyList<(int Start, int Length)>>? _builtWith; // the finder whose matches the built RTF colours
    // Back colours of the ranges coloured one by one, as they were before, in the order saved (put back in reverse, so
    // overlapping ranges end with their first colour); the hits saved and the hits coloured; and whether one couldn't be saved.
    private readonly List<(int Start, int Length, int Color)> _saved = new();
    private readonly HashSet<int> _savedHits = new();
    private readonly HashSet<int> _coloured = new();
    private bool _restoreByReload;
    private double _changeMs = 1;  // time one colour change takes in this document (batches so far: their time / their changes)
    private double _batchMs;
    private int _batchChanges;
    private bool _loadingFile;     // LoadFile is at work
    private long _loadMs;          // time the document took to load: putting many colours back costs more than loading it again
    private int _changes;          // colour changes in the running batch
    private bool _colourQueued;    // colouring the matches on screen is queued (after a scroll)
    private bool _onPage;          // a user's .rtf file shown on PreviewColors' white page (dark mode)

    public DocumentView()
    {
        ReadOnly = true;
        BorderStyle = BorderStyle.None;
        BackColor = SystemColors.Window;
        DetectUrls = false;
        ShortcutsEnabled = true;
        WordWrap = true;
        ScrollBars = RichTextBoxScrollBars.Vertical;
        _goOn.Tick += (_, _) =>
        {
            _goOn.Stop();
            if (_seeking >= 0) ScrollToChar(_seeking);
            SelectAgain();
        };
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _goOn.Dispose();
        base.Dispose(disposing);
    }

    /// <summary>For so long the text is laid out in one go before the window gets its turn.</summary>
    internal int LayOutMs { get; set; } = 100;

    /// <summary>The text up to the match to be shown is still being laid out; the view goes there as soon as it is.</summary>
    internal bool Seeking => _seeking >= 0;

    /// <summary>Shows a document; with <paramref name="find"/>, built paragraphs come with their matches coloured.</summary>
    public void SetDocument(PreviewResult r, Func<string, IReadOnlyList<(int Start, int Length)>>? find = null)
    {
        ForgetMatches();
        ForgetSaved();
        _selectAgain = null;
        _text = null;
        _laidOut = 0;
        _blocks = r.Rtf == null ? r.Document ?? Array.Empty<DocBlock>() : null;
        _builtWith = _blocks != null ? find : null;
        _changeMs = 1;
        _batchMs = 0;
        _batchChanges = 0;
        var colors = PreviewColors.Now;
        if (r.Rtf != null && colors.FilePageBack is { } page)
        {
            BackColor = page;
            if (colors.FilePageText is { } ink) ForeColor = ink;
            _onPage = true;
        }
        else if (_onPage)
        {
            BackColor = SystemColors.Window;
            ResetForeColor();
            _onPage = false;
        }
        try
        {
            Load(r.Rtf ?? BuildRtf(_blocks!, find));
        }
        catch
        {
            _shownRtf = null;
            _blocks = null;
            Text = r.Rtf ?? string.Join(Environment.NewLine, (r.Document ?? Array.Empty<DocBlock>()).Select(b => b.Text));
        }
    }

    /// <summary>Empties the view.</summary>
    public void Reset()
    {
        ForgetMatches();
        ForgetSaved();
        _selectAgain = null;
        _text = null;
        _laidOut = 0;
        _shownRtf = null;
        _blocks = null;
        _builtWith = null;
        Clear();
    }

    /// <summary>A document can bring pictures, but no objects of other programs.</summary>
    protected override object CreateRichEditOleCallback() => new PicturesOnly();

    /// <summary>The document took too long to load: only its beginning is shown.</summary>
    public bool CutShort { get; private set; }

    /// <summary>The longest a long document may keep the window waiting, as its beginning lets expect.</summary>
    internal int MaxWaitMs { get; set; } = 1000;

    /// <summary>
    /// Loads RTF; the text read before is forgotten. The beginning of a long document goes in first, then, from the start again, as
    /// much of it as can be expected in the time there is: RichEdit reads all it is given before it returns, and right-to-left text
    /// takes it ten times as long as Latin text.
    /// </summary>
    private void Load(string rtf)
    {
        _ = Handle;
        CutShort = false;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (int part = FirstPart, next; part < rtf.Length / 2; part = next)
        {
            next = 4 * part;
            try
            {
                next = Next(LoadPart(rtf, part, MaxWaitMs));
                if (next < rtf.Length && part == FirstPart && !CutShort)
                {
                    // The first document in a script waits for its fonts too. That time says nothing of the rest, and doesn't count.
                    clock.Restart();
                    next = Next(LoadPart(rtf, part, MaxWaitMs));
                }
                if (CutShort |= next < 2 * part) return;
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException) { } // for how the part ends: the next one may do
            int Next(long ms) => (int)Math.Min((MaxWaitMs - clock.ElapsedMilliseconds) * part / Math.Max(1, ms), rtf.Length);
        }
        LoadPart(rtf, rtf.Length, MaxLoadMs);
    }

    /// <summary>Loads the same paragraphs with other matches coloured: as much of them as before, however busy the PC is now.</summary>
    private void LoadAgain(string rtf)
    {
        int length = CutShort && _shownRtf != null ? SameText(_shownRtf, rtf) : rtf.Length;
        try { LoadPart(rtf, length, MaxLoadMs); }
        catch (Exception e) when (CutShort && e is ArgumentException or InvalidOperationException) { Load(rtf); } // for how the part ends
    }

    /// <summary>
    /// Loads the first <paramref name="length"/> characters or so, and returns how long that took. The bytes go in as they
    /// were in the file: the Rtf property would turn them into this PC's code page first, and stop at the first zero.
    /// </summary>
    private long LoadPart(string rtf, int length, int withinMs)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using (var stream = new RtfStream(rtf, withinMs, length))
        {
            _loadingFile = true;
            try { LoadFile(stream, RichTextBoxStreamType.RichText); }
            finally { _loadingFile = false; }
            CutShort |= stream.OutOfTime;
            _shownRtf = stream.Cut ?? rtf;
        }
        _text = null;
        _laidOut = 0;
        return _loadMs = clock.ElapsedMilliseconds;
    }

    private void ForgetSaved()
    {
        _saved.Clear();
        _savedHits.Clear();
        _coloured.Clear();
        _restoreByReload = false;
    }

    private void ForgetMatches()
    {
        _hits.Clear();
        _current = -1;
        _searchFrom = 0;
        _pendingScroll = -1;
        _placed = -1;
        _seeking = -1;
    }

    /// <summary>
    /// Colours what <paramref name="find"/> returns in the shown text (RichEdit's own text: bullets, line breaks, table
    /// delimiters and the cut are already in it) and scrolls to the first match, or to the first one after the line equal
    /// to <paramref name="anchorLine"/> ("Slide 3") and before the next such heading, else to that line. Null removes the colours.
    /// </summary>
    public void Highlight(Func<string, IReadOnlyList<(int Start, int Length)>>? find, string? anchorLine = null)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            HighlightCore(find, anchorLine);
            SelectAgain();
        }
        finally { LastHighlightMs = clock.ElapsedMilliseconds; }
    }

    private void HighlightCore(Func<string, IReadOnlyList<(int Start, int Length)>>? find, string? anchorLine)
    {
        if (!IsHandleCreated) _ = Handle;
        var selected = _selectAgain ?? Selected();
        bool reloaded = false;
        if (_blocks != null && !ReferenceEquals(find, _builtWith))
        {
            // Built here: the matches go into the RTF (one load, however many there are).
            _builtWith = find;
            try
            {
                LoadAgain(BuildRtf(_blocks, find));
                reloaded = true;
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException) { }
        }
        // The colours of the last matches go back to what they were (a reload already did that).
        if (reloaded) ForgetSaved();
        else Restore();
        _selectAgain = selected.cpMin < selected.cpMax && selected != Selected() ? selected : null; // loaded again, nothing is
        ForgetMatches();
        if (find == null) return;
        // Positions in RichEdit's own text are what Select takes; RichTextBox.Text leaves out table delimiters.
        string text = _text ??= StoredText();
        IReadOnlyList<(int Start, int Length)>? found = null;
        try { found = find(text); }
        catch (Exception e) when (e is not OutOfMemoryException) { found = null; }
        if (found != null)
        {
            foreach (var (s, l) in found)
            {
                int a = Math.Clamp(s, 0, text.Length), b = Math.Clamp(s + Math.Max(0, l), a, text.Length);
                if (b > a) _hits.Add((a, b - a));
                if (_hits.Count >= MaxHits) break;
            }
            _hits.Sort((x, y) => x.Start.CompareTo(y.Start));
        }
        int target = -1;
        if (anchorLine != null && LineStart(text, anchorLine, 0) is int anchor and >= 0)
        {
            _searchFrom = anchor;
            int next = NextHeadingStart(text, anchorLine, anchor);
            int i = _hits.FindIndex(h => h.Start >= anchor);
            if (i >= 0 && (next < 0 || _hits[i].Start < next)) { _current = i; target = _hits[i].Start; }
            else target = anchor;
        }
        else if (_hits.Count > 0)
        {
            _current = 0;
            target = _hits[0].Start;
        }
        // Placed, then the current match and (an RTF file) the matches on screen are coloured.
        if (target >= 0) ScrollToChar(target);
        else ColourVisible();
    }

    /// <summary>Matches coloured, and the current one with its line (diagnostics).</summary>
    internal (int Count, int Current, int Line, int FirstVisibleLine, int Y, int Height) MatchState =>
        (_hits.Count, _current, _current >= 0 ? GetLineFromCharIndex(_hits[_current].Start) : -1, GetLineFromCharIndex(CharAt(new Point(2, 2))),
         _current >= 0 ? PlaceOf(_hits[_current].Start).Y : -1, ClientSize.Height);

    /// <summary>
    /// The characters RichEdit holds where the current match is coloured, read back by position (EM_GETTEXTRANGE), so
    /// it shows whether the colour landed on the word (diagnostics); null when there is no current match.
    /// </summary>
    internal string? CurrentHitText => _current >= 0 ? TextRange(_hits[_current].Start, _hits[_current].Length) : null;

    /// <summary>Moves to the next (or previous) match, wrapping around; false when there is none.</summary>
    public bool FindNext(bool backwards)
    {
        int n = _hits.Count;
        if (n == 0) return false;
        int next;
        if (_current >= 0) next = (_current + (backwards ? -1 : 1) + n) % n;
        else
        {
            next = backwards ? _hits.FindLastIndex(h => h.Start < _searchFrom) : _hits.FindIndex(h => h.Start >= _searchFrom);
            if (next < 0) next = backwards ? n - 1 : 0;
        }
        int old = _current;
        _current = next;
        WithoutRedraw(() =>
        {
            if (old >= 0) ColourHit(old, PreviewColors.Match);
            ColourHit(next, PreviewColors.CurrentMatch);
        });
        int start = _hits[next].Start;
        (_seeking, _placed) = (-1, start); // no longer for the match before
        if (!LaidOut(start) || PlaceOf(start).Y is var y && (y < 0 || y > ClientSize.Height - Font.Height * 2)) ScrollToChar(start);
        return true;
    }

    /// <summary>
    /// Puts back the back colours of the matches coloured one by one (those that were on screen: a few format changes),
    /// or loads the document again when that is cheaper (many of them in a large document) or one couldn't be saved.
    /// </summary>
    private void Restore()
    {
        bool reload = _restoreByReload || _saved.Count * _changeMs > Math.Max(_loadMs, 100);
        if (reload && _coloured.Count > 0)
        {
            ForgetSaved();
            if (_shownRtf != null)
            {
                try
                {
                    LoadPart(_shownRtf, _shownRtf.Length, MaxLoadMs);
                    return;
                }
                catch (Exception e) when (e is ArgumentException or InvalidOperationException) { }
            }
            WithoutRedraw(() => SetBack(0, TextLength, tomAutoColor));
            return;
        }
        if (_saved.Count > 0)
        {
            WithoutRedraw(() =>
            {
                for (int i = _saved.Count - 1; i >= 0; i--)
                {
                    var s = _saved[i];
                    SetBack(s.Start, s.Length, s.Color);
                }
            });
        }
        ForgetSaved();
    }

    /// <summary>
    /// Colours the current match, and (an RTF file) the matches on screen that aren't coloured yet: saved first, all of
    /// them before any is coloured, so overlapping ranges save the document's own colours.
    /// </summary>
    private void ColourVisible()
    {
        _colourQueued = false;
        if (IsDisposed || !IsHandleCreated || _hits.Count == 0) return;
        var todo = new List<int>();
        if (_current >= 0 && !_coloured.Contains(_current)) todo.Add(_current);
        if (_blocks == null && ClientSize.Width > 0 && ClientSize.Height > 0 && _coloured.Count < MaxColouredOneByOne)
        {
            int first = CharAt(Point.Empty);
            int last = CharAt(new Point(ClientSize.Width - 1, ClientSize.Height - 1));
            int room = Math.Min(MaxColouredPerScreen, MaxColouredOneByOne - _coloured.Count);
            for (int i = FirstHitEndingAfter(first); i < _hits.Count && _hits[i].Start <= last && todo.Count < room; i++)
                if (i != _current && !_coloured.Contains(i)) todo.Add(i);
        }
        if (todo.Count == 0) return;
        WithoutRedraw(() =>
        {
            foreach (int i in todo) Save(i);
            foreach (int i in todo) ColourHit(i, i == _current ? PreviewColors.CurrentMatch : PreviewColors.Match);
        });
    }

    /// <summary>Colours the matches that came on screen, once the scrolling settles.</summary>
    private void QueueColourVisible()
    {
        if (_colourQueued || _blocks != null || _hits.Count == 0 || !IsHandleCreated || IsDisposed) return;
        _colourQueued = true;
        BeginInvoke(ColourVisible);
    }

    /// <summary>Index of the first match that ends after the position (the matches are sorted by start).</summary>
    private int FirstHitEndingAfter(int position)
    {
        int lo = 0, hi = _hits.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (_hits[mid].Start + _hits[mid].Length <= position) lo = mid + 1;
            else hi = mid;
        }
        // A long match starting earlier can still reach past it: look back a little.
        while (lo > 0 && _hits[lo - 1].Start + _hits[lo - 1].Length > position) lo--;
        return lo;
    }

    /// <summary>Colours one match, saving the back colours it had first.</summary>
    private void ColourHit(int index, Color color)
    {
        Save(index);
        _coloured.Add(index);
        var (start, length) = _hits[index];
        // Built text is light in dark mode: a match coloured here gets the dark match text too (most already have it
        // from the RTF), and since the text colour isn't saved, the built document is loaded again to put it back.
        if (_blocks != null && PreviewColors.Now.MatchText is { } onMatch)
        {
            _restoreByReload = true;
            SetBack(start, length, ColorTranslator.ToWin32(color), ColorTranslator.ToWin32(onMatch));
        }
        else SetBack(start, length, ColorTranslator.ToWin32(color));
    }

    /// <summary>Saves the back colours of one match's characters (its runs, when they differ), once per match.</summary>
    private void Save(int index)
    {
        if (!_savedHits.Add(index) || _restoreByReload) return;
        var (start, length) = _hits[index];
        int before = _saved.Count;
        var todo = new Stack<(int Start, int Length)>();
        todo.Push((start, length));
        while (todo.Count > 0)
        {
            if (_saved.Count - before >= MaxRunsPerHit || _saved.Count >= MaxSavedRuns)
            {
                // Too many runs to put back one by one: the document is loaded again instead.
                _restoreByReload = true;
                _saved.Clear();
                return;
            }
            var (s, l) = todo.Pop();
            int color = GetBack(s, l);
            if (color != tomUndefined || l == 1)
            {
                _saved.Add((s, l, color));
                continue;
            }
            // Not one colour over the range: its halves, the first one on top.
            int half = l / 2;
            todo.Push((s + half, l - half));
            todo.Push((s, half));
        }
    }

    private CHARRANGE Selected()
    {
        var range = new CHARRANGE();
        SendMessage(Handle, EM_EXGETSEL, IntPtr.Zero, ref range);
        return range;
    }

    /// <summary>
    /// Selects what was selected before the document was loaded again, once the text up to there is laid out: RichEdit does that first
    /// in any case, and the window waits. The match goes before it.
    /// </summary>
    private void SelectAgain()
    {
        if (_seeking >= 0 || _selectAgain is not { } range) return;
        if (!LaidOut(range.cpMax))
        {
            _goOn.Start();
            return;
        }
        _selectAgain = null;
        WithoutRedraw(() => SendMessage(Handle, EM_EXSETSEL, IntPtr.Zero, ref range));
    }

    /// <summary>The back colour of a range: tomAutoColor when it is the window's, tomUndefined when there are several.</summary>
    private int GetBack(int start, int length)
    {
        int color = tomUndefined;
        WithFont(start, length, font => font.GetBackColor(out color));
        return color;
    }

    /// <summary>Sets the back colour of a range (tomAutoColor: the window's), with <paramref name="text"/> the text colour too.</summary>
    private void SetBack(int start, int length, int color, int? text = null)
    {
        _changes++;
        _laidOut = Math.Min(_laidOut, start);
        WithFont(start, length, font =>
        {
            font.SetBackColor(color);
            if (text is { } ink) font.SetForeColor(ink);
        });
    }

    /// <summary>
    /// The format of a range, by RichEdit's object model: its messages only know the format of what is selected, and the selection is
    /// the user's. Nor would it do to put that back each time: for a selection far down, RichEdit lays out all the text before it.
    /// </summary>
    private void WithFont(int start, int length, Action<ITextFont> use)
    {
        if (TextDocument() is not { } tom || tom.Range(start, start + length, out var range) != 0) return;
        if (range.GetFont(out var font) == 0)
        {
            use(font);
            Marshal.ReleaseComObject(font);
        }
        Marshal.ReleaseComObject(range);
    }

    /// <summary>
    /// The text exactly as RichEdit holds it (EM_GETTEXTEX with GT_RAWTEXT): '\r' ends paragraphs, and table row and
    /// cell delimiters and object markers are in it, so an index into it is a character position. RichTextBox.Text
    /// (a text stream) leaves the delimiters out, which moves every position after a table.
    /// </summary>
    private string StoredText()
    {
        try
        {
            var length = new GETTEXTLENGTHEX { flags = GTL_NUMCHARS | GTL_PRECISE, codepage = CP_UNICODE };
            int n = (int)SendMessage(Handle, EM_GETTEXTLENGTHEX, ref length, IntPtr.Zero);
            if (n <= 0) return n == 0 ? "" : Text;
            var buffer = new char[n + 1];
            var get = new GETTEXTEX { cb = buffer.Length * 2, flags = GT_RAWTEXT, codepage = CP_UNICODE };
            int got = (int)SendMessage(Handle, EM_GETTEXTEX, ref get, buffer);
            return got > 0 ? new string(buffer, 0, Math.Min(got, n)) : Text;
        }
        catch (Exception e) when (e is EntryPointNotFoundException or OverflowException) { return Text; }
    }

    /// <summary>RichEdit's characters from a position (EM_GETTEXTRANGE).</summary>
    private string TextRange(int start, int length)
    {
        length = Math.Clamp(length, 0, 4096);
        var buffer = Marshal.AllocHGlobal((length + 1) * 2);
        try
        {
            var range = new TEXTRANGE { chrg = new CHARRANGE { cpMin = start, cpMax = start + length }, lpstrText = buffer };
            int got = (int)SendMessage(Handle, EM_GETTEXTRANGE, IntPtr.Zero, ref range);
            return got > 0 ? Marshal.PtrToStringUni(buffer, Math.Min(got, length)) : "";
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private record struct CHARRANGE { public int cpMin, cpMax; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TEXTRANGE { public CHARRANGE chrg; public IntPtr lpstrText; }

    [StructLayout(LayoutKind.Sequential)]
    private struct GETTEXTLENGTHEX { public int flags, codepage; }

    [StructLayout(LayoutKind.Sequential)]
    private struct GETTEXTEX { public int cb, flags, codepage; public IntPtr lpDefaultChar, lpUsedDefChar; }

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, ref CHARRANGE lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, ref TEXTRANGE lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, ref GETTEXTLENGTHEX wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, ref GETTEXTEX wParam, [Out] char[] lParam);

    /// <summary>
    /// Runs a batch of format changes without painting or scrolling, then shows the result once; the
    /// time it took per colour change is what putting colours back is reckoned at (against loading the document again).
    /// </summary>
    private void WithoutRedraw(Action change)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        _changes = 0;
        var scroll = Point.Empty;
        SendMessage(Handle, EM_GETSCROLLPOS, IntPtr.Zero, ref scroll);
        SendMessage(Handle, WM_SETREDRAW, IntPtr.Zero, IntPtr.Zero);
        var mask = SendMessage(Handle, EM_SETEVENTMASK, IntPtr.Zero, IntPtr.Zero);
        SendMessage(Handle, EM_SETREADONLY, IntPtr.Zero, IntPtr.Zero); // or its object model refuses the changes
        var tom = TextDocument();
        int frozen = 0;
        tom?.Freeze(out frozen);
        try { change(); }
        finally
        {
            tom?.Unfreeze(out frozen);
            SendMessage(Handle, EM_SETREADONLY, (IntPtr)1, IntPtr.Zero);
            SendMessage(Handle, EM_SETSCROLLPOS, IntPtr.Zero, ref scroll);
            SendMessage(Handle, EM_SETEVENTMASK, IntPtr.Zero, mask);
            SendMessage(Handle, WM_SETREDRAW, (IntPtr)1, IntPtr.Zero);
            Invalidate();
            LastBatchMs = clock.ElapsedMilliseconds;
            if (_changes > 0)
            {
                _batchMs += clock.Elapsed.TotalMilliseconds;
                _batchChanges += _changes;
                _changeMs = _batchMs / _batchChanges;
            }
        }
    }

    /// <summary>
    /// Where a character of the stored text is, and which one is at a place. RichTextBox has methods for both. But they compare the
    /// answer with the length of its Text, and to get that copy all of it, each time. It is also too short (see <see cref="StoredText"/>).
    /// </summary>
    private Point PlaceOf(int index)
    {
        var place = Point.Empty;
        SendMessage(Handle, EM_POSFROMCHAR, ref place, (IntPtr)index);
        return place;
    }

    private int CharAt(Point place) => (int)SendMessage(Handle, EM_CHARFROMPOS, IntPtr.Zero, ref place);

    /// <summary>Has RichEdit lay out the text up to a character, for a little while; false when there is more to do.</summary>
    private bool LaidOut(int index)
    {
        if (_laidOutFor != ClientSize.Width) (_laidOutFor, _laidOut) = (ClientSize.Width, 0);
        if (_laidOut == 0) _step = FirstStep;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (long before = 0, now; _laidOut < index; before = now)
        {
            int next = Math.Min(_laidOut + _step, index);
            PlaceOf(next);
            _laidOut = next;
            now = clock.ElapsedMilliseconds;
            _step = (int)Math.Clamp(_step * StepMs / Math.Max(1, now - before), Math.Max(FirstStep / 4, _step / 4), Math.Min(MaxStep, _step * 4));
            if (now >= LayOutMs) break;
        }
        return _laidOut >= index;
    }

    /// <summary>Puts the character a third of the way down, now or once the view has a size (RichEdit can't place text before).</summary>
    /// <param name="again">Also check once more after the queued layout work (the first call of a placement).</param>
    private void ScrollToChar(int index, bool again = true)
    {
        if (!IsHandleCreated || !Visible || ClientSize.Width <= 0 || ClientSize.Height <= 0)
        {
            _pendingScroll = index;
            _seeking = -1;
            return;
        }
        _pendingScroll = -1;
        _placed = index;
        int c = Math.Clamp(index, 0, TextLength), want = ClientSize.Height / 3;
        _seeking = LaidOut(c) ? -1 : index;
        if (_seeking >= 0)
        {
            _goOn.Start();
            return;
        }
        // RichEdit lays out the text up to there first, but maybe not for good: measure again after scrolling, and once more
        // when the queued layout work is done.
        for (int pass = 0; pass < 3; pass++)
        {
            int y = PlaceOf(c).Y;
            if (Math.Abs(y - want) <= Font.Height) break;
            var scroll = Point.Empty;
            SendMessage(Handle, EM_GETSCROLLPOS, IntPtr.Zero, ref scroll);
            scroll.Y = Math.Max(0, scroll.Y + y - want);
            SendMessage(Handle, EM_SETSCROLLPOS, IntPtr.Zero, ref scroll);
        }
        ColourVisible();
        if (again)
        {
            BeginInvoke(() =>
            {
                if (_placed == index && !IsDisposed) ScrollToChar(index, again: false);
            });
        }
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        // Placed while the view was still being laid out (or wrapped at another width): place it again.
        if (_pendingScroll >= 0) ScrollToChar(_pendingScroll);
        else if (_placed >= 0) ScrollToChar(_placed);
        else QueueColourVisible();
    }

    protected override void OnVScroll(EventArgs e)
    {
        base.OnVScroll(e);
        QueueColourVisible();
    }

    /// <summary>
    /// RichTextBox has RichEdit tell how large the whole text is, whenever it changes and at every new size (for ContentsResized). For
    /// that RichEdit lays out all of it, and the window waits. Otherwise it lays out what is seen, and the rest bit by bit when there
    /// is time.
    /// </summary>
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        SendMessage(Handle, EM_SETEVENTMASK, IntPtr.Zero, SendMessage(Handle, EM_GETEVENTMASK, IntPtr.Zero, IntPtr.Zero) & ~ENM_REQUESTRESIZE);
    }

    protected override void WndProc(ref Message m)
    {
        if (_loadingFile && m.Msg == EM_GETLINECOUNT) return; // LoadFile ends with this, and it takes a layout of all lines, too
        // The user scrolls, clicks or types: leave the view where they put it (and colour the matches it brings).
        bool user = m.Msg is 0x0115 /* WM_VSCROLL */ or 0x020A /* WM_MOUSEWHEEL */ or 0x0201 /* WM_LBUTTONDOWN */ or 0x0100 /* WM_KEYDOWN */;
        if (user) _placed = _seeking = -1;
        if (m.Msg is 0x0201 or 0x0100) _selectAgain = null; // a click or a key goes on from another place
        base.WndProc(ref m);
        if (user) QueueColourVisible();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (_pendingScroll >= 0) ScrollToChar(_pendingScroll);
    }

    /// <summary>Start of the first line from <paramref name="from"/> on that is exactly <paramref name="line"/>; -1 when none.</summary>
    private static int LineStart(string text, string line, int from)
    {
        for (int at = text.IndexOf(line, from, StringComparison.Ordinal); at >= 0; at = text.IndexOf(line, at + 1, StringComparison.Ordinal))
        {
            bool starts = at == 0 || text[at - 1] is '\n' or '\r' or '\v';
            int end = at + line.Length;
            bool ends = end == text.Length || text[end] is '\n' or '\r' or '\v';
            if (starts && ends) return at;
        }
        return -1;
    }

    /// <summary>The next heading like "Slide N" after the anchor ("Slide N+1" or any later slide); -1 when none.</summary>
    private static int NextHeadingStart(string text, string anchorLine, int anchor)
    {
        int space = anchorLine.LastIndexOf(' ');
        if (space < 0 || !int.TryParse(anchorLine.AsSpan(space + 1), out _)) return -1;
        string prefix = anchorLine[..(space + 1)];
        for (int at = text.IndexOf(prefix, anchor + anchorLine.Length, StringComparison.Ordinal); at >= 0; at = text.IndexOf(prefix, at + 1, StringComparison.Ordinal))
        {
            if (at > 0 && text[at - 1] is not ('\n' or '\r' or '\v')) continue;
            int end = at + prefix.Length;
            while (end < text.Length && char.IsAsciiDigit(text[end])) end++;
            if (end > at + prefix.Length && (end == text.Length || text[end] is '\n' or '\r' or '\v')) return at;
        }
        return -1;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, out IntPtr lParam);

    private ITextDocument? _tom;

    protected override void OnHandleDestroyed(EventArgs e)
    {
        // The text object model belongs to this window: a new handle gets its own.
        if (_tom != null)
        {
            try { Marshal.ReleaseComObject(_tom); } catch (ArgumentException) { }
            _tom = null;
        }
        base.OnHandleDestroyed(e);
    }

    /// <summary>
    /// RichEdit's text object model. Format changes made while it is frozen cost about a fifth as much
    /// (2,000 one by one: 2.8 s instead of 14 s on this PC). Null when it isn't available.
    /// </summary>
    private ITextDocument? TextDocument()
    {
        if (_tom != null) return _tom;
        try
        {
            SendMessage(Handle, 0x0400 + 60 /* EM_GETOLEINTERFACE */, IntPtr.Zero, out IntPtr ole);
            if (ole == IntPtr.Zero) return null;
            try { _tom = Marshal.GetObjectForIUnknown(ole) as ITextDocument; }
            finally { Marshal.Release(ole); }
        }
        catch (Exception e) when (e is COMException or InvalidCastException) { _tom = null; }
        return _tom;
    }

    /// <summary>The start of TOM's ITextDocument, up to Range (tom.h order).</summary>
    [ComImport, Guid("8CC497C0-A1DF-11CE-8098-00AA0047BE5D"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface ITextDocument
    {
        [PreserveSig] int GetName(out IntPtr name);
        [PreserveSig] int GetSelection(out IntPtr selection);
        [PreserveSig] int GetStoryCount(out int count);
        [PreserveSig] int GetStoryRanges(out IntPtr stories);
        [PreserveSig] int GetSaved(out int value);
        [PreserveSig] int SetSaved(int value);
        [PreserveSig] int GetDefaultTabStop(out float value);
        [PreserveSig] int SetDefaultTabStop(float value);
        [PreserveSig] int New();
        [PreserveSig] int Open(IntPtr var, int flags, int codePage);
        [PreserveSig] int Save(IntPtr var, int flags, int codePage);
        [PreserveSig] int Freeze(out int count);
        [PreserveSig] int Unfreeze(out int count);
        void _VtblGap1_4(); // BeginEditCollection to Redo
        [PreserveSig] int Range(int start, int end, out ITextRange range);
    }

    [ComImport, Guid("8CC497C2-A1DF-11CE-8098-00AA0047BE5D"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface ITextRange
    {
        void _VtblGap1_11(); // GetText to SetEnd
        [PreserveSig] int GetFont(out ITextFont font);
    }

    [ComImport, Guid("8CC497C3-A1DF-11CE-8098-00AA0047BE5D"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface ITextFont
    {
        void _VtblGap1_11(); // GetDuplicate to SetAnimation
        [PreserveSig] int GetBackColor(out int color);
        [PreserveSig] int SetBackColor(int color);
        void _VtblGap2_5(); // GetBold to GetForeColor
        [PreserveSig] int SetForeColor(int color);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, ref Point lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, ref Point wParam, IntPtr lParam);

    /// <param name="find">Colours its matches in each paragraph (\highlight4); null = no colours, the RTF as always.</param>
    /// <param name="colors">The text colours; null = the set for this run.</param>
    internal static string BuildRtf(IReadOnlyList<DocBlock> blocks, Func<string, IReadOnlyList<(int Start, int Length)>>? find = null, PreviewColors? colors = null)
    {
        colors ??= PreviewColors.Now;
        var sb = new StringBuilder();
        sb.Append(@"{\rtf1\ansi\ansicpg1252\deff0{\fonttbl{\f0\fswiss Segoe UI;}}{\colortbl;");
        AppendColor(sb, colors.DocText);
        AppendColor(sb, colors.DocHeading);
        AppendColor(sb, colors.DocCaption);
        // \highlight4 is the match colour; a set with its own text colour on matches adds that as \cf5.
        string matchGroup = MatchGroup + " ";
        if (find != null)
        {
            AppendColor(sb, PreviewColors.Match);
            if (colors.MatchText is { } onMatch)
            {
                AppendColor(sb, onMatch);
                matchGroup = MatchGroup + @"\cf5 ";
            }
        }
        sb.Append('}');
        sb.Append(TextStart + @"\uc1\f0\fs20\cf1\sa120 ");
        int left = MaxChars;
        foreach (var b in blocks)
        {
            bool cut = b.Text.Length > left; // one paragraph may be megabytes long
            string text = cut ? b.Text[..left] : b.Text;
            left -= text.Length;
            switch (b.Style)
            {
                case DocBlockStyle.Title: sb.Append(@"\pard\sa200\fs40\b\cf2 "); break;
                case DocBlockStyle.Heading1: sb.Append(@"\pard\sb240\sa120\fs32\b\cf2 "); break;
                case DocBlockStyle.Heading2: sb.Append(@"\pard\sb200\sa100\fs26\b\cf2 "); break;
                case DocBlockStyle.Heading3: sb.Append(@"\pard\sb160\sa80\fs22\b\cf2 "); break;
                case DocBlockStyle.ListItem: sb.Append(@"\pard\li360\fi-200\sa60\fs20\cf1 \bullet  "); break;
                case DocBlockStyle.Caption: sb.Append(@"\pard\sa120\fs18\i\cf3 "); break;
                default: sb.Append(@"\pard\sa120\fs20\cf1 "); break;
            }
            if (find == null) Escape(sb, text);
            else EscapeHighlighted(sb, text, find, matchGroup);
            sb.Append(@"\b0\i0\par").Append('\n');
            if (cut) { sb.Append(@"\i (truncated)\i0\par "); break; }
        }
        sb.Append('}');
        return sb.ToString();
    }

    // Neither can stand in the text itself, where braces and backslashes are escaped.
    private const string MatchGroup = @"{\highlight4", TextStart = @"\viewkind4";

    /// <summary>
    /// How far the text in <paramref name="shown"/>, a document cut short, reaches in <paramref name="rtf"/>, both built of the
    /// same paragraphs with different matches coloured (<see cref="BuildRtf"/>): as far, but for what the colours take.
    /// </summary>
    internal static int SameText(string shown, string rtf)
    {
        int at = shown.Length - 1 - shown.IndexOf(TextStart, StringComparison.Ordinal) + rtf.IndexOf(TextStart, StringComparison.Ordinal);
        for (int i = 0; (i = shown.IndexOf(MatchGroup, i, StringComparison.Ordinal)) >= 0; i++) at -= Group(shown, i);
        for (int i = 0; (i = rtf.IndexOf(MatchGroup, i, StringComparison.Ordinal)) >= 0 && i < at; i++) at += Group(rtf, i);
        return Math.Clamp(at, 0, rtf.Length);

        static int Group(string s, int i) => s.IndexOf(' ', i) + 1 - i + 1; // its opening and its brace
    }

    private static void AppendColor(StringBuilder sb, Color c) =>
        sb.Append(@"\red").Append(c.R).Append(@"\green").Append(c.G).Append(@"\blue").Append(c.B).Append(';');

    /// <summary>A paragraph with its matches in groups opened by <paramref name="matchGroup"/> (sorted, clamped, overlaps merged).</summary>
    private static void EscapeHighlighted(StringBuilder sb, string s, Func<string, IReadOnlyList<(int Start, int Length)>> find, string matchGroup)
    {
        IReadOnlyList<(int Start, int Length)>? found = null;
        if (s.Length > 0)
        {
            try { found = find(s); }
            catch (Exception e) when (e is not OutOfMemoryException) { found = null; }
        }
        if (found is not { Count: > 0 })
        {
            Escape(sb, s);
            return;
        }
        var ranges = new List<(int Start, int End)>(found.Count);
        foreach (var (start, length) in found)
        {
            int a = Math.Clamp(start, 0, s.Length), b = Math.Clamp(start + Math.Max(0, length), a, s.Length);
            if (b > a) ranges.Add((a, b));
        }
        ranges.Sort((x, y) => x.Start.CompareTo(y.Start));
        int at = 0;
        foreach (var (a, b) in ranges)
        {
            if (b <= at) continue;
            int from = Math.Max(a, at);
            Escape(sb, s.AsSpan(at, from - at));
            sb.Append(matchGroup);
            Escape(sb, s.AsSpan(from, b - from));
            sb.Append('}');
            at = b;
        }
        Escape(sb, s.AsSpan(at));
    }

    private static void Escape(StringBuilder sb, ReadOnlySpan<char> s)
    {
        foreach (char c in s)
        {
            switch (c)
            {
                case '\\': sb.Append(@"\\"); break;
                case '{': sb.Append(@"\{"); break;
                case '}': sb.Append(@"\}"); break;
                case '\n': sb.Append(@"\line "); break;
                case '\r': break;
                case '\t': sb.Append(@"\tab "); break;
                default:
                    if (c < 0x80) sb.Append(c);
                    else sb.Append(@"\u").Append((short)c).Append('?');
                    break;
            }
        }
    }
}

/// <summary>Info card: big icon/thumbnail + facts, then a hex dump (binary files) or the folder listing.</summary>
internal sealed class InfoView : UserControl
{
    private readonly HeaderPanel _header = new() { Dock = DockStyle.Top };
    private readonly TextView _hex = new() { Dock = DockStyle.Fill, ShowLineNumbers = false, Visible = false };
    private readonly TableView _table = new() { Dock = DockStyle.Fill, Visible = false };

    public InfoView()
    {
        BackColor = SystemColors.Window;
        Controls.Add(_hex);
        Controls.Add(_table);
        Controls.Add(_header);
    }

    public void SetResult(PreviewResult r)
    {
        _header.Set(r);
        _hex.Visible = r.HexDump != null;
        if (r.HexDump != null) _hex.SetText(r.HexDump);
        // Note: Control.Visible reads false while the parent is hidden, so use the computed flag.
        bool showTable = r.HexDump == null && r.Table != null;
        _table.Visible = showTable;
        _table.SetData(showTable ? r.Table : null);
    }

    public void Clear() => _header.Set(null);

    private sealed class HeaderPanel : Control
    {
        private Bitmap? _icon; // not owned
        private string _title = "";
        private string _sub = "";
        private List<KeyValuePair<string, string>> _meta = new();
        private List<string> _diag = new();

        public HeaderPanel()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = SystemColors.Window;
            Height = 160;
        }

        public void Set(PreviewResult? r)
        {
            _icon = r?.Image;
            _title = r == null ? "" : (Path.GetFileName(r.Path) is { Length: > 0 } n ? n : r.Path);
            _sub = r?.FormatName ?? "";
            _meta = r?.Metadata ?? new();
            _diag = r?.Diagnostics ?? new();
            _laidOutWidth = -1;
            UpdateHeight();
            Invalidate();
        }

        // "Tried, without success" lines wrap to the card's width (a busy previewer's advice is long): measured and drawn alike.
        private const TextFormatFlags DiagFlags = TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl;
        private int _laidOutWidth = -1;

        /// <summary>The width the text column gets, as OnPaint lays it out.</summary>
        private int TextWidth() => Math.Max(50, ClientSize.Width - (_icon != null ? 16 + 128 + 20 : 16) - 12);

        private int DiagHeight(string d, int w) =>
            Math.Max(Font.Height, TextRenderer.MeasureText(d, Font, new Size(w, int.MaxValue), DiagFlags).Height);

        private void UpdateHeight()
        {
            int w = TextWidth();
            _laidOutWidth = ClientSize.Width;
            int lines = 2 + _meta.Count + (_diag.Count > 0 ? 1 + _diag.Count : 0);
            int extra = 0;
            foreach (var d in _diag) extra += DiagHeight(d, w) - Font.Height;
            Height = Math.Max(Math.Min(_icon?.Height ?? 0, 128) + 24, 20 + lines * (Font.Height + 4) + extra + 12);
        }

        protected override void OnClientSizeChanged(EventArgs e)
        {
            base.OnClientSizeChanged(e);
            // A new width wraps the lines differently; setting Height alone keeps the width, so this settles at once.
            if (_diag.Count > 0 && ClientSize.Width != _laidOutWidth) UpdateHeight();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            int x = 16, y = 12;
            if (_icon != null)
            {
                int s = Math.Min(128, Math.Max(_icon.Width, _icon.Height));
                var fit = Util.BitmapUtil.FitSize(_icon.Size, new Size(s, s), allowUpscale: true);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(_icon, new Rectangle(x + (128 - fit.Width) / 2, y + (128 - fit.Height) / 2, fit.Width, fit.Height));
                x += 128 + 20;
            }
            int w = Math.Max(50, ClientSize.Width - x - 12);
            using (var bold = new Font(Font.FontFamily, Font.Size + 3, FontStyle.Bold))
            {
                TextRenderer.DrawText(g, _title, bold, new Rectangle(x, y, w, bold.Height + 2), ForeColor, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                y += bold.Height + 2;
            }
            var colors = PreviewColors.Now;
            TextRenderer.DrawText(g, _sub, Font, new Rectangle(x, y, w, Font.Height + 2), colors.InfoSub, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            y += Font.Height + 10;
            int keyW = 0;
            foreach (var kv in _meta) keyW = Math.Max(keyW, TextRenderer.MeasureText(kv.Key, Font).Width);
            keyW = Math.Min(keyW + 8, 140);
            foreach (var kv in _meta)
            {
                TextRenderer.DrawText(g, kv.Key, Font, new Rectangle(x, y, keyW, Font.Height + 2), colors.InfoKey, TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
                TextRenderer.DrawText(g, kv.Value, Font, new Rectangle(x + keyW, y, w - keyW, Font.Height + 2), ForeColor, TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
                y += Font.Height + 4;
            }
            if (_diag.Count > 0)
            {
                y += 4;
                TextRenderer.DrawText(g, "Tried, without success:", Font, new Point(x, y), colors.InfoKey, TextFormatFlags.NoPrefix);
                y += Font.Height + 2;
                foreach (var d in _diag)
                {
                    int h = DiagHeight(d, w);
                    TextRenderer.DrawText(g, d, Font, new Rectangle(x, y, w, h + 2), colors.InfoDiag, DiagFlags);
                    y += h + 2;
                }
            }
        }
    }
}
