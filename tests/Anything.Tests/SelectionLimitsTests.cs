using System.Globalization;
using Anything.Core;

namespace Anything.Tests;

/// <summary>A command never works on part of a selection: it takes every selected file, or says why not and does nothing.</summary>
public sealed class SelectionLimitsTests
{
    [Fact]
    public void It_says_so_only_when_more_are_selected_than_the_command_takes()
    {
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        try
        {
            Assert.Null(SelectionLimits.TooMany(0, 2_000, "Print"));
            Assert.Null(SelectionLimits.TooMany(2_000, 2_000, "Print"));
            Assert.Equal("3,500 files are selected. Print works on up to 2,000 at once.", SelectionLimits.TooMany(3_500, 2_000, "Print"));
        }
        finally { CultureInfo.CurrentCulture = culture; }
    }

    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Anything.sln"))) return dir.FullName;
        throw new DirectoryNotFoundException("The tests run outside the source tree: Anything.sln wasn't found above " + AppContext.BaseDirectory);
    }

    /// <summary>The window's commands can't be tried here: read from the source, so one added later that takes the first files fails.</summary>
    [Fact]
    public void No_command_of_the_window_takes_just_the_first_of_the_selected_results()
    {
        var calls = new List<string>();
        foreach (string file in Directory.GetFiles(Path.Combine(RepoRoot(), "src", "Anything"), "MainForm*.cs"))
            foreach (string line in File.ReadAllLines(file))
                if (line.Contains(" SelectedPaths(") && !line.Contains("List<string> SelectedPaths(int max)")) calls.Add(line.Trim());
        Assert.NotEmpty(calls);
        Assert.All(calls, line => Assert.True(
            line.Contains(" SelectedPaths(1)")                          // one file is meant: the folder it is in
            || line.Contains(" SelectedPaths(max)")                     // SelectedPathsFor, once it has looked at how many there are
            || line.Contains(" SelectedPaths(SelectionLimits.Menu)"),   // the right-click menu, which looks at that first too
            "Takes only the first of the selected files, without a word: " + line));
    }
}
