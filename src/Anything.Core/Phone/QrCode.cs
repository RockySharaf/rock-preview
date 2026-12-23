using System.Text;

namespace Anything.Core.Phone;

/// <summary>
/// A QR code for a short text such as a web address (ISO/IEC 18004): bytes as they are, error correction level M (a
/// reader copes with about 15% of it unreadable), versions 1 to 10, the mask the standard's penalty rules like best.
/// </summary>
public sealed class QrCode
{
    /// <summary>The most bytes the largest version here (10) holds.</summary>
    public const int MaxBytes = 213;

    /// <summary>The light margin a reader needs on every side, in modules.</summary>
    public const int QuietZone = 4;

    // Level M, by version (the first entry stands for no version): codewords in all, how many of each block are error
    // correction, and the number of blocks.
    static ReadOnlySpan<short> Codewords => [0, 26, 44, 70, 100, 134, 172, 196, 242, 292, 346];
    static ReadOnlySpan<byte> CorrectionPerBlock => [0, 10, 16, 26, 18, 24, 16, 18, 22, 22, 26];
    static ReadOnlySpan<byte> Blocks => [0, 1, 1, 1, 2, 2, 4, 4, 4, 5, 5];

    // The middle one of the alignment patterns' rows and columns (the others are at 6 and at the size less 7).
    static ReadOnlySpan<byte> MiddleAlignment => [0, 0, 0, 0, 0, 0, 0, 22, 24, 26, 28];

    readonly bool[,] _dark;     // by row, then column
    readonly bool[,] _reserved; // the patterns every symbol of this version has, and the format: no data, never masked

    QrCode(int version)
    {
        Version = version;
        Size = 17 + 4 * version;
        _dark = new bool[Size, Size];
        _reserved = new bool[Size, Size];
    }

    /// <summary>1 to 10: how large the symbol is.</summary>
    public int Version { get; }

    /// <summary>The mask over the data, 0 to 7.</summary>
    public int Mask { get; private set; }

    /// <summary>Modules (small squares) on a side, without the quiet zone.</summary>
    public int Size { get; }

    /// <summary>Whether a module is dark.</summary>
    public bool this[int row, int column] => _dark[row, column];

    /// <summary>The code for a text, as UTF-8. Throws when it is longer than <see cref="MaxBytes"/>.</summary>
    public static QrCode Encode(string text) => Encode(Encoding.UTF8.GetBytes(text));

    /// <summary>As above for bytes; a test may ask for one mask instead of the best.</summary>
    internal static QrCode Encode(ReadOnlySpan<byte> data, int? mask = null)
    {
        int version = 1;
        while (version <= 10 && data.Length > Capacity(version)) version++;
        if (version > 10) throw new ArgumentException($"A QR code here holds at most {MaxBytes} bytes.", nameof(data));
        var code = new QrCode(version);
        code.DrawPatterns();
        code.DrawCodewords(Interleave(DataCodewords(data, version), version));
        int best = mask ?? 0;
        if (mask is null)
        {
            int least = int.MaxValue;
            for (int m = 0; m < 8; m++)
            {
                code.DrawFormat(m);
                code.ApplyMask(m);
                int penalty = code.Penalty();
                code.ApplyMask(m); // the same again takes it off
                if (penalty < least) (least, best) = (penalty, m);
            }
        }
        code.DrawFormat(best);
        code.ApplyMask(best);
        code.Mask = best;
        return code;
    }

    /// <summary>How many bytes of text a version holds: its data codewords less the mode and the count.</summary>
    internal static int Capacity(int version) => DataLength(version) - (version < 10 ? 2 : 3);

    static int DataLength(int version) => Codewords[version] - CorrectionPerBlock[version] * Blocks[version];

    // ---- the codewords ------------------------------------------------------------------------------------

    /// <summary>The data codewords: byte mode, the count, the bytes, the terminator, then the standard's padding.</summary>
    internal static byte[] DataCodewords(ReadOnlySpan<byte> data, int version)
    {
        var result = new byte[DataLength(version)];
        int at = 0;
        void Put(int value, int bits)
        {
            for (int i = bits - 1; i >= 0; i--, at++)
                if ((value >> i & 1) != 0) result[at >> 3] |= (byte)(0x80 >> (at & 7));
        }
        Put(0b0100, 4);
        Put(data.Length, version < 10 ? 8 : 16);
        foreach (byte b in data) Put(b, 8);
        // The terminator (four zeros) and the zeros up to the next whole byte are there already. After the mode's four bits
        // and whole bytes, they always end the byte begun.
        for (int i = (at + 7) >> 3, pad = 0xEC; i < result.Length; i++, pad ^= 0xEC ^ 0x11) result[i] = (byte)pad;
        return result;
    }

