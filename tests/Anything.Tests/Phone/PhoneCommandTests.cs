using Anything.Core.Phone;

namespace Anything.Tests.Phone;

/// <summary>"-rshare &lt;files&gt;" on the command line: what File Explorer's Send to › RShare starts Rock Preview with.</summary>
public sealed class PhoneCommandTests
{
    static (bool Read, string[] Files, int Index) Read(int at, params string[] args)
    {
        int i = at;
        bool read = PhoneCommand.TryRead(args, ref i, out var files);
        return (read, [.. files], i);
    }

    [Fact]
    public void Everything_after_it_is_a_file_or_folder()
    {
        string[] files = [@"C:\a b\one.txt", @"\\server\share\two, three.txt", @"D:\folder"];
        var (read, got, at) = Read(1, ["--demo", "-rshare", .. files]);
        Assert.True(read);
        Assert.Equal(files, got);
        Assert.Equal(4, at); // the last argument it used
    }

    [Fact]
    public void Another_switch_ends_the_list()
    {
        // The copy started as administrator is given "-restarted" after everything else.
        var (read, got, at) = Read(0, "-rshare", @"C:\a.txt", "-restarted");
        Assert.True(read);
        Assert.Equal([@"C:\a.txt"], got);
        Assert.Equal(1, at);
    }

    [Theory]
    [InlineData("-rshare")]
    [InlineData("--RShare")]
    [InlineData("/rshare")]
    public void Alone_it_just_opens_the_window(string written)
    {
        var (read, got, at) = Read(0, written);
        Assert.True(read);
        Assert.Empty(got);
        Assert.Equal(0, at);
    }

    [Theory]
    [InlineData("rshare")]        // words to search for
    [InlineData("-rshared")]
    [InlineData("-share")]
    [InlineData("")]
    [InlineData("-")]
    public void Anything_else_is_left_alone(string other)
    {
        var (read, got, at) = Read(0, other, @"C:\a.txt");
        Assert.False(read);
        Assert.Empty(got);
        Assert.Equal(0, at);
    }

    [Fact]
    public void A_drive_keeps_its_backslash()
    {
        // "D:\" in quotes: the backslash escapes the quote, which then arrives with the argument.
        Assert.Equal([@"D:\"], Read(0, "-rshare", "D:\"").Files);
        Assert.Empty(Read(0, "-rshare", "").Files);
    }
}
