using System.Text.RegularExpressions;

namespace Anything.Tests;

/// <summary>
/// What the Microsoft Store copy offers on its first starts, where it scans folders unless its helper is on and doesn't
/// start with Windows unless that is turned on: Start with Windows once, then the helper on 3 starts at most, never both
/// in one run, each answer kept. Read from the source, as its windows can't be made in the tests.
/// </summary>
public sealed class StoreFirstRunTests
{
    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Anything.sln"))) return dir.FullName;
        throw new DirectoryNotFoundException("The tests run outside the source tree: Anything.sln wasn't found above " + AppContext.BaseDirectory);
    }

    static string Source(string file) => File.ReadAllText(Path.Combine(RepoRoot(), "src", "Anything", file));

    /// <summary>A method's text, from its signature to the brace that closes it at the class's indentation.</summary>
    static string Method(string source, string signature)
    {
        int start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, "not found: " + signature);
        int end = source.IndexOf("\n    }", start, StringComparison.Ordinal);
        Assert.True(end > start, "no end for: " + signature);
        return source[start..end];
    }

    static IEnumerable<string> AppSources() =>
        Directory.EnumerateFiles(Path.Combine(RepoRoot(), "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar) && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar));

    // ---- back in the tray after a Store update ----

    [Fact]
    public void Only_the_Store_copy_registers_its_restart_and_only_after_an_update()
    {
        var callers = AppSources().Where(f => File.ReadAllText(f).Contains("RegisterApplicationRestart(", StringComparison.Ordinal))
            .Select(f => Path.GetFileName(f)!).ToArray();
        Assert.Equal(new[] { "StorePackage.cs" }, callers);
        string store = Source("StorePackage.cs");
        string register = Method(store, "public static void RegisterRestartAfterUpdate()");
        // In the tray (-startup), and never after a crash, a hang or a restart of the PC: the startup task starts it then,
        // and a second start would show a window.
        Assert.Contains(@"RegisterApplicationRestart(""-startup"", RESTART_NO_CRASH | RESTART_NO_HANG | RESTART_NO_REBOOT)", register);
        Assert.Contains("const uint RESTART_NO_CRASH = 1, RESTART_NO_HANG = 2, RESTART_NO_REBOOT = 8;", store);
        Assert.Single(Regex.Matches(store, @"RegisterApplicationRestart\(""").Cast<Match>());
    }

    [Fact]
    public void The_restart_is_registered_by_the_running_Store_copy_before_the_app_starts()
    {
        string program = Source("Program.cs");
        const string call = "if (StorePackage.IsInstalled && !cmd.Demo) StorePackage.RegisterRestartAfterUpdate();";
        Assert.Single(Regex.Matches(program, Regex.Escape("RegisterRestartAfterUpdate(")).Cast<Match>());
        int owned = program.IndexOf("if (!owned)", StringComparison.Ordinal);
        int exit = program.IndexOf("if (cmd.Exit) return 0;", StringComparison.Ordinal);
        int at = program.IndexOf(call, StringComparison.Ordinal);
        int create = program.IndexOf("AnythingApp.Create(cmd)", StringComparison.Ordinal);
        // Only the copy that owns the mutex (a second start forwards and ends), not one that exits at once.
        Assert.True(owned > 0 && exit > owned && at > exit && create > at, "the restart isn't registered between the mutex and the app's start");
    }

    // ---- Start with Windows, offered once ----

    [Fact]
    public void Its_answers_are_kept_in_the_settings()
    {
        string settings = Source("Settings.cs");
        Assert.Contains(@"s.StoreStartupOffered = Bool(""store_startup_offered"", false);", settings);
        Assert.Contains(@"B(""store_startup_offered"", StoreStartupOffered);", settings);
        Assert.Contains(@"s.StoreIndexingBarRuns = Math.Max(0, Int(""store_indexing_bar_runs"", 0));", settings);
        Assert.Contains(@"W(""store_indexing_bar_runs"", StoreIndexingBarRuns);", settings);
    }

    [Fact]
    public void Start_with_Windows_is_offered_by_the_first_window_of_a_Store_run_once_ever()
    {
        string take = Method(Source("AnythingApp.cs"), "public bool TakeStartupOffer()");
        Assert.Contains("if (_startupOfferLooked) return false;", take);
        Assert.Contains("StartupOfferedThisRun = StorePackage.IsInstalled && !IsDemo && !Settings.StartWithWindows && !Settings.StoreStartupOffered;", take);
        // Kept as made as soon as it shows, answered or not: left unanswered, it would come back at every start, and the
        // bar offering instant indexing (never in a run that offered this) would never show.
        Assert.Matches(new Regex(@"if \(StartupOfferedThisRun\)\s*\{\s*Settings\.StoreStartupOffered = true;\s*Settings\.Save\(\);\s*\}"), take);
        Assert.DoesNotContain("StoreStartupOffered = true", Method(Source("MainForm.Hints.cs"), "void BuildStartupBar()"));
        // Turn on goes through the startup task.
        string answer = Method(Source("AnythingApp.cs"), "public bool AnswerStartupOffer(bool turnOn)");
        Assert.Contains("Settings.ApplyStartWithWindows();", answer);
        Assert.Contains("Settings.Save();", answer);
        // Each window asks as it loads, before its first look at the instant-indexing bar.
        string load = Method(Source("MainForm.cs"), "protected override void OnLoad(EventArgs e)");
        int offer = load.IndexOf("ShowStartupOfferOnce();", StringComparison.Ordinal);
        int bars = load.IndexOf("ApplyUiSettings();", StringComparison.Ordinal);
        Assert.True(offer > 0 && bars > offer, "the offer is looked at after the instant-indexing bar");
        string hints = Source("MainForm.Hints.cs");
        Assert.Contains("if (!_app.TakeStartupOffer()) return;", Method(hints, "void ShowStartupOfferOnce()"));
        // Windows refusing (turned off in Task Manager) is said, not passed over.
        Assert.Contains("Windows has Rock Preview turned off in Task Manager › Startup apps. Turn it on there.", hints);
        Assert.Contains("_app.AnswerStartupOffer(turnOn: true)", hints);
        Assert.Contains("_app.AnswerStartupOffer(turnOn: false)", hints);
    }

    // ---- the bar offering instant indexing ----

    [Fact]
    public void The_instant_indexing_bar_shows_on_three_starts_at_most_and_not_beside_the_startup_offer()
    {
        string bar = Method(Source("MainForm.cs"), "void UpdateInfoBar()");
        Assert.Contains("!_app.StoreIndexingBarSnoozed", bar);
        Assert.Contains("!_app.StartupOfferedThisRun", bar);
        Assert.Contains("_app.StoreIndexingBarDue", bar);
        Assert.Contains("_app.StoreIndexingBarShown();", bar);
        string helper = Source("AnythingApp.IndexHelper.cs");
        Assert.Contains("public const int StoreIndexingBarStarts = 3;", helper);
        Assert.Contains("public bool StoreIndexingBarDue => _storeIndexingBarCounted || Settings.StoreIndexingBarRuns < StoreIndexingBarStarts;", helper);
        // Counted once per start, as it first shows.
        string shown = Method(helper, "public void StoreIndexingBarShown()");
        Assert.Contains("if (_storeIndexingBarCounted) return;", shown);
        Assert.Contains("Settings.StoreIndexingBarRuns++;", shown);
    }

    [Fact]
    public void The_Store_bar_can_wait_for_another_start_or_be_declined_for_good()
    {
        string build = Method(Source("MainForm.cs"), "void BuildInfoBar()");
        // Not now: this run only, every window. Don't ask again: today's Dismiss, kept.
        Assert.Contains(@"new LinkLabel { AutoSize = true, Text = ""Not now""", build);
        Assert.Contains("_app.StoreIndexingBarSnoozed = true;", build);
        Assert.Contains(@"Text = store ? ""Don't ask again"" : ""Dismiss""", build);
        Assert.Contains("_app.Settings.StoreIndexingBarDismissed = true;", build);
        // Only the Store copy has the extra link: the GitHub copy's bar is as it was.
        Assert.Matches(new Regex(@"if \(store\)\s*\{[^}]*""Not now"""), build);
    }

    [Fact]
    public void The_Store_texts_no_longer_say_scanning_is_slower_only_the_first_time()
    {
        // The first index is what's slower, and reading a drive without a change journal again at each start: not new files.
        foreach (string file in new[] { "SettingsForm.cs", "MainForm.cs" })
        {
            string text = Source(file);
            Assert.DoesNotContain("slower the first time", text);
            Assert.DoesNotContain("takes longer the first time", text);
        }
        string card = Method(Source("SettingsForm.cs"), "(string Status, Control? Button) StoreInstantIndexing(");
        Assert.Contains("New, changed and deleted files still show up at once", card);
        // The other drives only catch up on what changed: said wherever it is so, on the card and in the bar.
        int again = card.IndexOf("string starts = index.ReadsDrivesAgain", StringComparison.Ordinal);
        int read = card.IndexOf("? \", and each time Rock Preview starts it reads your drives again to catch up", StringComparison.Ordinal);
        int caughtUp = card.IndexOf(": \". After that, each start usually only catches up on what changed.", StringComparison.Ordinal);
        Assert.True(again > 0 && read > again && caughtUp > read, "the card doesn't say which drives are read again");
        Assert.Contains("store ? _app.IndexManager.ReadsDrivesAgain && _app.OffersIndexHelper", Method(Source("MainForm.cs"), "void UpdateInfoBar()"));
        string readme = File.ReadAllText(Path.Combine(RepoRoot(), "README.md"));
        Assert.DoesNotContain("slower the first time", readme);
        Assert.DoesNotContain("keeps up as files change", readme);
        Assert.DoesNotContain("reads the drives again to catch up", readme);
        Assert.Contains("When the Store updates it, Rock Preview asks Windows to start it again in the tray.", readme);
    }
}