    /// <summary>
    /// The data in its blocks with their error correction, in the order the symbol holds them: the first codeword of every
    /// block, the second of every block..., then the error correction the same way. Later blocks can be one longer.
    /// </summary>
    static byte[] Interleave(byte[] data, int version)
    {
        int count = Blocks[version], correction = CorrectionPerBlock[version];
        int shorter = data.Length / count, longer = data.Length % count;
        var blocks = new byte[count][];
        var checks = new byte[count][];
        for (int i = 0, from = 0; i < count; i++)
        {
            int length = shorter + (i >= count - longer ? 1 : 0);
            blocks[i] = data[from..(from + length)];
            checks[i] = ErrorCorrection(blocks[i], correction);
            from += length;
        }
        var result = new byte[Codewords[version]];
        int at = 0;
        for (int i = 0; i <= shorter; i++)
            foreach (var block in blocks)
                if (i < block.Length) result[at++] = block[i];
        for (int i = 0; i < correction; i++)
            foreach (var check in checks) result[at++] = check[i];
        return result;
    }

    /// <summary>A block's Reed-Solomon codewords: what is left of it divided by the generator polynomial over GF(256).</summary>
    internal static byte[] ErrorCorrection(ReadOnlySpan<byte> block, int count)
    {
        // The generator (x - 1)(x - 2)(x - 4)..., its highest power left out: it is always 1.
        var generator = new byte[count];
        generator[^1] = 1;
        byte root = 1;
        for (int i = 0; i < count; i++)
        {
            for (int j = 0; j < count; j++)
                generator[j] = (byte)(Times(generator[j], root) ^ (j + 1 < count ? generator[j + 1] : 0));
            root = Times(root, 2);
        }
        var rest = new byte[count];
        foreach (byte b in block)
        {
            byte factor = (byte)(b ^ rest[0]);
            rest.AsSpan(1).CopyTo(rest);
            rest[^1] = 0;
            for (int j = 0; j < count; j++) rest[j] ^= Times(generator[j], factor);
        }
        return rest;
    }

    /// <summary>Multiplication in GF(256) with the standard's polynomial, x^8 + x^4 + x^3 + x^2 + 1.</summary>
    static byte Times(byte x, byte y)
    {
        int product = 0;
        for (int i = 7; i >= 0; i--)
        {
            product = product << 1 ^ (product >> 7) * 0x11D;
            product ^= (y >> i & 1) * x;
        }
        return (byte)product;
    }

    // ---- the symbol ---------------------------------------------------------------------------------------

    void Reserve(int row, int column, bool dark)
    {
        _dark[row, column] = dark;
        _reserved[row, column] = true;
    }

    /// <summary>The finder, timing and alignment patterns, the version (from 7 on), and room for the format.</summary>
    void DrawPatterns()
    {
        for (int i = 0; i < Size; i++)
        {
            Reserve(6, i, i % 2 == 0);
            Reserve(i, 6, i % 2 == 0);
        }
        DrawFinder(3, 3);
        DrawFinder(3, Size - 4);
        DrawFinder(Size - 4, 3);
        int[] centers = Version == 1 ? [] : Version < 7 ? [6, Size - 7] : [6, MiddleAlignment[Version], Size - 7];
        foreach (int row in centers)
            foreach (int column in centers)
            {
                if (row == 6 && column == 6 || row == 6 && column == Size - 7 || row == Size - 7 && column == 6) continue; // a finder is there
                for (int r = -2; r <= 2; r++)
                    for (int c = -2; c <= 2; c++)
                        Reserve(row + r, column + c, Math.Max(Math.Abs(r), Math.Abs(c)) != 1);
            }
        DrawFormat(0); // reserves its place; the mask chosen writes it again
        if (Version < 7) return;
        int rest = Version;
        for (int i = 0; i < 12; i++) rest = rest << 1 ^ (rest >> 11) * 0x1F25;
        int bits = Version << 12 | rest;
        for (int i = 0; i < 18; i++)
        {
            bool dark = (bits >> i & 1) != 0;
            Reserve(i / 3, Size - 11 + i % 3, dark);
            Reserve(Size - 11 + i % 3, i / 3, dark);
        }
    }

    /// <summary>A finder pattern around its middle, with the light separator beside it.</summary>
    void DrawFinder(int row, int column)
    {
        for (int r = -4; r <= 4; r++)
            for (int c = -4; c <= 4; c++)
            {
                if (row + r < 0 || row + r >= Size || column + c < 0 || column + c >= Size) continue;
                int ring = Math.Max(Math.Abs(r), Math.Abs(c));
                Reserve(row + r, column + c, ring != 2 && ring != 4);
            }
    }

