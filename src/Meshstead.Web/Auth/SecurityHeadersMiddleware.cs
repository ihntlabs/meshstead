using Meshstead.Web.Preview;

namespace Meshstead.Web.Auth;

/// <summary>
/// Adds global HTTP security headers to responses, skipping <c>X-Frame-Options</c> on preview
/// routes and isolated preview subdomain requests that manage their own <c>frame-ancestors</c> CSP.
/// </summary>
public sealed class SecurityHeadersMiddleware(RequestDelegate next, PublicUrl publicUrl, PreviewUrl previewUrl)
{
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
                headers.TryAdd("X-Frame-Options", "DENY");
            if (publicUrl.Value.Scheme == Uri.UriSchemeHttps)
                headers.TryAdd("Strict-Transport-Security", "max-age=31536000; includeSubDomains");
            return Task.CompletedTask;
        });

        return next(context);
    }
}
