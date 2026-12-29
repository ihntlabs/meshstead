using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using Meshstead.Artifacts;
using Meshstead.Orgs;
using Meshstead.Tools;

namespace Meshstead.Web.Preview;

/// <summary>
/// Intercepts requests targeting the isolated preview host (<see cref="PreviewUrl"/>) before static files,
/// authentication, Wolverine endpoints, SignalR, or SPA fallback run. Matched preview host requests NEVER fall
/// through to the main Meshstead app.
/// </summary>
public sealed class PreviewProxyMiddleware(RequestDelegate next, PreviewUrl previewUrl, PublicUrl publicUrl, PreviewSessionStore sessions)
{
    public const string PreviewCookieName = "meshstead.preview";
    public const string EnterPath = "/_meshstead/enter";
    private const string AuthCookieName = "meshstead.auth";

    private static readonly HashSet<string> HopByHopHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Authenticate", "Proxy-Authorization",
        "TE", "Trailer", "Transfer-Encoding", "Upgrade", "Proxy-Connection", "Host",
    };

    private static readonly HashSet<string> ScrubbedCookies = new(StringComparer.OrdinalIgnoreCase)
    {
        AuthCookieName, PreviewCookieName,
    };

    private static readonly HashSet<string> JavaScriptMediaTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "application/javascript",
        "text/javascript",
        "application/x-javascript",
        "application/ecmascript",
        "text/ecmascript",
    };

    private readonly string _publicOrigin = publicUrl.Value.GetLeftPart(UriPartial.Authority);

    public async Task InvokeAsync(HttpContext context, ISandboxClient sandbox, IOrgSnapshotSource snapshots, ILogger<PreviewProxyMiddleware> log)
    {
        if (!previewUrl.Configured || !previewUrl.MatchesRequestHost(context.Request.Host, out var slug))
        {
            await next(context);
            return;
        }

        // Security boundary: never fall through to Meshstead API, SignalR, static files, or SPA routes on preview hosts.
        if (string.Equals(context.Request.Path.Value, EnterPath, StringComparison.Ordinal))
        {
            await HandleEnterAsync(context, slug);
            return;
        }

        var session = sessions.TryGetSession(context.Request.Cookies[PreviewCookieName], slug);
        if (session is null)
        {
            await WriteHtmlAsync(context, StatusCodes.Status401Unauthorized, "Preview session expired",
                "This live preview session has expired. Reopen the preview from Meshstead.");
            return;
        }

        if (!await sessions.CheckAccessAsync(session, snapshots, context.RequestAborted))
        {
            await WriteHtmlAsync(context, StatusCodes.Status403Forbidden, "Preview access revoked",
                "You no longer have access to this workspace preview.");
            return;
        }

        if (!previewUrl.IsWildcard && IsServiceWorkerScriptRequest(context.Request))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.ContentType = "text/plain; charset=utf-8";
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.WriteAsync("Service workers are disabled in single-host preview mode.", Encoding.UTF8, context.RequestAborted);
            return;
        }

        if (context.WebSockets.IsWebSocketRequest)
            await ProxyWebSocketAsync(context, session, sandbox, log);
        else
            await ProxyHttpAsync(context, session, sandbox, log);
    }

    private async Task HandleEnterAsync(HttpContext context, string? slug)
    {
        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        var ticket = context.Request.Query["ticket"].ToString();
        var rawNext = context.Request.Query["next"].ToString();
        if (!PreviewPartData.TryNormalizePath(rawNext, out var nextPath))
        {
            await WriteHtmlAsync(context, StatusCodes.Status400BadRequest, "Invalid preview path",
                "The requested preview path is not valid.");
            return;
        }

        var previousSessionId = context.Request.Cookies[PreviewCookieName];
        var session = sessions.RedeemTicket(ticket, slug);
        if (session is null)
        {
            await WriteHtmlAsync(context, StatusCodes.Status403Forbidden, "Invalid preview ticket",
                "This preview link has already been used or expired. Open it again from Meshstead.");
            return;
        }

        if (!previewUrl.IsWildcard)
        {
            var previousSession = sessions.PeekSession(previousSessionId);
            var sameWorkspaceAndPerson = previousSession is not null
                && string.Equals(previousSession.WorkspaceKey, session.WorkspaceKey, StringComparison.Ordinal)
                && previousSession.Person == session.Person;
            if (!sameWorkspaceAndPerson)
            {
                // Clear browser storage/cache on workspace or caller switch in single-host mode.
                // Explicitly omit "cookies" from Clear-Site-Data because "cookies" clears the entire
                // registrable domain (which could wipe meshstead.auth on the parent domain as well as
                // the freshly issued meshstead.preview cookie on this response).
                context.Response.Headers["Clear-Site-Data"] = "\"cache\", \"storage\"";
                if (previousSession is not null)
                    sessions.RevokeSession(previousSession.Id);

                // Best-effort expire host-only Path=/ app cookies left by the previous workspace on
                // this single preview host (cookies with narrower Path or parent Domain cannot be
                // cleared from a host-only Path=/ deletion).
                var deleteOptions = new CookieOptions
                {
                    Path = "/",
                    HttpOnly = true,
                    Secure = previewUrl.IsHttps,
                    SameSite = previewUrl.IsHttps ? SameSiteMode.None : SameSiteMode.Lax,
                };
                foreach (var cookieName in context.Request.Cookies.Keys)
                {
                    if (ScrubbedCookies.Contains(cookieName)) continue;
                    context.Response.Cookies.Delete(cookieName, deleteOptions);
                }
            }
        }

        // Strictly host-only cookie: never set Domain so parent/sibling subdomains stay isolated.
        context.Response.Cookies.Append(PreviewCookieName, session.Id, new CookieOptions
        {
            HttpOnly = true,
            Path = "/",
            Secure = previewUrl.IsHttps,
            SameSite = previewUrl.IsHttps ? SameSiteMode.None : SameSiteMode.Lax,
            MaxAge = PreviewSessionStore.MaxLifetime,
        });
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Redirect(nextPath, permanent: false);
    }

    private async Task ProxyHttpAsync(HttpContext context, PreviewSession session, ISandboxClient sandbox, ILogger log)
    {
        using var handler = NewTunnelHandler(sandbox, session);
        using var client = new HttpMessageInvoker(handler, disposeHandler: false);
        using var upstreamRequest = BuildUpstreamRequest(context, session.Port);

        HttpResponseMessage upstreamResponse;
        try
        {
            upstreamResponse = await client.SendAsync(upstreamRequest, context.RequestAborted);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return;
        }
        catch (SandboxUnavailableException)
        {
            await WriteHtmlAsync(context, StatusCodes.Status502BadGateway, "Preview server unavailable",
                $"Nothing is listening on port {session.Port} in this workspace. Start the server and refresh.");
            return;
        }
        catch (HttpRequestException ex)
        {
            if (ex.InnerException is SandboxUnavailableException)
            {
                await WriteHtmlAsync(context, StatusCodes.Status502BadGateway, "Preview server unavailable",
                    $"Nothing is listening on port {session.Port} in this workspace. Start the server and refresh.");
                return;
            }
            log.LogDebug("Preview HTTP upstream error for {Workspace}:{Port}: {Type}", session.WorkspaceKey, session.Port, ex.GetType().Name);
            await WriteHtmlAsync(context, StatusCodes.Status502BadGateway, "Preview error",
                $"The server on port {session.Port} did not return a valid HTTP response.");
            return;
        }

        using (upstreamResponse)
        {
            CopyResponseHeaders(context, upstreamResponse, session.Port);
            if (!HttpMethods.IsHead(context.Request.Method))
            {
                var isSse = string.Equals(upstreamResponse.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase);
                await using var body = await upstreamResponse.Content.ReadAsStreamAsync(context.RequestAborted);
                if (isSse)
                    await CopyFlushingAsync(body, context.Response.Body, context.RequestAborted);
                else
                    await body.CopyToAsync(context.Response.Body, context.RequestAborted);
            }
        }
    }

    private async Task ProxyWebSocketAsync(HttpContext context, PreviewSession session, ISandboxClient sandbox, ILogger log)
    {
        using var handler = NewTunnelHandler(sandbox, session);
        using var invoker = new HttpMessageInvoker(handler, disposeHandler: false);
        using var upstream = new ClientWebSocket();

        foreach (var protocol in context.WebSockets.WebSocketRequestedProtocols)
            upstream.Options.AddSubProtocol(protocol);

        upstream.Options.SetRequestHeader("Origin", $"http://localhost:{session.Port}");
        if (ScrubCookieHeader(context.Request.Headers.Cookie) is { } scrubbedCookie)
            upstream.Options.SetRequestHeader("Cookie", scrubbedCookie);
        if (context.Request.Headers.UserAgent is { Count: > 0 } ua)
            upstream.Options.SetRequestHeader("User-Agent", ua.ToString());

        var target = new Uri($"ws://localhost:{session.Port}{context.Request.Path}{context.Request.QueryString}");
        try
        {
            await upstream.ConnectAsync(target, invoker, context.RequestAborted);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (ex is WebSocketException or HttpRequestException or SandboxUnavailableException or IOException)
        {
            log.LogDebug("Preview WebSocket upstream error for {Workspace}:{Port}: {Type}", session.WorkspaceKey, session.Port, ex.GetType().Name);
            await WriteHtmlAsync(context, StatusCodes.Status502BadGateway, "Preview WebSocket unavailable",
                $"Could not connect a WebSocket to port {session.Port} in this workspace.");
            return;
        }

        using var screenWindow = session.Port == ScreenWorkspaceResolver.NoVncPort
            && context.RequestServices.GetService<EgressWindows>() is { } egress
            ? await egress.OpenAsync(session.WorkspaceKey, session.Org, session.Room, context.RequestAborted)
            : null;
        using var downstream = await context.WebSockets.AcceptWebSocketAsync(upstream.SubProtocol);
        await RelayWebSocketsAsync(downstream, upstream, context.RequestAborted);
    }

    private static SocketsHttpHandler NewTunnelHandler(ISandboxClient sandbox, PreviewSession session) => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        AutomaticDecompression = DecompressionMethods.None,
        PooledConnectionLifetime = TimeSpan.Zero,
        ConnectCallback = async (_, ct) => await sandbox.OpenTcpAsync(session.WorkspaceKey, session.Port, ct),
    };

    private static HttpRequestMessage BuildUpstreamRequest(HttpContext context, int port)
    {
        var req = context.Request;
        var target = new Uri($"http://localhost:{port}{req.Path}{req.QueryString}");
        var msg = new HttpRequestMessage(new HttpMethod(req.Method), target);
        msg.Headers.Host = $"localhost:{port}";
        msg.Headers.TryAddWithoutValidation("X-Forwarded-Host", req.Host.Value);
        msg.Headers.TryAddWithoutValidation("X-Forwarded-Proto", req.Scheme);

        var hasBody = req.ContentLength > 0 || req.Headers.ContainsKey("Transfer-Encoding")
            || (!HttpMethods.IsGet(req.Method) && !HttpMethods.IsHead(req.Method) && !HttpMethods.IsDelete(req.Method) && !HttpMethods.IsTrace(req.Method));
        if (hasBody)
        {
            msg.Content = new StreamContent(req.Body);
            if (req.ContentLength is { } contentLength)
                msg.Content.Headers.ContentLength = contentLength;
        }

        foreach (var (key, value) in req.Headers)
        {
            if (HopByHopHeaders.Contains(key)) continue;
            if (string.Equals(key, "Cookie", StringComparison.OrdinalIgnoreCase))
            {
                if (ScrubCookieHeader(value) is { } cleaned)
                    msg.Headers.TryAddWithoutValidation("Cookie", cleaned);
                continue;
            }
            if (string.Equals(key, "Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
            if (!msg.Headers.TryAddWithoutValidation(key, value.ToArray()))
                msg.Content?.Headers.TryAddWithoutValidation(key, value.ToArray());
        }
        return msg;
    }

    private void CopyResponseHeaders(HttpContext context, HttpResponseMessage upstream, int port)
    {
        var resp = context.Response;
        resp.StatusCode = (int)upstream.StatusCode;

        string? upstreamCsp = null;
        void ApplyHeaders(HttpHeaders headers)
        {
            foreach (var (key, values) in headers)
            {
                if (string.Equals(key, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(key, "X-Frame-Options", StringComparison.OrdinalIgnoreCase)
                    || (!previewUrl.IsWildcard && string.Equals(key, "Service-Worker-Allowed", StringComparison.OrdinalIgnoreCase)))
                    continue;
                if (string.Equals(key, "Content-Security-Policy", StringComparison.OrdinalIgnoreCase))
                {
                    upstreamCsp = string.Join("; ", values);
                    continue;
                }
                if (string.Equals(key, "Set-Cookie", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var raw in values)
                        if (SanitizeSetCookie(raw) is { } sanitized)
                            resp.Headers.Append("Set-Cookie", sanitized);
                    continue;
                }
                if (string.Equals(key, "Location", StringComparison.OrdinalIgnoreCase)
                    && resp.StatusCode is >= 300 and < 400
                    && values.FirstOrDefault() is { } loc)
                {
                    resp.Headers.Location = RewriteLocalRedirect(loc, port);
                    continue;
                }
                resp.Headers[key] = values.ToArray();
            }
        }

        ApplyHeaders(upstream.Headers);
        ApplyHeaders(upstream.Content.Headers);
        if (!previewUrl.IsWildcard)
        {
            AppendVaryTokens(resp.Headers, "Service-Worker", "Sec-Fetch-Dest");
            if (IsJavaScriptResponse(context, upstream))
                resp.Headers.CacheControl = "no-store";
        }
        resp.Headers["Content-Security-Policy"] = BuildFrameAncestorsCsp(upstreamCsp, _publicOrigin);
    }

    private static bool IsJavaScriptResponse(HttpContext context, HttpResponseMessage upstream)
    {
        var mediaType = upstream.Content.Headers.ContentType?.MediaType;
        if (!string.IsNullOrEmpty(mediaType) && JavaScriptMediaTypes.Contains(mediaType))
            return true;

        var path = context.Request.Path.Value;
        return path is not null
            && (path.EndsWith(".js", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".mjs", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".cjs", StringComparison.OrdinalIgnoreCase));
    }

    private static void AppendVaryTokens(IHeaderDictionary headers, params string[] tokens)
    {
        var existing = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in headers.Vary)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = part.Trim();
                if (trimmed.Length > 0 && seen.Add(trimmed))
                    existing.Add(trimmed);
            }
        }
        foreach (var token in tokens)
        {
            if (seen.Add(token))
                existing.Add(token);
        }
        headers.Vary = string.Join(", ", existing);
    }

    public static bool IsServiceWorkerScriptRequest(HttpRequest request) =>
        HasHeaderToken(request.Headers["Service-Worker"], "script")
        || HasHeaderToken(request.Headers["Sec-Fetch-Dest"], "serviceworker");

    private static bool HasHeaderToken(Microsoft.Extensions.Primitives.StringValues values, string token)
    {
        foreach (var raw in values)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                if (string.Equals(part.Trim(), token, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    public static string? ScrubCookieHeader(Microsoft.Extensions.Primitives.StringValues rawHeaders)
    {
        if (rawHeaders.Count == 0) return null;
        var kept = new List<string>();
        foreach (var header in rawHeaders)
        {
            if (string.IsNullOrWhiteSpace(header)) continue;
            foreach (var part in header.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = part.Trim();
                var eq = trimmed.IndexOf('=');
                if (eq <= 0) continue;
                var name = trimmed[..eq].Trim();
                if (!ScrubbedCookies.Contains(name)) kept.Add(trimmed);
            }
        }
        return kept.Count > 0 ? string.Join("; ", kept) : null;
    }

    public static string? SanitizeSetCookie(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var segments = raw.Split(';');
        var nameValue = segments[0].Trim();
        var eq = nameValue.IndexOf('=');
        if (eq <= 0) return null;
        var cookieName = nameValue[..eq].Trim();
        if (ScrubbedCookies.Contains(cookieName)) return null;

        var kept = new List<string> { nameValue };
        for (var i = 1; i < segments.Length; i++)
        {
            var attr = segments[i].Trim();
            if (attr.Length == 0) continue;
            var attrEq = attr.IndexOf('=');
            var attrName = attrEq >= 0 ? attr[..attrEq].Trim() : attr;
            if (string.Equals(attrName, "Domain", StringComparison.OrdinalIgnoreCase)) continue;
            kept.Add(attr);
        }
        return string.Join("; ", kept);
    }

    public static string RewriteLocalRedirect(string location, int port)
    {
        if (!Uri.TryCreate(location, UriKind.Absolute, out var uri)) return location;
        var isLocal = uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || uri.Host == "127.0.0.1"
            || uri.Host is "::1" or "[::1]";
        var matchesPort = uri.Port == port || uri.IsDefaultPort;
        return isLocal && matchesPort ? uri.AbsolutePath + uri.Query + uri.Fragment : location;
    }

    public static string BuildFrameAncestorsCsp(string? existingCsp, string publicOrigin)
    {
        var directive = $"frame-ancestors 'self' {publicOrigin}";
        if (string.IsNullOrWhiteSpace(existingCsp)) return directive;
        var parts = existingCsp.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(d => d.Trim())
            .Where(d => d.Length > 0 && !d.StartsWith("frame-ancestors", StringComparison.OrdinalIgnoreCase))
            .ToList();
        parts.Add(directive);
        return string.Join("; ", parts);
    }

    private static async Task CopyFlushingAsync(Stream source, Stream destination, CancellationToken ct)
    {
        var buffer = new byte[8192];
        int n;
        while ((n = await source.ReadAsync(buffer, ct)) > 0)
        {
            await destination.WriteAsync(buffer.AsMemory(0, n), ct);
            await destination.FlushAsync(ct);
        }
    }

    private static async Task RelayWebSocketsAsync(WebSocket downstream, WebSocket upstream, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);

        async Task Pump(WebSocket from, WebSocket to)
        {
            var buffer = new byte[16 * 1024];
            try
            {
                while (!linked.IsCancellationRequested)
                {
                    var result = await from.ReceiveAsync(buffer, linked.Token);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        if (to.State is WebSocketState.Open or WebSocketState.CloseReceived)
                            await to.CloseOutputAsync(result.CloseStatus ?? WebSocketCloseStatus.NormalClosure, result.CloseStatusDescription ?? "", linked.Token);
                        break;
                    }
                    await to.SendAsync(buffer.AsMemory(0, result.Count), result.MessageType, result.EndOfMessage, linked.Token);
                }
            }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
            {
                await linked.CancelAsync();
            }
        }

        await Task.WhenAll(Pump(downstream, upstream), Pump(upstream, downstream));
    }

    private async Task WriteHtmlAsync(HttpContext context, int status, string title, string message)
    {
        if (context.Response.HasStarted) return;
        context.Response.StatusCode = status;
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Content-Security-Policy"] = BuildFrameAncestorsCsp(null, _publicOrigin);
        const string styles = "body{font-family:system-ui,-apple-system,sans-serif;max-width:34rem;margin:4rem auto;padding:0 1.25rem;color:#1f2328}h1{font-size:1.125rem}p{color:#57606a;line-height:1.5}";
        var html = $"""
            <!doctype html>
            <html lang="en">
            <head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>{WebUtility.HtmlEncode(title)}</title>
            <style>{styles}</style></head>
            <body><h1>{WebUtility.HtmlEncode(title)}</h1><p>{WebUtility.HtmlEncode(message)}</p></body>
            </html>
            """;
        await context.Response.WriteAsync(html, Encoding.UTF8, context.RequestAborted);
    }
}
