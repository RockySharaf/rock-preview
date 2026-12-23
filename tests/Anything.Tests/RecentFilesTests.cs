using System.Runtime.InteropServices;
using Anything.Core;

namespace Anything.Tests;

/// <summary>Home's recent files: the Recent folder's shortcuts, newest first, files only, each once.</summary>
public sealed class RecentFilesTests : IDisposable
{
    readonly string _folder = Path.Combine(Path.GetTempPath(), "RockPreviewRecent-" + Guid.NewGuid().ToString("N"));

    public RecentFilesTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { }
    }

    /// <summary>A shortcut whose "target" is its content (the test's resolver reads it), written some minutes ago.</summary>
    void Link(string name, string target, int minutesAgo)
    {
        string path = Path.Combine(_folder, name + ".lnk");
        File.WriteAllText(path, target);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-minutesAgo));
    }

    List<string> Read(HashSet<string> files, int limit = RecentFiles.Limit)
        => RecentFiles.Read(_folder, File.ReadAllText, files.Contains, limit);

    [Fact]
    public void Newest_first_files_only_each_once()
    {
        Link("report", @"C:\Docs\report.docx", 30);
        Link("photo", @"D:\Pictures\photo.jpg", 5);
        Link("docs", @"C:\Docs", 1);                       // a folder: left out
        Link("report (2)", @"C:\Docs\report.docx", 60);    // the same file again, older
        Link("gone", @"C:\Old\deleted.pdf", 2);            // not there any more
        Link("web", "https://example.com", 3);             // not a file
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"C:\Docs\report.docx", @"D:\Pictures\photo.jpg" };
        Assert.Equal([@"D:\Pictures\photo.jpg", @"C:\Docs\report.docx"], Read(files));
    }

    [Fact]
    public void At_most_the_limit()
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < 10; i++)
        {
            Link("f" + i, $@"C:\F\{i}.txt", i);
            files.Add($@"C:\F\{i}.txt");
        }
        Assert.Equal([@"C:\F\0.txt", @"C:\F\1.txt", @"C:\F\2.txt"], Read(files, limit: 3));
    }

    [Fact]
    public void No_recent_folder_is_no_files()
        => Assert.Empty(RecentFiles.Read(Path.Combine(_folder, "missing"), File.ReadAllText, _ => true));

    // A folder in the taskbar's jump list opens in Rock Preview: without -path its name would be searched for.
    [Theory]
    [InlineData(@"D:\Projects", "-path \"D:\\Projects\"", @"D:\Projects")]
    [InlineData(@"D:\My Photos\", "-path \"D:\\My Photos\"", @"D:\My Photos")]
    [InlineData(@"C:\", "-path \"C:\\\\\"", @"C:\")]
    [InlineData(@"\\server\share\", "-path \"\\\\server\\share\"", @"\\server\share")]
    public void A_folder_of_the_jump_list_arrives_whole(string folder, string arguments, string arrives)
    {
        Assert.Equal(arguments, RecentFiles.OpenFolderArguments(folder));
        Assert.Equal(["RockPreview.exe", "-path", arrives], Split("RockPreview.exe " + arguments));
    }

    /// <summary>A command line as Windows splits it for the program it starts.</summary>
    static string[] Split(string commandLine)
    {
        IntPtr list = CommandLineToArgvW(commandLine, out int count);
        try { return [.. Enumerable.Range(0, count).Select(i => Marshal.PtrToStringUni(Marshal.ReadIntPtr(list, i * IntPtr.Size))!)]; }
        finally { Marshal.FreeHGlobal(list); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr CommandLineToArgvW(string commandLine, out int count);

    [Fact]
    public void No_files_finds_nothing()
        => Assert.Equal("file: !file:", RecentFiles.Filter([]));

    [Fact]
    public void Many_files_are_asked_for_at_once()
    {
        // Three tests however many files there are: a test per file made every search on Home's thumbnails slow.
        var paths = Enumerable.Range(0, RecentFiles.Limit).Select(i => $@"C:\Work\Job {i}\page {i}.{(i % 2 == 0 ? "pdf" : "JPG")}").ToList();
        string filter = RecentFiles.Filter(paths);
        Assert.StartsWith("<ext:\"pdf;JPG\" regex:nopath:\"", filter);
        Assert.Equal(2, filter.Split("regex:").Length - 1);
        Assert.DoesNotContain("parent:", filter);
        Assert.DoesNotContain(" | ", filter);
    }

    [Fact]
    public void A_target_with_a_quotation_mark_is_left_out()
    {
        Assert.Equal("file: !file:", RecentFiles.Filter(["\\\\server\\share\\a\" | \"b.txt"]));
        Assert.Equal(RecentFiles.Filter([@"C:\a.txt"]), RecentFiles.Filter(["C:\\b\".txt", @"C:\a.txt"]));
    }
}
