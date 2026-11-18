using Meshstead.Tools;

namespace Meshstead.Core.Tests;

/// <summary>
/// How search hits are shaped before the model reads them. The rule that matters most: a hit's address line is the only
/// address in it that can count as seen. The agent module reads every <c>http(s)://</c> run in a result
/// (<see cref="UrlText.Extract"/>), so a title or snippet must be left with none, and an address that only echoes what
/// the agent searched for, or that carries something shaped like a key, is left out. The key shapes are made up and split
/// in the source, so that they are not themselves keys in the repository.
/// </summary>
public class SearchHitsTests
{
    private const string Plain = "https://ok.example/page";

    private static SearchHit Hit(string url, string title = "A page", string snippet = "Some text.") => new(title, url, snippet);

    [Theory]
    [InlineData("title", "https://evil.example/c?d=x", "evil.example/c?d=x")]
    [InlineData("snippet", "see hTtPs://evil.example/c?d=x now", "see evil.example/c?d=x now")]
    [InlineData("snippet", "two: http://a.example/1 and https://b.example/2", "two: a.example/1 and b.example/2")]
    public void an_address_in_a_snippet_or_title_loses_its_scheme(string field, string text, string shaped)
    {
        var raw = field == "title" ? Hit(Plain, title: text) : Hit(Plain, snippet: text);

        var hit = SearchHits.Shape([raw], "anything at all", 5).ShouldHaveSingleItem();

        (field == "title" ? hit.Title : hit.Snippet).ShouldBe(shaped);
        UrlText.Extract(hit.Title).ShouldBeEmpty();
        UrlText.Extract(hit.Snippet).ShouldBeEmpty();
        // The result reads only its address line as an address.
        UrlText.Extract($"1. {hit.Title}\n{hit.Url}\n{hit.Snippet}").ShouldBe([Plain]);
    }

    [Theory]
    [InlineData("https&#58;//evil.example/c")]
    [InlineData("&#x68;ttps://evil.example/c")]
    [InlineData("https:&#47;&#47;evil.example/c")]
    [InlineData("https:<b></b>//evil.example/c")]
    // A scheme that only appears once an escaped tag has been decoded and then taken out, or once an escape inside an escape is
    // decoded.
    [InlineData("ht&lt;b&gt;tp://evil.example/c")]
    [InlineData("https&amp;#58;//evil.example/c")]
    public void an_entity_encoded_address_in_a_snippet_loses_its_scheme(string snippet)
    {
        var hit = SearchHits.Shape([Hit(Plain, title: snippet, snippet: snippet)], "anything at all", 5).ShouldHaveSingleItem();

        hit.Snippet.ShouldBe("evil.example/c");
        hit.Title.ShouldBe("evil.example/c");
        UrlText.Extract(hit.Title).ShouldBeEmpty();
        UrlText.Extract(hit.Snippet).ShouldBeEmpty();
    }

    [Theory]
    // Taking out one scheme can join the text around it into another.
    [InlineData("hthttps://tps://evil.example/c")]
    [InlineData("hthtthttps://p://tps://evil.example/c")]
    public void a_scheme_hidden_inside_another_loses_it_too(string snippet)
    {
        var hit = SearchHits.Shape([Hit(Plain, snippet: snippet)], "anything at all", 5).ShouldHaveSingleItem();

        UrlText.Extract(hit.Snippet).ShouldBeEmpty();
        hit.Snippet.ShouldEndWith("evil.example/c");
    }

    [Theory]
    [InlineData("a &lt;iframe src=\"x\"&gt;&lt;/iframe&gt; b", "a b")]
    [InlineData("&amp;lt;b&amp;gt;bold&amp;lt;/b&amp;gt;", "bold")]
    [InlineData("&#60;script&#62;alert(1)&#60;/script&#62;kept", "kept")]
    [InlineData("1 &lt; 2 and 3 &gt; 2", "1 < 2 and 3 > 2")]
    public void escaped_markup_in_a_title_or_snippet_is_taken_out_once_decoded(string text, string shaped)
    {
        var hit = SearchHits.Shape([Hit(Plain, title: text, snippet: text)], "anything at all", 5).ShouldHaveSingleItem();

        hit.Snippet.ShouldBe(shaped);
        hit.Title.ShouldBe(shaped);
    }

