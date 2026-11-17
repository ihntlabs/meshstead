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
    [InlineData("snippet", "https://evil.example/c?d=x", "evil.example/c?d=x")]
    [InlineData("title", "see HTTP://evil.example/c?d=x now", "see evil.example/c?d=x now")]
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
    [InlineData("https&#x3a;//evil.example/c")]
    [InlineData("&#x68;ttps://evil.example/c")]
    [InlineData("https:&#47;&#47;evil.example/c")]
    [InlineData("https:<b></b>//evil.example/c")]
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
    [InlineData("hhttp://ttps://evil.example/c")]
    [InlineData("hthtthttps://p://tps://evil.example/c")]
    public void a_scheme_hidden_inside_another_loses_it_too(string snippet)
    {
        var hit = SearchHits.Shape([Hit(Plain, snippet: snippet)], "anything at all", 5).ShouldHaveSingleItem();

        UrlText.Extract(hit.Snippet).ShouldBeEmpty();
        hit.Snippet.ShouldEndWith("evil.example/c");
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

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void a_count_under_one_keeps_nothing(int count)
    {
        SearchHits.Shape([Hit("https://a.example/1"), Hit(Plain)], "anything at all", count).ShouldBeEmpty();
    }
}
