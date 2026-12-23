using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Anything.Core;
using Anything.Preview;

namespace Anything.Tests;

/// <summary>
/// What Rock Preview does with administrator rights, and what it starts when it has them. The tests don't run as
/// administrator, so it is read from the source. When one fails, the way it is written changed: make sure the rule it
/// names still holds before changing the test.
/// </summary>
public sealed class AdministratorSourceTests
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

    /// <summary>Every source file of the program, the libraries and the command-line tool.</summary>
    static IEnumerable<string> Sources() => Directory.EnumerateFiles(Path.Combine(RepoRoot(), "src"), "*.cs", SearchOption.AllDirectories)
        .Where(file => !file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar));

    static IEnumerable<string> SourcesWith(string pattern) => Sources().Where(file => Regex.IsMatch(File.ReadAllText(file), pattern));

    [Fact]
    public void Windows_libraries_are_loaded_from_System32_only()
    {
        // They are all Windows' own: never one beside the program.
        foreach (var library in new[] { typeof(FileIndex).Assembly, typeof(PreviewPane).Assembly })
            Assert.Equal(DllImportSearchPath.System32, library.GetCustomAttribute<DefaultDllImportSearchPathsAttribute>()?.Paths);
        foreach (string program in new[] { "Anything", "Anything.Cli" })
            Assert.Contains("[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]",
                File.ReadAllText(Path.Combine(RepoRoot(), "src", program, "Program.cs")));
        Assert.Empty(SourcesWith(@"DllImportSearchPath\.(?!System32\b)"));
        Assert.Empty(SourcesWith(@"\bNativeLibrary\.(Try)?Load\(|\bLoadLibrary(Ex)?[AW]?\("));
    }

    [Fact]
    public void Programs_are_started_by_their_full_path()
    {
        // A bare name is looked for in other folders than Windows' own too. (shell:AppsFolder names no file.)
        Assert.Empty(SourcesWith("""(ProcessStartInfo|Process\.Start)\(\s*[$@]*"(?!shell:AppsFolder)"""));
        Assert.Contains("Process.Start(Anything.Core.DeleteHelper.For(exe, folder))", Method(Source("Setup.cs"), "static void StartDeleteHelper("));
        var helper = Anything.Core.DeleteHelper.For("a.exe", "a");
        Assert.Equal(Path.Combine(Environment.SystemDirectory, "cmd.exe"), helper.FileName);
        Assert.Contains($"\"{Path.Combine(Environment.SystemDirectory, "ping.exe")}\"", helper.Arguments);
    }

    /// <summary>
    /// A program started by one that runs as administrator runs as administrator too: files, programs and web pages are
    /// opened by the desktop's own File Explorer then, with the user's normal rights.
    /// </summary>
    [Theory]
    [InlineData("FileOps.cs", "public static List<string> Open(")]
    [InlineData("FileOps.cs", "public static void OpenWith(")]
    [InlineData("MainForm.Browse.cs", "bool StartAddress(")]
    [InlineData("AnythingApp.cs", "internal static void OpenWebPage(")]
    [InlineData("Setup.cs", "public static void LaunchInstalled(")]
    [InlineData("Interop/ShellContextMenu.cs", "public static bool Show(")]
    [InlineData("Interop/ShellContextMenu.cs", "public static bool InvokeVerb(")]
    [InlineData("Explorer/ExplorerHost.AsUser.cs", "List<string> SelectionForExplorer(")]
    [InlineData("Explorer/ExplorerHost.AsUser.cs", "bool RunVerbInExplorer(")]
    public void What_it_opens_gets_the_users_normal_rights(string file, string method)
        => Assert.Contains("DesktopShell.Needed", Method(Source(file), method));

    [Fact]
    public void The_folder_view_s_own_ways_of_opening_ask_first()
    {
        string host = Source("Explorer", "ExplorerHost.cs");
        Assert.Contains("if (OpenSelectionInExplorer()) return true;", Method(host, "bool OnDefaultCommand()"));
        Assert.Contains("if (RunVerbInExplorer(verb)) return true;", Method(host, "public bool InvokeVerbOnSelection(string verb)"));
        Assert.Contains("CatchPrograms(menu, host);", Source("Explorer", "ExplorerHost.MenuItems.cs")); // its right-click menu
    }

    [Fact]
    public void The_elevated_half_of_an_install_leaves_the_users_own_part_alone()
    {
        // It may run as the administrator whose password was typed: start with Windows, folders opening with Rock Preview
        // and the settings are changed by the copy that waits for it, in the user's own account.
        string setup = Source("Setup.cs"), install = Method(setup, "public static void Install(Options o, Action<string> status)");
        Assert.Contains("bool ownPart = !o.OwnPartDone && ", install);
        Assert.Contains("if (ownPart) InstallOwnPart(o);", install);
        Assert.DoesNotMatch(@"(?<!Registry\.LocalMachine : )Registry\.CurrentUser", install); // the Settings › Apps entry of "Just me"
        Assert.Matches(@"if \(code != 0\) return code;[^}]*\bInstallOwnPart\(o\);", Method(setup, "public static int InstallForEveryone("));
        Assert.Equal(2, Regex.Count(setup, @"\bInstallOwnPart\(o\);"));
        // And that copy's window doesn't close before its turn has come.
        Assert.Matches(@"if \(_waiting && [^)]*\) e\.Cancel = true;", Source("SetupForm.cs"));
    }

    [Fact]
    public void The_elevated_half_of_an_uninstall_is_never_told_to_delete_the_users_data()
    {
        // It touches nothing in the user's own folders: the copy without rights that waits for it deletes the data.
        string uninstall = Method(Source("Setup.cs"), "static int UninstallForEveryone(");
        Assert.DoesNotContain("-removedata", uninstall);
        Assert.Matches(@"if \(code == 0\)\s*\{\s*if \(removeData\) DeleteUserData\(\);", uninstall);
    }

    [Fact]
    public void What_is_installed_with_administrator_rights_is_the_program_Windows_asked_about()
    {
        string setup = Method(Source("Setup.cs"), "public static void Install(Options o, Action<string> status)");
        int held = setup.IndexOf("using var held = Program.IsElevated() ? OwnProgram.Hold() : null;", StringComparison.Ordinal);
        Assert.True(held > 0 && setup.IndexOf("CopyWithRetry(", StringComparison.Ordinal) > held, "the program is copied before it is held");

        string service = Method(Source("IndexService.cs"), "public static void Install(SecurityIdentifier user)");
        Assert.Matches(@"\)\s*\{\s*using var held = Anything\.Core\.OwnProgram\.Hold\(\);", service);
        // It starts already told to unpack its DLLs where only administrators can put any.
        int unpack = service.IndexOf("\"DOTNET_BUNDLE_EXTRACT_BASE_DIR=\" + UnpackFolder", StringComparison.Ordinal);
        Assert.True(unpack > 0 && service.IndexOf(" StartService(", StringComparison.Ordinal) is var start && (start < 0 || start > unpack), "the service starts before it knows its folder");
        Assert.Contains("static string UnpackFolder => Path.Combine(InstallFolder, ", Source("IndexService.cs"));
    }

    [Fact]
    public void An_install_for_everyone_checks_its_folder_before_anything_changes()
    {
        string setup = Source("Setup.cs"), install = Method(setup, "public static void Install(Options o, Action<string> status)");
        int check = install.IndexOf("if (FolderProblem(o) is { } problem) throw", StringComparison.Ordinal);
        Assert.True(check > 0 && install.IndexOf("CloseRunning(", StringComparison.Ordinal) > check, "Rock Preview is closed before the folder is checked");
        Assert.Contains("if (o.AllUsers) SharedProgramFolder.Prepare(folder, ", install);
        Assert.Contains("if (FolderProblem(o) is { } problem) throw", Method(setup, "public static int InstallForEveryone(")); // before Windows asks
    }

    [Fact]
    public void What_another_program_sends_is_limited()
    {
        string window = Method(Source("AnythingApp.cs"), "sealed class MessageWindow : NativeWindow");
        Assert.Contains("cds.cbData is >= 0 and <= MaxCommandLine", window);
        // Programs Windows keeps in a sandbox are let in only where a normal program has to be: to a copy with more rights.
        Assert.Contains("if (Program.IsElevated()) Native.ChangeWindowMessageFilterEx(", window);
        Assert.Single(Regex.Matches(window, @"ChangeWindowMessageFilterEx\("));
    }
}
