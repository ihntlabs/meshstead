using System.Text;
using Meshstead.Web.Auth;
using Meshstead.Web.Preview;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;

namespace Meshstead.Web.Tests.Auth;

public sealed class SecurityHeadersMiddlewareTests
{
    private const string ExpectedEnforcedCsp = "object-src 'none'; frame-ancestors 'none'";

    private sealed class TestResponseFeature : HttpResponseFeature
    {
        private readonly List<(Func<object, Task> Callback, object State)> _onStarting = [];

        public override void OnStarting(Func<object, Task> callback, object state) =>
            _onStarting.Add((callback, state));

        public async Task FireOnStartingAsync()
        {
            for (var i = _onStarting.Count - 1; i >= 0; i--)
            {
                var (callback, state) = _onStarting[i];
                await callback(state);
            }
        }
    }

    private static (PublicUrl Public, PreviewUrl Preview) Configure(string publicUrl, string? previewUrl)
    {
        var map = new Dictionary<string, string?> { ["Meshstead:PublicUrl"] = publicUrl };
        if (previewUrl is not null)
            map["Meshstead:Preview:PublicUrl"] = previewUrl;
        var config = new ConfigurationBuilder().AddInMemoryCollection(map).Build();
        var pub = PublicUrl.Read(config);
        var prev = PreviewUrl.Read(config, pub);
        return (pub, prev);
    }

    private static async Task<HttpContext> InvokeAsync(
        PublicUrl publicUrl,
        PreviewUrl previewUrl,
        string host,
        string path = "/",
        RequestDelegate? next = null)
    {
        var middleware = new SecurityHeadersMiddleware(
            next ?? (_ => Task.CompletedTask),
            publicUrl,
            previewUrl);

        var ctx = new DefaultHttpContext();
        var feature = new TestResponseFeature();
        ctx.Features.Set<IHttpResponseFeature>(feature);
        ctx.Request.Host = HostString.FromUriComponent(host);
        ctx.Request.Path = path;

        await middleware.InvokeAsync(ctx);
        await feature.FireOnStartingAsync();
        return ctx;
    }

    [Theory]
    [InlineData(
        "https://meshstead.example.org",
        "off",
        "meshstead.example.org",
        "wss://meshstead.example.org",
        "frame-src 'self'",
        true)]
    [InlineData(
        "https://meshstead.example.org",
        "https://preview.example.org",
        "meshstead.example.org",
        "wss://meshstead.example.org",
        "frame-src 'self' https://preview.example.org",
        true)]
    [InlineData(
        "https://meshstead.example.org:8443",
        "https://*.preview.example.org",
        "meshstead.example.org:8443",
        "wss://meshstead.example.org:8443",
        "frame-src 'self' https://*.preview.example.org",
        true)]
    [InlineData(
        "http://localhost:8780",
        null,
        "localhost:8780",
        "ws://localhost:8780",
        "frame-src 'self' http://*.preview.localhost:8780",
        false)]
    [InlineData(
        "http://localhost:8080",
        "off",
        "localhost:8080",
        "ws://localhost:8080",
        "frame-src 'self'",
        false)]
    public async Task emits_enforced_and_report_only_csp_on_main_app_responses(
        string publicUrl,
        string? previewUrl,
        string requestHost,
        string expectedWsOrigin,
        string expectedFrameSrc,
        bool expectHsts)
    {
        var (pub, prev) = Configure(publicUrl, previewUrl);

        var ctx = await InvokeAsync(pub, prev, requestHost, "/");
        var headers = ctx.Response.Headers;

        headers["X-Content-Type-Options"].ToString().ShouldBe("nosniff");
        headers["Referrer-Policy"].ToString().ShouldBe("no-referrer");
        headers["Permissions-Policy"].ToString().ShouldBe("camera=(), geolocation=(), payment=(), microphone=(self)");
        headers["X-Frame-Options"].ToString().ShouldBe("DENY");
        headers["Content-Security-Policy"].ToString().ShouldBe(ExpectedEnforcedCsp);
        headers["Content-Security-Policy"].ToString().ShouldNotContain("frame-src");
        headers["Content-Security-Policy"].ToString().ShouldNotContain("base-uri");

        var reportOnly = headers["Content-Security-Policy-Report-Only"].ToString();
        reportOnly.ShouldBe(SecurityHeadersMiddleware.BuildReportOnlyCsp(pub, prev));
        reportOnly.ShouldContain("default-src 'self'");
        reportOnly.ShouldContain("script-src 'self';");
        reportOnly.ShouldNotContain("script-src 'self' 'unsafe-inline'");
        reportOnly.ShouldContain($"connect-src 'self' {expectedWsOrigin};");
        reportOnly.ShouldContain("object-src 'none';");
        reportOnly.ShouldContain("base-uri 'none';");
        reportOnly.ShouldContain("form-action 'self';");
        reportOnly.ShouldContain("frame-ancestors 'none';");
        reportOnly.ShouldEndWith(expectedFrameSrc);

        headers.ContainsKey("Strict-Transport-Security").ShouldBe(expectHsts);
    }

