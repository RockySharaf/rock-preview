using Anything.Core;
using Anything.Core.Search;

namespace Anything.Tests.Search;

public class QueryParserTests
{
    static string P(string q, SearchOptions? o = null) => QueryParser.Parse(q, o ?? new SearchOptions()).ToString()!;

    [Theory]
    [InlineData("", "ALL")]
    [InlineData("   ", "ALL")]
    [InlineData("a", "'a'")]
    [InlineData("a b", "AND('a','b')")]
    [InlineData("a|b", "OR('a','b')")]
    [InlineData("a | b", "OR('a','b')")]
    [InlineData("a|b c", "AND(OR('a','b'),'c')")]
    [InlineData("a b|c", "AND('a',OR('b','c'))")]
    [InlineData("!a b", "AND(NOT('a'),'b')")]
    [InlineData("!a|b", "OR(NOT('a'),'b')")]
    [InlineData("<a b>|c", "OR(AND('a','b'),'c')")]
    [InlineData("!<a|b>", "NOT(OR('a','b'))")]
    [InlineData("\"a b\"", "'a b'")]
    [InlineData("\"a|b<c>\"", "'a|b<c>'")]
    [InlineData("foo\" bar\"", "'foo bar'")]
    [InlineData("<a b", "AND('a','b')")]
    [InlineData("a>", "'a'")]
    [InlineData("\"abc", "'abc'")]
    [InlineData("a || b", "OR('a','b')")]
    [InlineData("| a |", "'a'")]
    [InlineData("<>", "ALL")]
    [InlineData(@"C:\Windows", @"'C:\Windows'")]
    [InlineData("foo!bar", "'foo!bar'")]
    public void Operators_and_grouping(string query, string expected) => Assert.Equal(expected, P(query));

    /// <summary>A file's text pasted into the search box by mistake: the box takes 32,767 characters.</summary>
    [Theory]
    [InlineData("<")]
    [InlineData("!")]
    [InlineData("case:")]
    [InlineData("file:")]
    [InlineData("<!case:")]
    public void Nesting_without_end_is_cut_off_instead_of_ending_the_app(string start)
    {
        string query = string.Concat(Enumerable.Repeat(start, 32_000 / start.Length)) + "a";
        P(query); // out of stack here ends the process: no exception to catch
        Assert.Null(new SearchEngine().Search(new FileIndex(), query, new SearchOptions(), SortKey.Name, false, CancellationToken.None).Error);
    }

    [Fact]
    public void Deep_nesting_that_somebody_could_have_typed_is_followed()
        => Assert.Equal("AND(NOT('a'),'b')", P(new string('<', 150) + "!a" + new string('>', 150) + " b"));

    [Theory]
    [InlineData("case:foo", "case:'foo'")]
    [InlineData("CASE:foo", "case:'foo'")]
    [InlineData("case:<a b>", "AND(case:'a',case:'b')")]
    [InlineData("case:ww:foo", "case:ww:'foo'")]
    [InlineData("diacritics:foo", "diacritics:'foo'")]
    [InlineData("path:foo", "path:'foo'")]
    [InlineData("nopath:foo", "nopath:'foo'")]
    [InlineData("wholeword:foo", "ww:'foo'")]
    [InlineData("nowildcards:a*", "nowildcards:'a*'")]
    [InlineData("regex:^a.*z$", "regex:'^a.*z$'")]
    [InlineData("regex:(a|b)", "regex:'(a|b)'")]
    [InlineData("<regex:a.b>", "regex:'a.b'")]
    [InlineData("<regex:a.b> c", "AND(regex:'a.b','c')")]
    [InlineData("case:!foo", "NOT(case:'foo')")]
    [InlineData("case:", "ALL")]
    [InlineData("file:", "file:")]
    [InlineData("files: foo", "AND(file:,'foo')")]
    [InlineData("folder:foo", "AND(folder:,'foo')")]
    [InlineData("folders:<a|b>", "AND(folder:,OR('a','b'))")]
    [InlineData("!file:", "NOT(file:)")]
    [InlineData("audio:", "audio:")]
    [InlineData("pic:cat", "AND(pic:,'cat')")]
    [InlineData("root:", "root:")]
    [InlineData("empty: dupe:", "AND(empty:,dupe:)")]
    public void Modifiers_and_restrictions(string query, string expected) => Assert.Equal(expected, P(query));

