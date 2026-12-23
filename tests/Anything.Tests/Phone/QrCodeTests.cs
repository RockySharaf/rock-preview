using System.Text;
using Anything.Core.Phone;

namespace Anything.Tests.Phone;

/// <summary>
/// The QR encoder against values known to be right (the standard's and a widely used encoder's), and read back by a
/// decoder written apart from it (<see cref="QrReader"/>), for every length and mask it makes.
/// </summary>
public class QrCodeTests
{
    // The standard's table of format strings for error correction level M, by mask.
    static readonly string[] FormatM =
    [
        "101010000010010", "101000100100101", "101111001111100", "101101101001011",
        "100010111111001", "100000011001110", "100111110010111", "100101010100000",
    ];

    [Fact]
    public void FormatBitsAreTheStandards()
    {
        for (int mask = 0; mask < 8; mask++)
            Assert.Equal(FormatM[mask], Convert.ToString(QrCode.FormatBits(mask), 2).PadLeft(15, '0'));
    }

    [Theory]
    // The standard's worked example, "01234567" in version 1-M.
    [InlineData("10 20 0C 56 61 80 EC 11 EC 11 EC 11 EC 11 EC 11", "A5 24 D4 C1 ED 36 C7 87 2C 55")]
    // "HELLO WORLD" in version 1-M, worked through in many tutorials.
    [InlineData("20 5B 0B 78 D1 72 DC 4D 43 40 EC 11 EC 11 EC 11", "C4 23 27 77 EB D7 E7 E2 5D 17")]
    public void ReedSolomonBlocksAreTheStandards(string data, string correction)
        => Assert.Equal(Bytes(correction), QrCode.ErrorCorrection(Bytes(data), 10));

    [Fact]
    public void DataIsTheModeTheCountTheBytesAndThePadding()
    {
        // 0100, 00000010, 'H' (48), 'i' (69), 0000, then EC 11 EC...
        Assert.Equal(Bytes("40 24 86 90 EC 11 EC 11 EC 11 EC 11 EC 11 EC 11"), QrCode.DataCodewords("Hi"u8, 1));
        // Exactly full: no padding.
        var full = QrCode.DataCodewords(new byte[14], 1);
        Assert.Equal(16, full.Length);
        Assert.Equal(0x40, full[0]);
        Assert.Equal(0xE0, full[1]);
        // The count takes 16 bits from version 10 on.
        Assert.Equal(Bytes("40 00 14 10"), QrCode.DataCodewords("A"u8, 10)[..4]);
    }

    [Fact]
    public void AWholeSymbolIsTheOneAnotherEncoderMakes()
    {
        // Made with "QRCode for JavaScript" (Kazuhiko Arase, as npm carries it): version 4-M, mask 3.
        var code = QrCode.Encode(Encoding.UTF8.GetBytes(SymbolText), SymbolMask);
        Assert.Equal(4, code.Version);
        Assert.Equal(Symbol, Rows(code));
    }

    [Fact]
    public void EveryLengthReadsBack()
    {
        var random = new Random(48700);
        var versions = new HashSet<int>();
        for (int length = 0; length <= QrCode.MaxBytes; length++)
        {
            var text = new byte[length];
            random.NextBytes(text);
            var code = QrCode.Encode(text);
            Assert.Equal(text, QrReader.Read((r, c) => code[r, c], code.Size, out int mask));
            Assert.Equal(code.Mask, mask);
            Assert.Equal(17 + 4 * code.Version, code.Size);
            versions.Add(code.Version);
        }
        Assert.Equal(Enumerable.Range(1, 10), versions.Order());
    }

    [Fact]
    public void EveryMaskOfEveryVersionReadsBack()
    {
        for (int version = 1; version <= 10; version++)
            for (int mask = 0; mask < 8; mask++)
            {
                var text = Encoding.ASCII.GetBytes(new string((char)('a' + version), QrCode.Capacity(version)));
                var code = QrCode.Encode(text, mask);
                Assert.Equal(version, code.Version);
                Assert.Equal(text, QrReader.Read((r, c) => code[r, c], code.Size, out int read));
                Assert.Equal(mask, read);
            }
    }

