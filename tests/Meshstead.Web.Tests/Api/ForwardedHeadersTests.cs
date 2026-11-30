using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class ForwardedHeadersTests(MeshsteadFixture f)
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
        var result = await FromAsync(MeshsteadFixture.KnownProxy);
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

    /// <summary>
    /// With no known proxy configured, nobody is trusted: ASP.NET Core checks the peer only against a list that is not empty, so the
    /// forwarded headers are switched off instead. The options <c>Program</c> builds from an empty configuration, run through the middleware.
    /// </summary>
    [Fact]
    public async Task without_known_proxies_forwarded_headers_are_ignored()
    {
        var options = new ForwardedHeadersOptions();
        Program.ConfigureForwardedHeaders(options, new ConfigurationBuilder().Build());
        var middleware = new ForwardedHeadersMiddleware(_ => Task.CompletedTask, NullLoggerFactory.Instance, Options.Create(options));
        var context = new DefaultHttpContext();
        context.Request.Scheme = "http";
        context.Connection.RemoteIpAddress = IPAddress.Parse("10.0.0.9");
        context.Request.Headers["X-Forwarded-Proto"] = "https";
        context.Request.Headers["X-Forwarded-For"] = "192.168.1.50";

        await middleware.Invoke(context);

        context.Request.IsHttps.ShouldBeFalse();
        context.Connection.RemoteIpAddress.ShouldBe(IPAddress.Parse("10.0.0.9"));
    }
}