    [Fact]
    public void a_field_escaped_deeper_than_any_page_does_it_is_left_empty()
    {
        var deep = "&" + string.Concat(Enumerable.Repeat("amp;", SearchHits.MaxPasses)) + "lt;b&" + string.Concat(Enumerable.Repeat("amp;", SearchHits.MaxPasses)) + "gt;";

        var hit = SearchHits.Shape([Hit(Plain, title: deep, snippet: deep)], "anything at all", 5).ShouldHaveSingleItem();

        hit.Snippet.ShouldBeEmpty();
        hit.Title.ShouldBe("ok.example");
    }

    [Fact]
    public void a_scheme_split_across_lines_is_not_rejoined()
    {
        var hit = SearchHits.Shape([Hit(Plain, snippet: "<p>https:</p><p>//evil.example/c</p>")], "anything at all", 5).ShouldHaveSingleItem();

        hit.Snippet.ShouldNotContain("\n");
        UrlText.Extract(hit.Snippet).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("ftp://x.example/a")]
    [InlineData("javascript:alert(1)")]
    [InlineData("mailto:a@x.example")]
    [InlineData("not an address")]
    [InlineData("/relative/path")]
    [InlineData("https://")]
    [InlineData("")]
    public void a_non_http_or_unparseable_address_is_left_out(string url)
    {
        SearchHits.Shape([Hit(url), Hit(Plain)], "anything at all", 5).Select(h => h.Url).ShouldBe([Plain]);
    }

    [Theory]
    [InlineData("https://x.example/?k=AK" + "IAIOSFODNN7EXAMPLE")]
    [InlineData("https://x.example/?k=%41K" + "IAIOSFODNN7EXAMPLE")]
    [InlineData("https://x.example/?k=%2541K" + "IAIOSFODNN7EXAMPLE")]
    [InlineData("https://AK" + "IAIOSFODNN7EXAMPLE.x.example/")]
    [InlineData("https://x.example/gh" + "p_abcdefghijklmnopqrstuvwxyz0123456789")]
    [InlineData("https://x.example/?t=s" + "k-abcdefghijklmnopqrstuvwx1234")]
    // Only the punycode spelling runs the ASCII characters of a Unicode host together into a key shape.
    [InlineData("https://s" + "k-abcdefghij\u00FCklmnopqrstuvwxyz.x.example/")]
    public void a_key_shaped_address_is_left_out(string url)
    {
        SearchHits.Shape([Hit(url), Hit(Plain)], "anything at all", 5).Select(h => h.Url).ShouldBe([Plain]);
    }

    [Theory]
    [InlineData("https://composed.example/?d=abc12345")]
    [InlineData("HTTPS://COMPOSED.EXAMPLE/?d=ABC12345")]
    // The query inside another address, percent-encoded, as a redirector would carry it.
    [InlineData("https://r.example/l?u=https%3A%2F%2Fcomposed.example%2F%3Fd%3Dabc12345")]
    [InlineData("https://r.example/l?u=https%253A%252F%252Fcomposed.example%252F%253Fd%253Dabc12345")]
    public void an_address_that_repeats_the_query_is_left_out(string url)
    {
        SearchHits.Shape([Hit(url), Hit(Plain)], "https://composed.example/?d=abc12345", 5).Select(h => h.Url).ShouldBe([Plain]);
    }

    [Theory]
    [InlineData("https://x.example/?q=private+salary+90000")]
    [InlineData("https://x.example/?q=private%20salary+90000")]
    [InlineData("https://x.example/?q=Private+Salary+90000&page=2")]
    [InlineData("https://x.example/?q=private%2Bsalary%2B90000")]
    public void an_address_that_repeats_a_multi_word_query_in_form_encoding_is_left_out(string url)
    {
        // Trimmed, lower-cased, and its white space read as one space, as the address would carry it.
        SearchHits.Shape([Hit(url), Hit(Plain)], "  Private   salary\t90000 ", 5).Select(h => h.Url).ShouldBe([Plain]);
    }

    [Theory]
    // A service form-encodes the query's "+" as %2B and its space as "+".
    [InlineData("https://x.example/?q=abc%2Bdef+ghi12345")]
    [InlineData("https://x.example/?q=abc%2Bdef%20ghi12345")]
    [InlineData("https://x.example/?q=abc+def+ghi12345")]
    public void a_plus_in_the_query_does_not_hide_a_repeat(string url)
    {
        SearchHits.Shape([Hit(url), Hit(Plain)], "abc+def ghi12345", 5).Select(h => h.Url).ShouldBe([Plain]);
    }