    [Fact]
    public void TheSmallestVersionThatFitsIsUsedAndTooLongIsRefused()
    {
        int[] capacity = [14, 26, 42, 62, 84, 106, 122, 152, 180, 213]; // the standard's table for bytes at level M
        for (int version = 1; version <= 10; version++)
        {
            Assert.Equal(capacity[version - 1], QrCode.Capacity(version));
            Assert.Equal(version, QrCode.Encode(new string('x', capacity[version - 1])).Version);
        }
        Assert.Throws<ArgumentException>(() => QrCode.Encode(new string('x', QrCode.MaxBytes + 1)));
    }

    [Fact]
    public void TheLongestPhoneAddressFitsVersion4()
        => Assert.Equal(4, QrCode.Encode("http://192.168.100.100:48719/" + new string('f', 32) + "/").Version);

    static byte[] Bytes(string hex) => Convert.FromHexString(hex.Replace(" ", ""));

    static string[] Rows(QrCode code) =>
        [.. Enumerable.Range(0, code.Size).Select(r => string.Concat(Enumerable.Range(0, code.Size).Select(c => code[r, c] ? '#' : '.')))];

    const string SymbolText = "http://192.168.1.20:48703/0123456789abcdef0123456789abcdef/";
    const int SymbolMask = 3;
    static readonly string[] Symbol =
    [
        "#######.#.#.#.#....#.####.#######",
        "#.....#.#.....#..#..##.#..#.....#",
        "#.###.#....#.####.###.###.#.###.#",
        "#.###.#.##.##..#.#........#.###.#",
        "#.###.#..#..#...#..#.##...#.###.#",
        "#.....#..#..#..##..##.#.#.#.....#",
        "#######.#.#.#.#.#.#.#.#.#.#######",
        "........#####..###..#..#.........",
        "#.##.###...#...#.#..###.#.#..#.##",
        "#.#.#...#.#.###....#.#.#####.####",
        "#.############..#...##.##.####..#",
        ".#......#..#....#.........##.#.##",
        "....#.##.###..##.#.##....#.###.#.",
        "##.###...#..#.#..#.####....#...#.",
        "......##.#....#..###.#...#...##..",
        "..####.##.####..#....#..##.#..#..",
        "#...#.####.#.####..#.#.##.#.#.#..",
        "..###..#...#.####.#....#..#.##..#",
        "....#.##...##..#.##..##.##..#.#..",
        "#.####..#.#..#...##.#...#.###..##",
        ".##..####....#..#########....##..",
        "##.###....#...#...##.####.#.....#",
        "..#.#######..##..#.....#...#.#.##",
        ".#..#..#.####..#....#..##...#...#",
        "#....####......####.#...######..#",
        "........##.#...#.####..##...##.#.",
        "#######.#.#..#....##...##.#.#..#.",
        "#.....#.######..#.##.##.#...#.#..",
        "#.###.#..##.#.##..#..#.######.###",
        "#.###.#.#.######.....#..##....#.#",
        "#.###.#.##.##.#####...#.####.##..",
        "#.....#..#..#.#.####...####.#...#",
        "#######.#.##.#..##.#####......#..",
    ];
}

/// <summary>
/// Reads a QR code's modules as a phone's reader does once it has found them: the format, the mask off, the codewords in
/// their order, the blocks' error correction checked (every syndrome must be zero), the text. Level M, bytes only.
/// </summary>
internal static class QrReader
{
    // Each version's blocks: how many, codewords in each, data codewords in each.
    static readonly (int Count, int Total, int Data)[][] Blocks =
    [
        [(1, 26, 16)], [(1, 44, 28)], [(1, 70, 44)], [(2, 50, 32)], [(2, 67, 43)], [(4, 43, 27)], [(4, 49, 31)],
        [(2, 60, 38), (2, 61, 39)], [(3, 58, 36), (2, 59, 37)], [(4, 69, 43), (1, 70, 44)],
    ];

