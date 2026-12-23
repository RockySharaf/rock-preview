using System.Diagnostics;
using System.IO;
using Anything.Core;
using Xunit;

namespace Anything.Tests;

/// <summary>What deletes the program's own file after an uninstall, run for real on a folder of its own.</summary>
public sealed class DeleteHelperTests : IDisposable
{
    readonly string _dir = Directory.CreateTempSubdirectory("RockPreviewTests-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Theory]
    [InlineData("Rock Preview")]
    [InlineData("100%TEMP% & more")]
    [InlineData("%i, ^that's (it) !PATH! ä")]
    public void The_program_its_old_copy_and_the_empty_folder_go(string name)
    {
        string folder = Directory.CreateDirectory(Path.Combine(_dir, name)).FullName;
        string exe = Path.Combine(folder, "RockPreview.exe");
        File.WriteAllText(exe, "");
        File.WriteAllText(exe + ".old1", "");
        Assert.True(Run(exe, folder) < 20_000);
        Assert.False(Directory.Exists(folder));
        Assert.True(Directory.Exists(_dir));
    }

    [Fact]
    public void It_waits_for_the_program_to_end_and_leaves_other_files_alone()
    {
        string exe = Path.Combine(_dir, "RockPreview.exe"), other = Path.Combine(_dir, "mine.txt");
        File.WriteAllText(other, "");
        using (var running = new FileStream(exe, FileMode.Create, FileAccess.Write, FileShare.Read))
        {
            using var p = Process.Start(DeleteHelper.For(exe, _dir))!;
            Assert.False(p.WaitForExit(2500));
            running.Dispose();
            Assert.True(p.WaitForExit(15_000));
        }
        Assert.False(File.Exists(exe));
        Assert.True(File.Exists(other));
    }

    static long Run(string exe, string folder)
    {
        var clock = Stopwatch.StartNew();
        using var p = Process.Start(DeleteHelper.For(exe, folder))!;
        Assert.True(p.WaitForExit(40_000));
        return clock.ElapsedMilliseconds;
    }
}
