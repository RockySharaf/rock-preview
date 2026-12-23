using System.Buffers.Binary;
using System.Drawing;
using System.IO.Compression;
using System.Text;
using System.Windows.Media.Imaging;
using Anything.Preview;
using Anything.Preview.Thumbnails;
using Anything.Preview.Util;
using static Anything.Tests.Content.Preview.PreviewFixtures;

namespace Anything.Tests.Content.Preview;

/// <summary>
/// Pictures and fonts whose headers claim far more than the file holds: a few bytes must never cost gigabytes or an
/// endless search. Real files, and damaged ones that still have something to show, show as they did.
/// </summary>
public sealed class PictureGuardTests : IDisposable
{
    readonly TempFolder _dir = new();
    static readonly Size Box = new(400, 300);

    public void Dispose() => _dir.Dispose();

    static PreviewResult Render(string path) =>
        PreviewRenderer.RenderAsync(path, Box, new PreviewOptions { AllowHostedHandler = false }, CancellationToken.None).GetAwaiter().GetResult();

    // ---------------------------------------------------------------- fonts

    [Fact]
    public void A_packed_font_that_unpacks_to_gigabytes_is_refused_before_unpacking()
    {
        byte[] packed = PreviewFixtures.Zlib(new byte[1 << 20]);
        Assert.Null(Frugal(() => FontPreview.WoffToSfnt(PreviewFixtures.Woff(tables: 100, unpacked: 1 << 20, packed))));
        Assert.Null(Frugal(() => FontPreview.WoffToSfnt(PreviewFixtures.Woff(tables: 1, unpacked: uint.MaxValue, packed))));
    }

    [Fact]
    public void A_small_packed_font_is_unpacked()
    {
        byte[] table = [.. Enumerable.Repeat((byte)7, 1001)];
        var sfnt = FontPreview.WoffToSfnt(PreviewFixtures.Woff(tables: 2, unpacked: 1001, PreviewFixtures.Zlib(table)));
        Assert.NotNull(sfnt);
        Assert.Equal(12 + 2 * 16 + 2 * 1004, sfnt!.Length);
        Assert.Equal(table, sfnt[44..1045]);
        Assert.Equal(1048u, BinaryPrimitives.ReadUInt32BigEndian(sfnt.AsSpan(12 + 16 + 8)));
    }

