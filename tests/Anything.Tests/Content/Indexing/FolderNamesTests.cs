using Anything.Core;
using Anything.Core.Content;
using Anything.Core.Content.Indexing;
using Anything.Core.Indexing;

namespace Anything.Tests.Content.Indexing;

/// <summary>
/// The name index has a folder's files under one name; the folders searched inside and left out can be written another way:
/// by a SUBST letter, or by a path that goes through a junction or a symbolic link. They count under every name they have.
/// </summary>
public class FolderNamesTests
{
    /// <summary>The drive letters and the links of a PC that isn't this one.</summary>
    sealed class Pc
    {
        public readonly List<DriveEntry> Letters = [Drive("C:"), Drive("D:")];
        public readonly Dictionary<string, string> Links = new(StringComparer.OrdinalIgnoreCase);

        static DriveEntry Drive(string letter) => new(letter + "\\", DriveKind.Fixed, "", "", true, null, null);
        public Pc Subst(string letter, string folder)
        {
            Remove(letter);
            Letters.Add(Drive(letter) with { SubstTarget = folder });
            return this;
        }
        public Pc Map(string letter, string share)
        {
            Remove(letter);
            Letters.Add(Drive(letter) with { Kind = DriveKind.Network, NetworkPath = share });
            return this;
        }
        public Pc Plug(string letter)
        {
            Remove(letter);
            Letters.Add(Drive(letter));
            return this;
        }
        public Pc Link(string folder, string target)
        {
            Links[folder] = target;
            return this;
        }
        public void Remove(string letter) => Letters.RemoveAll(d => d.Root == letter + "\\");

        public FolderNames Names(params string[] roots) => new(Letters, roots, Links.GetValueOrDefault);

        public Harness Session(ContentSettings settings, FakeStore? store = null, params (string Path, string Body)[] files)
        {
            var h = new Harness(settings, store, new ContentIndexOptions { Letters = () => [.. Letters], LinkTarget = Links.GetValueOrDefault });
            foreach (var (path, body) in files) h.File(path, body, body.Length + 10, 1000);
            h.Start();
            h.Settle();
            return h;
        }
    }

    static ContentSettings Inside(params string[] folders)
    {
        var s = Harness.DefaultSettings();
        s.Folders = [.. folders];
        return s;
    }

    static string[] Words(FakeStore store) => [.. store.Live().Select(d => d.Doc.Body).Order()];