    /// <summary>The 15 format bits for level M and a mask, as the symbol holds them (BCH code and the standard's own mask).</summary>
    internal static int FormatBits(int mask)
    {
        int data = mask, rest = data; // level M is 00 in front of the mask
        for (int i = 0; i < 10; i++) rest = rest << 1 ^ (rest >> 9) * 0x537;
        return (data << 10 | rest) ^ 0x5412;
    }

    /// <summary>The format, twice: around the first finder, and beside the other two; and the module that is always dark.</summary>
    void DrawFormat(int mask)
    {
        int bits = FormatBits(mask);
        for (int i = 0; i < 15; i++)
        {
            bool dark = (bits >> i & 1) != 0;
            if (i < 8) Reserve(i < 6 ? i : i + 1, 8, dark);
            else Reserve(8, i == 8 ? 7 : 14 - i, dark);
            if (i < 8) Reserve(8, Size - 1 - i, dark);
            else Reserve(Size - 15 + i, 8, dark);
        }
        Reserve(Size - 8, 8, true);
    }

    /// <summary>The codewords' bits, in columns two wide from the right, up and down in turn, around what is reserved.</summary>
    void DrawCodewords(byte[] codewords)
    {
        int at = 0;
        bool up = true;
        for (int right = Size - 1; right > 0; right -= 2, up = !up)
        {
            if (right == 6) right--; // the timing pattern's column is stepped over
            for (int i = 0; i < Size; i++)
                for (int column = right; column > right - 2; column--)
                {
                    int row = up ? Size - 1 - i : i;
                    if (_reserved[row, column] || at >= codewords.Length * 8) continue; // the few bits left over stay light
                    _dark[row, column] = (codewords[at >> 3] >> (7 - (at & 7)) & 1) != 0;
                    at++;
                }
        }
    }

    void ApplyMask(int mask)
    {
        for (int row = 0; row < Size; row++)
            for (int column = 0; column < Size; column++)
                if (!_reserved[row, column] && Masked(mask, row, column)) _dark[row, column] ^= true;
    }

    static bool Masked(int mask, int row, int column) => mask switch
    {
        0 => (row + column) % 2 == 0,
        1 => row % 2 == 0,
        2 => column % 3 == 0,
        3 => (row + column) % 3 == 0,
        4 => (row / 2 + column / 3) % 2 == 0,
        5 => row * column % 2 + row * column % 3 == 0,
        6 => (row * column % 2 + row * column % 3) % 2 == 0,
        _ => ((row + column) % 2 + row * column % 3) % 2 == 0,
    };

    /// <summary>
    /// The standard's four marks against a symbol that is hard to read: long runs of one colour, 2 x 2 blocks of one
    /// colour, what looks like a finder pattern, and too much of one colour.
    /// </summary>
    int Penalty()
    {
        int penalty = 0, darkCount = 0;
        for (int line = 0; line < Size; line++)
        {
            penalty += LinePenalty(line, rows: true) + LinePenalty(line, rows: false);
            for (int i = 0; i < Size; i++)
            {
                bool dark = _dark[line, i];
                if (dark) darkCount++;
                if (line > 0 && i > 0 && dark == _dark[line - 1, i] && dark == _dark[line, i - 1] && dark == _dark[line - 1, i - 1]) penalty += 3;
            }
        }
        int modules = Size * Size;
        return penalty + Math.Abs(darkCount * 20 - modules * 10) / modules * 10; // 10 for each whole 5% away from half
    }

    int LinePenalty(int line, bool rows)
    {
        bool Dark(int i) => i >= 0 && i < Size && (rows ? _dark[line, i] : _dark[i, line]); // light outside, as the quiet zone is
        bool Light(int from, int to)
        {
            for (int i = from; i < to; i++) if (Dark(i)) return false;
            return true;
        }
        int penalty = 0;
        for (int i = 0, run = 0; i < Size; i++)
        {
            run = i > 0 && Dark(i) == Dark(i - 1) ? run + 1 : 1;
            if (run == 5) penalty += 3;
            else if (run > 5) penalty++;
        }
        // Dark, light, three dark, light, dark, with four light on one side at least.
        for (int i = 0; i + 7 <= Size; i++)
            if (Dark(i) && !Dark(i + 1) && Dark(i + 2) && Dark(i + 3) && Dark(i + 4) && !Dark(i + 5) && Dark(i + 6)
                && (Light(i - 4, i) || Light(i + 7, i + 11)))
                penalty += 40;
        return penalty;
    }
}
