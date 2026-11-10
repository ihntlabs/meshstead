using System.Net;

namespace Porchlight.Web.Tests.Api;

[Collection("porchlight")]
public class ForwardedHeadersTests(PorchlightFixture f)
{
    private Task<IScenarioResult> FromAsync(string remoteIp) =>
        f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = IPAddress.Parse(remoteIp));
            s.WithRequestHeader("X-Forwarded-Proto", "https");
            s.WithRequestHeader("X-Forwarded-For", "192.168.1.50");
            s.Get.Url("/health");
            s.StatusCodeShouldBe(200);
        });

    [Fact]
    public async Task forwarded_headers_only_from_known_proxy()
    {
        var result = await FromAsync("10.0.0.9");
        result.Context.Request.IsHttps.ShouldBeFalse();
        result.Context.Connection.RemoteIpAddress.ShouldBe(IPAddress.Parse("10.0.0.9"));
    }

    [Fact]
    public async Task forwarded_headers_from_known_proxy_are_applied()
    {
        var result = await FromAsync(PorchlightFixture.KnownProxy);
        result.Context.Request.IsHttps.ShouldBeTrue();
        result.Context.Connection.RemoteIpAddress.ShouldBe(IPAddress.Parse("192.168.1.50"));
    }

    [Theory]
    [InlineData("127.0.0.1")] // ASP.NET trusts 127.0.0.0/8 by default (KnownIPNetworks)
    [InlineData("::1")]       // ...and ::1 (KnownProxies)
    public async Task loopback_is_not_trusted_by_default(string loopback)
    {
        var result = await FromAsync(loopback);
        result.Context.Request.IsHttps.ShouldBeFalse();
    }
}
