using Anything.Core;
using Anything.Core.Search;

namespace Anything.Tests.Search;

public class SearchEngineTests : SearchTestBase
{
    const string Song = @"C:\Music\song.mp3", SongTwo = @"C:\Music\Song Two.MP3", Track = @"C:\Music\track.wav", Cafe = @"C:\Music\Café.flac";
    const string Report = @"C:\Docs\report.docx", Notes = @"C:\Docs\notes.txt", OldZip = @"C:\Docs\Archive\old.zip", Notes2 = @"C:\Docs\Archive\notes.txt";
    const string App = @"C:\Program Files\App\app.exe", Readme = @"C:\Program Files\App\readme";
    const string FooBar_ = @"D:\foo_bar.txt", FooBar = @"D:\foobar.txt", BarFoo = @"D:\bar foo.txt", Its = @"D:\it's.txt", Clip = @"D:\clip.mkv", Image = @"D:\image.PNG";

    // ---------------- basics ----------------

    [Fact]
    public void Empty_query_returns_all_live_entries()
    {
        Assert.Equal(Tree.Index.LiveCount, Run("").Ids.Length);
        Tree.Index.Remove(Tree.Id(@"C:\Docs\Archive"));
        var r = Find("");
        Assert.Equal(Tree.Index.LiveCount, r.Length);
        Assert.DoesNotContain(OldZip, r);
        Assert.DoesNotContain(@"C:\Docs\Archive", r);
    }

    [Fact]
    public void Plain_terms_are_case_insensitive_substrings_of_the_name()
    {
        AssertFinds("song", Song, SongTwo);
        AssertFinds("SONG", Song, SongTwo);
        AssertFinds("music", @"C:\Music");
        AssertFinds("zzz");
    }

    [Fact]
    public void And_or_not_grouping_quotes()
    {
        AssertFinds("song mp3", Song, SongTwo);
        AssertFinds("song | track", Song, SongTwo, Track);
        AssertFinds("song !two", Song);
        AssertFinds("<song | track> !wav", Song, SongTwo);
        AssertFinds("\"bar foo\"", BarFoo);
        AssertFinds("bar foo", FooBar_, FooBar, BarFoo);
        // OR binds tighter than AND: (foo | song) two
        AssertFinds("foo | song two", SongTwo);
        AssertFinds("!<a | e | o | u> file:", Clip, Its);
        AssertFinds("\"song | track\"");
    }

    [Fact]
    public void Wildcards_match_the_whole_name()
    {
        AssertFinds("*.mp3", Song, SongTwo);
        AssertFinds("*.mp");
        AssertFinds("s*.mp3", Song, SongTwo);
        AssertFinds("so?g.*", Song);
        AssertFinds("t*", Track);
        AssertFinds("*a*e*", App, Cafe, Image, @"C:\Docs\Archive", @"C:\Program Files", Readme);
        AssertFinds("nowildcards:*.mp3");
        AssertFinds(@"C:\Music\*.wav", Track);
        AssertFinds(@"*\archive\*", OldZip, Notes2);
    }