    [Theory]
    [InlineData("ext:mp3;wav", "ext:mp3;wav")]
    [InlineData("extension:mp3", "ext:mp3")]
    [InlineData("size:>1mb", "size:>1mb")]
    [InlineData("size:>=1mb", "size:>=1mb")]
    [InlineData("size:<1mb", "size:<1mb")]
    [InlineData("size:<=1mb", "size:<=1mb")]
    [InlineData("size:=1mb", "size:=1mb")]
    [InlineData("size:!=1mb", "size:!=1mb")]
    [InlineData("size:1mb..2mb", "size:1mb..2mb")]
    [InlineData("<size:>1mb>", "size:>1mb")]
    [InlineData("dm:today|dc:today", "OR(dm:today,dc:today)")]
    [InlineData("datemodified:2024", "dm:2024")]
    [InlineData("datecreated:2024", "dc:2024")]
    [InlineData("attributes:H", "attrib:H")]
    [InlineData("parent:\"C:\\Program Files\"", "parent:C:\\Program Files")]
    [InlineData("infolder:C:\\x", "parent:C:\\x")]
    [InlineData("nosubfolders:C:\\x", "parent:C:\\x")]
    [InlineData("parents:2", "depth:2")]
    [InlineData("!ext:txt", "NOT(ext:txt)")]
    [InlineData("ext:", "ext:")]
    [InlineData("unknownfn:abc", "'unknownfn:abc'")]
    public void Functions(string query, string expected) => Assert.Equal(expected, P(query));

    [Theory]
    [InlineData("quot:hi", "'\"hi'")]
    [InlineData("apos:", "'''")]
    [InlineData("amp:", "'&'")]
    [InlineData("lt:gt:", "'<>'")]
    [InlineData("default:", "'default:'")]
    public void Literal_macros(string query, string expected) => Assert.Equal(expected, P(query));

    [Fact]
    public void Global_options_become_term_defaults()
    {
        Assert.Equal("case:'foo'", P("foo", new SearchOptions { MatchCase = true }));
        Assert.Equal("'foo'", P("nocase:foo", new SearchOptions { MatchCase = true }));
        Assert.Equal("ww:'foo'", P("foo", new SearchOptions { MatchWholeWord = true }));
        Assert.Equal("path:'foo'", P("foo", new SearchOptions { MatchPath = true }));
        Assert.Equal("nopath:'foo'", P("nopath:foo", new SearchOptions { MatchPath = true }));
        Assert.Equal("diacritics:'foo'", P("foo", new SearchOptions { MatchDiacritics = true }));
    }

    [Fact]
    public void Regex_option_makes_whole_query_one_regex()
    {
        Assert.Equal("regex:'^a b|c$'", P("  ^a b|c$ ", new SearchOptions { Regex = true }));
    }

    [Fact]
    public void Filter_is_anded()
    {
        var node = QueryParser.ParseWithFilter("song", new SearchOptions { Filter = "ext:mp3;wav", Regex = false });
        Assert.Equal("AND('song',ext:mp3;wav)", node.ToString());
        var regexNode = QueryParser.ParseWithFilter("^s", new SearchOptions { Filter = "audio:", Regex = true });
        Assert.Equal("AND(regex:'^s',audio:)", regexNode.ToString());
    }

    static IEnumerable<TermFlags> FlagsOf(QueryNode node) => node switch
    {
        AndNode a => a.Children.SelectMany(FlagsOf),
        OrNode o => o.Children.SelectMany(FlagsOf),
        NotNode n => FlagsOf(n.Child),
        TextNode t => [t.Flags],
        FunctionNode f => [f.Flags],
        _ => [],
    };

