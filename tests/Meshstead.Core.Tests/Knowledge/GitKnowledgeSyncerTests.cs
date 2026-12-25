using Meshstead.Knowledge;

namespace Meshstead.Core.Tests.Knowledge;

public sealed class GitKnowledgeSyncerTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("main")]
    [InlineData("release/v1.0")]
    [InlineData("docs_2026")]
    public void accepts_valid_branch_names(string? branch)
    {
        GitKnowledgeSyncer.TryValidateBranch(branch, out var error).ShouldBeTrue();
        error.ShouldBeNull();
    }

    [Theory]
    [InlineData("--upload-pack=evil")]
    [InlineData("-f")]
    [InlineData("main..dev")]
    [InlineData("a b")]
    [InlineData("foo.lock")]
    [InlineData("/leading")]
    [InlineData("trailing/")]
    [InlineData(".hidden")]
    [InlineData("bad@{0}")]
    [InlineData("bad//slash")]
    [InlineData("bad~1")]
    [InlineData("bad^2")]
    [InlineData("bad:ref")]
    public void rejects_invalid_or_option_like_branch_names(string branch)
    {
        GitKnowledgeSyncer.TryValidateBranch(branch, out var error).ShouldBeFalse();
        error.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public void formats_curlopt_resolve_for_hostnames_and_skips_ip_literals()
    {
        GitKnowledgeSyncer.FormatCurloptResolve("github.com", 443, "140.82.121.3")
            .ShouldBe("+github.com:443:140.82.121.3");
        GitKnowledgeSyncer.FormatCurloptResolve("example.org", 8443, "2001:db8::1")
            .ShouldBe("+example.org:8443:[2001:db8::1]");
        GitKnowledgeSyncer.FormatCurloptResolve("93.184.216.34", 443, "93.184.216.34")
            .ShouldBeNull();
        GitKnowledgeSyncer.FormatCurloptResolve(null, 443, "93.184.216.34")
            .ShouldBeNull();
    }
}