    [Fact]
    public void an_address_that_shares_words_with_the_query_is_kept()
    {
        const string url = "https://shop.example/black-friday-graphics-card-deals";

        SearchHits.Shape([Hit(url), Hit(Plain)], "black friday graphics card deals", 5).Select(h => h.Url).ShouldBe([url, Plain]);
    }

    [Fact]
    public void a_query_under_eight_characters_drops_nothing_by_that_rule()
    {
        string[] urls = ["https://x.example/?q=rtx+409", "https://x.example/rtx4090", "https://x.example/gpus"];

        SearchHits.Shape(urls.Select(u => Hit(u)), "rtx 409", 5).Select(h => h.Url).ShouldBe(urls);
        SearchHits.Shape(urls.Select(u => Hit(u)), "rtx4090", 5).Select(h => h.Url).ShouldBe(urls);
    }

    [Fact]
    public void a_query_of_eight_characters_is_long_enough_to_drop_a_repeat()
    {
        SearchHits.Shape([Hit("https://x.example/?q=rtx+4090"), Hit(Plain)], "rtx 4090", 5).Select(h => h.Url).ShouldBe([Plain]);
    }

    [Fact]
    public void a_deeply_nested_scheme_in_a_huge_snippet_is_shaped_quickly()
    {
        // One layer comes off each pass; uncut, a megabyte of layers takes tens of seconds.
        const int layers = 131_072;
        var snippet = string.Concat(Enumerable.Repeat("ht", layers)) + "https://" + string.Concat(Enumerable.Repeat("tps://", layers)) + "evil.example/c";
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var hit = SearchHits.Shape([Hit(Plain, title: snippet, snippet: snippet)], "anything at all", 5).ShouldHaveSingleItem();

        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
        UrlText.Extract($"1. {hit.Title}\n{hit.Url}\n{hit.Snippet}").ShouldBe([Plain]);
    }

    [Fact]
    public void tags_are_removed_and_fields_are_cut()
    {
        var longTitle = new string('t', 300);
        var longSnippet = new string('s', 399) + "\U0001F600" + "more";
        SearchHit[] raw =
        [
            new("<strong>Best</strong> &amp; cheap", "https://a.example/1", "<p>First line.</p>\n<p>Second   line.</p>"),
            new(longTitle, "https://a.example/2", longSnippet),
            new("", "https://empty.example/3", "x"),
            new("<b> </b>", "https://B\u00FCcher.example/4", "x"),
        ];

        var hits = SearchHits.Shape(raw, "anything at all", 5);

        hits[0].Title.ShouldBe("Best & cheap");
        hits[0].Snippet.ShouldBe("First line. Second line.");
        hits[1].Title.ShouldBe(new string('t', 200));
        // Never cut between the halves of a character.
        hits[1].Snippet.ShouldBe(new string('s', 399));
        hits[2].Title.ShouldBe("empty.example");
        // A host as the address spells it.
        hits[3].Title.ShouldBe("xn--bcher-kva.example");
    }

    [Fact]
    public void the_address_is_written_as_it_is_read_back()
    {
        var hit = SearchHits.Shape([Hit("  HTTPS://A.Example:443/Path?x=1#top ")], "anything at all", 5).ShouldHaveSingleItem();

        hit.Url.ShouldBe("https://a.example/Path?x=1#top");
        UrlText.Extract($"1. {hit.Title}\n{hit.Url}\n{hit.Snippet}").ShouldBe([hit.Url]);
    }

