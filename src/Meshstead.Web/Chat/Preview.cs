using System.Net.Http.Headers;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace Meshstead.Web.Chat;

/// <summary>
/// SPIKE (spike/dev-workspace). <c>/preview/{roomId}/{port}/{**path}</c>: opens a server running in a dev room's
/// workspace. The viewer must be signed in and in the room now, and the room must be a dev room; the request goes to
/// the sandbox service, which tunnels it into the container. Meshstead's cookies are never forwarded.
/// <para>
/// With <c>Meshstead:Sandbox:PreviewHost</c> set (e.g. <c>127.0.0.1:8781</c> beside <c>localhost:8781</c>), the
/// preview is served from that other host, so the app's JavaScript does not run on Meshstead's origin (where it could
/// call the API as the viewer). On Meshstead's host the route checks the session and hands a two-minute ticket to the
/// preview host; there the ticket becomes a cookie for that one room and port, and membership is checked again on every
/// request. The preview host serves nothing but <c>/preview/</c>.
/// </para>
/// </summary>
public static class Preview
{
    public const string TicketQuery = "meshstead-preview-ticket";
    private const string CookieName = "meshstead.preview";
    private const string Purpose = "Meshstead.Spike.Preview";

    private static readonly HashSet<string> Dropped = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Transfer-Encoding", "TE", "Trailer", "Upgrade", "Proxy-Connection",
        "Host", "Cookie", "Authorization",
    };

    private static HttpClient? _http;

    /// <summary>Before routing: on the preview host, anything but /preview/ is not there.</summary>
    public static void UsePreviewHost(WebApplication app)
    {
        var previewHost = app.Configuration["Meshstead:Sandbox:PreviewHost"];
        if (string.IsNullOrWhiteSpace(previewHost)) return;
        app.Use(async (ctx, next) =>
        {
            if (IsPreviewHost(ctx, previewHost) && !ctx.Request.Path.StartsWithSegments("/preview"))
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            await next();
        });
    }

    public static void Map(WebApplication app) =>
        // Anonymous to the auth middleware: on the preview host there is no session cookie; the checks are below.
        app.Map("/preview/{roomId:guid}/{port:int}/{**path}", Handle).AllowAnonymous();

    private static bool IsPreviewHost(HttpContext ctx, string previewHost) =>
        string.Equals(ctx.Request.Host.Value, previewHost, StringComparison.OrdinalIgnoreCase);

    private static async Task Handle(HttpContext ctx, Guid roomId, int port, string? path, IQuerySession session,
        IDataProtectionProvider protection, IOptions<SandboxOptions> sandbox, IConfiguration config)
    {
        var ct = ctx.RequestAborted;
        if (port is < 3000 or > 9000 || !DevWorkspaces.IsDevRoom(roomId)) { ctx.Response.StatusCode = 404; return; }

        var previewHost = config["Meshstead:Sandbox:PreviewHost"];
        var protector = protection.CreateProtector(Purpose).ToTimeLimitedDataProtector();
        var scope = $"{roomId:N}|{port}";
        var cookiePath = $"/preview/{roomId}/{port}/";

        if (string.IsNullOrWhiteSpace(previewHost))
        {
            // Same origin (the brief's literal route): the session cookie, and membership.
            if (ctx.User.GetPersonId() is not { } me || !await InRoomAsync(session, me.Value, roomId, ct)) { await NotThere(ctx); return; }
            await ForwardAsync(ctx, roomId, port, path, sandbox.Value, sameOrigin: true);
            return;
        }

        if (!IsPreviewHost(ctx, previewHost))
        {
            // Meshstead's host: check the session, then hand over to the preview host with a short ticket.
            if (ctx.User.GetPersonId() is not { } me || !await InRoomAsync(session, me.Value, roomId, ct)) { await NotThere(ctx); return; }
            var ticket = protector.Protect($"{me.Value:N}|{scope}", TimeSpan.FromMinutes(2));
            var query = QueryWithout(ctx.Request.Query, TicketQuery);
            query.Add($"{TicketQuery}={Uri.EscapeDataString(ticket)}");
            ctx.Response.Redirect($"{ctx.Request.Scheme}://{previewHost}{cookiePath}{path}?{string.Join('&', query)}");
            return;
        }

        // The preview host. A ticket becomes this room and port's cookie, then the same address without it.
        if (ctx.Request.Query.TryGetValue(TicketQuery, out var t) && Unprotect(protector, t.ToString(), scope) is { } fromTicket)
        {
            ctx.Response.Cookies.Append(CookieName, protector.Protect($"{fromTicket:N}|{scope}", TimeSpan.FromHours(12)), new CookieOptions
            {
                Path = cookiePath,
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Secure = ctx.Request.IsHttps,
                MaxAge = TimeSpan.FromHours(12),
            });
            var rest = QueryWithout(ctx.Request.Query, TicketQuery);
            ctx.Response.Redirect($"{cookiePath}{path}{(rest.Count > 0 ? "?" + string.Join('&', rest) : "")}");
            return;
        }
        var person = ctx.Request.Cookies.TryGetValue(CookieName, out var c) ? Unprotect(protector, c, scope) : null;
        if (person is null)
        {
            // No cookie for this preview yet (or it ran out): back to Meshstead's host, which hands out a new ticket.
            var publicUrl = config["Meshstead:PublicUrl"]!.TrimEnd('/');
            ctx.Response.Redirect($"{publicUrl}{cookiePath}{path}{ctx.Request.QueryString}");
            return;
        }
        if (!await InRoomAsync(session, person.Value, roomId, ct)) { await NotThere(ctx); return; }
        await ForwardAsync(ctx, roomId, port, path, sandbox.Value, sameOrigin: false);
    }

    private static Guid? Unprotect(ITimeLimitedDataProtector protector, string value, string scope)
    {
        try
        {
            var parts = protector.Unprotect(value).Split('|', 2);
            return parts.Length == 2 && parts[1] == scope && Guid.TryParseExact(parts[0], "N", out var person) ? person : null;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    private static List<string> QueryWithout(IQueryCollection query, string name) =>
        query.Where(q => q.Key != name)
            .SelectMany(q => q.Value.Select(v => $"{Uri.EscapeDataString(q.Key)}={Uri.EscapeDataString(v ?? "")}"))
            .ToList();

    /// <summary>The person exists, and is in the room now (the same rule as every room endpoint).</summary>
    private static async Task<bool> InRoomAsync(IQuerySession session, Guid personId, Guid roomId, CancellationToken ct)
    {
        var person = await session.LoadAsync<Person>(personId, ct);
        return person is not null && await session.MemberRoomAsync(roomId, person, ct) is not null;
    }

    private static Task NotThere(HttpContext ctx)
    {
        ctx.Response.StatusCode = StatusCodes.Status404NotFound;
        return Task.CompletedTask;
    }

    private static async Task ForwardAsync(HttpContext ctx, Guid roomId, int port, string? path, SandboxOptions options, bool sameOrigin)
    {
        var http = _http ??= new HttpClient(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false, UseProxy = false })
        {
            BaseAddress = new Uri(options.Url!.TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromMinutes(5),
        };
        var key = WorkspaceKey.ForRoom(roomId);
        var query = QueryWithout(ctx.Request.Query, TicketQuery);
        using var request = new HttpRequestMessage(new HttpMethod(ctx.Request.Method),
            // The app sees the path the browser asked for, prefix and all: it serves under its base path ($MESHSTEAD_PREVIEW<port>/).
            $"v1/workspaces/{key}/preview/{port}/preview/{roomId}/{port}/{path}{(query.Count > 0 ? "?" + string.Join('&', query) : "")}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Token);
        if (ctx.Request.ContentLength > 0 || ctx.Request.Headers.TransferEncoding.Count > 0)
            request.Content = new StreamContent(ctx.Request.Body);
        foreach (var (name, values) in ctx.Request.Headers)
        {
            if (Dropped.Contains(name) || name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase)) continue;
            if (!request.Headers.TryAddWithoutValidation(name, values.ToArray()))
                request.Content?.Headers.TryAddWithoutValidation(name, values.ToArray());
        }
        // The app's own cookies go through; Meshstead's (meshstead.*) never do.
        var cookies = ctx.Request.Cookies.Where(kv => !kv.Key.StartsWith("meshstead.", StringComparison.OrdinalIgnoreCase))
            .Select(kv => $"{kv.Key}={kv.Value}").ToList();
        if (cookies.Count > 0) request.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", cookies));

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ctx.RequestAborted);
        }
        catch (Exception) when (!ctx.RequestAborted.IsCancellationRequested)
        {
            ctx.Response.StatusCode = StatusCodes.Status502BadGateway;
            await ctx.Response.WriteAsync("The sandbox can't be reached.\n");
            return;
        }
        using (response)
        {
            ctx.Response.StatusCode = (int)response.StatusCode;
            foreach (var (name, values) in response.Headers.Concat(response.Content.Headers))
            {
                if (Dropped.Contains(name)) continue;
                // On Meshstead's own origin the app must not set cookies (it could replace the session's).
                if (sameOrigin && name.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase)) continue;
                ctx.Response.Headers[name] = values.ToArray();
            }
            await using var body = await response.Content.ReadAsStreamAsync(ctx.RequestAborted);
            await body.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
        }
    }
}