    [Fact]
    public void A_folder_has_the_name_it_is_written_with_then_those_its_letter_and_the_links_on_its_way_give_it()
    {
        var pc = new Pc().Subst("S:", @"C:\Work").Map("Z:", @"\\nas\jobs").Link(@"C:\Users", @"D:\Users").Link(@"D:\Users\Me\Documents", @"C:\Docs")
            .Link(@"C:\Work\Shared", @"\\nas\jobs\Shared");
        var names = pc.Names("C:", "D:");
        Assert.Equal([@"C:\Work\Jobs"], names.Of(@"C:\Work\Jobs"));
        Assert.Equal([@"S:\Jobs", @"C:\Work\Jobs"], names.Of(@"S:\Jobs"));
        Assert.Equal([@"S:\", @"C:\Work"], names.Of(@"S:\"));
        Assert.Equal([@"C:\Users\Me\Documents\Letters", @"D:\Users\Me\Documents\Letters", @"C:\Docs\Letters"], names.Of(@"C:\Users\Me\Documents\Letters"));
        Assert.Equal([@"Z:\Clients", @"\\nas\jobs\Clients"], names.Of(@"Z:\Clients"));
        Assert.Equal([@"S:\Shared\2026", @"C:\Work\Shared\2026", @"\\nas\jobs\Shared\2026"], names.Of(@"S:\Shared\2026"));
        Assert.Equal([@"%NOWHERE%\x"], names.Of(@"%NOWHERE%\x"));

        // The folders searched by name go by another name themselves: S:\Jobs, and Z: for the share.
        names = pc.Names(@"S:\Jobs", "Z:");
        Assert.Equal([@"C:\Work\Jobs\2026", @"S:\Jobs\2026"], names.Of(@"C:\Work\Jobs\2026"));
        Assert.Equal([@"C:\Work", @"S:\Jobs"], names.Of(@"C:\Work"));
        Assert.Equal([@"C:\Worker"], names.Of(@"C:\Worker"));
        Assert.Equal([@"\\nas\jobs\Clients", @"Z:\Clients"], names.Of(@"\\nas\jobs\Clients"));

        Assert.Equal([@"S:/Jobs/*/Private", @"C:\Work\Jobs\*\Private"], FolderNames.OfRule("S:/Jobs/*/Private", pc.Names("C:").Of));
        Assert.Equal([@"S:\Old*", @"C:\Work\Old*"], FolderNames.OfRule(@"S:\Old*", f => f == "S:" ? ["S:", @"C:\Work"] : [f]));
        Assert.Equal([@"*\Backup\*"], FolderNames.OfRule(@"*\Backup\*", pc.Names("C:").Of));
    }

    [Theory]
    [InlineData(@"S:\Jobs", @"C:\Work\Jobs")]                       // a SUBST letter
    [InlineData(@"S:\", @"C:\Work")]
    [InlineData(@"C:\Users\Me\Documents", @"D:\Docs")]             // Documents, moved to another drive with a junction
    [InlineData(@"C:\Home\Me\Notes", @"D:\Home\Me\Notes")]         // every user's folder moved
    [InlineData(@"D:\Desk", @"C:\Work\Desk")]                      // a link that is written with the letter
    public void A_folder_searched_inside_is_read_where_it_is(string written, string real)
    {
        var pc = new Pc().Subst("S:", @"C:\Work").Link(@"C:\Users\Me\Documents", @"D:\Docs").Link(@"C:\Home", @"D:\Home").Link(@"D:\Desk", @"S:\Desk");
        using var h = pc.Session(Inside(written), null, (real + @"\Deep\plan.txt", "aardvark"), (real + " 2\\other.txt", "bison"), (@"C:\Elsewhere\no.txt", "caribou"));
        Assert.Equal(["aardvark"], Words(h.Store));
        Assert.Equal(h.Id(real + @"\Deep\plan.txt"), h.BoundId(real + @"\Deep\plan.txt"));
    }

    [Theory]
    [InlineData(@"S:\Private")]
    [InlineData(@"D:\Link\Private")]
    [InlineData(@"S:\*vate")]
    [InlineData(@"D:\Link\Priv*")]
    public void A_folder_left_out_is_left_out_whichever_way_it_is_written(string leftOut)
    {
        var pc = new Pc().Subst("S:", @"C:\Work").Link(@"D:\Link", @"C:\Work");
        foreach (var inside in (string[])[@"C:\Work", @"S:\", @"D:\Link"])
        {
            var s = Inside(inside);
            s.ExcludeFolders = [leftOut];
            using var h = pc.Session(s, null, (@"C:\Work\plan.txt", "aardvark"), (@"C:\Work\Private\diary.txt", "bison"));
            Assert.Equal(["aardvark"], Words(h.Store));
        }
    }

    [Fact]
    public void A_folder_searched_by_name_through_a_letter_is_read_inside_by_the_path_it_really_has()
    {
        // C: isn't searched by name; S:\Jobs, picked by its letter, is.
        var pc = new Pc().Subst("S:", @"C:\Work");
        foreach (var (inside, words) in ((string, string[])[])[(@"C:\Work\Jobs\2026", ["aardvark"]), (@"C:\Work", ["aardvark", "bison"]), (@"C:\Worker", [])])
        {
            using var h = new Harness(Inside(inside), null, new ContentIndexOptions { Letters = () => [.. pc.Letters], LinkTarget = pc.Links.GetValueOrDefault });
            h.Root(@"S:\Jobs");
            h.File(@"S:\Jobs\2026\plan.txt", "aardvark");
            h.File(@"S:\Jobs\2025\plan.txt", "bison");
            h.Start();
            h.Settle();
            Assert.Equal(words, Words(h.Store));
        }
    }

    [Fact]
    public void A_letter_made_after_the_start_is_followed_and_so_is_what_it_shows_next()
    {
        var pc = new Pc();
        using var h = pc.Session(Inside(@"S:\Jobs"), null, (@"C:\Work\Jobs\plan.txt", "aardvark"), (@"C:\Other\Jobs\plan.txt", "bison"));
        Assert.Empty(Words(h.Store));
        pc.Subst("S:", @"C:\Work");
        h.Settle();
        Assert.Equal(["aardvark"], Words(h.Store));

        // subst /d and subst again, between two looks: other folders have the letter now.
        pc.Subst("S:", @"C:\Other");
        h.Settle();
        Assert.Equal(["bison"], Words(h.Store));

        // A drive of its own takes the letter, and goes: neither folder is S:\Jobs any more.
        pc.Plug("S:");
        h.Settle();
        Assert.Empty(Words(h.Store));
        pc.Remove("S:");
        h.Settle();
        Assert.Empty(Words(h.Store));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the store was made anew (Rebuild) in the first session
    public void A_letter_not_there_yet_at_a_start_keeps_the_words_read_through_it(bool rebuilt)
    {
        // Both letters are made by a script at sign-in, sometimes after the app has started. The share is searched by its own name.
        var pc = new Pc().Subst("S:", @"C:\Work").Map("Z:", @"\\nas\jobs");
        (string, string)[] files = [(@"C:\Work\Jobs\plan.txt", "aardvark"), (@"\\nas\jobs\Clients\list.txt", "bison"), (@"\\nas\jobs\no.txt", "caribou")];
        var settings = Inside(@"S:\Jobs", @"Z:\Clients");
        var one = pc.Session(settings, null, files);
        var store = one.Store;
        if (rebuilt)
        {
            one.Content.Rebuild();
            one.Settle();
        }
        Assert.Equal(["aardvark", "bison"], Words(store));
        one.Dispose();

        pc.Remove("S:");
        pc.Remove("Z:");
        using var two = pc.Session(settings, store, files);
        two.Pass(60_000, step: 10_000);
        Assert.Equal(["aardvark", "bison"], Words(store));
        Assert.Equal(0, two.Files.Reads);
        pc.Subst("S:", @"C:\Work").Map("Z:", @"\\nas\jobs");
        two.Settle();
        Assert.Equal(["aardvark", "bison"], Words(store));
        Assert.Equal(0, two.Files.Reads);

        // Taken off the list while its letter is away: gone at once, as ever.
        pc.Remove("S:");
        two.Content.Apply(Inside(@"Z:\Clients"));
        two.Settle();
        Assert.Equal(["bison"], Words(store));
    }

    [Fact]
    public void The_count_of_files_to_read_inside_goes_by_the_same_names()
    {
        var pc = new Pc().Subst("S:", @"C:\Work").Link(@"C:\Users\Me\Documents", @"D:\Docs");
        var index = new FileIndex();
        int c = index.AddRoot("C:"), d = index.AddRoot("D:");
        int work = index.Add("Work", c, FileAttributes.Directory, -1, 0, 0), docs = index.Add("Docs", d, FileAttributes.Directory, -1, 0, 0);
        int secret = index.Add("Private", work, FileAttributes.Directory, -1, 0, 0);
        for (int i = 0; i < 3; i++) index.Add($"w{i}.pdf", work, FileAttributes.Archive, 1000, 1, 0);
        for (int i = 0; i < 4; i++) index.Add($"d{i}.pdf", docs, FileAttributes.Archive, 1000, 1, 0);
        for (int i = 0; i < 5; i++) index.Add($"p{i}.pdf", secret, FileAttributes.Archive, 1000, 1, 0);
        index.Add("out.pdf", d, FileAttributes.Archive, 1000, 1, 0);
        var s = Inside(@"S:\", @"C:\Users\Me\Documents");
        s.ExcludeFolders = [@"S:\Private"];
        var census = ContentEstimator.CountIndex(index, s, allRootsInScope: false, CancellationToken.None, roots => pc.Names([.. roots]));
        Assert.Equal(7, census.Kinds[ContentKind.Pdf].Files);
    }

    [Fact]
    public void The_letters_of_this_pc_are_told_without_asking_a_drive()
    {
        var letters = VolumeKeys.Letters(shares: false);
        string system = Path.GetPathRoot(Environment.SystemDirectory)!;
        var drive = Assert.Single(letters, l => l.Root == system.ToUpperInvariant());
        Assert.Equal(DriveKind.Fixed, drive.Kind);
        Assert.Null(drive.SubstTarget);
        Assert.Equal(letters, VolumeKeys.Letters(shares: false)); // the same when nothing changed: what the follower looks at
        // The system folder has one name.
        Assert.Equal([Environment.SystemDirectory], new FolderNames(letters, [system[..2]]).Of(Environment.SystemDirectory));
    }

    [Fact]
    public void A_junction_on_this_disk_is_followed()
    {
        string temp = Directory.CreateTempSubdirectory("anything-names-").FullName;
        string link = Path.Combine(temp, "link"), real = Path.Combine(temp, "real");
        try
        {
            Directory.CreateDirectory(Path.Combine(real, "Docs"));
            using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{real}\"")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!)
                p.WaitForExit();
            Assert.True(Directory.Exists(Path.Combine(link, "Docs")));
            Assert.Equal([Path.Combine(link, "Docs"), Path.Combine(real, "Docs")], new FolderNames(VolumeKeys.Letters(shares: false), []).Of(Path.Combine(link, "Docs")));
        }
        finally
        {
            try { Directory.Delete(link); } catch (IOException) { } // the link first: deleting the folder can't reach through it then
            Directory.Delete(temp, true);
        }
    }
}