    [Fact]
    public void Backslash_switches_to_full_path_matching()
    {
        AssertFinds(@"music\", Song, SongTwo, Track, Cafe);
        AssertFinds(@"\docs\archive", @"C:\Docs\Archive", OldZip, Notes2);
        AssertFinds("path:archive", @"C:\Docs\Archive", OldZip, Notes2);
        AssertFinds(@"nopath:music\");
        AssertFinds("music", new SearchOptions { MatchPath = true }, @"C:\Music", Song, SongTwo, Track, Cafe);
        AssertFinds("nopath:music", new SearchOptions { MatchPath = true }, @"C:\Music");
        AssertFinds(@"C:\", AllFolders.Concat(new[] { Song, SongTwo, Track, Cafe, Report, Notes, OldZip, Notes2, App, Readme }).Where(p => p.StartsWith(@"C:")).ToArray());
    }

    [Fact]
    public void Case_modifiers_and_option()
    {
        AssertFinds("case:Song", SongTwo);
        AssertFinds("case:song", Song);
        AssertFinds("song", new SearchOptions { MatchCase = true }, Song);
        AssertFinds("nocase:song", new SearchOptions { MatchCase = true }, Song, SongTwo);
        AssertFinds("case:<Song | track>", SongTwo, Track);
    }

    [Fact]
    public void Diacritics_are_ignored_unless_requested()
    {
        AssertFinds("cafe", Cafe);
        AssertFinds("CAFÉ", Cafe);
        AssertFinds("diacritics:cafe");
        AssertFinds("diacritics:café", Cafe);
        AssertFinds("cafe", new SearchOptions { MatchDiacritics = true });
        AssertFinds("nodiacritics:cafe", new SearchOptions { MatchDiacritics = true }, Cafe);
        AssertFinds("caf?.flac", Cafe);
    }

    [Fact]
    public void Whole_word()
    {
        AssertFinds("ww:foo", FooBar_, BarFoo);
        AssertFinds("wholeword:bar", FooBar_, BarFoo);
        AssertFinds("foo", new SearchOptions { MatchWholeWord = true }, FooBar_, BarFoo);
        AssertFinds("nowholeword:foo", new SearchOptions { MatchWholeWord = true }, FooBar_, FooBar, BarFoo);
    }

    [Fact]
    public void Whole_word_needs_a_boundary_only_where_the_term_starts_or_ends_with_a_letter_or_digit()
    {
        const string Invoice = @"E:\invoice.pdf", Final = @"E:\report_final.docx", Inv = @"E:\inv-2024.pdf", Copy = @"E:\scan(1).png";
        const string Concat = @"E:\concatenate.txt", Cat = @"E:\cat.txt", Meeting = @"E:\会议记录2024.docx", Excel = @"E:\Excelファイル.xlsx";
        foreach (var f in new[] { Invoice, Final, Inv, Copy, Concat, Cat, Meeting, Excel }) Tree.File(f, 1);
        var ww = new SearchOptions { MatchWholeWord = true };

        AssertFinds(".pdf", ww, Invoice, Inv);
        AssertFinds("_final", ww, Final);
        AssertFinds("-2024", ww, Inv);
        AssertFinds("(1)", ww, Copy);
        AssertFinds("会议", ww, Meeting);
        AssertFinds("excel", ww, Excel);
        AssertFinds(@"e:\ .pdf", ww, Invoice, Inv); // a term starting with punctuation, as the README's "c:\projects\ .cs"
        // A term that starts and ends with a letter still needs boundaries on both sides.
        AssertFinds("cat", ww, Cat);
        AssertFinds("voice", ww);
        AssertFinds("2024", ww, Inv, Meeting); // Chinese runs straight into the digits, with no space
        AssertFinds("inv", ww, Inv);
    }

    [Fact]
    public void Whole_word_needs_no_boundary_only_in_scripts_written_without_spaces()
    {
        const string HebrewWord = @"E:\של.txt", HebrewLonger = @"E:\שלום.txt", ArabicWord = @"E:\من.txt", ArabicLonger = @"E:\منزل.txt";
        const string Super = @"E:\スーパー2024.pdf", Market = @"E:\スーパーmarket.png", Coffee = @"E:\コーヒー1.jpg";
        const string Thai = @"E:\สวัสดีครับ.txt", Korean = @"E:\회의록2024.docx", Chinese = @"E:\会议记录.docx";
        foreach (var f in new[] { HebrewWord, HebrewLonger, ArabicWord, ArabicLonger, Super, Market, Coffee, Thai, Korean, Chinese }) Tree.File(f, 1);
        var ww = new SearchOptions { MatchWholeWord = true };

        // Hebrew and Arabic are written with spaces: a term inside a longer word is not a whole word.
        AssertFinds("של", ww, HebrewWord);
        AssertFinds("من", ww, ArabicWord);
        AssertFinds("של", HebrewWord, HebrewLonger);
        // Japanese (with the long-vowel mark at the edge), Chinese, Thai and Korean need no boundary.
        AssertFinds("スーパー", ww, Super, Market);
        AssertFinds("コーヒー", ww, Coffee);
        AssertFinds("记录", ww, Chinese);
        AssertFinds("สวัสดี", ww, Thai);
        AssertFinds("회의", ww, Korean);
        AssertFinds("market", ww, Market);
    }

    [Fact]
    public void Regex_terms_and_errors()
    {
        AssertFinds("regex:^song", Song, SongTwo);
        AssertFinds("case:regex:^Song", SongTwo);
        AssertFinds(@"regex:\.(wav|flac)$", Track, Cafe);
        AssertFinds("<regex:^tr> wav", Track);
        AssertFinds(@"path:regex:\\music\\s", Song, SongTwo);
        AssertFinds(@"^s.*\.mp3$", new SearchOptions { Regex = true }, Song, SongTwo);
        AssertFinds("noregex:song", new SearchOptions { Regex = false }, Song, SongTwo);

        var bad = Run("regex:[abc");
        Assert.NotNull(bad.Error);
        Assert.Contains("regular expression", bad.Error);
        Assert.Empty(bad.Ids);
        Assert.NotNull(Run("(unclosed", new SearchOptions { Regex = true }).Error);
    }

    [Fact]
    public void File_and_folder_restrictions()
    {
        AssertFinds("folder:", AllFolders);
        AssertFinds("folders:<doc | mus>", @"C:\Docs", @"C:\Music");
        AssertFinds("file: notes", Notes, Notes2);
        AssertFinds("folder:a", @"C:\Docs\Archive", @"C:\Program Files", @"C:\Program Files\App");
        Assert.Equal(Tree.Index.LiveCount - AllFolders.Length, Find("files:").Length);
        AssertFinds("!file: !folder:");
    }

    // ---------------- thumbnails while searching ----------------

    static readonly SearchOptions Inside = new() { InsideFolders = true };

    [Fact]
    public void Inside_folders_finds_every_file_in_a_folder_found_and_no_folders()
    {
        // C:\Docs is found: its files and those in Archive below it come, the folders themselves don't.
        AssertFinds("docs", Inside, Report, Notes, OldZip, Notes2);
        AssertFinds("archive", Inside, OldZip, Notes2);
        // Files found by their own names come too, once each.
        AssertFinds("song", Inside, Song, SongTwo);
        AssertFinds("archive | notes", Inside, Notes, OldZip, Notes2);
        AssertFinds("empty", Inside);
        // Without it, the same search finds the folder.
        AssertFinds("archive", @"C:\Docs\Archive");
    }

    [Fact]
    public void Inside_folders_applies_the_filter_to_the_files()
    {
        AssertFinds("docs", Inside with { Filter = "zip:" }, OldZip);
        // A folder scope keeps the files inside it, while the query still finds the folder by its name.
        AssertFinds("archive | app", Inside with { Filter = @"""C:\Docs\""" }, OldZip, Notes2);
    }

    [Fact]
    public void Inside_folders_never_brings_in_a_whole_drive()
    {
        // C: and D: are found by their names, like App: only App's files come.
        AssertFinds("len:<=3", Inside, App, Readme);
    }

    [Fact]
    public void Inside_folders_with_presorted_order()
    {
        Engine.SortCacheThreshold = 1;
        Assert.Equal([Notes2, OldZip], Find("archive", Inside));
        Assert.Equal([OldZip, Notes2], Find("archive", Inside, SortKey.Name, descending: true));
    }

    // ---------------- slow regular expressions ----------------

    /// <summary>Matches "photo.jpg" at once, and tries every way to split a long run of letters that ends in a dash.</summary>
    const string SlowPattern = @"regex:^(\w+\.?)+$";

    static FileIndex NamesThatBacktrack(int slow)
    {
        var index = new FileIndex();
        int root = index.AddRoot("C:");
        index.Add("photo.jpg", root, FileAttributes.Archive, 1, 1, 1);
        for (int i = 0; i < slow; i++) index.Add($"IMG_20240101_123456789_HDR_edited{i}-", root, FileAttributes.Archive, 1, 1, 1);
        return index;
    }

    static SearchResults Search(FileIndex index, string query, CancellationToken ct = default)
        => new SearchEngine().Search(index, query, new SearchOptions(), SortKey.Name, false, ct);

    [Fact]
    public void A_regex_too_slow_for_the_names_stops_the_search_and_says_so()
    {
        var r = Search(NamesThatBacktrack(2_000), SlowPattern);
        Assert.Empty(r.Ids);
        Assert.Contains("too slow", r.Error);
        Assert.True(r.Elapsed < TimeSpan.FromSeconds(20), $"{r.Elapsed.TotalSeconds:F1} s"); // 2,000 names cost over 3 minutes
    }

    [Fact]
    public void A_name_a_regex_took_too_long_on_is_mentioned_and_the_others_are_found()
    {
        var index = NamesThatBacktrack(1);
        var r = Search(index, SlowPattern);
        Assert.Equal(["photo.jpg"], r.Ids.Select(index.Name));
        Assert.Contains("1 name", r.Error);
        Assert.Null(Search(index, @"regex:\.jpg$").Error);
    }

    [Fact]
    public void A_cancelled_search_ends_at_once_even_in_a_slow_regex()
    {
        var index = NamesThatBacktrack(2_000);
        using var cts = new CancellationTokenSource();
        var paths = new FolderPathCache(index);
        var ctx = new SearchContext(index, paths, DateTime.Now) { Cancellation = cts.Token };
        var matcher = new QueryCompiler(ctx, largeIndex: false).Compile(QueryParser.Parse(SlowPattern, new SearchOptions()));
        cts.Cancel();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int id = 1; id < index.Count; id++) Assert.False(matcher.IsMatch(id, ctx)); // up to 2,048 names between two checks before
        Assert.True(sw.ElapsedMilliseconds < 5_000, $"{sw.ElapsedMilliseconds} ms");
        Assert.ThrowsAny<OperationCanceledException>(() => Search(index, SlowPattern, cts.Token));
    }

    // ---------------- folders first ----------------

    static readonly SearchOptions FoldersFirst = new() { FoldersFirst = true };

    [Fact]
    public void Folders_first_puts_the_folders_found_before_the_files_each_in_order()
    {
        // "o" finds folders (Docs, Program Files, Music) and files; by name the folders come first, in name order too.
        var mixed = Find("o", sort: SortKey.Name);
        var first = Find("o", FoldersFirst, SortKey.Name);
        Assert.Equal(mixed.Order(), first.Order());
        var folders = first.TakeWhile(p => AllFolders.Contains(p)).ToArray();
        Assert.NotEmpty(folders);
        Assert.Equal(mixed.Where(p => AllFolders.Contains(p)), folders);
        Assert.Equal(mixed.Where(p => !AllFolders.Contains(p)), first.Skip(folders.Length));
        // Descending too: still folders first, each group descending.
        var down = Find("o", FoldersFirst, SortKey.Name, descending: true);
        Assert.Equal(folders.Reverse(), down.Take(folders.Length));
    }

    [Fact]
    public void Folders_first_with_presorted_order()
    {
        Engine.SortCacheThreshold = 1;
        var mixed = Find("o", sort: SortKey.Name);
        var first = Find("o", FoldersFirst, SortKey.Name);
        Assert.Equal(mixed.Where(p => AllFolders.Contains(p)).Concat(mixed.Where(p => !AllFolders.Contains(p))), first);
        // Everything (no query) with the cache's own order: the cache isn't changed by it.
        var all = Find("", sort: SortKey.Name);
        Find("", FoldersFirst, SortKey.Name);
        Assert.Equal(all, Find("", sort: SortKey.Name));
    }

    [Fact]
    public void Exact_files_by_folder_and_whole_name()
    {
        // What Home's recent files as thumbnails asks for: each file by its folder and its whole name, no look-alikes.
        string Exact(params string[] paths) => RecentFiles.Filter(paths);
        AssertFinds(Exact(Notes), Notes); // not the notes.txt in Archive
        AssertFinds(Exact(Notes, SongTwo), Notes, SongTwo);
        AssertFinds(Exact(@"C:\Docs\notes"));
        AssertFinds(Exact(@"C:\Music\notes.txt", Report), Report); // the names and folders of files here, but not one of them
        AssertFinds(Exact(Notes.ToUpperInvariant()), Notes);
        AssertFinds(Exact(Readme, FooBar_), Readme, FooBar_); // one without an extension
        AssertFinds("file: " + Exact(Readme, FooBar_, @"C:\Docs\a.b;c"), Readme, FooBar_); // one ext: can't be asked for
        AssertFinds($"<file: {Exact(Its, Image)}> pic:", Image);
        AssertFinds(Exact(Song), Song); // not "Song Two.MP3"
        AssertFinds(Exact(@"C:\Docs\Archive\old.zip"), OldZip);
        // With whole words on (the default now), and on a file whose name has regex characters in it.
        AssertFinds(Exact(Notes), new SearchOptions { MatchWholeWord = true }, Notes);
        AssertFinds(Exact(Its), Its);
    }

    // ---------------- functions ----------------

    [Fact]
    public void Ext_function()
    {
        AssertFinds("ext:mp3;wav", Song, SongTwo, Track);
        AssertFinds("ext:MP3", Song, SongTwo);
        AssertFinds("ext:.png", Image);
        AssertFinds("ext:fl*", Cafe);
        AssertFinds("ext: file:", Readme);
        AssertFinds("extension:zip", OldZip);
    }

    [Fact]
    public void Size_function_comparisons_ranges_constants()
    {
        AssertFinds("size:>1mb", Song, Cafe, OldZip);
        AssertFinds("size:>=1mb", Song, Cafe, OldZip, App);
        AssertFinds("size:<=3kb", SongTwo, Notes, Notes2, Readme, FooBar_, FooBar, BarFoo, Its, Clip, Image);
        AssertFinds("size:<1kb file: !parent:D:", Notes, Notes2, Readme);
        AssertFinds("size:1mb..10mb", App, Song);
        AssertFinds("size:1mb", App);
        AssertFinds("size:=5mb", Song);
        AssertFinds("size:!=1 parent:D:");
        AssertFinds("size:1kb-4kb", SongTwo);
        AssertFinds("size:1.5kb..3072", SongTwo);
        AssertFinds("size:0.5gb..");
        AssertFinds("size:..100 file: !parent:D:", Notes, Notes2, Readme);
        AssertFinds("size:empty", Notes);
        AssertFinds("size:tiny", SongTwo, Notes2, Readme, FooBar_, FooBar, BarFoo, Its, Clip, Image);
        AssertFinds("size:small", Track);
        AssertFinds("size:medium", Report, App);
        AssertFinds("size:large", Song);
        AssertFinds("size:huge", Cafe);
        AssertFinds("size:gigantic", OldZip);
        AssertFinds("size:unknown", AllFolders);
        AssertFinds("size:empty;gigantic", Notes, OldZip);
        Assert.NotNull(Run("size:abc").Error);
        Assert.Equal(Tree.Index.LiveCount, Find("size:").Length);
    }

    [Fact]
    public void Date_absolute_formats()
    {
        AssertFinds("dm:2024-05-15", Song);
        AssertFinds("dm:15/05/2024", Song);
        AssertFinds("dm:05/15/2024", Song);
        AssertFinds("dm:2024/05/15", Song);
        AssertFinds("dm:2024-05", Song, SongTwo, Track, App);
        AssertFinds("dm:2024", Song, SongTwo, Track, Cafe, Notes, App);
        AssertFinds("dm:2020", OldZip);
        AssertFinds("dm:\"2024-05-15 10\"", Song);
        AssertFinds("dm:2024-05-15T10:00", Song);
        AssertFinds("dm:2024-05-15T10:01");
        AssertFinds("datemodified:2023-06-01", Report);
        AssertFinds("dc:2024-01-01", Song, SongTwo);
        AssertFinds("datecreated:2023", Track, Cafe);
        Assert.NotNull(Run("dm:2024-13-01").Error);
        Assert.NotNull(Run("dm:notadate").Error);
    }

    [Theory]
    [InlineData("dm:0000-05")]
    [InlineData("dm:9999")]
    [InlineData("dm:9999-12")]
    [InlineData("dm:\u0662\u0660\u0662\u0663")] // 2023 in Arabic digits
    [InlineData("dm:last\u0663days")]
    [InlineData("size:\u0663kb")]
    public void A_date_or_size_that_cant_be_read_is_named(string query) => Assert.Contains("invalid value", Run(query).Error);

    [Fact]
    public void Date_comparisons_and_ranges_use_periods()
    {
        AssertFinds("dm:>2024-05-14", Song, App);
        AssertFinds("dm:>=2024-05-14", Song, SongTwo, App);
        AssertFinds("dm:<2024", Report, OldZip, Readme);
        AssertFinds("dm:<=2023", Report, OldZip, Readme);
        AssertFinds("dm:2024-04..2024-05", Cafe, Song, SongTwo, Track, App);
        AssertFinds("dm:2022..2023", Report, Readme);
        AssertFinds("dm:2024-05-14;2020", SongTwo, OldZip);
    }

    [Fact]
    public void Date_keywords()
    {
        AssertFinds("dm:today", Song);
        AssertFinds("dm:yesterday", SongTwo);
        AssertFinds("dm:tomorrow", App);
        AssertFinds("dm:thisweek", Song, SongTwo, App);
        AssertFinds("dm:lastweek", Track);
        AssertFinds("dm:nextweek");
        AssertFinds("dm:thismonth", Song, SongTwo, Track, App);
        AssertFinds("dm:lastmonth", Cafe);
        AssertFinds("dm:thisyear", Song, SongTwo, Track, Cafe, Notes, App);
        AssertFinds("dm:lastyear", Report);
        AssertFinds("dm:pastweek", Song, SongTwo, Track);
        AssertFinds("dm:pastmonth", Song, SongTwo, Track, Cafe);
        AssertFinds("dm:pastyear", Song, SongTwo, Track, Cafe, Notes, Report);
        AssertFinds("dm:last2weeks", Song, SongTwo, Track);
        AssertFinds("dm:past3days", Song, SongTwo);
        AssertFinds("dm:last3hours", Song);
        AssertFinds("dm:last10mins");
        AssertFinds("dm:next1day", App);
        AssertFinds("dm:may", Song, SongTwo, Track, App);
        AssertFinds("dm:april", Cafe);
        AssertFinds("dm:jan", Notes);
        AssertFinds("dm:>=yesterday", Song, SongTwo, App);
        AssertFinds("dm:unknown file:", Notes2, FooBar_, FooBar, BarFoo, Its, Clip, Image);
        AssertFinds("dc:thisyear", Song, SongTwo);
    }

    [Fact]
    public void Attributes()
    {
        AssertFinds("attrib:H", Notes);
        AssertFinds("attrib:R", OldZip);
        AssertFinds("attributes:S", App);
        AssertFinds("attrib:D", AllFolders);
        AssertFinds("attrib:HA", Notes);
        AssertFinds("attrib:RH");
        AssertFinds("!attrib:A", AllFolders);
        Assert.NotNull(Run("attrib:Q").Error);
    }

    [Fact]
    public void Parent_functions()
    {
        AssertFinds(@"parent:C:\Music", Song, SongTwo, Track, Cafe);
        AssertFinds(@"parent:c:\music\", Song, SongTwo, Track, Cafe);
        AssertFinds("infolder:\"C:\\Program Files\\App\"", App, Readme);
        AssertFinds(@"nosubfolders:C:\Docs", Report, Notes, @"C:\Docs\Archive");
        AssertFinds(@"parent:D:", DFiles.Append(@"D:\R&D").ToArray());
        AssertFinds(@"parent:D:\ file:", DFiles);
        AssertFinds(@"parent:C:\Nope");
    }

    [Fact]
    public void Name_shape_functions()
    {
        AssertFinds("startwith:song", Song, SongTwo);
        AssertFinds("case:startwith:Song", SongTwo);
        AssertFinds("endwith:.txt", Notes, Notes2, FooBar_, FooBar, BarFoo, Its);
        AssertFinds("endwith:o.txt", BarFoo);
        AssertFinds("len:7 file:", App, OldZip);
        AssertFinds("len:<=3", "C:", "D:", @"C:\Program Files\App", @"D:\R&D");
        AssertFinds("len:11..12", SongTwo, Report, FooBar_, BarFoo);
    }

    [Fact]
    public void Depth_and_root()
    {
        AssertFinds("depth:0", "C:", "D:");
        AssertFinds("depth:3", OldZip, Notes2, App, Readme);
        AssertFinds("parents:3", OldZip, Notes2, App, Readme);
        AssertFinds("depth:>=3 ext:txt", Notes2);
        var rootLevel = new[] { @"C:\Music", @"C:\Docs", @"C:\Empty", @"C:\Program Files", @"D:\R&D" }.Concat(DFiles).ToArray();
        AssertFinds("depth:1", rootLevel);
        AssertFinds("root:", rootLevel);
    }

    [Fact]
    public void Depth_of_folders_nested_without_end()
    {
        const int Levels = 20_000; // no program can open the last ones by path, but one folder in the other they can be made
        var index = new FileIndex();
        var ids = new List<int> { index.AddRoot("C:") };
        for (int i = 1; i <= Levels; i++) ids.Add(index.Add("d", ids[^1], FileAttributes.Directory, -1, 1, 1));
        var ctx = new SearchContext(index, new FolderPathCache(index), DateTime.Now);
        foreach (int level in new[] { 5, 3, Levels, Levels - 1, 0, 1, Levels / 2 }) Assert.Equal(level, ctx.Depth(ids[level]));
    }

    [Fact]
    public void Children_functions()
    {
        AssertFinds("empty:", @"C:\Empty", @"D:\R&D");
        AssertFinds("child:song", @"C:\Music");
        AssertFinds("child:*.exe", @"C:\Program Files\App");
        AssertFinds("child:app", @"C:\Program Files", @"C:\Program Files\App");
        AssertFinds("child:", AllFolders.Except([@"C:\Empty", @"D:\R&D"]).ToArray());
        AssertFinds("childcount:0", @"C:\Empty", @"D:\R&D");
        AssertFinds("childcount:4", "C:", @"C:\Music");
        AssertFinds("childcount:>=5", "D:");
        AssertFinds("childfilecount:2", @"C:\Docs", @"C:\Docs\Archive", @"C:\Program Files\App");
        AssertFinds("childfoldercount:1", @"C:\Docs", @"C:\Program Files", "D:");
        Tree.Index.Remove(Tree.Id(@"C:\Docs\Archive\old.zip"));
        Tree.Index.Remove(Tree.Id(@"C:\Docs\Archive\notes.txt"));
        AssertFinds("empty:", @"C:\Empty", @"D:\R&D", @"C:\Docs\Archive");
    }

    [Fact]
    public void Dupe_post_filter()
    {
        AssertFinds("dupe:", Notes, Notes2);
        AssertFinds("dupe: ext:txt", Notes, Notes2);
        AssertFinds("dupe: notes !archive\\");
        Tree.File(@"D:\SONG.MP3", 1);
        AssertFinds("dupe: *.mp3", Song, @"D:\SONG.MP3");
    }

    [Fact]
    public void A_cancelled_search_doesnt_compare_the_names_of_everything_it_found()
    {
        using var cts = new CancellationTokenSource();
        int[] ids = [Tree.Id(Notes), Tree.Id(Song), Tree.Id(Notes2)];
        Assert.Equal([ids[0], ids[2]], SearchEngine.DupeFilter(Tree.Index, ids, cts.Token));
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => SearchEngine.DupeFilter(Tree.Index, ids, cts.Token));
    }

    [Fact]
    public void Type_function()
    {
        AssertFinds("type:\"file folder\"", AllFolders);
        AssertFinds("type:\"Text Document\"", Notes, Notes2, FooBar_, FooBar, BarFoo, Its);
        AssertFinds("type:\"mp3 file\"", Song, SongTwo);
        AssertFinds("type:\"MKV File\"", Clip);
        AssertFinds("type:application", App);
    }

    [Fact]
    public void Macros()
    {
        AssertFinds("audio:", Song, SongTwo, Track, Cafe);
        AssertFinds("audio:song", Song, SongTwo);
        AssertFinds("zip:", OldZip);
        AssertFinds("doc:", Report, Notes, Notes2, FooBar_, FooBar, BarFoo, Its);
        AssertFinds("exe:", App);
        AssertFinds("pic:", Image);
        AssertFinds("video:", Clip);
        AssertFinds("!audio: path:music", @"C:\Music");
        AssertFinds("apos:", Its);
        AssertFinds("amp:", @"D:\R&D");
        AssertFinds("quot:");
        AssertFinds("lt: | gt:");
    }

    [Fact]
    public void Filter_is_anded_with_the_query()
    {
        AssertFinds("song", new SearchOptions { Filter = "ext:mp3" }, Song, SongTwo);
        AssertFinds("t", new SearchOptions { Filter = "audio:" }, SongTwo, Track);
        AssertFinds("", new SearchOptions { Filter = "folder:" }, AllFolders);
        AssertFinds("^s", new SearchOptions { Regex = true, Filter = "ext:mp3" }, Song, SongTwo);
        Assert.NotNull(Run("x", new SearchOptions { Filter = "size:bogus" }).Error);
    }

    [Fact]
    public void Filter_scopes_ignore_match_whole_words_and_match_case()
    {
        // The app's folder scopes: a name follows "C:\Docs\" (no word boundary), and the folder may be typed in another case.
        var strict = new SearchOptions { MatchWholeWord = true, MatchCase = true };
        AssertFinds("", strict with { Filter = @"file: ""c:\DOCS\""" }, Report, Notes, OldZip, Notes2);
        // parent: compares folders itself (ignoring case, diacritics kept), whatever the toggles: a guard, not the fix.
        AssertFinds("", strict with { Filter = @"file: parent:""c:\docs""" }, Report, Notes);
        AssertFinds("", strict with { Filter = @"file: <""c:\docs\archive\"" | ""C:\MUSIC\"">" }, OldZip, Notes2, Song, SongTwo, Track, Cafe);
        AssertFinds("", strict with { Filter = @"audio: ""c:\music\""" }, Song, SongTwo, Track, Cafe);
        AssertFinds("^s", strict with { Regex = true, Filter = @"""c:\music\""" }, Song);

        // The query itself keeps the window's options.
        AssertFinds("song", strict with { Filter = @"""c:\music\""" }, Song);
        // Whole words need no boundary after a trailing backslash, so a typed folder finds what is in it.
        AssertFinds(@"""C:\Docs\""", new SearchOptions { MatchWholeWord = true }, @"C:\Docs\Archive", Report, Notes, OldZip, Notes2);
        AssertFinds(@"""c:\DOCS\""", new SearchOptions { MatchCase = true });
        AssertFinds(@"""C:\Docs\""", new SearchOptions { MatchCase = true }, @"C:\Docs\Archive", Report, Notes, OldZip, Notes2);
    }

    [Fact]
    public void Filter_scopes_match_diacritics()
    {
        const string Accented = @"C:\Café\menu.txt", Plain = @"C:\Cafe\menu.txt";
        Tree.File(Accented, 1);
        Tree.File(Plain, 1);
        AssertFinds("", new SearchOptions { Filter = @"file: ""C:\cafe\""" }, Plain);
        AssertFinds("", new SearchOptions { Filter = @"file: ""c:\CAFÉ\""" }, Accented);
        AssertFinds("", new SearchOptions { Filter = @"file: parent:""C:\café""" }, Accented); // parent: as above: a guard
        AssertFinds("", new SearchOptions { Filter = @"file: nodiacritics:""C:\cafe\""" }, Plain, Accented);

        // The query itself ignores diacritics unless the window asks for them.
        AssertFinds(@"""C:\cafe\""", Plain, Accented);
        AssertFinds(@"""C:\cafe\""", new SearchOptions { MatchDiacritics = true }, Plain);
    }

    [Fact]
    public void Results_report_elapsed()
    {
        var r = Run("song");
        Assert.True(r.Elapsed > TimeSpan.Zero);
        Assert.Null(r.Error);
    }

    [Fact]
    public void Cancellation_throws()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            Engine.Search(Tree.Index, "song", new SearchOptions(), SortKey.Name, false, cts.Token));
    }

    [Fact]
    public async Task Search_holds_read_lock_without_deadlocking_writers()
    {
        var t = Task.Run(() => { for (int i = 0; i < 50; i++) Tree.Index.Add("x" + i, Tree.Id("D:"), FileAttributes.Archive, 1, 0, 0); });
        for (int i = 0; i < 50; i++) Run("x");
        await t;
        Assert.Equal(50, Find("startwith:x").Length);
    }
}