    static readonly int[][] Alignment =
        [[], [6, 18], [6, 22], [6, 26], [6, 30], [6, 34], [6, 22, 38], [6, 24, 42], [6, 26, 46], [6, 28, 50]];

    static readonly string[] VersionBits = ["000111110010010100", "001000010110111100", "001001101010011001", "001010010011010011"]; // 7 to 10

    public static byte[] Read(Func<int, int, bool> dark, int size, out int mask)
    {
        int version = (size - 17) / 4;
        Assert.Equal(0, (size - 17) % 4);
        Assert.InRange(version, 1, 10);
        CheckPatterns(dark, size, version);
        mask = ReadFormat(dark, size);

        var bits = new List<bool>();
        bool up = true;
        foreach (int right in Enumerable.Range(0, size).Reverse().Where(c => c != 6).Chunk(2).Select(pair => pair[0]))
        {
            int left = right == 7 ? 5 : right - 1;
            foreach (int row in up ? Enumerable.Range(0, size).Reverse() : Enumerable.Range(0, size))
                foreach (int column in (int[])[right, left])
                    if (!IsPattern(row, column, size, version)) bits.Add(dark(row, column) ^ Mask(mask, row, column));
            up = !up;
        }
        var groups = Blocks[version - 1];
        int total = groups.Sum(g => g.Count * g.Total);
        Assert.Equal(version is >= 2 and <= 6 ? 7 : 0, bits.Count - total * 8); // the standard's remainder bits
        var codewords = Enumerable.Range(0, total).Select(i => (byte)bits.Skip(i * 8).Take(8).Aggregate(0, (v, b) => v << 1 | (b ? 1 : 0))).ToArray();

        var blocks = groups.SelectMany(g => Enumerable.Range(0, g.Count).Select(_ => (g.Data, Correction: g.Total - g.Data, Words: new List<byte>()))).ToArray();
        var next = new Queue<byte>(codewords);
        for (int i = 0; i < blocks.Max(b => b.Data); i++)
            foreach (var b in blocks) if (i < b.Data) b.Words.Add(next.Dequeue());
        for (int i = 0; i < blocks[0].Correction; i++)
            foreach (var b in blocks) b.Words.Add(next.Dequeue());
        foreach (var b in blocks) CheckSyndromes(b.Words, b.Correction);

        return ReadText([.. blocks.SelectMany(b => b.Words.Take(b.Data))], version);
    }

    static byte[] ReadText(byte[] data, int version)
    {
        int at = 0;
        int Take(int count)
        {
            int value = 0;
            for (int i = 0; i < count; i++, at++) value = value << 1 | (data[at / 8] >> (7 - at % 8) & 1);
            return value;
        }
        Assert.Equal(4, Take(4)); // bytes
        int length = Take(version < 10 ? 8 : 16);
        var text = new byte[length];
        for (int i = 0; i < length; i++) text[i] = (byte)Take(8);
        Assert.Equal(0, Take(4));
        for (int pad = 0; at < data.Length * 8; pad++) Assert.Equal(pad % 2 == 0 ? 0xEC : 0x11, Take(8));
        return text;
    }

    /// <summary>The finders with their light edge, the timing lines, the alignment patterns, the version, the dark module.</summary>
    static void CheckPatterns(Func<int, int, bool> dark, int size, int version)
    {
        string[] finder = ["#######.", "#.....#.", "#.###.#.", "#.###.#.", "#.###.#.", "#.....#.", "#######.", "........"];
        for (int r = 0; r < 8; r++)
            for (int c = 0; c < 8; c++)
            {
                bool expected = finder[r][c] == '#';
                Assert.Equal(expected, dark(r, c));
                Assert.Equal(expected, dark(r, size - 1 - c));
                Assert.Equal(expected, dark(size - 1 - r, c));
            }
        for (int i = 8; i < size - 8; i++)
        {
            Assert.Equal(i % 2 == 0, dark(6, i));
            Assert.Equal(i % 2 == 0, dark(i, 6));
        }
        string[] alignment = ["#####", "#...#", "#.#.#", "#...#", "#####"];
        foreach (var (row, column) in AlignmentCenters(size, version))
            for (int r = 0; r < 5; r++)
                for (int c = 0; c < 5; c++)
                    Assert.Equal(alignment[r][c] == '#', dark(row - 2 + r, column - 2 + c));
        if (version >= 7)
            for (int i = 0; i < 18; i++)
            {
                bool expected = VersionBits[version - 7][17 - i] == '1';
                Assert.Equal(expected, dark(i / 3, size - 11 + i % 3));
                Assert.Equal(expected, dark(size - 11 + i % 3, i / 3));
            }
        Assert.True(dark(size - 8, 8));
    }

