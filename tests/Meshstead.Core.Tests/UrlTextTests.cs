using Meshstead.Tools;

namespace Meshstead.Core.Tests;

/// <summary>The one normalizer: the agent module and <c>web_fetch</c> both read addresses through it.</summary>
public class UrlTextTests
{
    [Theory]
    [InlineData("HTTPS://Example.ORG:443/a?b=c#d", "https://example.org/a?b=c#d")]
    [InlineData("http://x.example:80", "http://x.example/")]
    [InlineData("https://x.example:8443/p", "https://x.example:8443/p")]
    public void an_address_is_spelled_one_way(string given, string normalized) => UrlText.Normalize(given).ShouldBe(normalized);

    [Fact]
    public void a_unicode_host_is_spelled_in_punycode_and_is_one_address_with_it()
    {
        // "\u0430pple": its first letter is Cyrillic, a look-alike of the Latin one.
        UrlText.Normalize("https://\u0430pple.example:443/p?q=1#f").ShouldBe("https://xn--pple-43d.example/p?q=1#f");
        UrlText.Normalize("https://XN--PPLE-43D.example/p?q=1#f").ShouldBe("https://xn--pple-43d.example/p?q=1#f");
        UrlText.Normalize("http://b\u00FCcher.example:8080/").ShouldBe("http://xn--bcher-kva.example:8080/");
    }

    [Theory]
    [InlineData("\u00A0https://x.example/a")]
    [InlineData("\u2003https://x.example/a")]
    [InlineData("https://x.example/a   ")]
    [InlineData(" \t\u00A0https://x.example/a\u2003 \n")]
    public void white_space_of_every_kind_around_it_is_trimmed(string given) => UrlText.Normalize(given).ShouldBe("https://x.example/a");

    [Theory]
    [InlineData("ftp://x")]
    [InlineData("javascript:1")]
    [InlineData("not a url")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("file:///etc/passwd")]
    [InlineData("/relative/path")]
    public void anything_but_an_absolute_http_address_is_none(string? given) => UrlText.Normalize(given).ShouldBeNull();

    [Fact]
    public void an_address_over_2048_characters_is_none()
    {
        const string start = "https://x.example/?q=";
        var longest = start + new string('a', 2_048 - start.Length);
        longest.Length.ShouldBe(2_048);

        UrlText.Normalize(longest).ShouldBe(longest);
        UrlText.Normalize(longest + "a").ShouldBeNull();
    }

    [Fact]
    public void an_address_that_grows_past_2048_when_spelled_is_none()
    {
        // 2,000 characters as given; every space becomes %20 when spelled, so it would be far longer.
        var given = "https://x.example/?q=" + new string(' ', 1_979) + "a";
        given.Length.ShouldBe(2_001);

        UrlText.Normalize(given).ShouldBeNull();
    }

    [Fact]
    public void addresses_are_found_in_text_without_their_punctuation()
    {
        UrlText.Extract("See https://a.example/x, and (https://b.example/y).")
            .ShouldBe(new HashSet<string> { "https://a.example/x", "https://b.example/y" }, ignoreOrder: true);
    }

    [Fact]
    public void an_address_ends_at_a_quote_a_bracket_or_a_backtick()
    {
        UrlText.Extract("""<https://a.example/1> "https://a.example/2" 'https://a.example/3' `https://a.example/4`""")
            .ShouldBe(new HashSet<string> { "https://a.example/1", "https://a.example/2", "https://a.example/3", "https://a.example/4" },
                ignoreOrder: true);
    }

    [Fact]
    public void found_addresses_are_normalized_and_bad_ones_dropped()
    {
        UrlText.Extract("Go to HTTPS://A.Example:443/x or http:// or https://[bad").ShouldBe(new HashSet<string> { "https://a.example/x" });
    }

    [Fact]
    public void text_with_no_address_has_none() => UrlText.Extract("nothing here, not even ftp://x.example").ShouldBeEmpty();
}
