using System.IO;
using System.Text.RegularExpressions;
using Anything.Core;
using Xunit;

namespace Anything.Tests;

/// <summary>Setup runs from an empty folder of its own when libraries lie beside it.</summary>
public sealed class SetupLaunchTests
{
    [Theory]
    [InlineData(@"C:\Users\Jürgen\Downloads\RockPreview-Setup.exe", "", true, true)]
    [InlineData(@"C:\Downloads\RockPreview-Setup (1).exe", "", true, true)]
    [InlineData(@"C:\Setup files\RockPreview.exe", "", false, false)] // the folder's name says nothing
    [InlineData(@"D:\RockPreview.exe", "-install -quiet", true, true)]
    [InlineData(@"D:\RockPreview.exe", "/update", true, true)]
    [InlineData(@"D:\RockPreview.exe", "-uninstall", true, false)]    // goes by its folder
    [InlineData(@"D:\RockPreview-Setup.exe", "--Uninstall", true, false)]
    [InlineData(@"D:\RockPreview.exe", "-rshare D:\\install", false, false)]
    [InlineData("", "", false, false)]
    public void Setup_is_known_by_its_name_or_a_switch(string exe, string args, bool setup, bool canMove)
    {
        string[] list = args.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(setup, SetupLaunch.IsOne(list, exe));
        Assert.Equal(canMove, SetupLaunch.CanMove(list, exe));
    }

    [Theory]
    [InlineData("version.dll", true)]
    [InlineData("VERSION.DLL", true)]
    [InlineData("winspool.drv", true)]
    [InlineData("a.b.ocx", true)]
    [InlineData("RockPreview-Setup.exe", false)]
    [InlineData("dll", false)]
    [InlineData("version.dll.crdownload", false)]
    [InlineData("", false)]
    public void Only_libraries_send_it_elsewhere(string file, bool library) => Assert.Equal(library, SetupLaunch.IsLibrary(file));

    [Fact]
    public void It_is_the_first_thing_the_program_does()
    {
        // Anything before it that asks Windows through .NET loads the very files it is there to avoid.
        Assert.Matches(@"static int Main\(string\[\] args\)\s*\{\s*//[^\n]*\n\s*if \(!StorePackage\.IsInstalled && CleanFolder\.RunElsewhere\(args\) is int done\) return done;", Source("Program.cs"));
        Assert.Contains("<EventSourceSupport>false</EventSourceSupport>", Source("Anything.csproj"));
        string code = Source("CleanFolder.cs");
        foreach (string net in new[] { "Environment.", "File.", "Directory.", "Path.Get", "Process.Start", "Marshal.", "SetLastError" }) Assert.DoesNotContain(net, code);
    }

    [Fact]
    public void Old_copies_are_cleared_away_only_in_the_users_own_temporary_folder()
    {
        // With administrator rights, a link that lies there could lead anywhere.
        string code = Source("CleanFolder.cs");
        Assert.Single(Regex.Matches(code, @"RemoveOld\(parent\);"));
        Assert.Matches(@"if \(IsElevated\(\)\)\s*\{[^}]*\}\s*else\s*\{\s*parent = Text\(&TempFolder\);\s*RemoveOld\(parent\);\s*\}", code);
        Assert.Contains("(found.Attributes & (Folder | Link)) != Folder", code);
    }

    [Fact]
    public void A_thumbnail_store_on_a_drive_that_comes_back_keeps_the_limit_chosen_meanwhile()
    {
        Assert.Matches(@"return \(\) =>[\s\S]*return ThumbStore\.Open\(folder, new ThumbStoreOptions \{ CapBytes = ThumbStore\.CapBytesFor\(Settings\.ThumbnailStoreMegabytes\) \}\);\s*\};", Source("AnythingApp.Thumbs.cs"));
        // While it is away, thumbnails aren't put into Windows' own cache instead.
        Assert.Matches(@"void LetGoOfStore\(\)\s*\{[^}]*UseStore\(ThumbStore\.Disabled\);", Source("ThumbHost.cs"));
    }

    static string Source(string file)
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "Anything.sln"))) dir = Path.GetDirectoryName(dir);
        return File.ReadAllText(Path.Combine(dir!, "src", "Anything", file));
    }
}
