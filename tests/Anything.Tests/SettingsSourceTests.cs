using System.Text.RegularExpressions;

namespace Anything.Tests;

/// <summary>
/// The settings file and the Settings window, which the tests can't make: read from the source. When one fails, the way
/// it is written changed.
/// </summary>
public sealed class SettingsSourceTests
{
    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Anything.sln"))) return dir.FullName;
        throw new DirectoryNotFoundException("The tests run outside the source tree: Anything.sln wasn't found above " + AppContext.BaseDirectory);
    }

    static string Source(params string[] path) => File.ReadAllText(Path.Combine([RepoRoot(), "src", "Anything", .. path]));

    /// <summary>A method's text, from its signature to the brace that closes it at the class's indentation.</summary>
    static string Method(string source, string signature)
    {
        int start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, "not found: " + signature);
        int end = source.IndexOf("\n    }", start, StringComparison.Ordinal);
        Assert.True(end > start, "no end for: " + signature);
        return source[start..end];
    }

    [Fact]
    public void Settings_that_could_not_be_read_are_never_saved_over()
    {
        // The defaults would take the place of everything in a file that was only busy for a moment.
        string settings = Source("Settings.cs"), load = Method(settings, "public static AppSettings Load(string path)"), save = Method(settings, "public void Save()");
        Assert.Contains("s.LoadProblem = file.Problem;", load);
        Assert.Matches(@"^public void Save\(\)\s*\{\s*if \(LoadProblem != null\) return;", save);
        // Read and written with care (SafeTextFile), and no other way.
        Assert.Contains("SafeTextFile.Read(path)", load);
        Assert.Contains("SafeTextFile.Write(FilePath, ", save);
        Assert.DoesNotMatch(@"\bFile\.", load + save);
    }

    [Fact]
    public void What_was_typed_last_is_kept_when_the_window_closes()
    {
        // The box that has the focus isn't left when the window closes.
        string closing = Method(Source("SettingsForm.cs"), "protected override void OnFormClosing(FormClosingEventArgs e)");
        Assert.Contains("PatternsChanged();", closing);
        Assert.Contains("EverydayChanged();", closing);
    }

    [Fact]
    public void The_mouse_wheel_scrolls_the_page_and_changes_no_choice()
    {
        // Windows' own list changes its choice when the page scrolls by under the pointer; ChoiceBox hands the wheel on.
        foreach (string file in Directory.EnumerateFiles(Path.Combine(RepoRoot(), "src", "Anything"), "SettingsForm*.cs"))
            Assert.DoesNotMatch(@"\bnew ComboBox\b|\bComboBox _\w+ = new\(", File.ReadAllText(file));
        Assert.Matches(@"m\.Msg == WM_MOUSEWHEEL && !DroppedDown", Source("SettingsForm.cs"));
    }

    [Fact]
    public void A_copy_that_never_updates_by_itself_is_not_offered_the_switch()
    {
        Assert.Matches(@"public bool UpdatesItself => [^;]*\bWhyNotByItself is null;", Source("AnythingApp.cs"));
        string card = Method(Source("SettingsForm.cs"), "void ShowAutoUpdate()");
        Assert.Contains("_app.WhyNotByItself", card);
        Assert.Contains("_autoUpdate.Enabled = whyNot is null", card);
        Assert.Contains("card.SetDescription(whyNot ?? ", card);
    }
}