    static IEnumerable<(int Row, int Column)> AlignmentCenters(int size, int version) =>
        from row in Alignment[version - 1]
        from column in Alignment[version - 1]
        where !(row < 9 && column < 9) && !(row < 9 && column > size - 9) && !(row > size - 9 && column < 9)
        select (row, column);

    static int ReadFormat(Func<int, int, bool> dark, int size)
    {
        // The highest bit first: along row 8 and up column 8 round the first finder; up from the bottom of column 8, then
        // along row 8 to the right edge.
        var first = new[] { 0, 1, 2, 3, 4, 5, 7, 8 }.Select(c => (Row: 8, Column: c)).Concat(new[] { 7, 5, 4, 3, 2, 1, 0 }.Select(r => (Row: r, Column: 8)));
        var second = Enumerable.Range(1, 7).Select(i => (Row: size - i, Column: 8)).Concat(Enumerable.Range(0, 8).Select(i => (Row: 8, Column: size - 8 + i)));
        string one = string.Concat(first.Select(m => dark(m.Row, m.Column) ? '1' : '0'));
        Assert.Equal(one, string.Concat(second.Select(m => dark(m.Row, m.Column) ? '1' : '0')));
        int open = Convert.ToInt32(one, 2) ^ 0b101010000010010;
        Assert.Equal(0, open >> 13); // level M
        Assert.Equal(0, Remainder(open, 0b10100110111));
        return open >> 10;
    }

    /// <summary>A binary polynomial's remainder, by long division.</summary>
    static int Remainder(int value, int divisor)
    {
        int Length(int v) => v == 0 ? 0 : (int)Math.Log2(v) + 1;
        while (Length(value) >= Length(divisor)) value ^= divisor << (Length(value) - Length(divisor));
        return value;
    }

    static bool IsPattern(int row, int column, int size, int version) =>
        row == 6 || column == 6
        || row <= 8 && (column <= 8 || column >= size - 8) || row >= size - 8 && column <= 8
        || version >= 7 && (row < 6 && column >= size - 11 || column < 6 && row >= size - 11)
        || AlignmentCenters(size, version).Any(a => Math.Abs(a.Row - row) <= 2 && Math.Abs(a.Column - column) <= 2);

    static bool Mask(int mask, int i, int j) => 0 == mask switch
    {
        0 => (i + j) % 2, 1 => i % 2, 2 => j % 3, 3 => (i + j) % 3, 4 => (i / 2 + j / 3) % 2,
        5 => i * j % 2 + i * j % 3, 6 => (i * j % 2 + i * j % 3) % 2, _ => (i * j % 3 + (i + j) % 2) % 2,
    };

    /// <summary>A block read without damage, as a polynomial, is zero at every power of 2 the generator is made of.</summary>
    static void CheckSyndromes(List<byte> words, int correction)
    {
        for (int power = 0; power < correction; power++)
        {
            int sum = 0;
            for (int i = 0; i < words.Count; i++)
                if (words[i] != 0) sum ^= Powers[(Logs[words[i]] + power * (words.Count - 1 - i)) % 255];
            Assert.Equal(0, sum);
        }
    }

    static readonly int[] Powers = new int[255], Logs = new int[256];

    static QrReader()
    {
        for (int i = 0, x = 1; i < 255; i++)
        {
            Powers[i] = x;
            Logs[x] = i;
            x *= 2;
            if (x > 255) x ^= 0b100011101;
        }
    }
}
