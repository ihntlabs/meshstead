using Meshstead.Web;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Web.Tests.Auth;

public sealed class OriginValidationMiddlewareTests
{
    private static readonly ServiceProvider Services = new ServiceCollection().AddLogging().BuildServiceProvider();
    private static OriginValidationMiddleware Create(string publicUrl, out Func<bool> wasCalled)
    {
        var called = false;
        wasCalled = () => called;
        return new OriginValidationMiddleware(
            _ =>
            {
                called = true;
                return Task.CompletedTask;
            },
            new PublicUrl(new Uri(publicUrl)));
    }

    private static DefaultHttpContext Context(string method, string path, string scheme, string host, string? origin)
    {
        var ctx = new DefaultHttpContext
        {
            RequestServices = Services,
        };
        ctx.Request.Method = method;
        ctx.Request.Path = path;
        ctx.Request.Scheme = scheme;
        ctx.Request.Host = HostString.FromUriComponent(host);
        ctx.Response.Body = new MemoryStream();
        if (origin is not null)
            ctx.Request.Headers.Origin = origin;
        return ctx;
    }

    [Theory]
    [InlineData("GET", "/hubs/chat", "https://abc123.preview.example.org")]
    [InlineData("POST", "/hubs/chat/negotiate", "https://abc123.preview.example.org")]
    [InlineData("POST", "/api/rooms", "https://abc123.preview.example.org")]
    [InlineData("DELETE", "/api/admin/agents/a1", "https://evil.example")]
    [InlineData("POST", "/api/rooms", "null")]
    public async Task rejects_disallowed_cross_origin_hub_and_unsafe_api_requests(string method, string path, string origin)
    {
        var middleware = Create("https://meshstead.example.org", out var called);
        var ctx = Context(method, path, "https", "meshstead.example.org", origin);

        await middleware.InvokeAsync(ctx);

        called().ShouldBeFalse();
        ctx.Response.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
    }

    [Theory]
    [InlineData("GET", "/hubs/chat", "http", "meshstead.example.org", "https://meshstead.example.org")]
    [InlineData("POST", "/api/rooms", "https", "meshstead.example.org", "https://meshstead.example.org")]
    [InlineData("POST", "/api/rooms", "http", "192.168.1.50:8080", "http://192.168.1.50:8080")]
    [InlineData("POST", "/api/rooms", "https", "meshstead.example.org", null)]
    [InlineData("GET", "/hubs/chat", "https", "meshstead.example.org", null)]
    [InlineData("GET", "/api/rooms", "https", "meshstead.example.org", "https://abc123.preview.example.org")]
    public async Task allows_same_origin_request_host_missing_origin_and_safe_api_reads(
        string method, string path, string scheme, string host, string? origin)
    {
        var middleware = Create("https://meshstead.example.org", out var called);
        var ctx = Context(method, path, scheme, host, origin);

        await middleware.InvokeAsync(ctx);

        called().ShouldBeTrue();
        ctx.Response.StatusCode.ShouldBe(StatusCodes.Status200OK);
    }
}
