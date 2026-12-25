using Microsoft.AspNetCore.Http;

namespace Meshstead.Web.Auth;

/// <summary>
/// Rejects cross-origin browser requests to SignalR hubs (<c>/hubs/*</c>) and unsafe API mutations
/// (<c>/api/*</c> outside <c>GET</c>/<c>HEAD</c>/<c>OPTIONS</c>) so sibling subdomains (such as
/// <c>*.preview.example.org</c>) sharing a <c>SameSite=Lax</c> site cannot authenticate with the
/// user's cookie. Requests without an <c>Origin</c> header (CLI, nodes, webhooks, server-to-server)
/// pass through unchanged.
/// </summary>
public sealed class OriginValidationMiddleware(RequestDelegate next, PublicUrl publicUrl)
{
    private readonly string _configuredOrigin = FormatOrigin(publicUrl.Value);

    public async Task InvokeAsync(HttpContext context)
    {
        if (!RequiresOriginCheck(context.Request))
        {
            await next(context);
            return;
        }

        var originHeader = context.Request.Headers.Origin.ToString();
        if (string.IsNullOrEmpty(originHeader))
        {
            await next(context);
            return;
        }

        if (IsAllowedOrigin(originHeader, context.Request))
        {
            await next(context);
            return;
        }

        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await Results.Problem(
            statusCode: StatusCodes.Status403Forbidden,
            title: "Cross-origin request rejected.").ExecuteAsync(context);
    }

    private static bool RequiresOriginCheck(HttpRequest request)
    {
        if (request.Path.StartsWithSegments("/hubs", StringComparison.OrdinalIgnoreCase))
            return true;

        if (request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
        {
            return !HttpMethods.IsGet(request.Method)
                && !HttpMethods.IsHead(request.Method)
                && !HttpMethods.IsOptions(request.Method);
        }

        return false;
    }

    private bool IsAllowedOrigin(string originHeader, HttpRequest request)
    {
        if (!Uri.TryCreate(originHeader.Trim(), UriKind.Absolute, out var parsed)
            || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
            || !string.IsNullOrEmpty(parsed.UserInfo)
            || !string.IsNullOrEmpty(parsed.Query)
            || !string.IsNullOrEmpty(parsed.Fragment)
            || parsed.AbsolutePath != "/")
        {
            return false;
        }

        var actual = FormatOrigin(parsed);
        if (string.Equals(actual, _configuredOrigin, StringComparison.Ordinal))
            return true;

        if (request.Host.HasValue
            && (request.Scheme == Uri.UriSchemeHttp || request.Scheme == Uri.UriSchemeHttps)
            && Uri.TryCreate($"{request.Scheme}://{request.Host.Value}", UriKind.Absolute, out var requestOrigin))
        {
            return string.Equals(actual, FormatOrigin(requestOrigin), StringComparison.Ordinal);
        }

        return false;
    }

    private static string FormatOrigin(Uri uri)
    {
        var host = uri.Host.ToLowerInvariant();
        if (uri.HostNameType == UriHostNameType.IPv6 && !host.StartsWith('['))
            host = $"[{host}]";

        return uri.IsDefaultPort
            ? $"{uri.Scheme.ToLowerInvariant()}://{host}"
            : $"{uri.Scheme.ToLowerInvariant()}://{host}:{uri.Port}";
    }
}