    /// <summary>Arial under a name Windows doesn't know: GDI+ takes an installed font of the same name instead of the file.</summary>
    static byte[] Font()
    {
        byte[] ttf = File.ReadAllBytes(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "arial.ttf"));
        foreach (var text in new[] { Encoding.ASCII, Encoding.BigEndianUnicode })
        {
            byte[] from = text.GetBytes("Arial"), to = text.GetBytes("Qwert");
            for (int at; (at = ttf.AsSpan().IndexOf(from)) >= 0;) to.CopyTo(ttf, at);
        }
        // Its tables' checksums again, as a program that renames fonts writes them.
        for (int i = 0, o = 12; i < BinaryPrimitives.ReadUInt16BigEndian(ttf.AsSpan(4)); i++, o += 16)
        {
            int at = (int)BinaryPrimitives.ReadUInt32BigEndian(ttf.AsSpan(o + 8)), length = (int)BinaryPrimitives.ReadUInt32BigEndian(ttf.AsSpan(o + 12));
            byte[] table = [.. ttf[at..(at + length)], .. new byte[3]];
            uint sum = 0;
            for (int n = 0; n < length; n += 4) sum += BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(n));
            BinaryPrimitives.WriteUInt32BigEndian(ttf.AsSpan(o + 4), sum);
        }
        return ttf;
    }

    /// <summary>The same font in a collection of one: its tables are counted from the start of the file.</summary>
    static byte[] Collection(byte[] ttf)
    {
        for (int i = 0, o = 12 + 8; i < BinaryPrimitives.ReadUInt16BigEndian(ttf.AsSpan(4)); i++, o += 16)
            BinaryPrimitives.WriteUInt32BigEndian(ttf.AsSpan(o), BinaryPrimitives.ReadUInt32BigEndian(ttf.AsSpan(o)) + 16);
        return [.. "ttcf"u8, .. Be32(0x00010000), .. Be32(1), .. Be32(16), .. ttf];
    }

    /// <summary>The same font as a WOFF file, its tables as they are (the format doesn't ask for packed ones).</summary>
    static byte[] Woff(byte[] ttf)
    {
        int tables = BinaryPrimitives.ReadUInt16BigEndian(ttf.AsSpan(4));
        uint moved = (uint)(44 + 20 * tables);
        var b = new List<byte>([.. "wOFF"u8, .. ttf[..4], .. Be32(moved + (uint)ttf.Length), .. ttf[4..6], .. new byte[30]]);
        for (int o = 12; o < 12 + 16 * tables; o += 16)
        {
            byte[] tag = ttf[o..(o + 4)], checksum = ttf[(o + 4)..(o + 8)], length = ttf[(o + 12)..(o + 16)];
            b.AddRange([.. tag, .. Be32(BinaryPrimitives.ReadUInt32BigEndian(ttf.AsSpan(o + 8)) + moved), .. length, .. length, .. checksum]);
        }
        return [.. b, .. ttf];
    }

    [Fact]
    public async Task Fonts_that_cannot_be_read_dont_keep_the_others_from_showing()
    {
        byte[] font = Font();
        string[] good = [_dir.File("good.ttf", font), _dir.File("good.woff", Woff(font)), _dir.File("good.ttc", Collection([.. font]))];
        string[] bad = [_dir.File("cut.ttf", font[..(font.Length / 2)]), _dir.File("old.fon", [.. "MZ"u8, .. new byte[4000]]), _dir.File("packed.woff2", [.. "wOF2"u8, .. new byte[4000]])];
        async Task<string?> Show(string path)
        {
            using var r = await FontPreview.RenderAsync(path, Box, CancellationToken.None);
            return r == null ? null : $"{r.Provider}: {r.GetMeta("Family")}";
        }
        foreach (string f in good) Assert.Equal("Font (GDI+): Qwert", await Show(f));
        for (int i = 0; i < 40; i++)
            foreach (string f in bad) Assert.Null(await Show(f));
        foreach (string f in good) Assert.Equal("Font (GDI+): Qwert", await Show(f));
    }

    /// <summary>The font with a table's contents replaced by noise; its list of tables stays as it is.</summary>
    static byte[] Damaged(byte[] font, string table)
    {
        byte[] b = [.. font];
        int o = b.AsSpan(0, 1000).IndexOf(Encoding.ASCII.GetBytes(table));
        int at = (int)BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(o + 8)), length = (int)BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(o + 12));
        new Random(14).NextBytes(b.AsSpan(at, length));
        return b;
    }

    [Fact]
    public async Task A_font_damaged_inside_neither_stops_the_program_nor_keeps_the_next_one_from_showing()
    {
        // Noise in the table for kerning kept GDI+ busy for 15 seconds and more, and no other thread could draw text.
        byte[] font = Font();
        string good = _dir.File("good.ttf", font);
        async Task<string?> Show(string path)
        {
            using var r = await FontPreview.RenderAsync(path, Box, CancellationToken.None);
            return r == null ? null : $"{r.Provider}: {r.GetMeta("Family")}";
        }
        Assert.Equal("Font (GDI+): Qwert", await Show(good));
        foreach (string table in new[] { "GPOS", "GSUB", "name", "cmap", "hhea", "maxp" })
        {
            Assert.False(FontPreview.IsSoundFont(Damaged(font, table)), table);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            string? shown = await Show(_dir.File(table + ".ttf", Damaged(font, table)));
            Assert.InRange(clock.ElapsedMilliseconds, 0, 8000);
            Assert.True(shown is null or "Font (WPF): Qwert", $"{table}: {shown}");
            Assert.Equal("Font (GDI+): Qwert", await Show(good));
        }
        Assert.True(FontPreview.IsSoundFont(Damaged(font, "head"))); // harmless, and its checksum is made in more than one way
    }

    [Theory]
    [InlineData("one.otf")]
    [InlineData("C# 100% [a], b.otf")]
    [InlineData("ä – ☃.otf")]
    public async Task Every_font_that_gdi_plus_does_not_take_shows_not_only_the_first(string name)
    {
        // As with PostScript outlines (.otf): GDI+ is out, here because of a wrong checksum.
        byte[] font = Font();
        font[12 + 7] ^= 1;
        Assert.False(FontPreview.IsSoundFont(font));
        for (int i = 0; i < 3; i++)
        {
            using var r = await FontPreview.RenderAsync(_dir.File(i + name, font), Box, CancellationToken.None);
            Assert.Equal("Font (WPF): Qwert", $"{r?.Provider}: {r?.GetMeta("Family")}");
        }
    }

    [Fact]
    public async Task A_font_that_was_shown_can_be_replaced_and_leaves_no_copy_behind()
    {
        // WPF would keep its file in use until the program ends.
        byte[] font = [.. Font(), .. new byte[4 * Random.Shared.Next(1, 100_000)]];
        font[12 + 7] ^= 1;
        string path = _dir.File("one.otf", font), copies = Path.Combine(Path.GetTempPath(), "Rock Preview fonts");
        string old = Path.Combine(Directory.CreateDirectory(copies).FullName, Guid.NewGuid() + ".ttf"); // the program was ended then
        File.WriteAllBytes(old, new byte[10]);
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddHours(-1));
        using (var r = await FontPreview.RenderAsync(path, Box, CancellationToken.None)) Assert.Equal("Font (WPF)", r?.Provider);
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        Assert.DoesNotContain(new DirectoryInfo(copies).GetFiles(), f => f.FullName == old || f.Length == font.Length);
    }

    [Fact]
    public void A_font_shows_even_without_room_for_a_copy()
    {
        string font = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "segoeui.ttf"), nowhere = Path.Combine(font, "no folder");
        byte[] data = File.ReadAllBytes(font);
        PreviewFixtures.OnWindowThread(() =>
        {
            using var picture = FontPreview.RenderWpf(data, "Segoe", 600, own: font, folder: nowhere).Bitmap;
            Assert.NotNull(picture);
            // A packed one can't be drawn from its own file: that failed, and may work next time.
            Assert.ThrowsAny<IOException>(() => FontPreview.RenderWpf(data, "Segoe", 600, own: null, folder: nowhere));
        });
    }

    [Fact]
    public async Task A_packed_font_with_only_a_wrong_checksum_shows()
    {
        byte[] font = Font();
        font[12 + 7] ^= 1;
        using var r = await FontPreview.RenderAsync(_dir.File("one.woff", Woff(font)), Box, CancellationToken.None);
        Assert.Equal("Font (WPF): Qwert", $"{r?.Provider}: {r?.GetMeta("Family")}");
    }

    [Fact]
    public void GdiPlus_does_not_get_to_see_the_tables_it_lays_letters_out_by()
    {
        byte[] font = Font(), hidden = [.. font];
        static List<string> Tables(byte[] d) =>
            Enumerable.Range(0, BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(4))).Select(t => Encoding.ASCII.GetString(d, 12 + 16 * t, 4)).ToList();
        var before = Tables(font);
        Assert.Contains("GPOS", before);
        FontPreview.HideLayoutTables(hidden);
        var after = Tables(hidden);
        Assert.DoesNotContain(after, t => t is "GPOS" or "GSUB" or "GDEF");
        Assert.Equal(before.Except(["GPOS", "GSUB", "GDEF"]), after.Intersect(before));
        Assert.Equal(after.Order(StringComparer.Ordinal), after); // Windows looks a table up in order
        Assert.True(FontPreview.IsSoundFont(hidden));
        // In a collection, in every font of it.
        byte[] collection = Collection([.. font]);
        FontPreview.HideLayoutTables(collection);
        Assert.Equal(-1, collection.AsSpan(0, 2000).IndexOf("GPOS"u8));
    }

    [Fact]
    public async Task A_font_shows_its_digits_too()
    {
        using var r = await FontPreview.RenderAsync(_dir.File("digits.ttf", Font()), new Size(700, 700), CancellationToken.None);
        var picture = (Bitmap)r!.Image!;
        // The third line of 22 pixel letters, below the capitals and the small ones.
        int ink = 0;
        for (int y = 52 + 53; y < 52 + 74; y++)
            for (int x = 16; x < 300; x++)
                if (picture.GetPixel(x, y).GetBrightness() < 0.5f) ink++;
        Assert.InRange(ink, 300, 5000);
    }

    [Fact]
    public void Only_a_font_that_is_all_there_goes_to_gdi_plus()
    {
        byte[] font = Font(), collection = Collection([.. font]);
        byte[] Without(string table)
        {
            byte[] b = [.. font];
            "XXXX"u8.CopyTo(b.AsSpan(b.AsSpan().IndexOf(Encoding.ASCII.GetBytes(table))));
            return b;
        }
        Assert.True(FontPreview.IsSoundFont(font));
        Assert.True(FontPreview.IsSoundFont(collection));
        Assert.True(FontPreview.IsSoundFont([.. "true"u8, .. font[4..]]));
        Assert.True(FontPreview.IsSoundFont([.. "OTTO"u8, .. font[4..]]));
        Assert.True(FontPreview.IsSoundFont(Without("glyf"))); // colour emoji have no outlines
        foreach (string table in new[] { "cmap", "head", "hhea", "hmtx", "maxp", "name" }) Assert.False(FontPreview.IsSoundFont(Without(table)));
        foreach (int length in new[] { 0, 3, 11, 12, 100, 5000, font.Length / 2, font.Length * 99 / 100 })
        {
            Assert.False(FontPreview.IsSoundFont(font[..length]));
            Assert.False(FontPreview.IsSoundFont(collection[..length]));
        }
        // Collections that count more fonts than they have, and one whose second font isn't there.
        Assert.False(FontPreview.IsSoundFont([.. "ttcf"u8, .. new byte[4], .. Be32(0), .. font]));
        Assert.False(FontPreview.IsSoundFont([.. "ttcf"u8, .. new byte[4], 0xFF, 0xFF, 0xFF, 0xFF, .. font]));
        Assert.False(FontPreview.IsSoundFont([.. "ttcf"u8, .. new byte[4], .. Be32(2), .. Be32(20), 0xFF, 0xFF, 0xFF, 0xFF, .. font]));
    }

    // ---------------------------------------------------------------- TGA

    [Fact]
    public void A_tga_that_is_only_a_header_makes_no_picture_of_64_megapixels()
    {
        Assert.Null(Frugal(() => TgaDecoder.Decode(PreviewFixtures.Tga(2, 8000, 8000, 32, []), out _)));
        Assert.Null(Frugal(() => TgaDecoder.Decode(PreviewFixtures.Tga(10, 8000, 8000, 24, [0xFF, 1, 2, 3]), out _)));
    }

    [Fact]
    public void A_tga_cut_short_shows_the_part_it_has()
    {
        // Half the rows of a 1.2-megapixel picture.
        using var bmp = TgaDecoder.Decode(PreviewFixtures.Tga(2, 1200, 1000, 24, [.. Enumerable.Repeat((byte)200, 1200 * 500 * 3)]), out _);
        Assert.Equal(new Size(1200, 1000), bmp!.Size);
        Assert.Equal(Color.FromArgb(200, 200, 200), bmp.GetPixel(5, 100));
        Assert.Equal(Color.FromArgb(0, 0, 0), bmp.GetPixel(5, 900));
    }

    [Fact]
    public void A_run_length_tga_of_one_colour_shows()
    {
        // 1,500 x 1,000 in the fewest bytes the format has: runs of 128 pixels.
        var runs = new List<byte>();
        for (int i = 0; i * 128 < 1_500_000; i++) runs.AddRange([0xFF, 10, 20, 30]);
        using var bmp = TgaDecoder.Decode(PreviewFixtures.Tga(10, 1500, 1000, 24, runs.ToArray()), out _);
        Assert.Equal(Color.FromArgb(30, 20, 10), bmp!.GetPixel(1499, 999));
    }

    // ---------------------------------------------------------------- Photoshop

    static readonly Color Red = Color.FromArgb(200, 0, 0);

    Bitmap? Psd(byte[] file, out bool fromThumbnail)
    {
        string path = _dir.File(Guid.NewGuid().ToString("N") + ".psd", file);
        bool thumb = false;
        var bmp = Frugal(() => PsdDecoder.Decode(path, Box, CancellationToken.None, out _, out thumb));
        fromThumbnail = thumb;
        return bmp;
    }

    [Fact]
    public void A_whole_photoshop_file_shows_its_own_pixels()
    {
        byte[] planes = [.. Enumerable.Repeat((byte)10, 12), .. Enumerable.Repeat((byte)20, 12), .. Enumerable.Repeat((byte)30, 12)];
        using var plain = Psd(PreviewFixtures.Psd(4, 3, PreviewFixtures.Jpeg(16, 12, Red), 0, planes), out bool thumb);
        Assert.False(thumb);
        Assert.Equal(Color.FromArgb(10, 20, 30), plain!.GetPixel(3, 2));

        // Packed: every row "4 times the value", 2 bytes.
        byte[] packed = [.. Enumerable.Repeat(new byte[] { 0, 2 }, 9).SelectMany(x => x),
            .. Enumerable.Repeat(new byte[] { 0xFD, 10 }, 3).SelectMany(x => x), .. Enumerable.Repeat(new byte[] { 0xFD, 20 }, 3).SelectMany(x => x),
            .. Enumerable.Repeat(new byte[] { 0xFD, 30 }, 3).SelectMany(x => x)];
        using var rle = Psd(PreviewFixtures.Psd(4, 3, null, 1, packed), out _);
        Assert.Equal(Color.FromArgb(10, 20, 30), rle!.GetPixel(0, 0));
    }

    [Fact]
    public void A_photoshop_file_cut_short_shows_its_saved_thumbnail_instead_of_wrong_colours()
    {
        // Red's plane is there, green's and blue's are not.
        using var bmp = Psd(PreviewFixtures.Psd(40, 30, PreviewFixtures.Jpeg(16, 12, Red), 0, [.. Enumerable.Repeat((byte)255, 1200)]), out bool thumb);
        Assert.True(thumb);
        Assert.InRange(bmp!.GetPixel(8, 6).R, 190, 210);
    }

    [Theory]
    [InlineData(true)]   // the lengths of all rows, each of them 0
    [InlineData(false)]  // not even those
    public void A_photoshop_header_without_the_pixels_costs_next_to_nothing(bool rowTable)
    {
        byte[] data = rowTable ? new byte[3 * 20_000 * 2] : [];
        using var bmp = Psd(PreviewFixtures.Psd(20_000, 20_000, PreviewFixtures.Jpeg(16, 12, Red), 1, data), out bool thumb);
        Assert.True(thumb);
        Assert.Equal(new Size(16, 12), bmp!.Size);
    }

    // ---------------------------------------------------------------- sizes only the header claims

    [Theory]
    // Up to 400 megapixels anything goes.
    [InlineData(20_000, 20_000, 1_000, true, false, false)]
    // A JPEG read in rows is scaled as it comes, however large; one that is held whole isn't decoded over the limit.
    [InlineData(65_500, 65_500, 3_000, true, true, false)]
    [InlineData(65_500, 65_500, 3_000, true, false, true)]
    [InlineData(30_000, 20_000, 300_000_000, true, false, true)]
    // Another format over the limit shows when the file is large enough to hold such a picture.
    [InlineData(30_000, 20_000, 100_000_000, false, false, false)]
    [InlineData(30_000, 20_000, 1_000_000, false, false, true)]
    [InlineData(int.MaxValue, int.MaxValue, 1_000_000, false, false, true)]
    public void Which_pictures_are_too_large_to_decode(int w, int h, long file, bool jpeg, bool scaled, bool tooMuch) =>
        Assert.Equal(tooMuch, WicImage.ClaimsTooMuch(w, h, file, jpeg, scaled));

    [Fact]
    public void A_small_file_that_claims_an_enormous_picture_shows_its_facts()
    {
        using var r = Render(_dir.File("claims.png", PreviewFixtures.Png(21_000, 20_000)));
        Assert.Equal(PreviewKind.Info, r.Kind);
        Assert.Equal("21000 × 20000", r.GetMeta("Dimensions"));
        Assert.Equal("not shown, the picture is too large", r.GetMeta("Preview"));
    }

    [Theory]
    [InlineData(0xC0, false)]
    [InlineData(0xC2, true)]
    public void A_progressive_jpeg_over_the_limit_is_not_decoded(byte sof, bool tooMuch)
    {
        using var fs = File.OpenRead(_dir.File("claims.jpg", PreviewFixtures.JpegHeader(21_000, 20_000, sof)));
        var dec = BitmapDecoder.Create(fs, BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        Assert.Equal(21_000, dec.Frames[0].PixelWidth);
        Assert.Equal(tooMuch, WicImage.ClaimsTooMuch(fs, dec, dec.Frames[0]));
    }

    [Fact]
    public void A_picture_saved_inside_a_file_is_not_decoded_over_the_limit()
    {
        Assert.Null(BitmapUtil.Decode(PreviewFixtures.Png(21_000, 20_000), Box));
        using var small = BitmapUtil.Decode(PreviewFixtures.Png(3, 2, new byte[2 * 4]), Box);
        Assert.Equal(new Size(3, 2), small!.Size);
    }

    [Theory]
    [InlineData(1)] // the first page leads back to itself
    [InlineData(2)] // the second to the first
    public void A_tiff_whose_pages_go_round_in_a_circle_ends(int pages)
    {
        using (var good = Render(_dir.File("good.tif", PreviewFixtures.Tiff(pages, circle: false))))
        {
            Assert.Equal(PreviewKind.Image, good.Kind);
            Assert.Equal(new Size(1, 1), good.Image!.Size);
        }
        string path = _dir.File("circle.tif", PreviewFixtures.Tiff(pages, circle: true));
        using var r = Soon(() => Render(path)); // Windows calls it no picture
        _ = Soon(() => Record.Exception(() => WicNative.DecodeThumbnail(path, ".tif", 96, null, out _, out _, waitForGate: true)?.Dispose()));
    }

    [Fact]
    public void Animations_play_unless_their_canvas_is_enormous()
    {
        using var small = Render(_dir.File("small.gif", PreviewFixtures.Gif(8, 6, frames: 3)));
        Assert.Equal(3, small.Frames!.Count);
        Assert.Equal(new Size(8, 6), small.Image!.Size);

        using var large = Render(_dir.File("large.gif", PreviewFixtures.Gif(60_000, 60_000, frames: 3)));
        Assert.Null(large.Frames);
        Assert.NotNull(large.Image); // the first frame, which is one pixel
    }

    // ---------------------------------------------------------------- lengths that lead round in circles

    [Fact]
    public void A_blender_file_whose_block_leads_back_to_itself_ends()
    {
        // 32-bit pointers: a block header is 20 bytes, and 0xFFFFFFEC is -20.
        byte[] block = [.. "REND"u8, 0xEC, 0xFF, 0xFF, 0xFF, .. new byte[12]];
        string path = _dir.File("loop.blend", [.. "BLENDER_v279"u8, .. block, .. new byte[100]]);
        Assert.Null(Soon(() => EmbeddedPreviews.FromBlend(path, Box)));
        Assert.Null(EmbeddedPreviews.FromBlend(_dir.File("short.blend", "BLENDER"u8.ToArray()), Box));
    }

    [Fact]
    public void The_thumbnail_in_a_blender_file_shows()
    {
        byte[] pixels = [.. Enumerable.Repeat(new byte[] { 10, 20, 30, 255 }, 6).SelectMany(x => x)];
        byte[] test = [3, 0, 0, 0, 2, 0, 0, 0, .. pixels];
        byte[] first = [.. "REND"u8, 8, 0, 0, 0, .. new byte[12], .. new byte[8]];
        string path = _dir.File("scene.blend", [.. "BLENDER_v279"u8, .. first, .. "TEST"u8, (byte)test.Length, 0, 0, 0, .. new byte[12], .. test, .. new byte[30]]);
        using var bmp = EmbeddedPreviews.FromBlend(path, Box);
        Assert.Equal(new Size(3, 2), bmp!.Size);
        Assert.Equal(Color.FromArgb(10, 20, 30), bmp.GetPixel(1, 1));
    }

    [Fact]
    public void A_file_full_of_thumbnail_names_without_an_end_is_given_up()
    {
        // Each of them made a search to the end of the data: 300,000 times 5 MB.
        string path = _dir.File("names.indd", Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("xmpGImg:image>", 360_000))));
        Assert.Null(Soon(() => EmbeddedPreviews.FindXmpThumbnail(path)));
    }

    [Fact]
    public void The_largest_of_the_saved_xmp_thumbnails_is_found()
    {
        byte[] small = PreviewFixtures.Jpeg(16, 12, Red), large = PreviewFixtures.Jpeg(200, 150, Red);
        static string Base64(byte[] b) => Convert.ToBase64String(b, Base64FormattingOptions.InsertLineBreaks).Replace("\r\n", "&#xA;");
        string xmp = $"<x><xmpGImg:image>{Base64(small)}</xmpGImg:image><rdf:li xmpGImg:image=\"{Base64(large)}\"/></x>";
        Assert.Equal(large, EmbeddedPreviews.FindXmpThumbnail(_dir.File("two.indd", Encoding.ASCII.GetBytes(xmp))));
    }

    [Fact]
    public void A_corel_file_whose_chunk_leads_past_the_end_is_no_error()
    {
        byte[] file = [.. "RIFF"u8, 0, 0, 0, 0, .. "CDRD"u8, .. "vrsn"u8, 0xF0, 0xFF, 0xFF, 0x7F, .. new byte[64]];
        Assert.Null(EmbeddedPreviews.FromCorel(_dir.File("chunk.cdr", file), Box, out _, out var version));
        Assert.Contains("CorelDRAW", version);
    }

    [Fact]
    public void Only_a_few_pictures_of_a_corel_file_are_tried()
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            for (int i = 0; i < 2000; i++)
                using (var s = zip.CreateEntry($"previews/{i}.png").Open()) s.Write(new byte[1000]);
            using (var s = zip.CreateEntry("previews/page.png").Open()) s.Write(PreviewFixtures.Png(30, 20, new byte[20 * 31]));
        }
        // The one real picture is smaller than the 2,000 that aren't, which are tried first and given up.
        Assert.Null(Soon(() => EmbeddedPreviews.FromCorel(_dir.File("many.cdr", ms.ToArray()), Box, out _, out _)));

        ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        using (var s = zip.CreateEntry("previews/thumbnail.png").Open()) s.Write(PreviewFixtures.Png(30, 20, new byte[20 * 31]));
        using var bmp = EmbeddedPreviews.FromCorel(_dir.File("one.cdr", ms.ToArray()), Box, out var kind, out _);
        Assert.Equal(new Size(30, 20), bmp!.Size);
        Assert.Equal("previews/thumbnail.png", kind);
    }

    [Fact]
    public void A_drawing_full_of_thumbnail_marks_is_given_up_after_a_few()
    {
        byte[] mark = [0x1F, 0x25, 0x6D, 0x07, 0xD4, 0x36, 0x28, 0x28, 0x9D, 0x57, 0xCA, 0x3F, 0x9D, 0x44, 0x10, 0x2B];
        var file = new byte[4 << 20];
        "AC1032"u8.CopyTo(file);
        for (int at = 64; at + 16 <= file.Length; at += 16) mark.CopyTo(file, at);
        Assert.Null(Soon(() => EmbeddedPreviews.FromDwg(_dir.File("marks.dwg", file), Box, out _, out _)));
    }

    [Fact]
    public void A_bitmap_whose_colour_table_is_larger_than_the_file_is_refused()
    {
        var dib = new byte[60];
        dib[0] = 40;
        dib[4] = 1; dib[8] = 1; dib[12] = 1; dib[14] = 8;
        Assert.Null(BitmapUtil.DibToBmp(dib)); // 256 colours, 1,024 bytes
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(32), 0x4000_0000);
        Assert.Null(BitmapUtil.DibToBmp(dib)); // the size of this table wraps round to nothing
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(32), 2);
        Assert.Equal(14 + 40 + 8, BitConverter.ToInt32(BitmapUtil.DibToBmp(dib)!, 10));
    }
}
