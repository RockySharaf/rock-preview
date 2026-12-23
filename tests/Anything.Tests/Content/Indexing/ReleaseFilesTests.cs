using Anything.Core;
using Anything.Core.Content;
using Anything.Core.Content.Indexing;
using Anything.Core.Content.Store;
using Anything.Core.Indexing;
using Anything.Tests.Indexing;

namespace Anything.Tests.Content.Indexing;

/// <summary>The text index on a drive that is being ejected: it closes its files, and goes on when the drive stays or is back.</summary>
public sealed class ReleaseFilesTests
{
    static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    static string? Found(Harness h)
    {
        using var view = h.Content.AcquireView();
        return view?.Store.Find(Harness.Key(@"C:\Users\Me\a.txt")) is null ? null : "found";
    }

    static Harness Ready()
    {
        var h = new Harness();
        h.Folder(@"C:\Users\Me");
        h.File(@"C:\Users\Me\a.txt", "alpha");
        h.Start();
        h.Settle();
        Assert.Equal("found", Found(h));
        return h;
    }

    [Fact]
    public void Nothing_is_held_until_it_goes_on_and_then_it_is_as_before()
    {
        using var h = Ready();
        int opens = h.StoreOpens, reads = h.Files.Reads;
        h.Content.ReleaseFiles(Wait);
        Assert.Null(h.Content.Follower);
        Assert.Null(h.Content.AcquireView());
        Assert.Equal(ContentPhase.Stopped, h.Content.Status.Phase);
        Assert.Equal("Search inside files waits for the drive its index is on", ContentPresentation.Progress(h.Content.Status));
        h.Content.ReleaseFiles(Wait); // asked again
        Assert.Equal(opens, h.StoreOpens);

        h.Content.ReopenFiles();
        h.Settle();
        Assert.Equal("found", Found(h));
        Assert.Equal(opens + 1, h.StoreOpens);
        Assert.Equal(reads, h.Files.Reads); // what was read is still there: nothing is read again
        Assert.NotEqual(ContentPhase.Stopped, h.Content.Status.Phase);
        h.Content.ReopenFiles(); // not let go of: nothing to do
        Assert.Equal(opens + 1, h.StoreOpens);
    }

    [Fact]
    public void Settings_changed_meanwhile_count_when_it_goes_on_and_open_nothing_before()
    {
        using var h = Ready();
        int opens = h.StoreOpens;
        h.Content.ReleaseFiles(Wait);
        var off = h.Settings.Clone();
        off.Mode = ContentMode.NamesOnly;
        h.Content.Apply(off);
        h.Content.Rebuild();
        h.Content.RetryProblems();
        Assert.Equal(opens, h.StoreOpens);
        Assert.Null(h.Content.Follower);
        h.Content.ReopenFiles();
        Assert.Equal(opens, h.StoreOpens);
        Assert.Null(h.Content.Follower);
        Assert.Equal(ContentPhase.Off, h.Content.Status.Phase);
    }

    [Fact]
    public void Stopped_for_good_it_stays_stopped()
    {
        using var h = Ready();
        h.Content.ReleaseFiles(Wait);
        h.Content.Stop(Wait);
        h.Content.ReopenFiles();
        Assert.Null(h.Content.Follower);
    }

    /// <summary>With the real store: every file of the index can be opened by another program once Windows has its answer.</summary>
    [Fact]
    public void No_file_of_the_index_is_open_once_it_let_go()
    {
        var dir = Directory.CreateTempSubdirectory("rp-release-");
        string folder = Path.Combine(dir.FullName, "Content"), docs = Path.Combine(dir.FullName, "docs");
        Directory.CreateDirectory(docs);
        File.WriteAllText(Path.Combine(docs, "a.txt"), "words to find");
        using var names = new IndexManager { DriveSource = () => [], LetterSource = () => 0 };
        var settings = Harness.DefaultSettings();
        settings.Folders = [docs];
        var content = new ContentIndex(() => ContentStore.Open(folder), ContentServices.Files(), roots: null, NoPowerPolicy.Instance, new ContentIndexOptions(IgnoreElevation: true)
        {
            VolumeResolver = p => p.StartsWith(docs, StringComparison.OrdinalIgnoreCase) ? ("path:T:", p[docs.Length..].Trim('\\'), @"T:\") : Harness.Resolve(p),
            RecentItems = () => [], Folder = folder,
        });
        try
        {
            names.Start(new IndexSettings { IndexNtfsVolumes = false, Folders = [docs], DatabasePath = Path.Combine(dir.FullName, "Anything.db") });
            Assert.True(SpinWait.SpinUntil(() => names.State == IndexState.Ready, 30_000), "the names were not read");
            content.Start(names, settings);
            Assert.True(SpinWait.SpinUntil(() => content.Status is { Phase: ContentPhase.UpToDate, Total: 1 }, 30_000), $"{content.Status}");
            Assert.Contains(Directory.GetFiles(folder), f => !Closed(f));
            string drive = dir.FullName;
            using var use = new DriveUse(() => drive, () => content.ReleaseFiles(Wait), content.ReopenFiles);
            nint notify = 0;
            Assert.True(SpinWait.SpinUntil(() => (notify = use.Registration.Notify) != 0, 10_000));
            DriveUseTests.Send(use, notify, 0x8001); // Windows wants to eject the drive
            Assert.All(Directory.GetFiles(folder), f => Assert.True(Closed(f), f));
            DriveUseTests.Send(use, notify, 0x8002); // and doesn't
            Assert.True(SpinWait.SpinUntil(() => content.Status is { Phase: ContentPhase.UpToDate, Total: 1, Done: 1 }, 30_000), $"{content.Status}");
        }
        finally
        {
            content.Stop(TimeSpan.FromSeconds(5));
            names.Dispose();
            try { dir.Delete(true); } catch (IOException) { }
        }
    }

    static bool Closed(string file)
    {
        try { using var f = File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None); return true; }
        catch (IOException) { return false; }
    }
}
