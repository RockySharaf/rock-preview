using System.Runtime.InteropServices;
using System.Text;
using Anything.Core;
using Anything.Core.Indexing;
using static Anything.Tests.Indexing.DriveIndexingTestSupport;

namespace Anything.Tests.Indexing;

/// <summary>
/// Changes a watched folder is told about that are out of date by the time they are read: renamed since, told under another
/// name, or thousands at once.
/// </summary>
public sealed class FolderEventTests : IDisposable
{
    readonly string _root = Directory.CreateTempSubdirectory("anything-events-").FullName;

    public void Dispose()
    {
        FolderCatchUpTests.Tidy(_root);
    }

    string At(string relative) => Path.Combine(_root, relative);

    (ScanSessionTests.Host Host, FolderIndexer Root) Scanned()
    {
        var host = new ScanSessionTests.Host();
        var root = new FolderIndexer(host, _root) { WatchBuffer = 1 << 20 };
        root.Scan(CancellationToken.None);
        root.StartMonitoring();
        return (host, root);
    }

    string[] OnDisk() => Expected(_root, [.. Directory.EnumerateFileSystemEntries(_root, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(_root, p))]);

    long SizeOf(FileIndex index, string path)
    {
        index.Lock.EnterReadLock();
        try
        {
            for (int i = 0; i < index.Count; i++) if (index.IsAlive(i) && index.GetFullPath(i).Equals(path, StringComparison.OrdinalIgnoreCase)) return index.Size(i);
            return -2;
        }
        finally { index.Lock.ExitReadLock(); }
    }

    [Fact]
    public void Files_written_into_a_folder_renamed_right_after_are_found_under_its_new_name()
    {
        // As package managers and sync programs do: unpack into pkg.tmp, then rename it. The changes are read a tenth of a
        // second later, when the folder isn't there under that name any more.
        Directory.CreateDirectory(At(@"pkg.tmp\lib"));
        var (host, root) = Scanned();
        using (root)
        {
            for (int i = 0; i < 40; i++) Write(At($@"pkg.tmp\lib\f{i}.js"));
            Write(At(@"pkg.tmp\new\deep\g.js"));
            for (int tries = 0; Directory.Exists(At("pkg.tmp")); tries++)
                try { Directory.Move(At("pkg.tmp"), At("pkg")); }
                catch (IOException) when (tries < 100) { Thread.Sleep(10); } // a virus scanner has a file in it open for a moment
            Assert.True(WaitFor(() => Paths(host.Index).SequenceEqual(OnDisk())), string.Join('\n', OnDisk().Except(Paths(host.Index)).Take(5)));
        }
    }

    [Fact]
    public void A_file_written_and_renamed_at_once_has_its_new_size()
    {
        Write(At("page.html"), "1");
        var (host, root) = Scanned();
        using (root)
        {
            File.WriteAllText(At("page.html"), "twelve chars");
            File.Move(At("page.html"), At("index.html"));
            Assert.True(WaitFor(() => SizeOf(host.Index, At("index.html")) == 12), $"size {SizeOf(host.Index, At("index.html"))}");
            Assert.Equal(-2, SizeOf(host.Index, At("page.html")));
        }
    }

    [Fact]
    public void A_file_changed_again_after_it_was_read_is_read_again()
    {
        Write(At("log.txt"), "1");
        var (host, root) = Scanned();
        using (root)
            for (int i = 2; i < 12; i++)
            {
                File.AppendAllText(At("log.txt"), "1");
                if ((i & 1) == 0) Thread.Sleep(30);
                int size = i;
                if (i % 5 == 0) Assert.True(WaitFor(() => SizeOf(host.Index, At("log.txt")) == size), $"{size}: {SizeOf(host.Index, At("log.txt"))}");
            }
    }

