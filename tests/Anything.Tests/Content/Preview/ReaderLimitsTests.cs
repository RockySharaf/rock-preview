using System.Drawing;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using System.Windows.Forms;
using Anything.Preview;
using Anything.Preview.UI;

namespace Anything.Tests.Content.Preview;

/// <summary>Archives, tables, facts and the mark of a download: what a file says about its own size is never believed.</summary>
public sealed class ReaderLimitsTests : IDisposable
{
    readonly TempFolder _dir = new();

    public void Dispose() => _dir.Dispose();

    // ---------------------------------------------------------------- tar

    [Theory]
    [InlineData(TarEntryFormat.Pax)]
    [InlineData(TarEntryFormat.Gnu)]
    public void A_tar_lists_its_files_long_names_included(TarEntryFormat format)
    {
        string deep = string.Join('/', Enumerable.Repeat("folder", 40)) + "/file.txt", endless = new string('n', 5000) + ".txt";
        byte[] tar = Tar(format, ("a.txt", 10), (deep, 2000), (endless, 0), ("last.txt", 1));
        foreach (var (name, bytes) in new[] { ("a.tar", tar), ("a.tgz", Gzip(tar)) })
        {
            using var r = ArchivePreview.RenderTar(_dir.File(name, bytes), CancellationToken.None);
            Assert.Equal(["a.txt", deep, endless[..1000] + "…", "last.txt"], r!.Table!.Rows.Select(row => row[0]));
            Assert.Equal(["10 B", "2 KB", "0 B", "1 B"], r.Table.Rows.Select(row => row[1]));
            Assert.Equal("4", r.GetMeta("Entries"));
            Assert.False(r.Table.Truncated);
        }
    }

    [Theory]
    [InlineData('x')]
    [InlineData('L')]
    public void A_tar_with_a_name_of_many_megabytes_lists_what_comes_before_it(char type)
    {
        byte[] whole = Tar(TarEntryFormat.Ustar, ("a.txt", 0));
        string path = _dir.File("a.tar", [.. whole[..512], .. Header("long", type, 100 << 20), .. new byte[1024]]);
        using var r = PreviewFixtures.Frugal(() => ArchivePreview.RenderTar(path, CancellationToken.None));
        Assert.Equal(["a.txt"], r!.Table!.Rows.Select(row => row[0]));
        Assert.True(r.Table.Truncated);
    }

    [Fact]
    public void A_packed_entry_of_gigabytes_is_not_unpacked_to_the_end()
    {
        // 64 MB of zeros pack to 64 KB, and a gzip file may be made of any number of such parts.
        byte[] zeros = Gzip(new byte[64 << 20]);
        const int Parts = 200;
        string path = _dir.File("a.tgz", [.. Gzip(Header("zeros", '0', Parts * (64L << 20))), .. Enumerable.Repeat(zeros, Parts).SelectMany(p => p), .. Gzip(Tar(TarEntryFormat.Ustar, ("last.txt", 0)))]);
        using var r = ArchivePreview.RenderTar(path, CancellationToken.None, limitMs: 100);
        Assert.Equal(["zeros"], r!.Table!.Rows.Select(row => row[0]));
        Assert.Equal("1+", r.GetMeta("Entries"));

        using var stop = new CancellationTokenSource();
        var other = new Thread(() => { Thread.Sleep(50); stop.Cancel(); }); // another file is selected (a timer would wait for a free thread)
        other.Start();
        Assert.Throws<OperationCanceledException>(() => ArchivePreview.RenderTar(path, stop.Token, limitMs: int.MaxValue));
        other.Join();
    }

    static byte[] Tar(TarEntryFormat format, params (string Name, int Size)[] files)
    {
        var ms = new MemoryStream();
        using (var w = new TarWriter(ms, format, leaveOpen: true))
            foreach (var (name, size) in files)
            {
                TarEntry e = format switch
                {
                    TarEntryFormat.Pax => new PaxTarEntry(TarEntryType.RegularFile, name),
                    TarEntryFormat.Gnu => new GnuTarEntry(TarEntryType.RegularFile, name),
                    _ => new UstarTarEntry(TarEntryType.RegularFile, name),
                };
                e.DataStream = new MemoryStream(new byte[size]);
                w.WriteEntry(e);
            }
        return ms.ToArray();
    }