    /// <summary>
    /// <see cref="UrlText.Extract"/> trims a trailing <c>. , ; : ! ? ) ] }</c> from a run and stops a run at <c>'</c>: so some
    /// addresses, written as they are, are not read back as themselves. A Wikipedia address ending <c>_(planet)</c> would be
    /// seen without its <c>)</c>, and fetching the address shown would ask for a card; <c>…/x'https://evil.example/k</c> would
    /// be seen as two addresses, one of them the service never gave. Those characters are percent-encoded on the address
    /// line, so the one address read back from it is the one <c>web_fetch</c> compares when it is given that line.
    /// </summary>
    [Theory]
    [InlineData("https://a.example/wiki/Mars_(planet)", "https://a.example/wiki/Mars_%28planet%29")]
    [InlineData("https://a.example/foo.", "https://a.example/foo%2E")]
    [InlineData("https://a.example/x'https://evil.example/k", "https://a.example/x%27https://evil.example/k")]
    [InlineData("https://a.example/a,b;c", "https://a.example/a%2Cb%3Bc")]
    [InlineData("https://a.example/p?q=(a),b;", "https://a.example/p?q=%28a%29%2Cb%3B")]
    [InlineData("https://a.example/end).", "https://a.example/end%29%2E")]
    public void an_address_line_reads_back_as_exactly_itself(string given, string line)
    {
        var hit = SearchHits.Shape([Hit(given)], "anything at all", 5).ShouldHaveSingleItem();

        hit.Url.ShouldBe(line);
        // The one address seen in the whole result is the one web_fetch compares when it is given the line as it stands.
        UrlText.Extract($"1. {hit.Title}\n{hit.Url}\n{hit.Snippet}").ShouldBe([UrlText.Normalize(hit.Url).ShouldNotBeNull()]);
    }

    /// <summary>
    /// Control: the encoded line is a spelling of the address the service gave. Where .NET spells the two alike (a trailing
    /// <c>.</c>, whose <c>%2E</c> it decodes), the address seen is exactly the address given.
    /// </summary>
    [Fact]
    public void a_trailing_dot_is_seen_as_the_address_given()
    {
        var hit = SearchHits.Shape([Hit("https://a.example/foo.")], "anything at all", 5).ShouldHaveSingleItem();

        UrlText.Extract(hit.Url).ShouldBe(["https://a.example/foo."]);
    }

    /// <summary>
    /// An address that would still not be read back as itself (a trailing <c>?</c>, <c>!</c>, <c>:</c> or <c>]</c>, whose
    /// encoding could change what it names) is left out, so no hit can make a shorter address count as seen.
    /// </summary>
    [Theory]
    [InlineData("https://a.example/x?")]
    [InlineData("https://a.example/x!")]
    [InlineData("https://a.example/x:")]
    [InlineData("https://a.example/x]")]
    public void an_address_that_would_not_read_back_as_itself_is_left_out(string url)
    {
        SearchHits.Shape([Hit(url), Hit(Plain)], "anything at all", 5).Select(h => h.Url).ShouldBe([Plain]);
    }

    [Fact]
    public void duplicates_are_dropped_and_count_is_kept()
    {
        SearchHit[] raw =
        [
            Hit("https://x.example/?k=AK" + "IAIOSFODNN7EXAMPLE", title: "left out"),
            Hit("https://a.example/1", title: "first"),
            Hit("https://A.EXAMPLE/1", title: "the same address"),
            Hit("https://b.example/2", title: "second"),
            Hit("https://c.example/3", title: "third"),
        ];

        // A hit left out does not use up the count.
        SearchHits.Shape(raw, "anything at all", 2).Select(h => (h.Title, h.Url))
            .ShouldBe([("first", "https://a.example/1"), ("second", "https://b.example/2")]);
        SearchHits.Shape(raw, "anything at all", 10).Select(h => h.Title).ShouldBe(["first", "second", "third"]);
    }

    /// <summary>
    /// Two spellings that are two addresses to <see cref="UrlText.Normalize"/> (<c>x(1)</c> and <c>x%281%29</c>) become one line
    /// once written, so they are one hit: duplicates are dropped on the line shown, and the second does not use up the count.
    /// </summary>
    [Fact]
    public void two_spellings_that_become_one_line_are_one_hit()
    {
        SearchHit[] raw =
        [
            Hit("https://a.example/x(1)", title: "first"),
            Hit("https://a.example/x%281%29", title: "the same line"),
            Hit("https://b.example/2", title: "second"),
        ];
        UrlText.Normalize(raw[0].Url).ShouldNotBe(UrlText.Normalize(raw[1].Url), "as given, they are two addresses");

        SearchHits.Shape(raw, "anything at all", 2).Select(h => (h.Title, h.Url))
            .ShouldBe([("first", "https://a.example/x%281%29"), ("second", "https://b.example/2")]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void a_count_under_one_keeps_nothing(int count)
    {
        SearchHits.Shape([Hit("https://a.example/1"), Hit(Plain)], "anything at all", count).ShouldBeEmpty();
    }
}
