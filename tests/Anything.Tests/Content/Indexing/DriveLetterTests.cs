using Anything.Core;
using Anything.Core.Content;
using Anything.Core.Content.Indexing;

namespace Anything.Tests.Content.Indexing;

/// <summary>
/// A drive letter stands for the drive that is there now: the next USB stick on E: is another volume, whose files and
/// stored text are never taken for the first one's.
/// </summary>
public class DriveLetterTests
{
    const string Me = @"C:\Users\Me";

    /// <summary>Sticks that take turns on E: (0 = none there), as VolumeKeys.For names them, and what each of them holds.</summary>
    sealed class Sticks
    {
        public int There = 1;
        readonly Dictionary<int, Dictionary<string, (string Body, long Size, long Modified)>> _files = [];

        public static string Key(int stick) => $"vol:{{E0E0E0E0-0000-0000-0000-00000000000{stick}}}";

        public (string, string, string) Resolve(string path)
        {
            string p = path.TrimEnd('\\');
            if (!p.StartsWith("E:", StringComparison.OrdinalIgnoreCase)) return Harness.Resolve(path);
            string rest = p.Length > 2 ? p[2..].Trim('\\') : "";
            return (There > 0 ? Key(There) : "path:E:", rest, @"E:\");
        }

        /// <summary>Writes a file on a stick (seen by the index and the disk once the stick is put in).</summary>
        public void Put(int stick, string path, string body, long modified)
        {
            if (!_files.TryGetValue(stick, out var files)) _files[stick] = files = new(StringComparer.OrdinalIgnoreCase);
            files[path] = (body, body.Length + 10, modified);
        }

        public Harness Session(ContentSettings settings, FakeStore? store = null)
        {
            var h = new Harness(settings, store, new ContentIndexOptions { VolumeResolver = Resolve });
            h.Folder(Me);
            if (There > 0) In(h, There);
            h.Start();
            h.Settle();
            return h;
        }

        /// <summary>A stick is put in: a new root entry with its files.</summary>
        public void In(Harness h, int stick)
        {
            There = stick;
            h.Folder("E:");
            h.Gate.Set("E:", RootStatus.Ready);
            foreach (var (path, f) in _files.GetValueOrDefault(stick) ?? []) h.File(path, f.Body, f.Size, f.Modified);
        }

        /// <summary>The stick is taken out: its root goes with everything below it.</summary>
        public void Out(Harness h)
        {
            There = 0;
            h.Index.Remove(h.Id("E:"));
            foreach (var path in h.Under("E:").Append("E:").ToList())
            {
                h.Files.Remove(path);
                h.Forget(path);
            }
            h.Gate.Set("E:", (RootGateState?)null);
            h.Index.RaiseChanged();
        }
    }

