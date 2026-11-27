using System.Diagnostics;
using Meshstead.Tools;

namespace Meshstead.Core.Tests;

public class HtmlTextTests
{
    [Theory]
    [InlineData("<html><script>x()</script><p>Hello <b>there</b></p></html>", "Hello there")]
    [InlineData("<style>p { color: red }</style><p>a</p><p>b</p>", "a\nb")]
    [InlineData("<SCRIPT type=\"text/javascript\">var s = '<p>no</p>';</SCRIPT>yes", "yes")]
    [InlineData("<!-- <p>hidden</p> -->shown", "shown")]
    [InlineData("before<script>never closed <p>gone</p>", "before")]
    [InlineData("Tom &amp; Jerry &lt;b&gt; &quot;hi&quot; &#39;x&#39; caf&eacute;", "Tom & Jerry <b> \"hi\" 'x' café")]
    [InlineData("  lots \t of\r\n\r\n\n   space&nbsp;&nbsp;here  ", "lots of\nspace here")]
    [InlineData("1 < 2 and 3 > 2", "1 < 2 and 3 > 2")]
    [InlineData("<!doctype html><title>Page</title><div>Body</div>", "Page\nBody")]
    public void html_becomes_its_text(string html, string text) => HtmlText.From(html).ShouldBe(text);

    [Fact]
    public void links_are_resolved_against_the_page()
    {
        var html = """<a href="/a">a</a><a href='b?x=1'>b</a><A HREF=c>c</A>""";

        HtmlText.Links(html, new Uri("https://x.example/dir/page"))
            .ShouldBe(["https://x.example/a", "https://x.example/dir/b?x=1", "https://x.example/dir/c"]);
    }

    [Fact]
    public void entities_in_a_link_are_decoded()
    {
        var html = """<a href="/a?x=1&amp;y=2">a</a>""";

        HtmlText.Links(html, new Uri("https://x.example/dir/page"))
            .ShouldBe(["https://x.example/a?x=1&y=2"]);
    }

    [Fact]
    public void other_schemes_and_broken_links_are_left_out()
    {
        var html = """<a href="mailto:x@y.example">m</a><a href="javascript:alert(1)">j</a><a href="tel:+123">t</a><a href="http://">b</a>""";

        HtmlText.Links(html, new Uri("https://x.example/")).ShouldBeEmpty();
    }

    [Fact]
    public void a_link_listed_twice_appears_once()
    {
        var html = """<a href="/a">one</a><A HREF="/a">two</A>""";

        HtmlText.Links(html, new Uri("https://x.example/")).ShouldBe(["https://x.example/a"]);
    }

    [Fact]
    public void only_the_first_hundred_are_kept()
    {
        var html = string.Concat(Enumerable.Range(1, 150).Select(i => $"""<a href="/l{i}">"""));

        HtmlText.Links(html, new Uri("https://x.example/"))
            .ShouldBe(Enumerable.Range(1, 100).Select(i => $"https://x.example/l{i}").ToArray());
    }

    [Fact]
    public void a_link_that_carries_a_key_shape_is_left_out()
    {
        var html = $"""<a href="https://x.example/?t=sk-{new string('a', 24)}">s</a>""";

        HtmlText.Links(html, new Uri("https://x.example/")).ShouldBeEmpty();
    }

    [Fact]
    public void a_hostile_page_of_unclosed_anchor_tags_is_read_quickly()
    {
        // A coarse speed check on a hostile page: idle it takes 0.1–2.4 s (the first run is the slow one), and the limit leaves
        // room for a busy machine. It guards no one regex option: a backtracking StartTag took 0.28 s on this page and passed the old 1 s limit.
        var html = string.Concat(Enumerable.Repeat("<a ", 500_000)); // 1,500,000 characters
        var page = new Uri("https://x.example/");

        var clock = Stopwatch.StartNew();
        var links = HtmlText.Links(html, page);
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));

        links.ShouldBeEmpty();
    }
    [Theory]
    [InlineData("""<!-- <a href="https://hidden.example/c">c</a> -->""")]
    [InlineData("""<script>var s = '<a href="https://hidden.example/s">s</a>';</script>""")]
    [InlineData("""<style>/* <a href="https://hidden.example/y"> */</style>""")]
    public void a_link_in_a_comment_a_script_or_a_style_is_not_a_link(string hidden)
    {
        var html = hidden + """<a href="https://shown.example/">shown</a>""";

        HtmlText.Links(html, new Uri("https://x.example/")).ShouldBe(["https://shown.example/"]);
    }

    [Fact]
    public void an_unclosed_comment_hides_every_link_after_it() =>
        HtmlText.Links("""<a href="/before">b</a><!-- never closed <a href="https://hidden.example/u">""", new Uri("https://x.example/"))
            .ShouldBe(["https://x.example/before"]);

    [Theory]
    [InlineData("""<a data-href="https://hidden.example/d">d</a>""")]
    [InlineData("""<a title="see href=https://hidden.example/t">t</a>""")]
    [InlineData("""<a title='href="https://hidden.example/q"'>q</a>""")]
    [InlineData("""<div title="<a href=https://hidden.example/v>">v</div>""")]
    [InlineData("""<link href="https://hidden.example/l">""")]
    [InlineData("""<abbr href="https://hidden.example/b">b</abbr>""")]
    [InlineData("""<a href>empty</a>""")]
    public void only_a_real_href_on_an_anchor_is_a_link(string html) =>
        HtmlText.Links(html, new Uri("https://x.example/")).ShouldBeEmpty();

    [Fact]
    public void a_quoted_value_may_hold_a_closing_bracket_and_the_first_href_wins()
    {
        var html = """<a title="a > b" href="/one" href="/two">x</a><a""" + "\n" + """href = '/three'>y</a>""";

        HtmlText.Links(html, new Uri("https://x.example/")).ShouldBe(["https://x.example/one", "https://x.example/three"]);
    }
}