    [Fact]
    public void Filter_is_read_with_plain_options_and_the_query_with_the_windows()
    {
        var window = new SearchOptions
        {
            MatchCase = true, MatchWholeWord = true, MatchPath = true,
            Filter = @"file: <""C:\a\"" | ""d:\B\""> parent:""C:\x""",
        };
        var node = Assert.IsType<AndNode>(QueryParser.ParseWithFilter("song", window));
        Assert.Equal(@"AND(case:ww:path:'song',file:,OR(diacritics:'C:\a\',diacritics:'d:\B\'),parent:C:\x)", node.ToString());
        Assert.Equal(new TermFlags(MatchCase: true, MatchDiacritics: false, WholeWord: true, PathMode.Path, Regex: false, Wildcards: true),
            Assert.IsType<TextNode>(node.Children[0]).Flags);
        var filter = node.Children.Skip(1).SelectMany(FlagsOf).ToList();
        Assert.Equal(4, filter.Count);
        Assert.All(filter, f => Assert.Equal(
            new TermFlags(MatchCase: false, MatchDiacritics: true, WholeWord: false, PathMode.Auto, Regex: false, Wildcards: true), f));

        // Regex on: the query is one regex, the filter stays plain text.
        var regex = QueryParser.ParseWithFilter("^s", window with { Regex = true, Filter = "ext:mp3 x" });
        Assert.Equal("AND(case:ww:path:regex:'^s',ext:mp3,diacritics:'x')", regex.ToString());
    }

    [Fact]
    public void Function_nodes_expose_operator_and_value()
    {
        var f = Assert.IsType<FunctionNode>(QueryParser.Parse("size:>=10kb", new SearchOptions()));
        Assert.Equal("size", f.Name);
        Assert.Equal(CompareOp.GreaterOrEqual, f.Op);
        Assert.Equal("10kb", f.Value);
    }

    // rockpreview-cli content:"annual report" arrives as content:annual report: Windows takes the quotes away.
    [Theory]
    [InlineData("content:annual report", "content:\"annual report\"")]
    [InlineData("!content:annual report", "!content:\"annual report\"")]
    [InlineData("!old draft", "!\"old draft\"")]
    [InlineData(@"parent:D:\My Photos", "parent:\"D:\\My Photos\"")]
    [InlineData("size:>1 mb", "size:>\"1 mb\"")]
    [InlineData("date-taken:last week", "date-taken:\"last week\"")]
    [InlineData("file:my docs", "file:\"my docs\"")]
    [InlineData("case:path:a b", "case:path:\"a b\"")]
    [InlineData("foo bar", "\"foo bar\"")]
    [InlineData(" ", "\" \"")] // names with a space
    [InlineData(@"C:\My Folder", "\"C:\\My Folder\"")] // a drive isn't a name:
    [InlineData("note: buy milk", "\"note: buy milk\"")] // nor is any other word
    // Query text already: no space, or quotes of its own.
    [InlineData("content:report", "content:report")]
    [InlineData("!draft", "!draft")]
    [InlineData("ext:jpg \"my photos\"", "ext:jpg \"my photos\"")]
    [InlineData("file: ", "file: ")]
    [InlineData("", "")]
    public void A_command_line_s_argument_gets_its_quotes_back_around_the_value(string argument, string term)
        => Assert.Equal(term, QueryParser.TermFromArgument(argument));

    [Fact]
    public void A_command_line_s_argument_searches_as_the_same_words_typed_with_quotes()
    {
        Assert.Equal("annual report", Assert.IsType<FunctionNode>(QueryParser.Parse(QueryParser.TermFromArgument("content:annual report"), new SearchOptions())).Value);
        Assert.IsType<NotNode>(QueryParser.Parse(QueryParser.TermFromArgument("!old draft"), new SearchOptions()));
        Assert.Equal(P("size:>\"1 mb\""), P(QueryParser.TermFromArgument("size:>1 mb")));
        Assert.Equal("'foo bar'", P(QueryParser.TermFromArgument("foo bar")));
    }
}
