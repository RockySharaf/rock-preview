namespace Anything.Tests.Phone;

/// <summary>
/// What of the RShare button, its place in the menus and its window can't be tried here, as windows can't be made in the tests: read from the
/// source. When one fails, the way it is written changed.
/// </summary>
public sealed class PhoneWindowSourceTests
{
    static string Source(string file)
    {
        var repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(repo.FullName, "Anything.sln"))) repo = repo.Parent!;
        return File.ReadAllText(Path.Combine(repo.FullName, "src", "Anything", file));
    }

    [Fact]
    public void RShareIsAtTheRightEndOfTheBarAndInTheFileMenu()
    {
        string bar = Source("MainForm.Browse.cs");
        Assert.Contains("_cmdRShare.Alignment = ToolStripItemAlignment.Right;", bar);
        Assert.Contains("_cmdPreview, _cmdRShare]);", bar);
        // At any width: in a window half a screen wide it was only in the "…" menu, where nobody looks for it.
        Assert.Contains("_commands.AlwaysShown = _cmdRShare;", bar);
        Assert.Contains("value.Overflow = ToolStripItemOverflow.Never;", Source("ExplorerTheme.cs"));
        Assert.Contains("Item(\"RS&hare...\", OpenRShare)", Source("MainForm.Commands.cs"));
    }

    [Fact]
    public void RShareIsInTheRightClickMenuOfOneOrSeveralFiles()
    {
        string results = Source("MainForm.Commands.cs"); // Windows' menu with our items on top, and the plain one where that can't show
        Assert.Contains("if (paths.Any(PhoneServer.CanOffer)) extras.Insert(1, new(\"RShare\", OpenRShare));", results);
        Assert.Contains("Item(\"RShare\", OpenRShare),", results);
        // The folder view's, whatever number of items is selected.
        string view = Source(Path.Combine("Explorer", "ExplorerHost.MenuItems.cs"));
        Assert.Contains("const string RShareName = \"RShare\";", view);
        Assert.Contains("if (host.GetSelectedPaths(1) is [var first] && PhoneServer.CanOffer(first)) AddItem(menu, under, RShareName, host.RaiseRShare);", view);
        // Once: the entry the Store's copy adds to Windows' own menu is taken out first.
        Assert.Contains("open = RemoveStoreRShare(menu, open);", view);
        Assert.Contains("Explorer.RShareChosen += () => Window?.OpenRShare();", Source("MainForm.Tabs.cs"));
    }

    [Fact]
    public void WhatTheBarHasNoRoomForIsUnderAButtonThatShows()
    {
        // WinForms' plain renderer draws nothing there: in a narrow window those buttons couldn't be found.
        string theme = Source("ExplorerTheme.cs");
        Assert.Matches(@"override void OnRenderOverflowButtonBackground\([^)]*\)\s*\{[^{}]*(\{[^{}]*\}[^{}]*)*DrawGlyph\([^}]*GMore", theme);
        // ...and it opens a menu of names, not WinForms' box of buttons, half empty and with icons nobody can read.
        Assert.Matches(@"OverflowButton\.DropDown\.Opening \+= [^;]*\{\s*e\.Cancel = true;[^}]*BeginInvoke\(ShowMore\)", theme);
        // Its rows borrow the buttons' own menus: they are given back, as a menu item disposes of the menu it has.
        Assert.Contains("foreach (var row in lent) row.DropDown = null!;", theme);
    }

    [Fact]
    public void AnAdministratorsRockPreviewNeverOpensIt()
    {
        // One way in for the button, the menus and File Explorer's Send to.
        string bar = Source("MainForm.Browse.cs");
        Assert.Matches(@"void OpenRShare\(string\? folder, IReadOnlyList<string> files\)\s*\{\s*if \(Program\.IsElevated\(\)\)[^{]*\{[^}]*return;\s*\}", bar);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(bar, @"PhoneTransferForm\.Open\("));
    }

    [Fact]
    public void FileExplorersSendToOpensItWithItsFiles()
    {
        string app = Source("AnythingApp.cs"), command = Source("CommandLine.cs");
        Assert.Contains("PhoneCommand.TryRead(args, ref i, out var share)", command);
        Assert.Contains("l.AddRange(RShare);", command); // on to the copy that runs
        Assert.Contains("if (cmd.RShare is not null) w.OpenRShare(cmd.RShare);", app);
        Assert.Matches(@"StartsInTray\(CommandLine cmd\) =>[^;]*cmd\.RShare is null", app);
        Assert.Contains("Shortcuts.Create(Shortcut, exe, PhoneCommand.Switch, ", Source("SendToMenu.cs"));
    }

    [Fact]
    public void ItIsPutInTheSendToMenuOnceAndByAnInstalledCopyOnly()
    {
        // Taken out by the user it stays out, and what the Store's copy writes there Windows' menus don't see.
        string app = Source("AnythingApp.cs"), settings = Source("Settings.cs");
        Assert.Contains("if (StorePackage.IsInstalled || InstalledCopy is null || Program.IsElevated() || Settings.LoadProblem is not null", app);
        Assert.Contains("if (made ? OurTarget() is { } target && !File.Exists(target) : !File.Exists(Shortcut)) Set(true, exe);", Source("SendToMenu.cs"));
        Assert.Contains("s.SendToMade = Bool(\"send_to_made\", false);", settings);
        Assert.Contains("B(\"send_to_made\", SendToMade);", settings);
    }

    [Fact]
    public void RemovingRockPreviewTakesItOutOfTheSendToMenu()
    {
        string setup = Source("Setup.cs");
        // An uninstall, and a portable copy's Remove from this PC, which keeps its program and other shortcuts.
        Assert.Matches(@"var shortcuts = DeleteShortcutsTo\(exe, Environment\.SpecialFolder\.SendTo\);\s*if \(!keepProgram\)", setup);
        Assert.Contains("foreach (string name in new[] { AppName, OldShortcutName, SendToName })", setup);
        Assert.Contains("public bool Any => Takeover || StartsWithWindows || SendTo || Service == ServiceFor.OnlyThisUser;", setup);
    }

    [Fact]
    public void ClosingAWindowIntoTheBackgroundStopsListening() =>
        // Run in background only hides the window, but for the user it is closed.
        Assert.Matches(@"PhoneTransferForm\.CloseFor\(w\);[^\n]*\n\s*w\.Hide\(\);", Source("AnythingApp.cs"));

    [Fact]
    public void EveryPartHasItsOwnWindowBeforeItsFont() =>
        // Otherwise the text of those that show later is scaled twice on a second screen with another scaling.
        Assert.Matches(@"MakeHandles\(this\);\s*Relayout\(\);", Source("PhoneTransferForm.cs"));
}