    /// <summary>The 512 bytes before an entry, with whatever size it is to claim.</summary>
    static byte[] Header(string name, char type, long size)
    {
        var h = new byte[512];
        Encoding.ASCII.GetBytes(name).CopyTo(h, 0);
        "0000644\0"u8.CopyTo(h.AsSpan(100));
        "0000000\0"u8.CopyTo(h.AsSpan(108));
        "0000000\0"u8.CopyTo(h.AsSpan(116));
        Encoding.ASCII.GetBytes(Convert.ToString(size, 8).PadLeft(11, '0') + "\0").CopyTo(h, 124);
        "00000000000\0"u8.CopyTo(h.AsSpan(136));
        h[156] = (byte)type;
        "ustar\00000"u8.CopyTo(h.AsSpan(257));
        h.AsSpan(148, 8).Fill((byte)' ');
        Encoding.ASCII.GetBytes(Convert.ToString(h.Sum(b => b), 8).PadLeft(6, '0') + "\0 ").CopyTo(h, 148);
        return h;
    }

    static byte[] Gzip(byte[] data)
    {
        var ms = new MemoryStream();
        using (var z = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true)) z.Write(data);
        return ms.ToArray();
    }

    // ---------------------------------------------------------------- tables and facts

    [Fact]
    public void A_window_full_of_endless_cells_is_drawn_at_once_and_copied_whole()
    {
        string cell = string.Concat(Enumerable.Repeat("a\n", 16_000));
        var row = Enumerable.Repeat(cell, 12).ToArray();
        PreviewFixtures.OnWindowThread(() =>
        {
            using var view = new TableView { Size = new Size(1000, 400) };
            _ = view.Handle;
            view.SetData(new TableData { Columns = [.. row.Select(_ => cell)], Rows = [.. Enumerable.Repeat(row, 100)], Caption = cell });
            using var bmp = new Bitmap(view.Width, view.Height);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            view.DrawToBitmap(bmp, new Rectangle(Point.Empty, view.Size));
            Assert.InRange(clock.ElapsedMilliseconds, 0, 15_000); // it took a minute; now two seconds, or five on a busy PC

            var grid = view.Controls.OfType<DataGridView>().Single();
            grid.ClearSelection();
            grid[1, 1].Selected = true;
            Assert.Equal(cell, grid.GetClipboardContent()!.GetText());
        });
    }

    [Fact]
    public void A_fact_of_megabytes_is_cut()
    {
        using var r = new PreviewResult("a.docx", PreviewKind.Info, "Info");
        r.AddMeta("Title", new string('t', 5 << 20));
        r.AddMeta("Author", "Somebody");
        Assert.Equal(new string('t', 2000) + "…", r.GetMeta("Title"));
        Assert.Equal("Somebody", r.GetMeta("Author"));
    }

    // ---------------------------------------------------------------- the mark of a download

    [Theory]
    [InlineData("[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=https://example.com/a\r\n", true)]
    [InlineData("[ZoneTransfer]\r\nZoneId=4", true)]
    [InlineData("[ZoneTransfer]\r\nZoneId=0\r\n", false)]
    [InlineData("ZoneId=", false)]
    [InlineData(null, false)]
    public void A_downloaded_file_is_told_by_its_mark(string? mark, bool downloaded)
    {
        string path = _dir.File("a.docx", [1, 2, 3]);
        if (mark != null) File.WriteAllText(path + ":Zone.Identifier", mark);
        Assert.Equal(downloaded, PreviewRenderer.InternetZone(path));
    }

    [Fact]
    public void A_mark_of_megabytes_is_not_read_whole()
    {
        string path = _dir.File("a.docx", [1, 2, 3]);
        File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=" + new string('u', 20 << 20));
        Assert.True(PreviewFixtures.Frugal(() => PreviewRenderer.InternetZone(path), 1 << 20));
    }
}
