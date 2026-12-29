using Meshstead.Node;

namespace Meshstead.Core.Tests.Node;

public sealed class NodePairClientTests
{
    [Fact]
    public async Task refuses_non_loopback_plain_http_without_explicit_opt_in()
    {
        var outcome = await NodePairClient.ExchangeAsync(
            "http://192.168.1.50:8780",
            "MSN-ABCD-1234",
            "test-device",
            allowInsecureHttp: false);

        outcome.Ok.ShouldBeFalse();
        outcome.Error.ShouldNotBeNull();
        outcome.Error.ShouldContain("--insecure-http");
    }

    [Fact]
    public async Task rejects_non_http_schemes()
    {
        var outcome = await NodePairClient.ExchangeAsync(
            "ftp://example.org",
            "MSN-ABCD-1234",
            "test-device",
            allowInsecureHttp: true);

        outcome.Ok.ShouldBeFalse();
        outcome.Error.ShouldNotBeNull();
        outcome.Error.ShouldContain("http:// or https://");
    }
}
