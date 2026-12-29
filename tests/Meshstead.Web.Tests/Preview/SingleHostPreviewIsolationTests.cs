using System.Net;
using System.Net.Sockets;
using System.Text;
using Meshstead.Orgs;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Web.Preview;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshstead.Web.Tests.Preview;

public sealed class SingleHostPreviewIsolationTests
{
    private sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class StubOrgSnapshotSource(OrgSnapshot snapshot) : IOrgSnapshotSource
    {
        public Task<OrgSnapshot> GetAsync(OrgId id, CancellationToken ct) => Task.FromResult(snapshot);
    }

    private sealed class RecordingSandboxClient(Func<string, int, CancellationToken, Task<Stream>>? onOpenTcp = null) : ISandboxClient
    {
        public int OpenTcpCalls { get; private set; }

        public Task<Stream> OpenTcpAsync(string workspace, int port, CancellationToken ct)
        {
            OpenTcpCalls++;
            if (onOpenTcp is null)
                throw new InvalidOperationException("Unexpected OpenTcpAsync call.");
            return onOpenTcp(workspace, port, ct);
        }

        public Task<RunResult> RunAsync(string workspace, RunRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task<FileContent?> ReadFileAsync(string workspace, string path, CancellationToken ct) => throw new NotSupportedException();
        public Task<WriteFileResult> WriteFileAsync(string workspace, string path, WriteFileRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task<FileListing?> ListAsync(string workspace, string path, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> RestoreAsync(string workspace, string checkpoint, bool replaceCopy, CancellationToken ct) => throw new NotSupportedException();
        public Task<SandboxStatus> StatusAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<SandboxExport?> ExportAsync(string workspace, string path, long maxBytes, CancellationToken ct) => throw new NotSupportedException();
        public Task<WorkspaceUsage> UsageAsync(string workspace, CancellationToken ct) => throw new NotSupportedException();
        public Task<SandboxZip> ZipAsync(string workspace, CancellationToken ct) => throw new NotSupportedException();
        public Task StopAsync(string workspace, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteWorkspaceAsync(string workspace, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteCheckpointsAsync(string workspace, IReadOnlyList<string> ids, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class MinimalUpstreamServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();

        public int Port { get; }

        public MinimalUpstreamServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptLoopAsync();
        }

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var tcp = await _listener.AcceptTcpClientAsync(_cts.Token);
                    _ = Task.Run(() => HandleAsync(tcp), _cts.Token);
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
        }

        private async Task HandleAsync(TcpClient tcp)
        {
            using (tcp)
            await using (var stream = tcp.GetStream())
            {
                var buf = new byte[4096];
                var sb = new StringBuilder();
                while (!sb.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    var n = await stream.ReadAsync(buf, _cts.Token);
                    if (n == 0) return;
                    sb.Append(Encoding.Latin1.GetString(buf, 0, n));
                }
                var firstLine = sb.ToString().Split("\r\n")[0];
                var path = firstLine.Split(' ')[1];
                var contentType = path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
                    || path.EndsWith(".mjs", StringComparison.OrdinalIgnoreCase)
                    ? "text/plain; charset=utf-8"
                    : "application/javascript; charset=utf-8";
                var body = Encoding.UTF8.GetBytes($"ok:{path}");
                var response = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\n" +
                    $"Content-Type: {contentType}\r\n" +
                    $"Content-Length: {body.Length}\r\n" +
                    $"Cache-Control: public, max-age=31536000\r\n" +
                    $"Vary: Accept-Encoding\r\n" +
                    $"Service-Worker-Allowed: /\r\n" +
                    $"X-Upstream-Echo: {path}\r\n" +
                    $"Connection: close\r\n\r\n");
                await stream.WriteAsync(response, _cts.Token);
                await stream.WriteAsync(body, _cts.Token);
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            _cts.Dispose();
        }
    }

    private static (PublicUrl Public, PreviewUrl Preview) BuildUrls(string previewOrigin)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Meshstead:PublicUrl"] = "https://meshstead.example.org",
                ["Meshstead:Preview:PublicUrl"] = previewOrigin,
            })
            .Build();
        var pub = PublicUrl.Read(config);
        return (pub, PreviewUrl.Read(config, pub));
    }

