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
}