    [Fact]
    public async Task formats_unicode_hosts_as_ascii_punycode_in_report_only_csp()
    {
        var (pub, prev) = Configure("https://münchen.example", "https://*.preview.münchen.example");

        var ctx = await InvokeAsync(pub, prev, "xn--mnchen-3ya.example", "/");
        var reportOnly = ctx.Response.Headers["Content-Security-Policy-Report-Only"].ToString();

        Ascii.IsValid(reportOnly).ShouldBeTrue();
        reportOnly.ShouldContain("connect-src 'self' wss://xn--mnchen-3ya.example;");
        reportOnly.ShouldEndWith("frame-src 'self' https://*.preview.xn--mnchen-3ya.example");
    }

    [Theory]
    [InlineData("https://*.preview.example.org", "0123456789abcdef.preview.example.org", "/")]
    [InlineData("https://preview.example.org", "preview.example.org", "/index.html")]
    [InlineData("https://preview.example.org", "meshstead.example.org", "/api/preview")]
    [InlineData("https://preview.example.org", "meshstead.example.org", "/api/preview/config")]
    public async Task skips_frame_options_and_main_app_csp_on_preview_hosts_and_preview_api_routes(
        string previewUrl,
        string requestHost,
        string path)
    {
        var (pub, prev) = Configure("https://meshstead.example.org", previewUrl);

        var ctx = await InvokeAsync(pub, prev, requestHost, path);
        var headers = ctx.Response.Headers;

        headers["X-Content-Type-Options"].ToString().ShouldBe("nosniff");
        headers["Referrer-Policy"].ToString().ShouldBe("no-referrer");
        headers["Permissions-Policy"].ToString().ShouldBe("camera=(), geolocation=(), payment=(), microphone=(self)");
        headers.ContainsKey("X-Frame-Options").ShouldBeFalse();
        headers.ContainsKey("Content-Security-Policy").ShouldBeFalse();
        headers.ContainsKey("Content-Security-Policy-Report-Only").ShouldBeFalse();
    }

    [Fact]
    public async Task preserves_preexisting_downstream_csp_headers()
    {
        var (pub, prev) = Configure("https://meshstead.example.org", "https://preview.example.org");
        const string customPolicy = "default-src 'none'; sandbox";

        var ctx = await InvokeAsync(pub, prev, "meshstead.example.org", "/custom", next: c =>
        {
            c.Response.Headers["Content-Security-Policy"] = customPolicy;
            return Task.CompletedTask;
        });

        ctx.Response.Headers["Content-Security-Policy"].ToString().ShouldBe(customPolicy);
        ctx.Response.Headers["Content-Security-Policy-Report-Only"].ToString()
            .ShouldBe(SecurityHeadersMiddleware.BuildReportOnlyCsp(pub, prev));
    }
}
