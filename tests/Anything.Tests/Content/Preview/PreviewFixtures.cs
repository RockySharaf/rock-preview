using System.Buffers.Binary;
using System.Drawing.Imaging;
using System.IO.Compression;
using System.Text;
using Anything.Core;
using Anything.Preview.Interop;
using Anything.Tests.Content.Readers;

namespace Anything.Tests.Content.Preview;

/// <summary>Small files made by hand for the preview's readers: valid ones, and ones whose sizes don't match what they hold.</summary>
internal static class PreviewFixtures
{
    /// <summary>What <paramref name="f"/> returns; the managed memory it asked for stays under <paramref name="maxBytes"/>.</summary>
    public static T Frugal<T>(Func<T> f, long maxBytes = 4 << 20)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        T r = f();
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, maxBytes);
        return r;
    }

    /// <summary>What <paramref name="f"/> returns, within seconds: these files once kept a reader busy for ever.</summary>
    public static T Soon<T>(Func<T> f)
    {
        var t = Task.Run(f);
        Assert.True(t.Wait(TimeSpan.FromSeconds(20)), "still busy after 20 seconds");
        return t.Result;
    }

    /// <summary>Runs a test of the pane or one of its views on a thread windows can live on. Nothing is shown on the screen.</summary>
    public static void OnWindowThread(Action test)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                // As in the app's message loop: what a view awaits comes back to this thread (DoEvents would undo that).
                System.Windows.Forms.WindowsFormsSynchronizationContext.AutoInstall = false;
                SynchronizationContext.SetSynchronizationContext(new System.Windows.Forms.WindowsFormsSynchronizationContext());
                test();
            }
            catch (Exception e) { failure = e; }
            // Whatever is cut between a previewer and this thread's windows ends with them. A later thread may get the same number.
            uint its = InputTie.GetCurrentThreadId();
            lock (InputTie.Untied)
                foreach (var tie in InputTie.Untied.Keys.Where(tie => tie.With == its).ToList()) InputTie.Untied.Remove(tie);
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "still busy after 60 seconds");
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
    }

    /// <summary>Has a file loaded for a user who comes to it with the mouse, as it were: before that, its program is tied to nothing.</summary>
    public static Task<bool> Loads(this PreviewHandlerHost host, string path, Guid previewer, bool outOfProcess = true, int patienceMs = 20_000)
    {
        var loads = host.LoadAsync(path, previewer, outOfProcess, patienceMs);
        host.Touch();
        return loads;
    }

    private static readonly System.Reflection.FieldInfo s_tie =
        typeof(PreviewHandlerHost).GetField("_tie", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

    public static InputTie? Tie(this PreviewHandlerHost host) => (InputTie?)s_tie.GetValue(host);

    /// <summary>
    /// Has a file loaded like that and does what the window does meanwhile; whether it shows. (A program that doesn't answer at
    /// once then is tied a little later, and on a slow computer that happens to any.)
    /// </summary>
    public static bool Load(this PreviewHandlerHost host, string path, Guid previewer, bool outOfProcess = false, int patienceMs = PreviewHandlerRules.PatienceMs)
    {
        var loads = host.Loads(path, previewer, outOfProcess, patienceMs);
        for (; !loads.IsCompleted; Thread.Sleep(1)) System.Windows.Forms.Application.DoEvents();
        bool Waits() => host.Hang.SettleMs == 0 && host.Tie() is { Suspicious: true };
        for (long end = Environment.TickCount64 + 1000; Waits() && Environment.TickCount64 < end; Thread.Sleep(1)) System.Windows.Forms.Application.DoEvents();
        return loads.GetAwaiter().GetResult();
    }

    /// <summary>A zip whose parts are written straight into it (one of many megabytes takes no memory here).</summary>
    public static byte[] Zip(params (string Name, Action<StreamWriter> Write)[] parts)
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, write) in parts)
            {
                using var w = new StreamWriter(zip.CreateEntry(name, CompressionLevel.Fastest).Open());
                write(w);
            }
        return ms.ToArray();
    }

    public static byte[] Be32(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); return b; }
    static byte[] Be16(int v) => [(byte)(v >> 8), (byte)v];
    static byte[] Le16(int v) => [(byte)v, (byte)(v >> 8)];
    static byte[] Le32(int v) => [.. Le16(v), .. Le16(v >> 16)];

    public static byte[] Zlib(byte[] data)
    {
        var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true)) z.Write(data);
        return ms.ToArray();
    }

    /// <summary>An 8-bit grey PNG that says it is <paramref name="w"/> x <paramref name="h"/>, whatever pixels it holds.</summary>
    public static byte[] Png(int w, int h, byte[]? pixels = null)
    {
        static byte[] Chunk(string type, byte[] data)
        {
            byte[] body = [.. Encoding.ASCII.GetBytes(type), .. data];
            return [.. Be32((uint)data.Length), .. body, .. Be32(PictureFixtures.Crc32(body))];
        }
        return [0x89, .. "PNG\r\n"u8, 0x1A, 0x0A,
            .. Chunk("IHDR", [.. Be32((uint)w), .. Be32((uint)h), 8, 0, 0, 0, 0]),
            .. Chunk("IDAT", Zlib(pixels ?? new byte[64])),
            .. Chunk("IEND", [])];
    }

    /// <summary>The start of a JPEG up to its (empty) scan: one grey component, <paramref name="sof"/> 0xC0 = baseline, 0xC2 = progressive.</summary>
    public static byte[] JpegHeader(int w, int h, byte sof)
    {
        byte[] quant = [0xFF, 0xDB, .. Be16(67), 0, .. Enumerable.Repeat((byte)16, 64)];
        byte[] frame = [0xFF, sof, .. Be16(11), 8, .. Be16(h), .. Be16(w), 1, 1, 0x11, 0];
        // One code of one bit for the DC and the AC table.
        byte[] huff = [0xFF, 0xC4, .. Be16(38), 0x00, 1, .. new byte[15], 0, 0x10, 1, .. new byte[15], 0];
        byte[] scan = [0xFF, 0xDA, .. Be16(8), 1, 1, 0x00, 0, sof == 0xC2 ? (byte)0 : (byte)63, 0, 0, 0];
        return [0xFF, 0xD8, 0xFF, 0xE0, .. Be16(16), .. "JFIF\0"u8, 1, 1, 0, 0, 1, 0, 1, 0, 0, .. quant, .. frame, .. huff, .. scan, 0xFF, 0xD9];
    }

    /// <summary>A GIF of <paramref name="frames"/> frames of one pixel on a canvas of the size given.</summary>
    public static byte[] Gif(int w, int h, int frames)
    {
        var b = new List<byte>([.. "GIF89a"u8, .. Le16(w), .. Le16(h), 0x80, 0, 0, 0, 0, 0, 255, 255, 255]);
        for (int i = 0; i < frames; i++)
            b.AddRange([0x21, 0xF9, 4, 4, 5, 0, 0, 0, 0x2C, 0, 0, 0, 0, 1, 0, 1, 0, 0, 2, 2, 0x44, 1, 0]);
        b.Add(0x3B);
        return b.ToArray();
    }

    /// <summary>A TIFF of grey pages of one pixel; in a circle, the last one names the first as the next.</summary>
    public static byte[] Tiff(int pages, bool circle)
    {
        const int Page = 2 + 9 * 12 + 4;
        var b = new List<byte>([.. "II*\0"u8, .. Le32(8)]);
        for (int i = 0; i < pages; i++)
        {
            (int Tag, int Value)[] tags = [(256, 1), (257, 1), (258, 8), (259, 1), (262, 1), (273, 8 + pages * Page), (277, 1), (278, 1), (279, 1)];
            b.AddRange(Le16(tags.Length));
            foreach (var (tag, value) in tags) b.AddRange([.. Le16(tag), .. Le16(4), .. Le32(1), .. Le32(value)]);
            b.AddRange(Le32(i < pages - 1 ? 8 + (i + 1) * Page : circle ? 8 : 0));
        }
        b.Add(128);
        return b.ToArray();
    }

    /// <summary>An uncompressed (type 2) or run-length (type 10) TGA header and the pixel bytes given.</summary>
    public static byte[] Tga(int type, int w, int h, int bits, byte[] pixels) =>
        [0, 0, (byte)type, 0, 0, 0, 0, 0, 0, 0, 0, 0, .. Le16(w), .. Le16(h), (byte)bits, 0x20, .. pixels];

    public static byte[] Jpeg(int w, int h, System.Drawing.Color color)
    {
        using var bmp = new System.Drawing.Bitmap(w, h, PixelFormat.Format24bppRgb);
        using (var g = System.Drawing.Graphics.FromImage(bmp)) g.Clear(color);
        var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Jpeg);
        return ms.ToArray();
    }

    /// <summary>
    /// An RGB Photoshop file of 8 bits with a saved thumbnail (or without), then the picture data exactly as given:
    /// <paramref name="compression"/> 0 = plain, 1 = the row lengths and the packed rows.
    /// </summary>
    public static byte[] Psd(int w, int h, byte[]? thumbnail, int compression, byte[] data)
    {
        byte[] resources = [];
        if (thumbnail != null)
        {
            byte[] value = [.. Be32(1), .. new byte[24], .. thumbnail];
            resources = [.. "8BIM"u8, .. Be16(1036), 0, 0, .. Be32((uint)value.Length), .. value, .. new byte[value.Length & 1]];
        }
        return [.. "8BPS"u8, .. Be16(1), .. new byte[6], .. Be16(3), .. Be32((uint)h), .. Be32((uint)w), .. Be16(8), .. Be16(3),
            .. Be32(0), .. Be32((uint)resources.Length), .. resources, .. Be32(0), .. Be16(compression), .. data];
    }

    /// <summary>A WOFF font whose tables all point at the same packed bytes and say they unpack to <paramref name="unpacked"/>.</summary>
    public static byte[] Woff(int tables, uint unpacked, byte[] packed)
    {
        int at = 44 + tables * 20;
        var b = new List<byte>([.. "wOFF"u8, .. Be32(0x00010000), .. Be32((uint)(at + packed.Length)), .. Be16(tables), .. new byte[30]]);
        for (int i = 0; i < tables; i++)
            b.AddRange([.. Encoding.ASCII.GetBytes($"t{i:000}"), .. Be32((uint)at), .. Be32((uint)packed.Length), .. Be32(unpacked), .. Be32(0)]);
        b.AddRange(packed);
        return b.ToArray();
    }
}
