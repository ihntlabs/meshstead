using Meshstead.Web.Auth;
using Meshstead.Web.Preview;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace Meshstead.Web.Tests.Preview;

public class PreviewUrlTests
{
    private static (IConfiguration Config, PublicUrl Main) Settings(
        string? previewUrl,
        string mainUrl = "https://meshstead.example.org")
    {
        var map = new Dictionary<string, string?> { ["Meshstead:PublicUrl"] = mainUrl };
        if (previewUrl is not null) map["Meshstead:Preview:PublicUrl"] = previewUrl;
        var config = new ConfigurationBuilder().AddInMemoryCollection(map).Build();
        return (config, PublicUrl.Read(config));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void unset_or_blank_returns_disabled(string? previewUrl)
    {
        var (config, main) = Settings(previewUrl);
        var url = PreviewUrl.Read(config, main);
        url.ShouldBe(PreviewUrl.Disabled);
        url.Configured.ShouldBeFalse();
    }

    [Fact]
    public void accepts_wildcard_and_single_host_https_and_local_http()
    {
        var (c1, m1) = Settings("https://*.preview.example.org");
        var wild = PreviewUrl.Read(c1, m1);
        wild.Configured.ShouldBeTrue();
        wild.IsWildcard.ShouldBeTrue();
        wild.Scheme.ShouldBe("https");
        wild.HostSuffix.ShouldBe("preview.example.org");
        wild.ExplicitPort.ShouldBeNull();

        var (c2, m2) = Settings("https://preview.example.org");
        var single = PreviewUrl.Read(c2, m2);
        single.Configured.ShouldBeTrue();
        single.IsWildcard.ShouldBeFalse();
        single.HostSuffix.ShouldBe("preview.example.org");
        single.ExplicitPort.ShouldBeNull();

        var (c3, m3) = Settings("http://*.preview.localhost:5180", "http://localhost:5180");
        var localWild = PreviewUrl.Read(c3, m3);
        localWild.Configured.ShouldBeTrue();
        localWild.IsWildcard.ShouldBeTrue();
        localWild.Scheme.ShouldBe("http");
        localWild.HostSuffix.ShouldBe("preview.localhost");
        localWild.ExplicitPort.ShouldBe(5180);

        var (c4, m4) = Settings("http://127.0.0.1:8780", "http://localhost:5180");
        var localSingle = PreviewUrl.Read(c4, m4);
        localSingle.Configured.ShouldBeTrue();
        localSingle.IsWildcard.ShouldBeFalse();
        localSingle.Scheme.ShouldBe("http");
        localSingle.HostSuffix.ShouldBe("127.0.0.1");
        localSingle.ExplicitPort.ShouldBe(8780);
    }

    [Theory]
    [InlineData("http://*.preview.example.org", "https://meshstead.example.org")]
    [InlineData("http://preview.example.org", "https://meshstead.example.org")]
    [InlineData("https://preview.example.org/app", "https://meshstead.example.org")]
    [InlineData("https://preview.example.org?x=1", "https://meshstead.example.org")]
    [InlineData("https://meshstead.example.org", "https://meshstead.example.org")]
    [InlineData("http://localhost:8780", "http://localhost:5180")]
    [InlineData("https://*.example.org", "https://meshstead.example.org")]
    [InlineData("https://*.meshstead.example.org", "https://meshstead.example.org")]
    public void rejects_insecure_malformed_or_overlapping_origins(string previewUrl, string mainUrl)
    {
        var (config, main) = Settings(previewUrl, mainUrl);
        Should.Throw<InvalidOperationException>(() => PreviewUrl.Read(config, main));
    }

    [Fact]
    public void matches_wildcard_slug_and_rejects_invalid_hosts()
    {
        var (config, main) = Settings("https://*.preview.example.org");
        var url = PreviewUrl.Read(config, main);

        url.MatchesRequestHost(new HostString("0123456789abcdef.preview.example.org"), out var slug).ShouldBeTrue();
        slug.ShouldBe("0123456789abcdef");

        url.MatchesRequestHost(new HostString("preview.example.org"), out _).ShouldBeFalse();
        url.MatchesRequestHost(new HostString("short.preview.example.org"), out _).ShouldBeFalse();
        url.MatchesRequestHost(new HostString("bad_slug_123456.preview.example.org"), out _).ShouldBeFalse();
        url.MatchesRequestHost(new HostString("a.0123456789abcdef.preview.example.org"), out _).ShouldBeFalse();
        url.MatchesRequestHost(new HostString("0123456789abcdef.preview.example.org", 8443), out _).ShouldBeFalse();
        url.MatchesRequestHost(new HostString("meshstead.example.org"), out _).ShouldBeFalse();
    }

    [Fact]
    public void matches_single_host_and_explicit_port()
    {
        var (config, main) = Settings("http://127.0.0.1:8780", "http://localhost:5180");
        var url = PreviewUrl.Read(config, main);

        url.MatchesRequestHost(new HostString("127.0.0.1", 8780), out var slug).ShouldBeTrue();
        slug.ShouldBeNull();

        url.MatchesRequestHost(new HostString("127.0.0.1", 5180), out _).ShouldBeFalse();
        url.MatchesRequestHost(new HostString("127.0.0.1"), out _).ShouldBeFalse();
        url.MatchesRequestHost(new HostString("localhost", 8780), out _).ShouldBeFalse();
    }

    [Fact]
    public void builds_enter_uri_with_escaped_ticket_and_path()
    {
        var (c1, m1) = Settings("https://*.preview.example.org");
        var wild = PreviewUrl.Read(c1, m1);
        wild.BuildEnterUri("0123456789abcdef", "tok+1/2=", "/docs/page?a=1&b=2").ShouldBe(
            "https://0123456789abcdef.preview.example.org/_meshstead/enter?ticket=tok%2B1%2F2%3D&next=%2Fdocs%2Fpage%3Fa%3D1%26b%3D2");

        var (c2, m2) = Settings("http://127.0.0.1:8780", "http://localhost:5180");
        var single = PreviewUrl.Read(c2, m2);
        single.BuildEnterUri("ignored", "abc", "/").ShouldBe(
            "http://127.0.0.1:8780/_meshstead/enter?ticket=abc&next=%2F");
    }

    [Fact]
    public void localhost_public_url_defaults_to_preview_localhost_wildcard()
    {
        var (c1, m1) = Settings(null, "http://localhost:8780");
        var p1 = PreviewUrl.Read(c1, m1);
        p1.Configured.ShouldBeTrue();
        p1.IsWildcard.ShouldBeTrue();
        p1.Scheme.ShouldBe("http");
        p1.HostSuffix.ShouldBe("preview.localhost");
        p1.ExplicitPort.ShouldBe(8780);
        p1.MatchesRequestHost(new HostString("0123456789abcdef.preview.localhost", 8780), out var slug).ShouldBeTrue();
        slug.ShouldBe("0123456789abcdef");
        p1.BuildEnterUri("0123456789abcdef", "tok", "/").ShouldBe(
            "http://0123456789abcdef.preview.localhost:8780/_meshstead/enter?ticket=tok&next=%2F");

        var (c2, m2) = Settings("   ", "http://localhost");
        var p2 = PreviewUrl.Read(c2, m2);
        p2.Configured.ShouldBeTrue();
        p2.IsWildcard.ShouldBeTrue();
        p2.Scheme.ShouldBe("http");
        p2.HostSuffix.ShouldBe("preview.localhost");
        p2.ExplicitPort.ShouldBeNull();

        var (c3, m3) = Settings(null, "https://localhost:5180");
        PreviewUrl.Read(c3, m3).ShouldBe(PreviewUrl.Disabled);
    }

    [Theory]
    [InlineData("off")]
    [InlineData("OFF")]
    [InlineData("disabled")]
    [InlineData("none")]
    public void explicit_disable_keywords_disable_localhost_default(string keyword)
    {
        var (config, main) = Settings(keyword, "http://localhost:8780");
        PreviewUrl.Read(config, main).ShouldBe(PreviewUrl.Disabled);
    }

    [Fact]
    public void preview_enabled_false_disables_localhost_and_explicit_url()
    {
        var map = new Dictionary<string, string?>
        {
            ["Meshstead:PublicUrl"] = "http://localhost:8780",
            ["Meshstead:Preview:Enabled"] = "false",
        };
        var config1 = new ConfigurationBuilder().AddInMemoryCollection(map).Build();
        PreviewUrl.Read(config1, PublicUrl.Read(config1)).ShouldBe(PreviewUrl.Disabled);

        map["Meshstead:PublicUrl"] = "https://meshstead.example.org";
        map["Meshstead:Preview:PublicUrl"] = "https://preview.example.org";
        var config2 = new ConfigurationBuilder().AddInMemoryCollection(map).Build();
        PreviewUrl.Read(config2, PublicUrl.Read(config2)).ShouldBe(PreviewUrl.Disabled);
    }

    [Fact]
    public void explicit_preview_url_overrides_localhost_default()
    {
        var (config, main) = Settings("http://127.0.0.1:8780", "http://localhost:8780");
        var url = PreviewUrl.Read(config, main);
        url.Configured.ShouldBeTrue();
        url.IsWildcard.ShouldBeFalse();
        url.HostSuffix.ShouldBe("127.0.0.1");
        url.ExplicitPort.ShouldBe(8780);
    }

    [Fact]
    public void display_origin_formats_disabled_localhost_single_host_and_wildcard()
    {
        PreviewUrl.Disabled.DisplayOrigin.ShouldBeNull();

        var (c1, m1) = Settings(null, "http://localhost:8780");
        PreviewUrl.Read(c1, m1).DisplayOrigin.ShouldBe("http://*.preview.localhost:8780");

        var (c2, m2) = Settings("https://preview.example.org");
        PreviewUrl.Read(c2, m2).DisplayOrigin.ShouldBe("https://preview.example.org");

        var (c3, m3) = Settings("https://*.preview.example.org");
        PreviewUrl.Read(c3, m3).DisplayOrigin.ShouldBe("https://*.preview.example.org");
    }
}
