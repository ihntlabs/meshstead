using System.Globalization;
using System.Text;
using Meshstead.Web.Preview;

namespace Meshstead.Web.Auth;

/// <summary>
/// Adds global HTTP security headers to responses, skipping <c>X-Frame-Options</c> and main-app
/// <c>Content-Security-Policy</c> headers on preview routes and isolated preview subdomain requests
/// that manage their own <c>frame-ancestors</c> CSP.
/// </summary>
/// <remarks>
/// Two CSP headers are emitted on main-app responses:
/// <list type="bullet">
/// <item>
/// <description>
/// Enforced <c>Content-Security-Policy</c> locks down <c>object-src 'none'</c> and
/// <c>frame-ancestors 'none'</c>. Enforcing <c>script-src</c>, <c>frame-src</c>, and <c>base-uri</c>
/// on the main document is intentionally deferred to report-only mode because <c>AppRunnerView.vue</c>
/// and <c>McpAppPart.vue</c> render user/server HTML inside
/// <c>&lt;iframe sandbox="allow-scripts" srcdoc="..."&gt;</c> with inline scripts and their own
/// <c>&lt;meta http-equiv="Content-Security-Policy"&gt;</c> (including MCP App <c>frameDomains</c> and
/// <c>baseUriDomains</c>). Under W3C CSP3, <c>srcdoc</c> iframes inherit the parent document's enforced
/// CSP, so enforcing <c>script-src</c>, <c>frame-src</c>, or <c>base-uri</c> on the main document would
/// break <c>srcdoc</c> Meshstead Apps and MCP Apps unless apps are served from an isolated preview host
/// (which remains optional for self-hosters).
/// </description>
/// </item>
/// <item>
/// <description>
/// <c>Content-Security-Policy-Report-Only</c> evaluates the full strict main-app policy (including
/// <c>script-src 'self'</c> with zero inline scripts, <c>base-uri 'none'</c>, <c>frame-src</c> scoped to
/// <c>'self'</c> plus the configured preview origin, and <c>connect-src 'self' ws/wss</c> matched to
/// <see cref="PublicUrl"/>) so violations appear in browser DevTools (no <c>report-to</c>/<c>report-uri</c>
/// collector is configured yet).
/// </description>
/// </item>
/// </list>
/// </remarks>
public sealed class SecurityHeadersMiddleware(RequestDelegate next, PublicUrl publicUrl, PreviewUrl previewUrl)
{
    private readonly string _enforcedCsp = BuildEnforcedCsp();
    private readonly string _reportOnlyCsp = BuildReportOnlyCsp(publicUrl, previewUrl);

    public static string BuildEnforcedCsp() => "object-src 'none'; frame-ancestors 'none'";

    public static string BuildReportOnlyCsp(PublicUrl publicUrl, PreviewUrl previewUrl)
    {
        var wsOrigin = FormatWsOrigin(publicUrl);
        var frameSrc = FormatAsciiPreviewOrigin(previewUrl) is { } origin ? $"'self' {origin}" : "'self'";
        return $"default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob: https:; font-src 'self' data:; media-src 'self' data: blob:; connect-src 'self' {wsOrigin}; worker-src 'self'; manifest-src 'self'; object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'; frame-src {frameSrc}";
    }

    private static string FormatWsOrigin(PublicUrl publicUrl)
    {
        var uri = publicUrl.Value;
        var wsScheme = uri.Scheme == Uri.UriSchemeHttps ? "wss" : "ws";
        var host = uri.HostNameType == UriHostNameType.IPv6 && !uri.IdnHost.StartsWith('[')
            ? $"[{uri.IdnHost}]"
            : uri.IdnHost;
        var port = uri.IsDefaultPort ? "" : $":{uri.Port}";
        return $"{wsScheme}://{host}{port}";
    }

    private static string? FormatAsciiPreviewOrigin(PreviewUrl previewUrl)
    {
        if (!previewUrl.Configured) return null;
        var asciiHost = Ascii.IsValid(previewUrl.HostSuffix)
            ? previewUrl.HostSuffix
            : new IdnMapping().GetAscii(previewUrl.HostSuffix);
        var prefix = previewUrl.IsWildcard ? "*." : "";
        var port = previewUrl.ExplicitPort is { } p ? $":{p}" : "";
        return $"{previewUrl.Scheme}://{prefix}{asciiHost}{port}";
    }

    public Task InvokeAsync(HttpContext context)
    {
        var isPreview = context.Request.Path.StartsWithSegments("/api/preview", StringComparison.OrdinalIgnoreCase)
            || previewUrl.MatchesRequestHost(context.Request.Host, out _);

        context.Response.OnStarting(() =>
        {
            var headers = context.Response.Headers;
            headers.TryAdd("X-Content-Type-Options", "nosniff");
            headers.TryAdd("Referrer-Policy", "no-referrer");
            headers.TryAdd("Permissions-Policy", "camera=(), geolocation=(), payment=(), microphone=(self)");
            if (!isPreview)
            {
                headers.TryAdd("X-Frame-Options", "DENY");
                headers.TryAdd("Content-Security-Policy", _enforcedCsp);
                headers.TryAdd("Content-Security-Policy-Report-Only", _reportOnlyCsp);
            }
            if (publicUrl.Value.Scheme == Uri.UriSchemeHttps)
                headers.TryAdd("Strict-Transport-Security", "max-age=31536000; includeSubDomains");
            return Task.CompletedTask;
        });

        return next(context);
    }
}
