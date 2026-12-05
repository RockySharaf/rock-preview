using Anything.Core;
using Anything.Core.Indexing;

namespace Anything.Tests.Indexing;

/// <summary>
/// The status bar while a drive is scanned: a fixed drive scanned instead of read says instant indexing is off where it
/// can be turned on, and only that folders are scanned in a copy that can't turn it on (the Microsoft Store's, which has
/// no service and may not ask for administrator rights): for the first time, or catching up on changes.
/// </summary>
public sealed class ScanningStatusTests
{
    [Fact]
    public void A_fixed_drive_scanned_instead_says_instant_indexing_is_off_where_it_can_be_turned_on() =>
        Assert.Equal($"Instant indexing is off: scanning folders (C:\\, {1234:N0} objects)",
            IndexManager.ScanningText(@"C:\", 1234, scannedInstead: true, canTurnOnInstantIndexing: true));

    [Fact]
    public void Where_it_cannot_be_turned_on_a_drive_s_first_scan_says_so()
    {
        string text = IndexManager.ScanningText(@"C:\", 1234, scannedInstead: true, canTurnOnInstantIndexing: false);
        Assert.Equal($"Scanning folders for the first time (C:\\, {1234:N0} objects)", text);
        Assert.DoesNotContain("instant", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("administrator", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Where_it_cannot_be_turned_on_a_rescan_says_it_catches_up_on_changes()
    {
        // The Store copy reads its drives again at each start: everything is searchable meanwhile, so it isn't "first".
        string text = IndexManager.ScanningText(@"C:\", 1234, scannedInstead: true, canTurnOnInstantIndexing: false, catchingUp: true);
        Assert.Equal($"Catching up on changes: scanning folders (C:\\, {1234:N0} objects)", text);
        Assert.DoesNotContain("instant", text, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Where_it_can_be_turned_on_a_rescan_says_the_same_as_before(bool catchingUp) =>
        Assert.Equal($"Instant indexing is off: scanning folders (C:\\, {1234:N0} objects)",
            IndexManager.ScanningText(@"C:\", 1234, scannedInstead: true, canTurnOnInstantIndexing: true, catchingUp));

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void Any_other_root_says_what_it_scans_either_way(bool canTurnOn, bool catchingUp) =>
        Assert.Equal($"Scanning E:\\ ({56:N0} objects)", IndexManager.ScanningText(@"E:\", 56, scannedInstead: false, canTurnOnInstantIndexing: canTurnOn, catchingUp));

    [Fact]
    public void The_status_bar_catches_up_when_the_root_had_its_entries_as_the_scan_began()
    {
        string source = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Anything.Core", "Indexing", "IndexManager.cs"));
        Assert.Contains("catchingUp: root is FolderIndexer { CatchingUp: true }", source);
        Assert.DoesNotContain("catchingUp: root.Complete", source);
    }

    [Fact]
    public void A_drive_the_helper_read_last_time_is_caught_up_on_not_scanned_for_the_first_time()
    {
        // Saved by a run that read C: through the helper (an NTFS root, with its journal's id): this run scans folders. The
        // copy isn't "complete" for a folder scan (no scan time of its own), yet every entry is loaded and searchable.
        string dir = Directory.CreateTempSubdirectory("anything-catchup-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "a.txt"), "a");
            var host = new ScanSessionTests.Host();
            int rootId = host.Index.Add(dir, FileIndex.NoParent, FileAttributes.Directory, -1, 0, 0);
            int file = host.Index.Add("a.txt", rootId, FileAttributes.Archive, 1, 0, 0);
            using var root = new FolderIndexer(host, dir);
            root.AttachLoaded(new LoadedRoot { Path = dir, Kind = RootKind.Ntfs, JournalId = 0x1234_5678, NextUsn = 99, RootId = rootId, Ids = [rootId, file] });
            Assert.False(root.Complete);
            Assert.True(root.CatchingUp);
            bool during = false;
            root.BeforeSwapForTest = () => during = root.CatchingUp;
            root.Scan(CancellationToken.None);
            Assert.True(during, "a rescan of loaded entries didn't say it catches up");
            Assert.True(root.Complete);

            // A drive with nothing loaded: its first scan.
            var fresh = new ScanSessionTests.Host();
            using var first = new FolderIndexer(fresh, dir);
            Assert.False(first.CatchingUp);
            bool firstDuring = true;
            first.BeforeFolderCommitForTest = _ => firstDuring = first.CatchingUp;
            first.Scan(CancellationToken.None);
            Assert.False(firstDuring, "a first scan said it catches up");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Anything.sln"))) return dir.FullName;
        throw new DirectoryNotFoundException("The tests run outside the source tree: Anything.sln wasn't found above " + AppContext.BaseDirectory);
    }

    [Fact]
    public void An_index_can_turn_instant_indexing_on_unless_told_otherwise()
    {
        using (var made = new IndexManager()) Assert.True(made.CanTurnOnInstantIndexing);
        using (var usual = (IndexManager)Services.CreateIndexManager()) Assert.True(usual.CanTurnOnInstantIndexing);
        using (var store = (IndexManager)Services.CreateIndexManager(canTurnOnInstantIndexing: false)) Assert.False(store.CanTurnOnInstantIndexing);
    }
}