    private static DefaultHttpContext CreateContext(string host, string path, string? query = null, string? sessionCookie = null)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = HttpMethods.Get;
        ctx.Request.Scheme = "https";
        ctx.Request.Host = HostString.FromUriComponent(host);
        ctx.Request.Path = path;
        if (query is not null)
            ctx.Request.QueryString = new QueryString(query);
        if (sessionCookie is not null)
            ctx.Request.Headers.Cookie = $"{PreviewProxyMiddleware.PreviewCookieName}={sessionCookie}";
        ctx.Response.Body = new MemoryStream();
        return ctx;
    }

    private static string ExtractPreviewCookieValue(HttpContext ctx)
    {
        var header = ctx.Response.Headers.SetCookie.ToString();
        header.ShouldContain($"{PreviewProxyMiddleware.PreviewCookieName}=");
        var start = header.IndexOf($"{PreviewProxyMiddleware.PreviewCookieName}=", StringComparison.Ordinal)
            + PreviewProxyMiddleware.PreviewCookieName.Length + 1;
        var end = header.IndexOf(';', start);
        return end >= 0 ? header[start..end] : header[start..];
    }

    private static (OrgId Org, PersonId Alice, PersonId Bob, RoomId RoomA, RoomId RoomB, StubOrgSnapshotSource Snapshots) CreateOrgFixture()
    {
        var orgId = new OrgId(Guid.NewGuid());
        var alice = new PersonId(Guid.NewGuid());
        var bob = new PersonId(Guid.NewGuid());
        var roomA = new RoomId(Guid.NewGuid());
        var roomB = new RoomId(Guid.NewGuid());
        var snapshot = new OrgSnapshot(
            orgId,
            new Dictionary<PersonId, OrgRole>
            {
                [alice] = OrgRole.Member,
                [bob] = OrgRole.Member,
            },
            new Dictionary<RoomId, IReadOnlySet<PersonId>>
            {
                [roomA] = new HashSet<PersonId> { alice, bob },
                [roomB] = new HashSet<PersonId> { alice, bob },
            });
        return (orgId, alice, bob, roomA, roomB, new StubOrgSnapshotSource(snapshot));
    }