    static ContentSettings WithE()
    {
        var s = Harness.DefaultSettings();
        s.Folders = [Me, @"E:\"];
        return s;
    }

    static string[] Bodies(FakeStore store, int stick) => [.. store.Live().Where(d => store.VolumeKey(d.Row.Volume) == Sticks.Key(stick)).Select(d => d.Doc.Body).Order()];

    static Sticks Two()
    {
        var sticks = new Sticks();
        sticks.Put(1, @"E:\Docs\only first.txt", "aardvark", 1000);
        sticks.Put(1, @"E:\Docs\both.txt", "bison of the first", 1001);
        sticks.Put(2, @"E:\Docs\both.txt", "bison of the second", 2001);
        sticks.Put(2, @"E:\Docs\only second.txt", "caribou", 2002);
        return sticks;
    }

    static readonly string[] First = ["aardvark", "bison of the first"], Second = ["bison of the second", "caribou"];

    /// <summary>The FileIndex id a document is bound to in what searches see (-1 = none).</summary>
    static int Bound(Harness h, ulong key)
    {
        using var view = h.Content.AcquireView();
        return view?.Store.Find(key) is { } doc && h.Content.MapFor(h.Index, view) is { } map ? map.FileId(view.Store.Segments[doc.Segment].Id, doc.Doc) : -1;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the ids moved (a Compact) between the sticks
    public void The_next_stick_on_the_letter_is_read_as_its_own_volume_and_the_first_ones_text_stays(bool compact)
    {
        var sticks = Two();
        using var h = sticks.Session(WithE());
        Assert.Equal(First, Bodies(h.Store, 1));

        sticks.Out(h);
        h.Settle();
        if (compact) h.Compact();
        sticks.In(h, 2);
        h.Settle();
        h.Pass(60_000, step: 10_000);
        Assert.Equal(First, Bodies(h.Store, 1));
        Assert.Equal(Second, Bodies(h.Store, 2));

        // The first one again: its documents are found by its own keys, and nothing is read again.
        int reads = h.Files.Reads;
        sticks.Out(h);
        h.Settle();
        if (compact) h.Compact();
        sticks.In(h, 1);
        h.Settle();
        Assert.Equal(reads, h.Files.Reads);
        Assert.Equal(First, Bodies(h.Store, 1));
        Assert.Equal(Second, Bodies(h.Store, 2));
        Assert.True(h.Follower.Roots.TryKeyOf(@"E:\Docs\both.txt", out ulong key, out _, out _, out _));
        Assert.Equal(ContentKeys.Of(Sticks.Key(1), @"Docs\both.txt"), key);
        Assert.Equal(h.Id(@"E:\Docs\both.txt"), Bound(h, key));
    }

    [Fact]
    public void Sticks_swapped_between_two_looks_at_the_index_are_told_apart()
    {
        // The first stick's entries go and the second's come in one step of the follower.
        var sticks = Two();
        using var h = sticks.Session(WithE());
        sticks.Out(h);
        sticks.In(h, 2);
        h.Settle();
        Assert.Equal(First, Bodies(h.Store, 1));
        Assert.Equal(Second, Bodies(h.Store, 2));
    }

    [Fact]
    public void A_big_stick_put_in_for_another_is_told_apart_by_the_one_volume_reconcile_too()
    {
        var sticks = Two();
        using var h = sticks.Session(WithE());
        h.Follower.MaxTouched = 3;
        sticks.Out(h);
        sticks.In(h, 2);
        h.Settle();
        Assert.Equal(First, Bodies(h.Store, 1));
        Assert.Equal(Second, Bodies(h.Store, 2));
    }

    [Fact]
    public void A_start_with_the_second_stick_in_keeps_the_text_of_the_first()
    {
        var sticks = Two();
        var one = sticks.Session(WithE());
        var store = one.Store;
        one.Dispose();

        sticks.There = 2;
        using (var two = sticks.Session(WithE(), store))
        {
            two.Pass(60_000, step: 10_000);
            Assert.Equal(First, Bodies(store, 1));
            Assert.Equal(Second, Bodies(store, 2));
        }

        sticks.There = 1;
        using var three = sticks.Session(WithE(), store);
        Assert.Equal(0, three.Files.Reads);
        Assert.Equal(First, Bodies(store, 1));
        Assert.Equal(Second, Bodies(store, 2));
    }

    [Fact]
    public void A_letter_taken_out_of_the_folders_loses_the_text_of_every_stick_that_had_it()
    {
        var sticks = Two();
        using var h = sticks.Session(WithE());
        sticks.Out(h);
        sticks.In(h, 2);
        h.Settle();
        h.Content.Apply(Harness.DefaultSettings());
        h.Settle();
        Assert.Empty(Bodies(h.Store, 1));
        Assert.Empty(Bodies(h.Store, 2));
    }

    [Fact]
    public void A_folder_kept_while_its_stick_is_away_at_start_keeps_its_text_and_reads_nothing_when_it_is_back()
    {
        // "Also search these folders" keeps E:\Docs in the index while its stick is away (offline).
        var sticks = Two();
        var settings = Harness.DefaultSettings();
        settings.Folders = [Me, @"E:\Docs"];
        var options = new ContentIndexOptions { VolumeResolver = sticks.Resolve };
        Harness Session(FakeStore? store, bool away)
        {
            var h = new Harness(settings, store, options);
            h.Folder(Me);
            h.Root(@"E:\Docs");
            h.File(@"E:\Docs\only first.txt", "aardvark", 18, 1000);
            h.File(@"E:\Docs\both.txt", "bison of the first", 28, 1001);
            if (away) h.Gate.Set(@"E:\Docs", RootStatus.Offline);
            h.Start();
            h.Settle();
            return h;
        }
        var one = Session(null, away: false);
        var store = one.Store;
        Assert.Equal(First, Bodies(store, 1));
        one.Dispose();

        sticks.There = 0;
        using var two = Session(store, away: true);
        two.Pass(60_000, step: 10_000);
        Assert.Equal(First, Bodies(store, 1));
        Assert.Equal(0, two.Files.Reads);
        // Still bound: a search inside files finds them while the stick is away.
        Assert.Equal(two.Id(@"E:\Docs\both.txt"), Bound(two, ContentKeys.Of(Sticks.Key(1), @"Docs\both.txt")));

        // Back: scanned again under a new root entry.
        sticks.There = 1;
        two.Index.Remove(two.Id(@"E:\Docs"));
        foreach (var path in two.Under(@"E:\Docs").ToList()) two.Forget(path);
        two.Root(@"E:\Docs");
        two.Gate.Set(@"E:\Docs", RootStatus.Ready);
        two.Readd(@"E:\Docs\only first.txt");
        two.Readd(@"E:\Docs\both.txt");
        two.Settle();
        Assert.Equal(0, two.Files.Reads);
        Assert.Equal(First, Bodies(store, 1));
        Assert.Equal(2, store.Live().Count);
    }

    [Fact]
    public void A_share_that_goes_by_its_letter_from_now_on_keeps_its_words_and_is_read_on()
    {
        // Mapped as Z: too. The letter wasn't there at first, so the names had the share's own name; then the same entries go by Z:.
        const string Share = @"\\nas\jobs";
        var s = Harness.DefaultSettings();
        s.ReadNetworkDrives = true;
        using var h = new Harness(s, options: new ContentIndexOptions
        {
            VolumeResolver = p => p.StartsWith("Z:", StringComparison.OrdinalIgnoreCase)
                ? (@"unc:\\NAS\JOBS", p.Length > 2 ? p[2..].Trim('\\') : "", @"Z:\")
                : Harness.Resolve(p),
        });
        h.File(Share + @"\a.txt", "first");
        h.Start();
        h.Settle();
        h.Gate.Set(Share, RootStatus.Offline);
        h.File(Share + @"\b.txt", "second");
        h.Settle();
        Assert.Equal((ContentPhase.Paused, 1, 2), (h.Content.Status.Phase, h.Content.Status.Done, h.Content.Status.Total));

        foreach (string name in new[] { "a.txt", "b.txt" }) h.Files.Move(Share + "\\" + name, @"Z:\" + name);
        h.Index.Rename(h.Id(Share), "Z:", FileIndex.NoParent); // the gate knows nothing of the old name now: away for good
        h.Settle();
        Assert.Equal((ContentPhase.UpToDate, 2, 2), (h.Content.Status.Phase, h.Content.Status.Done, h.Content.Status.Total));
        Assert.Equal([Share + @"\a.txt", @"Z:\b.txt"], h.Files.ReadPaths);
        Assert.Equal(("first", "second"), (h.Doc(Share + @"\a.txt")!.Body, h.Doc(Share + @"\b.txt")!.Body));
        Assert.Equal(h.Id(Share + @"\a.txt"), h.BoundId(Share + @"\a.txt"));

        // The other way round: the letter is given up, and the share is indexed by its own name.
        h.Index.Rename(h.Id(Share), Share, FileIndex.NoParent);
        h.Gate.Set("Z:", RootStatus.Offline);
        h.Gate.Set(Share, RootStatus.Ready);
        foreach (string name in new[] { "a.txt", "b.txt" }) h.Files.Move(@"Z:\" + name, Share + "\\" + name);
        h.Change(Share + @"\a.txt", "edited");
        h.Settle();
        Assert.Equal("edited", h.Doc(Share + @"\a.txt")!.Body);
        Assert.Equal(ContentPhase.UpToDate, h.Content.Status.Phase);
    }
}
