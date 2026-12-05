using System.Text.RegularExpressions;

namespace Anything.Tests;

/// <summary>
/// How copies, moves, pastes and deletes are kept off the window's thread (the window froze until they ended), where
/// the windows themselves can't be made in the tests: read from the source. When one fails, the way it is written changed.
/// </summary>
public sealed class FreezeFixSourceTests
{
    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Anything.sln"))) return dir.FullName;
        throw new DirectoryNotFoundException("The tests run outside the source tree: Anything.sln wasn't found above " + AppContext.BaseDirectory);
    }

    static string Source(string file) => File.ReadAllText(Path.Combine(RepoRoot(), "src", "Anything", file));

    [Fact]
    public void TheFolderViewPasteTypesNoKeys()
    {
        // SendKeys waited for the view's own paste, which copied on the window's thread, and ran other messages meanwhile.
        Assert.DoesNotContain("SendToView(\"^v\")", Source("MainForm.Browse.cs"));
        Assert.Matches(@"void CmdPaste\(\)\s*\{[^}]*_explorer\.Paste\(\)", Source("MainForm.Browse.cs"));
    }

    [Fact]
    public void CtrlVInTheFolderViewIsRockPreviewsPaste()
    {
        string host = Source(Path.Combine("Explorer", "ExplorerHost.cs"));
        var cmdKey = Regex.Match(host, @"protected override bool ProcessCmdKey\(ref Message msg, Keys keyData\)(.*?)\n    }", RegexOptions.Singleline);
        Assert.True(cmdKey.Success, "ExplorerHost.ProcessCmdKey wasn't found");
        string body = cmdKey.Groups[1].Value;
        int paste = body.IndexOf("PasteFromClipboard()", StringComparison.Ordinal), view = body.IndexOf("TranslateAccelerator", StringComparison.Ordinal);
        Assert.True(paste >= 0 && view > paste, "the paste no longer comes before the view's own accelerators");
        Assert.Contains("ViewKeyRules.ForKey(", body);
    }

    [Fact]
    public void TheDropTargetHandsOnTheWrapper()
    {
        string drag = Source(Path.Combine("Interop", "ShellDragDrop.cs"));
        Assert.Matches(@"_inner\.DragEnter\(Passed", drag);
        Assert.Matches(@"_inner\.Drop\(Passed", drag);
        Assert.DoesNotMatch(@"_inner\.(DragEnter|Drop)\((pDataObj|_data)\b", drag);
        Assert.Matches(@"AsyncDropData\.Lease\([^;]*DropDataSource\.Own", drag); // Rock Preview's own drag out
    }

    [Fact]
    public void ThePasteDropsOnTheFoldersOwnTargetThroughTheWrapper()
    {
        string paste = Source(Path.Combine("Interop", "ShellPaste.cs"));
        Assert.Contains("CreateViewObject(", paste);
        Assert.Matches(@"target\.Drop\(lease\.Data", paste);
    }

    [Fact]
    public void NothingTellsASourceThatItsPasteSucceeded()
    {
        // "Paste Succeeded" made the shell's own data object recycle every file it named that was still at the source:
        // all of a cut pasted into its own folder, the files a cancelled or skipped move had left (measured).
        string src = Path.Combine(RepoRoot(), "src", "Anything");
        foreach (string file in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)) continue;
            Assert.DoesNotContain("AsyncDropRules.PasteSucceeded", File.ReadAllText(file));
        }
        Assert.Contains("AsyncDropRules.EmptiesClipboardAfterPaste(", Source(Path.Combine("Interop", "ShellPaste.cs")));
    }

    [Fact]
    public void TheSameCutIsNotPastedTwiceAtOnce()
    {
        string paste = Source(Path.Combine("Interop", "ShellPaste.cs"));
        var into = Regex.Match(paste, @"public static Started Into\((.*?)\n    }", RegexOptions.Singleline);
        Assert.True(into.Success, "ShellPaste.Into wasn't found");
        int refused = into.Groups[1].Value.IndexOf("AsyncDropRules.RepeatsARunningCut(", StringComparison.Ordinal);
        int drop = into.Groups[1].Value.IndexOf("target.Drop(", StringComparison.Ordinal);
        Assert.True(refused >= 0 && drop > refused, "a second paste of a cut still being moved is no longer refused before the drop");
    }

    [Fact]
    public void AHeldDeleteOrPasteKeyActsOnce()
    {
        string host = Source(Path.Combine("Explorer", "ExplorerHost.cs"));
        var cmdKey = Regex.Match(host, @"protected override bool ProcessCmdKey\(ref Message msg, Keys keyData\)(.*?)\n    }", RegexOptions.Singleline);
        Assert.True(cmdKey.Success, "ExplorerHost.ProcessCmdKey wasn't found");
        string body = cmdKey.Groups[1].Value;
        int repeats = body.IndexOf("action != ViewKeyAction.None && ((long)msg.LParam & 0x40000000) != 0", StringComparison.Ordinal);
        Assert.True(repeats >= 0 && body.IndexOf("DeleteSelection()", StringComparison.Ordinal) > repeats
            && body.IndexOf("PasteFromClipboard()", StringComparison.Ordinal) > repeats, "a held key's repeats are no longer dropped first");
    }

    [Fact]
    public void AWindowOpenBeforeTheFolderViewsDeleteIsNotItsOwn()
    {
        // A Properties window or a message box already open kept the delete looking under way (the preview held back)
        // for up to 10 minutes: the watch notes the windows open when it is made, before the verb runs.
        string reference = Source(Path.Combine("Interop", "ShellProcessReference.cs"));
        Assert.Contains("FileOpRules.CountsForDelete(_openBefore.Contains(", reference);
        Assert.Contains("d.Watch is { Over: false }", Source("MainForm.Delete.cs"));
        Assert.DoesNotContain("ShellWindowShownNow", Source("MainForm.Delete.cs"));
    }

    [Fact]
    public void ThePasteSelectsWhatItBrought()
    {
        string host = Source(Path.Combine("Explorer", "ExplorerHost.cs"));
        var method = Regex.Match(host, @"internal ShellPaste\.Started PasteData\((.*?)\n    }", RegexOptions.Singleline);
        Assert.True(method.Success, "ExplorerHost.PasteData wasn't found");
        Assert.Contains("SelectPasted(pasted)", method.Groups[1].Value);
    }

    [Fact]
    public void DeleteInTheFolderViewIsTheShellsOwnThreadVerb()
    {
        string host = Source(Path.Combine("Explorer", "ExplorerHost.cs"));
        var cmdKey = Regex.Match(host, @"protected override bool ProcessCmdKey\(ref Message msg, Keys keyData\)(.*?)\n    }", RegexOptions.Singleline);
        Assert.True(cmdKey.Success, "ExplorerHost.ProcessCmdKey wasn't found");
        string body = cmdKey.Groups[1].Value;
        int delete = body.IndexOf("DeleteSelection()", StringComparison.Ordinal), view = body.IndexOf("TranslateAccelerator", StringComparison.Ordinal);
        Assert.True(delete >= 0 && view > delete, "the delete no longer comes before the view's own accelerators (its Delete ran on the window's thread)");
        // A second Delete while the first still runs is refused, then the window is told (the preview lets go), then the
        // view's verb runs (on the shell's thread), not its key.
        var method = Regex.Match(host, @"public bool DeleteSelection\(\)(.*?)\n    }", RegexOptions.Singleline);
        Assert.True(method.Success, "ExplorerHost.DeleteSelection wasn't found");
        string verbCall = method.Groups[1].Value;
        int repeat = verbCall.IndexOf("FileOpRules.RepeatsADelete(", StringComparison.Ordinal);
        int watch = verbCall.IndexOf("ShellProcessReference.WatchShellVerb()", StringComparison.Ordinal);
        int raised = verbCall.IndexOf("DeletingSelection?.Invoke(watch)", StringComparison.Ordinal);
        int verb = verbCall.IndexOf("InvokeVerbOnSelection(\"delete\")", StringComparison.Ordinal);
        Assert.True(repeat >= 0 && watch > repeat, "a second Delete of items still being deleted is no longer refused first");
        Assert.True(raised > watch && verb > raised, "DeleteSelection no longer tells the window before the view's delete verb");
        // The shell's delete thread takes no reference on the process (measured): exit and updates wait through the watch.
        Assert.True(verbCall.IndexOf("watch.Start()", StringComparison.Ordinal) > verb,
            "the folder view's delete is no longer counted as work exit and updates wait for");
        Assert.Contains("_explorer.DeleteSelection()", Source("MainForm.Browse.cs")); // the command bar's Delete
        Assert.Contains("Explorer.DeletingSelection +=", Source("MainForm.Tabs.cs"));
    }

    [Fact]
    public void ResultsDeletesRunOffTheUiThread()
    {
        string src = Path.Combine(RepoRoot(), "src", "Anything");
        foreach (string file in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)) continue;
            Assert.DoesNotContain("FileOps.Delete(", File.ReadAllText(file));
        }
        string worker = Source("BackgroundDelete.cs");
        Assert.Contains("SetApartmentState(ApartmentState.STA)", worker);
        Assert.Contains("IsBackground = false", worker);
        Assert.Contains("ShellProcessReference.Hold()", worker); // exit and automatic updates wait for it
        Assert.Contains("BackgroundDelete.Start(", Source("MainForm.Delete.cs"));
    }

    [Fact]
    public void TheResultsMenuRunsDeleteAndPasteItself()
    {
        string menu = Source(Path.Combine("Interop", "ShellContextMenu.cs"));
        int delete = menu.IndexOf("\"delete\"", StringComparison.Ordinal), paste = menu.IndexOf("\"paste\"", StringComparison.Ordinal);
        int invoke = menu.IndexOf("menu.InvokeCommand(ref info);", StringComparison.Ordinal);
        Assert.True(delete >= 0 && paste >= 0 && invoke > delete && invoke > paste, "the menu's delete or paste no longer comes before its own InvokeCommand");
        string commands = Source("MainForm.Commands.cs");
        Assert.Matches(@"onDelete:\s*permanent\s*=>\s*DeletePaths\(paths, permanent\)", commands);
        Assert.Contains("ShellPaste.ClipboardInto(", commands);
    }

    [Fact]
    public void TheNavigationPanesDeleteOfAPlainFolderIsTheWindows()
    {
        // The tree's own Delete ran the whole delete on the window's thread (measured 2.1 s for 2,000 files).
        string tree = Source(Path.Combine("Explorer", "NavigationTree.cs"));
        var cmdKey = Regex.Match(tree, @"protected override bool ProcessCmdKey\(ref Message msg, Keys keyData\)(.*?)\n    }", RegexOptions.Singleline);
        Assert.True(cmdKey.Success, "NavigationTree.ProcessCmdKey wasn't found");
        string body = cmdKey.Groups[1].Value;
        int take = body.IndexOf("TakeDeleteKey(", StringComparison.Ordinal), own = body.IndexOf("IsTreeKey(keyData)", StringComparison.Ordinal);
        Assert.True(take >= 0 && own > take, "the plain folder's Delete no longer comes before the tree's own keys");
        Assert.Contains("FileOpRules.IsPlainTreeFolder(", tree);
        Assert.Matches(@"FolderDeleteRequested \+= \(path, permanent\) => DeletePaths\(\[path\], permanent\)", Source("MainForm.NavTree.cs"));
    }

    [Fact]
    public void ThePreviewOpensNoFileBeingDeleted()
    {
        var update = Regex.Match(Source("MainForm.cs"), @"void UpdatePreviewNow\(\)(.*?)\n    }", RegexOptions.Singleline);
        Assert.True(update.Success, "MainForm.UpdatePreviewNow wasn't found");
        string body = update.Groups[1].Value;
        int held = body.IndexOf("HeldByDelete(path)", StringComparison.Ordinal), show = body.IndexOf("ShowPreview(path)", StringComparison.Ordinal);
        Assert.True(held >= 0 && show > held, "the preview no longer asks whether a delete is still working on the file");
    }

    [Fact]
    public void CetCompatStaysOff() // a third-party context-menu handler crashes the app with CET on
        => Assert.Contains("<CETCompat>false</CETCompat>", Source("Anything.csproj"));
}
