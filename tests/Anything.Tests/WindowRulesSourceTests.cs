using System.Text.RegularExpressions;

namespace Anything.Tests;

/// <summary>
/// More rules of the main window that can't be tried here, as its windows can't be made in the tests: read from the
/// source, so a change that breaks one fails.
/// </summary>
public sealed class WindowRulesSourceTests
{
    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Anything.sln"))) return dir.FullName;
        throw new DirectoryNotFoundException("The tests run outside the source tree: Anything.sln wasn't found above " + AppContext.BaseDirectory);
    }

    static string Source(params string[] file) => File.ReadAllText(Path.Combine([RepoRoot(), "src", "Anything", .. file])).ReplaceLineEndings("\n");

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
    public void A_search_the_window_was_started_with_stays_when_its_first_folder_opens()
    {
        // "RockPreview.exe invoice" sets the words before the window loads, and the folder it opens comes in later.
        string browse = Source("MainForm.Browse.cs");
        Assert.DoesNotContain("_search.Clear()", Method(browse, "void OnExplorerNavigated("));
        Assert.Contains("void OpenStartLocation() => OpenFirst(", browse);
        string start = Method(browse, "void OpenFirst(string? location)");
        Assert.Contains("GoToStartPlace(opening: true)", start);
        Assert.DoesNotContain("GoToStartPlace()", start);
        Assert.Contains("if (!opening) LeaveResults();", Method(browse, "void GoToStartPlace(bool opening = false)"));
    }

    [Fact]
    public void A_search_inside_a_folder_uses_the_name_the_index_has_for_it()
    {
        // The folder open under another name (a SUBST drive, a linked folder): searched by that name nothing was found.
        string browse = Source("MainForm.Browse.cs");
        string filter = Method(browse, "string? BrowseFilter()");
        Assert.Equal(2, Regex.Matches(filter, @"Quote\(WithSlash\(IndexedName\(").Count);
        Assert.Equal(2, Regex.Matches(filter, @"Quote\(").Count);
    }

    [Fact]
    public void A_path_with_forward_slashes_opens_from_the_address_bar_and_the_command_line()
    {
        Assert.Contains("string typed = AddressCommand.Backslashes(text.Trim());", Source("MainForm.Browse.cs"));
        Assert.Contains("c.Path = Anything.Core.AddressCommand.Backslashes(RepairQuotedPath(args[++i]));", Source("CommandLine.cs"));
    }

    [Fact]
    public void Paths_read_from_the_index_are_used_only_after_a_second_look()
    {
        // The index can be renumbered on another thread in the middle of the reading: a Delete would take other files then.
        string window = Source("MainForm.cs"), commands = Source("MainForm.Commands.cs");
        foreach (string reader in new[]
        {
            Method(window, "string? DropFolderAt("), Method(window, "string? PathOf(int id)"),
            Method(commands, "List<string> SelectedPaths(int max)"), Method(commands, "List<string> SelectedResultFolders(int max)"),
        })
            Assert.InRange(reader.LastIndexOf("GetFullPath(", StringComparison.Ordinal), 0, reader.LastIndexOf("ResultsStillCurrent", StringComparison.Ordinal));
        string row = Method(window, "Row? RowAt(int index)");
        Assert.Contains("r = Row.Build(_resultIndex!, _ids[index]);\n        if (!ResultsStillCurrent) return null;\n        _rows[index] = r;", row);
        Assert.Contains("if (!index.StillAt(generation)) throw", Method(Source("Export.cs"), "static int Write("));
    }

    [Fact]
    public void Home_s_recent_files_are_never_read_on_the_window_s_thread()
    {
        // Each is a shortcut to resolve and a file to look for, on whatever drive or share it is.
        foreach (string file in Directory.GetFiles(Path.Combine(RepoRoot(), "src", "Anything"), "*.cs"))
            foreach (string line in File.ReadAllLines(file))
                if (line.Contains("RecentFiles.Read(")) Assert.True(line.Contains("Task.Run(() => RecentFiles.Read("), $"{Path.GetFileName(file)}: {line.Trim()}");
    }

    [Fact]
    public void A_window_hidden_to_the_tray_lets_go_of_the_previewed_file()
        => Assert.Contains("if (Visible) QueuePreview();\n        else if (_loaded) ReleasePreview();", Method(Source("MainForm.cs"), "protected override void OnVisibleChanged("));

    [Fact]
    public void An_export_is_written_off_the_window_s_thread_and_stopped_only_when_asked()
    {
        // Millions of rows, and dates read from the disk: the window froze until they were all in the file.
        string exporter = Method(Source("Export.cs"), "public static Task<int> ExportAsync(");
        Assert.Matches(@"(?s)Task\.Factory\.StartNew\(.*WholeFile\.Write\(path, file => .*Write\(file,", exporter);
        Assert.Contains("await ResultExporter.ExportAsync(", Method(Source("MainForm.Export.cs"), "async void Export()"));
        Assert.Contains("if (!e.Cancel && StaysForExport(e.CloseReason)) e.Cancel = true;", Method(Source("MainForm.cs"), "protected override void OnFormClosing("));
        Assert.Contains("StopExport();", Method(Source("MainForm.cs"), "protected override void OnFormClosed("));
    }

    [Fact]
    public void A_folder_on_another_computer_is_never_looked_for_on_the_window_s_thread()
    {
        // Windows takes 20 seconds or more to say that a computer doesn't answer, and the window stood still for them.
        string host = Source("Explorer", "ExplorerHost.cs");
        string navigate = Method(host, "public bool Navigate(string location,");
        int waits = navigate.IndexOf("if (NetworkPlaces.MayKeepWaiting(location))\n            return WhenItAnswers(", StringComparison.Ordinal);
        Assert.True(waits > 0 && waits < navigate.IndexOf("SHCreateItemFromParsingName(", StringComparison.Ordinal));
        foreach (string step in new[] { "public void GoBack()", "public void GoForward(", "public void GoUp(" }) Assert.Contains("StepWhenItAnswers(", Method(host, step));
        Assert.DoesNotContain("Directory.Exists(", Method(host, "bool OnDefaultCommand()"));
        Assert.Contains("OpensWhenItAnswers(folder)", Method(host, "bool OnDefaultCommand()"));
        string browse = Source("MainForm.Browse.cs");
        string address = Method(browse, "bool OpenAddress(string text)");
        Assert.DoesNotContain("Exists(", address);
        Assert.DoesNotContain("CanParse(", address);
        Assert.Contains("if (!NetworkPlaces.MayKeepWaiting(inside ?? expanded)) return OpenTyped(", address);
    }

    [Fact]
    public void Files_dropped_back_in_their_own_folder_are_refused_in_every_view()
    {
        // Copying comes first here, so without this a drag let go where it began made "name - Copy" of everything.
        string over = Method(Source("Interop", "ShellDragDrop.cs"), "int Over(int keys, POINTL pt, ref int effect)");
        int refused = over.IndexOf("if (Refuses(keys, pt, result))", StringComparison.Ordinal);
        Assert.InRange(refused, 0, over.IndexOf("effect = result;", StringComparison.Ordinal));
        // Windows' own two views say which folder a drop goes to, each its own way...
        Assert.Contains("CopyFirstInside(tab.Explorer.Handle, folderNamed: tab.Explorer.FolderNamed)", Source("MainForm.Browse.cs"));
        Assert.Contains("CopyFirstInside(_hwndTree, folderAt: FolderAt)", Source("Explorer", "NavigationTree.cs"));
        // ... and the results, the thumbnails, the address bar and the tabs ask the rule themselves.
        int views = 0;
        foreach (string file in Directory.GetFiles(Path.Combine(RepoRoot(), "src", "Anything"), "MainForm*.cs"))
        {
            string source = File.ReadAllText(file);
            for (int at = 0; (at = source.IndexOf("ShellDragDrop.AcceptDrops(", at, StringComparison.Ordinal)) >= 0; at++, views++)
                Assert.InRange(source.IndexOf("UnlessRefused(", at, StringComparison.Ordinal), at, source.IndexOf("dragEnded:", at, StringComparison.Ordinal));
        }
        Assert.Equal(4, views);
    }

    [Fact]
    public void A_drag_never_waits_for_a_folder_on_another_computer()
    {
        // Its drop target, asked for from a computer that is switched off, held up both windows of the drag.
        Assert.Contains("places.Answers(folder) ? folder : null", Method(Source("Interop", "ShellDragDrop.cs"), "public static void AcceptDrops("));
    }

    [Fact]
    public void Inverting_the_selection_takes_a_folder_s_items_all_together()
    {
        // One by one, by their places, 5,000 files took the view ten seconds.
        string invert = Method(Source("Explorer", "ExplorerHost.cs"), "public void InvertSelection()");
        Assert.Contains("fv.SelectAndPositionItems(", invert);
        Assert.DoesNotContain("fv.Item(", invert);
        Assert.DoesNotContain("fv.SelectItem(", invert);
    }

    [Fact]
    public void Many_files_are_looked_up_for_the_shell_folder_by_folder()
    {
        // One by one, by their whole paths, 20,000 took half a minute with the window frozen.
        Assert.Contains("ShellIdLists.Of(paths)", Method(Source("Interop", "ShellDragDrop.cs"), "public static IntPtr CreateDataObject("));
        string menu = Source("Interop", "ShellContextMenu.cs");
        Assert.Contains("ShellIdLists.Of(paths)", Method(menu, "public static bool Show("));
        Assert.Contains("ShellIdLists.Of(paths)", Method(menu, "public static bool InvokeVerb("));
    }

    [Fact]
    public void Pinned_folders_still_being_put_in_order_are_not_moved_again()
    {
        // Windows has only some of them pinned meanwhile: a second move worked out from those mixed with the first.
        string begin = Method(Source("Explorer", "NavigationTree.PinOrder.cs"), "bool BeginPinDrag(IntPtr notify)");
        int moving = begin.IndexOf("if (QuickAccessPins.Moving) return true;", StringComparison.Ordinal);
        Assert.True(moving > 0 && moving < begin.IndexOf("QuickAccessPins.Read()", StringComparison.Ordinal));
        Assert.Contains("return QuickAccessPins.JustMoved;", begin);
    }

    [Fact]
    public void The_command_bar_is_reached_from_the_keyboard()
    {
        Assert.Contains("MenuKey.Watch();", Source("MainForm.cs"));
        string browse = Source("MainForm.Browse.cs");
        Assert.Contains("if (MenuKey.Handle(ref m, _commands)) return;", Method(browse, "protected override void WndProc("));
        Assert.Contains("_commands.KeyboardBack += ReturnFocus;", browse);
        // Esc on the bar goes back to the files, and doesn't close the search they came from.
        string keys = Method(Source("MainForm.Commands.cs"), "protected override bool ProcessCmdKey(");
        int bar = keys.IndexOf("if (Control.FromHandle(msg.HWnd) is ToolStrip) break;", StringComparison.Ordinal);
        Assert.True(bar > keys.IndexOf("case Keys.Escape:", StringComparison.Ordinal));
        // A command runs with the keyboard back in the files: Rename types the new name there.
        string theme = Source("ExplorerTheme.cs");
        string key = Method(theme, "protected override bool ProcessDialogKey(Keys keyData)");
        int back = key.LastIndexOf("GiveKeyboardBack();", StringComparison.Ordinal);
        Assert.True(back > 0 && back < key.IndexOf(".PerformClick();", StringComparison.Ordinal) && back < key.IndexOf(".PerformButtonClick();", StringComparison.Ordinal));
        // The button for what a narrow window has no room for: WinForms draws nothing there by itself.
        Assert.Contains("DrawGlyph(", Method(theme, "protected override void OnRenderOverflowButtonBackground("));
    }

    [Fact]
    public void Refresh_asks_for_the_thumbnails_again()
    {
        // They were kept for as long as the window was open: a picture edited meanwhile showed as it had been.
        Assert.Contains("_grid.RefreshThumbs();", Method(Source("MainForm.Commands.cs"), "void RefreshResults()"));
        Assert.Contains("ThumbHost.ForgetFailures();", Method(Source("ThumbnailGrid.cs"), "public void RefreshThumbs()"));
    }

    [Fact]
    public void Dark_or_light_is_looked_up_once_for_the_whole_run()
    {
        // Windows' own answer changes when its theme does, and colours set by then would stay: half light, half dark.
        Assert.Contains("public static bool Dark { get; } = Application.IsDarkModeEnabled;", Source("ExplorerTheme.cs"));
        Assert.Contains("Application.SetColorMode(Application.IsDarkModeEnabled ? SystemColorMode.Dark : SystemColorMode.Classic);", Source("Program.cs"));
        foreach (string file in Directory.GetFiles(Path.Combine(RepoRoot(), "src", "Anything"), "*.cs", SearchOption.AllDirectories))
            if (Path.GetFileName(file) is not ("ExplorerTheme.cs" or "Program.cs"))
                Assert.False(File.ReadAllText(file).Contains("IsDarkModeEnabled"), Path.GetFileName(file) + " asks for itself instead of ExplorerTheme.Dark");
    }
}