    [Fact]
    public async Task single_host_enter_emits_clear_site_data_on_first_entry_and_workspace_or_person_switch_and_revokes_prior_session()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.Zero));
        var sessions = new PreviewSessionStore(clock);
        var (pub, prev) = BuildUrls("https://preview.example.org");
        var middleware = new PreviewProxyMiddleware(_ => Task.CompletedTask, prev, pub, sessions);
        var (org, alice, bob, roomA, roomB, snapshots) = CreateOrgFixture();
        var sandbox = new RecordingSandboxClient();

        // 1. First entry (no prior cookie): emits Clear-Site-Data for cache & storage, NOT cookies.
        var t1 = sessions.IssueTicket(alice, org, roomA, Guid.NewGuid(), new Workspace("ws-a", Scope.Room(roomA)), 5173);
        var c1 = CreateContext("preview.example.org", PreviewProxyMiddleware.EnterPath, $"?ticket={Uri.EscapeDataString(t1.Token)}&next=%2F");
        await middleware.InvokeAsync(c1, sandbox, snapshots, NullLogger<PreviewProxyMiddleware>.Instance);

        c1.Response.StatusCode.ShouldBe(StatusCodes.Status302Found);
        c1.Response.Headers["Clear-Site-Data"].ToString().ShouldBe("\"cache\", \"storage\"");
        c1.Response.Headers["Clear-Site-Data"].ToString().ShouldNotContain("cookies");
        var session1 = ExtractPreviewCookieValue(c1);
        sessions.PeekSession(session1).ShouldNotBeNull();

        // 2. Re-entering the SAME workspace for the SAME person: no Clear-Site-Data emitted.
        var t2 = sessions.IssueTicket(alice, org, roomA, Guid.NewGuid(), new Workspace("ws-a", Scope.Room(roomA)), 5173);
        var c2 = CreateContext("preview.example.org", PreviewProxyMiddleware.EnterPath, $"?ticket={Uri.EscapeDataString(t2.Token)}&next=%2F", sessionCookie: session1);
        await middleware.InvokeAsync(c2, sandbox, snapshots, NullLogger<PreviewProxyMiddleware>.Instance);

        c2.Response.StatusCode.ShouldBe(StatusCodes.Status302Found);
        c2.Response.Headers.ContainsKey("Clear-Site-Data").ShouldBeFalse();
        var session2 = ExtractPreviewCookieValue(c2);
        sessions.PeekSession(session2).ShouldNotBeNull();

        // 3. Switching to a DIFFERENT workspace (same person): emits Clear-Site-Data and revokes prior session.
        var t3 = sessions.IssueTicket(alice, org, roomB, Guid.NewGuid(), new Workspace("ws-b", Scope.Room(roomB)), 5173);
        var c3 = CreateContext("preview.example.org", PreviewProxyMiddleware.EnterPath, $"?ticket={Uri.EscapeDataString(t3.Token)}&next=%2F", sessionCookie: session2);
        await middleware.InvokeAsync(c3, sandbox, snapshots, NullLogger<PreviewProxyMiddleware>.Instance);

        c3.Response.StatusCode.ShouldBe(StatusCodes.Status302Found);
        c3.Response.Headers["Clear-Site-Data"].ToString().ShouldBe("\"cache\", \"storage\"");
        sessions.PeekSession(session2).ShouldBeNull();
        var session3 = ExtractPreviewCookieValue(c3);
        sessions.PeekSession(session3).ShouldNotBeNull();

        // 4. Switching to a DIFFERENT person (even on the same workspace): emits Clear-Site-Data and revokes prior session.
        var t4 = sessions.IssueTicket(bob, org, roomB, Guid.NewGuid(), new Workspace("ws-b", Scope.Room(roomB)), 5173);
        var c4 = CreateContext("preview.example.org", PreviewProxyMiddleware.EnterPath, $"?ticket={Uri.EscapeDataString(t4.Token)}&next=%2F", sessionCookie: session3);
        await middleware.InvokeAsync(c4, sandbox, snapshots, NullLogger<PreviewProxyMiddleware>.Instance);

        c4.Response.StatusCode.ShouldBe(StatusCodes.Status302Found);
        c4.Response.Headers["Clear-Site-Data"].ToString().ShouldBe("\"cache\", \"storage\"");
        sessions.PeekSession(session3).ShouldBeNull();
    }

    [Fact]
    public async Task wildcard_enter_does_not_emit_clear_site_data()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.Zero));
        var sessions = new PreviewSessionStore(clock);
        var (pub, prev) = BuildUrls("https://*.preview.example.org");
        var middleware = new PreviewProxyMiddleware(_ => Task.CompletedTask, prev, pub, sessions);
        var (org, alice, _, roomA, roomB, snapshots) = CreateOrgFixture();
        var sandbox = new RecordingSandboxClient();

        var t1 = sessions.IssueTicket(alice, org, roomA, Guid.NewGuid(), new Workspace("ws-a", Scope.Room(roomA)), 5173);
        var c1 = CreateContext($"{t1.Slug}.preview.example.org", PreviewProxyMiddleware.EnterPath, $"?ticket={Uri.EscapeDataString(t1.Token)}&next=%2F");
        await middleware.InvokeAsync(c1, sandbox, snapshots, NullLogger<PreviewProxyMiddleware>.Instance);

        c1.Response.StatusCode.ShouldBe(StatusCodes.Status302Found);
        c1.Response.Headers.ContainsKey("Clear-Site-Data").ShouldBeFalse();
        var session1 = ExtractPreviewCookieValue(c1);

        var t2 = sessions.IssueTicket(alice, org, roomB, Guid.NewGuid(), new Workspace("ws-b", Scope.Room(roomB)), 5173);
        var c2 = CreateContext($"{t2.Slug}.preview.example.org", PreviewProxyMiddleware.EnterPath, $"?ticket={Uri.EscapeDataString(t2.Token)}&next=%2F", sessionCookie: session1);
        await middleware.InvokeAsync(c2, sandbox, snapshots, NullLogger<PreviewProxyMiddleware>.Instance);

        c2.Response.StatusCode.ShouldBe(StatusCodes.Status302Found);
        c2.Response.Headers.ContainsKey("Clear-Site-Data").ShouldBeFalse();
        sessions.PeekSession(session1).ShouldNotBeNull();
    }

    [Fact]
    public async Task invalid_ticket_in_single_host_mode_returns_403_without_clear_site_data_or_revocation()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.Zero));
        var sessions = new PreviewSessionStore(clock);
        var (pub, prev) = BuildUrls("https://preview.example.org");
        var middleware = new PreviewProxyMiddleware(_ => Task.CompletedTask, prev, pub, sessions);
        var (org, alice, _, roomA, _, snapshots) = CreateOrgFixture();
        var sandbox = new RecordingSandboxClient();

        var validTicket = sessions.IssueTicket(alice, org, roomA, Guid.NewGuid(), new Workspace("ws-a", Scope.Room(roomA)), 5173);
        var activeSession = sessions.RedeemTicket(validTicket.Token, null)!;

        var invalidCtx = CreateContext("preview.example.org", PreviewProxyMiddleware.EnterPath, "?ticket=bogus&next=%2F", sessionCookie: activeSession.Id);
        await middleware.InvokeAsync(invalidCtx, sandbox, snapshots, NullLogger<PreviewProxyMiddleware>.Instance);

        invalidCtx.Response.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
        invalidCtx.Response.Headers.ContainsKey("Clear-Site-Data").ShouldBeFalse();
        sessions.PeekSession(activeSession.Id).ShouldNotBeNull();
    }

    [Theory]
    [InlineData("Service-Worker", "script")]
    [InlineData("Service-Worker", " SCRIPT ")]
    [InlineData("Sec-Fetch-Dest", "serviceworker")]
    [InlineData("Sec-Fetch-Dest", "ServiceWorker")]
    public async Task single_host_preview_blocks_service_worker_scripts_before_calling_sandbox(string headerName, string headerValue)
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.Zero));
        var sessions = new PreviewSessionStore(clock);
        var (pub, prev) = BuildUrls("https://preview.example.org");
        var middleware = new PreviewProxyMiddleware(_ => Task.CompletedTask, prev, pub, sessions);
        var (org, alice, _, roomA, _, snapshots) = CreateOrgFixture();
        var sandbox = new RecordingSandboxClient();

        var ticket = sessions.IssueTicket(alice, org, roomA, Guid.NewGuid(), new Workspace("ws-a", Scope.Room(roomA)), 5173);
        var session = sessions.RedeemTicket(ticket.Token, null)!;

        var ctx = CreateContext("preview.example.org", "/sw.js", sessionCookie: session.Id);
        ctx.Request.Headers[headerName] = headerValue;

        await middleware.InvokeAsync(ctx, sandbox, snapshots, NullLogger<PreviewProxyMiddleware>.Instance);

        ctx.Response.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
        ctx.Response.ContentType.ShouldBe("text/plain; charset=utf-8");
        ctx.Response.Headers.CacheControl.ToString().ShouldBe("no-store");
        sandbox.OpenTcpCalls.ShouldBe(0);

        ctx.Response.Body.Position = 0;
        var body = await new StreamReader(ctx.Response.Body, Encoding.UTF8).ReadToEndAsync();
        body.ShouldBe("Service workers are disabled in single-host preview mode.");
    }

    [Fact]
    public async Task single_host_proxies_normal_requests_and_strips_service_worker_allowed_while_wildcard_preserves_both()
    {
        using var upstream = new MinimalUpstreamServer();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.Zero));
        var (org, alice, _, roomA, _, snapshots) = CreateOrgFixture();

        RecordingSandboxClient NewSandbox() => new(async (_, _, ct) =>
        {
            var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, upstream.Port, ct);
            return tcp.GetStream();
        });

        // Single-host mode: normal GET succeeds, strips Service-Worker-Allowed, appends Vary tokens,
        // and forces Cache-Control: no-store on JavaScript responses (by media type or extension).
        {
            var sessions = new PreviewSessionStore(clock);
            var (pub, prev) = BuildUrls("https://preview.example.org");
            var middleware = new PreviewProxyMiddleware(_ => Task.CompletedTask, prev, pub, sessions);
            var sandbox = NewSandbox();

            var ticket = sessions.IssueTicket(alice, org, roomA, Guid.NewGuid(), new Workspace("ws-a", Scope.Room(roomA)), upstream.Port);
            var session = sessions.RedeemTicket(ticket.Token, null)!;

            var ctx = CreateContext("preview.example.org", "/app.js", sessionCookie: session.Id);
            await middleware.InvokeAsync(ctx, sandbox, snapshots, NullLogger<PreviewProxyMiddleware>.Instance);

            ctx.Response.StatusCode.ShouldBe(StatusCodes.Status200OK);
            sandbox.OpenTcpCalls.ShouldBe(1);
            ctx.Response.Headers.ContainsKey("Service-Worker-Allowed").ShouldBeFalse();
            ctx.Response.Headers.CacheControl.ToString().ShouldBe("no-store");
            var varyTokens = ctx.Response.Headers.Vary.ToString().Split(',').Select(v => v.Trim()).ToList();
            varyTokens.ShouldContain("Accept-Encoding");
            varyTokens.ShouldContain("Service-Worker");
            varyTokens.ShouldContain("Sec-Fetch-Dest");
            ctx.Response.Headers["X-Upstream-Echo"].ToString().ShouldBe("/app.js");
            ctx.Response.Body.Position = 0;
            (await new StreamReader(ctx.Response.Body, Encoding.UTF8).ReadToEndAsync()).ShouldBe("ok:/app.js");

            // Extension-based JS check (.mjs served with text/plain still forced to no-store).
            var mjsCtx = CreateContext("preview.example.org", "/worker.mjs", sessionCookie: session.Id);
            await middleware.InvokeAsync(mjsCtx, sandbox, snapshots, NullLogger<PreviewProxyMiddleware>.Instance);
            mjsCtx.Response.StatusCode.ShouldBe(StatusCodes.Status200OK);
            mjsCtx.Response.Headers.CacheControl.ToString().ShouldBe("no-store");

            // Non-JS response keeps upstream Cache-Control while still carrying Vary tokens.
            var txtCtx = CreateContext("preview.example.org", "/data.txt", sessionCookie: session.Id);
            await middleware.InvokeAsync(txtCtx, sandbox, snapshots, NullLogger<PreviewProxyMiddleware>.Instance);
            txtCtx.Response.StatusCode.ShouldBe(StatusCodes.Status200OK);
            txtCtx.Response.Headers.CacheControl.ToString().ShouldBe("public, max-age=31536000");
            txtCtx.Response.Headers.Vary.ToString().ShouldContain("Service-Worker");
        }

        // Wildcard mode: SW script requests pass through, Service-Worker-Allowed and Cache-Control are preserved,
        // and Vary: Service-Worker is not injected.
        {
            var sessions = new PreviewSessionStore(clock);
            var (pub, prev) = BuildUrls("https://*.preview.example.org");
            var middleware = new PreviewProxyMiddleware(_ => Task.CompletedTask, prev, pub, sessions);
            var sandbox = NewSandbox();

            var ticket = sessions.IssueTicket(alice, org, roomA, Guid.NewGuid(), new Workspace("ws-a", Scope.Room(roomA)), upstream.Port);
            var session = sessions.RedeemTicket(ticket.Token, ticket.Slug)!;

            var ctx = CreateContext($"{ticket.Slug}.preview.example.org", "/sw.js", sessionCookie: session.Id);
            ctx.Request.Headers["Service-Worker"] = "script";
            ctx.Request.Headers["Sec-Fetch-Dest"] = "serviceworker";
            await middleware.InvokeAsync(ctx, sandbox, snapshots, NullLogger<PreviewProxyMiddleware>.Instance);

            ctx.Response.StatusCode.ShouldBe(StatusCodes.Status200OK);
            sandbox.OpenTcpCalls.ShouldBe(1);
            ctx.Response.Headers["Service-Worker-Allowed"].ToString().ShouldBe("/");
            ctx.Response.Headers.CacheControl.ToString().ShouldBe("public, max-age=31536000");
            ctx.Response.Headers.Vary.ToString().ShouldBe("Accept-Encoding");
            ctx.Response.Body.Position = 0;
            (await new StreamReader(ctx.Response.Body, Encoding.UTF8).ReadToEndAsync()).ShouldBe("ok:/sw.js");
        }
    }

    [Fact]
    public async Task single_host_workspace_switch_expires_app_cookies_while_preserving_preview_and_auth_cookies()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.Zero));
        var sessions = new PreviewSessionStore(clock);
        var (pub, prev) = BuildUrls("https://preview.example.org");
        var middleware = new PreviewProxyMiddleware(_ => Task.CompletedTask, prev, pub, sessions);
        var (org, alice, _, roomA, roomB, snapshots) = CreateOrgFixture();
        var sandbox = new RecordingSandboxClient();

        var t1 = sessions.IssueTicket(alice, org, roomA, Guid.NewGuid(), new Workspace("ws-a", Scope.Room(roomA)), 5173);
        var s1 = sessions.RedeemTicket(t1.Token, null)!;

        var t2 = sessions.IssueTicket(alice, org, roomB, Guid.NewGuid(), new Workspace("ws-b", Scope.Room(roomB)), 5173);
        var switchCtx = CreateContext("preview.example.org", PreviewProxyMiddleware.EnterPath, $"?ticket={Uri.EscapeDataString(t2.Token)}&next=%2F");
        switchCtx.Request.Headers.Cookie = $"{PreviewProxyMiddleware.PreviewCookieName}={s1.Id}; app_session=stale-ws-a; meshstead.auth=do-not-delete";

        await middleware.InvokeAsync(switchCtx, sandbox, snapshots, NullLogger<PreviewProxyMiddleware>.Instance);

        switchCtx.Response.StatusCode.ShouldBe(StatusCodes.Status302Found);
        var setCookies = switchCtx.Response.Headers.SetCookie.ToArray();

        setCookies.ShouldContain(c => c!.StartsWith("app_session=;", StringComparison.Ordinal)
            && c.Contains("expires=Thu, 01 Jan 1970 00:00:00 GMT", StringComparison.OrdinalIgnoreCase)
            && c.Contains("path=/", StringComparison.OrdinalIgnoreCase));

        setCookies.ShouldContain(c => c!.StartsWith($"{PreviewProxyMiddleware.PreviewCookieName}=", StringComparison.Ordinal)
            && !c.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase));

        setCookies.ShouldNotContain(c => c!.StartsWith("meshstead.auth=", StringComparison.OrdinalIgnoreCase));
        sessions.PeekSession(s1.Id).ShouldBeNull();
    }

    [Fact]
    public void peek_session_does_not_extend_expiry_and_revoke_session_removes_session()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.Zero));
        var sessions = new PreviewSessionStore(clock);
        var (org, alice, _, roomA, _, _) = CreateOrgFixture();

        var ticket = sessions.IssueTicket(alice, org, roomA, Guid.NewGuid(), new Workspace("ws-a", Scope.Room(roomA)), 5173);
        var session = sessions.RedeemTicket(ticket.Token, null)!;
        var initialExpiry = session.ExpiresAt;

        clock.Advance(TimeSpan.FromHours(2));
        var peeked = sessions.PeekSession(session.Id);
        peeked.ShouldNotBeNull();
        peeked.ExpiresAt.ShouldBe(initialExpiry);

        clock.Advance(TimeSpan.FromHours(3)); // Past 4h sliding expiry
        sessions.PeekSession(session.Id).ShouldBeNull();

        var ticket2 = sessions.IssueTicket(alice, org, roomA, Guid.NewGuid(), new Workspace("ws-a", Scope.Room(roomA)), 5173);
        var session2 = sessions.RedeemTicket(ticket2.Token, null)!;
        sessions.RevokeSession(session2.Id);
        sessions.PeekSession(session2.Id).ShouldBeNull();
        sessions.TryGetSession(session2.Id, null).ShouldBeNull();
    }
}
