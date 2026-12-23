using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Anything.Core.Phone;
using Microsoft.Win32.SafeHandles;

namespace Anything.Tests.Phone;

/// <summary>A folder sent as a .zip, read back with .NET's own reader.</summary>
public sealed class PhoneZipTests : IDisposable
{
    readonly string _folder = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "phone-zip-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose()
    {
        // A junction is taken away as itself first: what it leads to isn't ours to empty.
        foreach (string link in Directory.GetDirectories(_folder, "*", SearchOption.AllDirectories).Where(d => (File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0)) Directory.Delete(link);
        PhoneServerTests.DeleteFolder(_folder);
    }

    string Write(string name, byte[] bytes)
    {
        string path = Path.Combine(_folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    static async Task<(ZipArchive Zip, List<string> LeftOut)> ZipAsync(string folder, string name, long longFrom = 0xF000_0000)
    {
        var bytes = new MemoryStream();
        var zip = new PhoneZip(data => { bytes.Write(data.Span); return ValueTask.CompletedTask; }) { LongFrom = longFrom };
        await zip.WriteAsync(folder, name, CancellationToken.None);
        return (new ZipArchive(new MemoryStream(bytes.ToArray())), zip.LeftOut);
    }

    static byte[] Read(ZipArchive zip, string name)
    {
        using var from = zip.GetEntry(name)!.Open(); // it checks the CRC at the end
        var to = new MemoryStream();
        from.CopyTo(to);
        return to.ToArray();
    }

    [Theory]
    [InlineData(0xF000_0000)]
    [InlineData(100)] // as if everything were past 4 GB: the format's 64-bit fields
    public async Task EverythingInTheFolderIsInTheZip(long longFrom)
    {
        var random = new Random(1);
        byte[] big = new byte[700_001], exact = new byte[0xFFFF], small = "hello"u8.ToArray();
        random.NextBytes(big);
        random.NextBytes(exact);
        string dated = Write("small.txt", small);
        File.SetLastWriteTime(dated, new DateTime(2024, 2, 29, 13, 37, 42));
        File.SetLastWriteTime(Write("old.txt", small), new DateTime(1970, 1, 1, 12, 0, 0));
        Write("sub/big.bin", big);
        Write("sub/deeper/exact.bin", exact);
        Write("sub/empty.txt", []);
        Write("Köln 🏖/été.txt", small);
        Directory.CreateDirectory(Path.Combine(_folder, "nothing in it"));

        var (zip, leftOut) = await ZipAsync(_folder, "Photos", longFrom);
        using (zip)
        {
            Assert.Empty(leftOut);
            Assert.Equal(
                ["Photos/", "Photos/Köln 🏖/", "Photos/Köln 🏖/été.txt", "Photos/nothing in it/", "Photos/old.txt", "Photos/small.txt",
                    "Photos/sub/", "Photos/sub/big.bin", "Photos/sub/deeper/", "Photos/sub/deeper/exact.bin", "Photos/sub/empty.txt"],
                zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal));
            Assert.Equal(big, Read(zip, "Photos/sub/big.bin"));
            Assert.Equal(exact, Read(zip, "Photos/sub/deeper/exact.bin"));
            Assert.Equal(small, Read(zip, "Photos/Köln 🏖/été.txt"));
            Assert.Empty(Read(zip, "Photos/sub/empty.txt"));
            Assert.Equal(new DateTime(2024, 2, 29, 13, 37, 42), zip.GetEntry("Photos/small.txt")!.LastWriteTime.DateTime);
            Assert.Equal(1980, zip.GetEntry("Photos/old.txt")!.LastWriteTime.Year); // the format's first year
        }
    }

    [Fact]
    public async Task AFolderWithMoreThan65535FilesFits()
    {
        // Counted without making that many files: the list at the end is what has to change.
        var bytes = new MemoryStream();
        var zip = new PhoneZip(data => { bytes.Write(data.Span); return ValueTask.CompletedTask; });
        for (int i = 0; i < 70_000; i++) await zip.AddFolderAsync("f" + i, new DateTime(2026, 1, 1));
        await zip.EndAsync();
        using var read = new ZipArchive(bytes);
        Assert.Equal(70_000, read.Entries.Count);
        Assert.Equal("f69999/", read.Entries[^1].FullName);
    }

    [Fact]
    public async Task WhatCannotBeReadIsLeftOutAndLinksAreNotFollowed()
    {
        Write("a.txt", "a"u8.ToArray());
        string held = Write("held.txt", "h"u8.ToArray()), locked = Write("locked.txt", "l"u8.ToArray()), outside = Path.Combine(_folder, "outside");
        Write("outside/secret.txt", "s"u8.ToArray());
        Write("inside/b.txt", "b"u8.ToArray());
        bool link = Junction(Path.Combine(_folder, "inside", "way out"), outside);

        using var holding = new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None);
        using var locking = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        locking.Lock(0, 1); // opens, and then can't be read
        var (zip, leftOut) = await ZipAsync(Path.Combine(_folder, "inside"), "In");
        using (zip)
        {
            Assert.Equal(link ? ["In/way out"] : [], leftOut);
            Assert.Equal(["In/", "In/b.txt"], zip.Entries.Select(e => e.FullName));
        }
        (zip, leftOut) = await ZipAsync(_folder, "All");
        using (zip)
        {
            Assert.Equal((string[])["All/held.txt", "All/locked.txt", .. link ? ["All/inside/way out"] : Array.Empty<string>()], leftOut);
            Assert.Equal("a"u8.ToArray(), Read(zip, "All/a.txt"));
            Assert.Equal("s"u8.ToArray(), Read(zip, "All/outside/secret.txt")); // where it really is, it is part of the folder
        }
    }

    [Fact]
    public async Task AFileBeingWrittenGoesAsItWasWhenItsTurnCame()
    {
        string path = Write("log.txt", new byte[300_000]);
        using var writing = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new MemoryStream();
        var zip = new PhoneZip(data =>
        {
            bytes.Write(data.Span);
            writing.Write(new byte[100_000]); // it grows as fast as it is read
            writing.Flush();
            return ValueTask.CompletedTask;
        });
        await zip.WriteAsync(_folder, "Logs", CancellationToken.None);
        using var read = new ZipArchive(bytes);
        Assert.Equal(300_000, Read(read, "Logs/log.txt").Length);
    }

    [Fact]
    public async Task ADateThatCannotBeIsNoTrouble()
    {
        string file = Write("sub/odd.txt", "odd"u8.ToArray());
        SetDate(file, 0x7000_0000_0000_0000); // the year 27,000 or so: Windows takes it, .NET has no such date
        SetDate(Path.GetDirectoryName(file)!, 0x7000_0000_0000_0000);
        Assert.Throws<ArgumentOutOfRangeException>(() => File.GetLastWriteTime(file));
        var (zip, leftOut) = await ZipAsync(_folder, "All");
        using (zip)
        {
            Assert.Empty(leftOut);
            Assert.Equal("odd"u8.ToArray(), Read(zip, "All/sub/odd.txt"));
            Assert.Equal(1980, zip.GetEntry("All/sub/odd.txt")!.LastWriteTime.Year);
        }
    }

    internal static void SetDate(string path, long date)
    {
        using var handle = Anything.Core.Indexing.Native.CreateFile(path, 0x100 /* FILE_WRITE_ATTRIBUTES */, 7, 0, 3 /* OPEN_EXISTING */, 0x02000000 /* FILE_FLAG_BACKUP_SEMANTICS */, 0);
        Assert.True(SetFileTime(handle, 0, 0, ref date));
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetFileTime(SafeFileHandle file, nint created, nint accessed, ref long modified);

    /// <summary>A junction, which needs no rights; false where that isn't possible.</summary>
    static bool Junction(string link, string target)
    {
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode == 0;
    }
}