    [Fact]
    public void A_change_told_under_a_short_name_is_the_same_file()
    {
        string folder = At("A folder with a long name");
        Write(Path.Combine(folder, "a file with a long name.txt"), "1");
        string shorter = ShortName(Path.Combine(folder, "a file with a long name.txt"));
        if (!shorter.Contains('~')) return; // this drive makes none
        var (host, root) = Scanned();
        using (root)
        {
            File.WriteAllText(shorter, "four");
            File.WriteAllText(Path.Combine(ShortName(folder), "second file, long name.txt"), "22");
            Assert.True(WaitFor(() => SizeOf(host.Index, Path.Combine(folder, "a file with a long name.txt")) == 4
                                      && SizeOf(host.Index, Path.Combine(folder, "second file, long name.txt")) == 2));
            Assert.Equal(OnDisk(), Paths(host.Index));
        }
    }

    [Fact]
    public void A_rename_told_late_does_not_put_another_folder_s_files_under_the_new_name()
    {
        // Moved in a circle, and read again before the news of it is: by then "a" holds what was in "b".
        Write(At(@"a\from a.txt"));
        Write(At(@"a\sub\deep in a.txt"));
        Write(At(@"b\from b.txt"));
        var host = new ScanSessionTests.Host();
        using var root = new FolderIndexer(host, _root);
        root.Scan(CancellationToken.None);
        root.StopMonitoring();
        Directory.Move(At("a"), At("c"));
        Directory.Move(At("b"), At("a"));
        root.Scan(CancellationToken.None);
        root.StopMonitoring();
        Assert.Equal(OnDisk(), Paths(host.Index));
        root.RenamedForTest(At("a"), At("c"));
        root.ProcessPending();
        Assert.Equal(OnDisk(), Paths(host.Index));
        root.RenamedForTest(At("b"), At("a"));
        root.ProcessPending();
        Assert.Equal(OnDisk(), Paths(host.Index));
        Assert.Contains(At(@"c\sub\deep in a.txt"), Paths(host.Index));
    }

    [Fact]
    public void Thousands_of_new_folders_at_once_are_all_found()
    {
        var (host, root) = Scanned();
        using (root)
        {
            for (int i = 0; i < 1500; i++) Write(At($@"node_modules\p{i % 60}\d{i}\index.js"));
            Assert.True(WaitFor(() => root.QueuedEvents == 0 && Paths(host.Index).Length == OnDisk().Length, 30_000), $"{Paths(host.Index).Length} of {OnDisk().Length}, {root.QueuedEvents} waiting");
            Assert.Equal(OnDisk(), Paths(host.Index));
            Assert.Empty(host.Rescans);
        }
    }

    [Fact]
    public void A_share_that_drops_partway_keeps_the_copy_there_was()
    {
        for (int i = 0; i < 6; i++) Write(At($@"share\d{i}\f.txt"));
        string away = At("away");
        // The connection drops once the first folder is listed: every listing after it fails.
        var stopped = Assert.Throws<RootUnavailableException>(() => FolderScanner.Scan(At("share"), ExclusionFilter.None, CancellationToken.None,
            onScanned: d => { if (Directory.Exists(At("share")) && d.FullPath == At("share")) Directory.Move(At("share"), away); }, failOnBrokenConnection: true));
        Assert.True(stopped.Offline);
        Directory.Move(away, At("share"));

        // The same in a rescan: what was indexed stays, and the root is offline.
        var host = new ScanSessionTests.Host();
        using var root = new FolderIndexer(host, At("share")) { IsNetwork = true };
        root.Scan(CancellationToken.None);
        var before = Paths(host.Index);
        Directory.Move(At("share"), away);
        File.WriteAllText(At("share"), "no folder"); // a "server" that answers with an error
        root.Scan(CancellationToken.None);
        Assert.Equal(before, Paths(host.Index));
        Assert.Equal(RootStatus.Offline, root.Status);
        root.StopMonitoring();
    }

    static string ShortName(string path)
    {
        var buffer = new StringBuilder(1024);
        return GetShortPathNameW(path, buffer, buffer.Capacity) is > 0 and < 1024 ? buffer.ToString() : path;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern int GetShortPathNameW(string path, StringBuilder shorter, int length);
}
