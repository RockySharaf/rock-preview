using System.Text;
using Anything.Core;

namespace Anything.Tests;

/// <summary>An exported list replaces the file it is saved over only once it is complete.</summary>
public sealed class WholeFileTests : IDisposable
{
    readonly string _folder = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "whole-file-" + Guid.NewGuid().ToString("N"))).FullName;
    string Target => Path.Combine(_folder, "list.csv");

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    static Action<Stream> Text(string text) => file => file.Write(Encoding.UTF8.GetBytes(text));

    /// <summary>Nothing but the exported file is ever left in the folder.</summary>
    string[] Left() => Directory.GetFiles(_folder).Select(f => Path.GetFileName(f)!).ToArray();

    [Fact]
    public void A_new_file_has_everything_that_was_written()
    {
        WholeFile.Write(Target, Text("one,two"));
        Assert.Equal("one,two", File.ReadAllText(Target));
        Assert.Equal(["list.csv"], Left());
    }

    [Fact]
    public void The_file_saved_over_stays_as_it_was_until_the_new_one_is_complete()
    {
        File.WriteAllText(Target, "the old list, longer than the new one");
        WholeFile.Write(Target, file =>
        {
            Text("new")(file);
            Assert.Equal("the old list, longer than the new one", File.ReadAllText(Target));
        });
        Assert.Equal("new", File.ReadAllText(Target));
        Assert.Equal(["list.csv"], Left());
    }

    [Fact]
    public void Failed_halfway_it_leaves_the_old_file_and_nothing_else()
    {
        File.WriteAllText(Target, "old");
        var full = Assert.Throws<IOException>(() => WholeFile.Write(Target, file => { Text("half")(file); throw new IOException("The disk is full."); }));
        Assert.Equal("The disk is full.", full.Message);
        Assert.Equal("old", File.ReadAllText(Target));
        Assert.Equal(["list.csv"], Left());
    }

    [Fact]
    public void Stopped_it_leaves_the_old_file_and_nothing_else()
    {
        File.WriteAllText(Target, "old");
        using var stop = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => WholeFile.Write(Target, file => { Text("all of it")(file); stop.Cancel(); }, stop.Token));
        Assert.Equal("old", File.ReadAllText(Target));
        Assert.Equal(["list.csv"], Left());
    }

    [Fact]
    public void Stopped_before_there_was_a_file_there_still_is_none()
    {
        Assert.Throws<OperationCanceledException>(() => WholeFile.Write(Target, _ => throw new OperationCanceledException()));
        Assert.Empty(Left());
    }

    [Fact]
    public void A_file_open_in_another_program_is_said_before_anything_is_written()
    {
        File.WriteAllText(Target, "old");
        using (new FileStream(Target, FileMode.Open, FileAccess.Read, FileShare.Read)) // as Excel holds a list it has open
        {
            var held = Assert.Throws<IOException>(() => WholeFile.Write(Target, _ => Assert.Fail("Written for nothing")));
            Assert.Contains("list.csv", held.Message);
        }
        Assert.Equal("old", File.ReadAllText(Target));
        Assert.Equal(["list.csv"], Left());
    }

    [Fact]
    public void A_read_only_file_is_said_before_anything_is_written()
    {
        File.WriteAllText(Target, "old");
        File.SetAttributes(Target, FileAttributes.ReadOnly);
        try { Assert.Throws<UnauthorizedAccessException>(() => WholeFile.Write(Target, _ => Assert.Fail("Written for nothing"))); }
        finally { File.SetAttributes(Target, FileAttributes.Normal); }
        Assert.Equal("old", File.ReadAllText(Target));
        Assert.Equal(["list.csv"], Left());
    }

    [Fact]
    public void The_longest_name_Windows_takes_can_be_written()
    {
        string longest = Path.Combine(_folder, new string('n', 251) + ".txt");
        WholeFile.Write(longest, Text("all"));
        Assert.Equal("all", File.ReadAllText(longest));
        Assert.Single(Left());
    }
}
