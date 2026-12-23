using Anything.Core;

namespace Anything.Tests;

public class FileCommandsTests
{
    static bool OpensProgram(string? verb, params string[] files) => FileCommands.OpensProgram([.. files.Select(f => @"C:\Files\" + f)], verb);

    /// <summary>Types and commands every Windows has.</summary>
    [Theory]
    [InlineData("a.bat", "open")]
    [InlineData("a.bat", "edit")]
    [InlineData("a.bat", "Print")]
    [InlineData("a.exe", "open")]
    [InlineData("a.vbs", "open2")]
    [InlineData("a.reg", "edit")]
    [InlineData("a.ps1", "Windows.PowerShell.Run")]
    [InlineData("a.lnk", "open")] // a shortcut to a program: Windows doesn't keep this one with the type
    [InlineData("a.unknown type", "Open")]
    public void ACommandWithAProgramOpensIt(string file, string verb) => Assert.True(OpensProgram(verb, file));

    [Theory]
    [InlineData("a.bat", "runas")] // the user asked for administrator
    [InlineData("a.exe", "RunAs")]
    [InlineData("a.lnk", "runas")]
    [InlineData("a.exe", "runasuser")]
    [InlineData("a.bat", "copy")]
    [InlineData("a.bat", "cut")]
    [InlineData("a.bat", "delete")]
    [InlineData("a.bat", "rename")]
    [InlineData("a.bat", "link")]
    [InlineData("a.bat", "copyaspath")]
    [InlineData("a.bat", "properties")]
    [InlineData("a.zip", "extract")]
    [InlineData("a.bat", "Windows.ModernShare")]
    [InlineData("a.bat", "no such command")]
    [InlineData("a.bat", "")]
    [InlineData("a.bat", null)]
    [InlineData("no extension", "delete")]
    [InlineData("a.", "delete")]
    public void TheShellsOwnWorkDoesNot(string file, string? verb) => Assert.False(OpensProgram(verb, file));

    [Fact]
    public void AFolderOpensHereButAFileBesideItDoesNot()
    {
        string folder = Path.GetFullPath(".");
        Assert.False(FileCommands.OpensProgram([folder], "open"));
        Assert.True(FileCommands.OpensProgram([folder, @"C:\Files\a.bat"], "open"));
        Assert.False(FileCommands.OpensProgram([folder, @"C:\Files\a.bat"], "delete"));
        Assert.False(FileCommands.OpensProgram([], "open"));
    }

    /// <summary>What Windows' own menu did with each letter, item for item.</summary>
    [Theory]
    [InlineData('o', 0)]
    [InlineData('O', 0)]
    [InlineData('i', 1)]  // the first mark counts
    [InlineData('u', -1)]
    [InlineData('p', 2)]  // no mark: its first letter
    [InlineData('r', 3)]
    [InlineData('d', -1)]
    [InlineData('e', 5)]  // a mark goes before a first letter
    [InlineData('z', -1)]
    [InlineData('n', -1)] // two: the letter moves between them
    [InlineData('q', -1)]
    [InlineData('l', 9)]
    [InlineData('c', -1)]
    public void ALetterChoosesTheItemWindowsWould(char typed, int item)
        => Assert.Equal(item, FileCommands.ByAccessKey(["&Open", "Open w&ith C&ursor", "Print", "R&&D", "Edit in Notepad", "&Exit", "Zebra &", "S&nd\tCtrl+N", "&Nice", "Quick && &Lazy", ""], typed));
}
