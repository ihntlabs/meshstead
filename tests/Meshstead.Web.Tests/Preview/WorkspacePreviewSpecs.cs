using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Artifacts;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Web.Preview;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Preview;

[Collection("meshstead")]
public class WorkspacePreviewSpecs(MeshsteadFixture f) : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<Guid> OrgAsync(Guid threadId)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<ConversationThread>(threadId))!.OrgId;
    }

    private async Task<ToolExecuted> ExecutedAsync(ExecuteTool cmd)
    {
        var tracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).InvokeMessageAndWaitAsync(cmd);
        return tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages())
            .OfType<ToolExecuted>().Distinct().ShouldHaveSingleItem();
    }

    private async Task<OpenPreviewResponse> OpenPreviewAsync(Guid person, Guid threadId, string agent, int port, string path = "/")
    {
        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            s.Post.Json(new OpenPreviewRequest(null, agent, port, path)).ToUrl($"/api/threads/{threadId}/preview");
            s.StatusCodeShouldBe(200);
        });
        return JsonSerializer.Deserialize<OpenPreviewResponse>(await res.ReadAsTextAsync(), Json)!;
    }

    private static (string Host, string Ticket, string Next, string Slug) ParseEnterUrl(string url)
    {
        var uri = new Uri(url);
        var host = uri.Authority;
        var slug = uri.Host.Split('.')[0];
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query);
        return (host, query["ticket"].ToString(), query["next"].ToString(), slug);
    }

    private async Task<string> RedeemPreviewCookieAsync(string previewHost, string ticket, string next = "/")
    {
        using var client = f.Host.Server.CreateClient();
        using var req = new HttpRequestMessage(HttpMethod.Get,
            $"https://{previewHost}/_meshstead/enter?ticket={Uri.EscapeDataString(ticket)}&next={Uri.EscapeDataString(next)}");
        req.Headers.Host = previewHost;
        using var resp = await client.SendAsync(req);
        resp.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        resp.Headers.Location?.ToString().ShouldBe(next);

        var setCookie = resp.Headers.GetValues("Set-Cookie").ShouldHaveSingleItem();
        setCookie.ShouldContain("meshstead.preview=");
        setCookie.ShouldContain("httponly", Case.Insensitive);
        setCookie.ShouldContain("secure", Case.Insensitive);
        setCookie.ShouldContain("samesite=none", Case.Insensitive);
        setCookie.ShouldNotContain("domain=", Case.Insensitive);
        return setCookie.Split(';', 2)[0];
    }

    [Fact]
    public async Task config_and_host_isolation_prevent_cross_routing()
    {
        var fam = await f.FamilyAsync(provider: "fake");

        var cfgRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/preview/config");
            s.StatusCodeShouldBe(200);
        });
        var cfg = JsonSerializer.Deserialize<PreviewConfigView>(await cfgRes.ReadAsTextAsync(), Json)!;
        cfg.Enabled.ShouldBeTrue();
        cfg.Wildcard.ShouldBeTrue();

        using var client = f.Host.Server.CreateClient();
        const string previewHost = "0123456789abcdef.preview.meshstead.test";

        // Preview host must never serve main Meshstead API routes or SPA root.
        using (var apiReq = new HttpRequestMessage(HttpMethod.Get, $"https://{previewHost}/api/rooms"))
        {
            apiReq.Headers.Host = previewHost;
            using var apiResp = await client.SendAsync(apiReq);
            apiResp.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        // Main host must never execute preview ticket redemption.
        using (var mainReq = new HttpRequestMessage(HttpMethod.Get, "https://meshstead.test/_meshstead/enter?ticket=abc&next=/"))
        {
            mainReq.Headers.Host = "meshstead.test";
            using var mainResp = await client.SendAsync(mainReq);
            mainResp.Headers.TryGetValues("Set-Cookie", out var cookies).ShouldBeFalse();
        }
    }

    [Fact]
    public async Task tickets_are_single_use_and_bound_to_their_slug()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var open = await OpenPreviewAsync(fam.Jeff, fam.PJThread, "jules", 5173, "/hello");
        var (host, ticket, next, _) = ParseEnterUrl(open.Url);
        next.ShouldBe("/hello");

        using var client = f.Host.Server.CreateClient();
        const string wrongHost = "fedcba9876543210.preview.meshstead.test";
        using (var wrongReq = new HttpRequestMessage(HttpMethod.Get,
            $"https://{wrongHost}/_meshstead/enter?ticket={Uri.EscapeDataString(ticket)}&next=%2F"))
        {
            wrongReq.Headers.Host = wrongHost;
            using var wrongResp = await client.SendAsync(wrongReq);
            wrongResp.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        }

        // Wrong-slug attempt should not have forged a cookie; note RedeemTicket consumes on hit,
        // so mint a fresh ticket and verify normal redemption + replay rejection.
        var open2 = await OpenPreviewAsync(fam.Jeff, fam.PJThread, "jules", 5173, "/hello");
        var (host2, ticket2, _, _) = ParseEnterUrl(open2.Url);
        _ = await RedeemPreviewCookieAsync(host2, ticket2, "/hello");

        using var replayReq = new HttpRequestMessage(HttpMethod.Get,
            $"https://{host2}/_meshstead/enter?ticket={Uri.EscapeDataString(ticket2)}&next=%2Fhello");
        replayReq.Headers.Host = host2;
        using var replayResp = await client.SendAsync(replayReq);
        replayResp.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task http_and_websocket_proxy_enforce_cookie_csp_and_redirect_hardening()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        using var upstream = new LoopbackUpstream();
        f.Sandbox.OnOpenTcp = async (_, _, ct) =>
        {
            var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, upstream.Port, ct);
            return tcp.GetStream();
        };

        var open = await OpenPreviewAsync(fam.Jeff, fam.PJThread, "jules", 5173, "/");
        var (previewHost, ticket, _, _) = ParseEnterUrl(open.Url);
        var previewCookie = await RedeemPreviewCookieAsync(previewHost, ticket, "/");

        using var client = f.Host.Server.CreateClient();

        // 1. Proxied GET strips auth/preview cookies, forwards app cookies, strips XFO & Domain=, sets CSP.
        using (var getReq = new HttpRequestMessage(HttpMethod.Get, $"https://{previewHost}/index.html"))
        {
            getReq.Headers.Host = previewHost;
            getReq.Headers.Add("Cookie", $"meshstead.auth=secret-auth; {previewCookie}; app_session=ok");
            using var resp = await client.SendAsync(getReq);
            resp.StatusCode.ShouldBe(HttpStatusCode.OK);
            var body = await resp.Content.ReadAsStringAsync();
            body.ShouldContain("upstream-ok:/index.html");
            resp.Headers.Contains("X-Frame-Options").ShouldBeFalse();
            resp.Headers.GetValues("Content-Security-Policy").ShouldHaveSingleItem()
                .ShouldContain("frame-ancestors 'self' https://meshstead.test");

            var outCookies = resp.Headers.GetValues("Set-Cookie").ToList();
            outCookies.ShouldContain(c => c.StartsWith("app_cookie=1", StringComparison.Ordinal) && !c.Contains("Domain=", StringComparison.OrdinalIgnoreCase));
            outCookies.ShouldNotContain(c => c.StartsWith("meshstead.auth=", StringComparison.OrdinalIgnoreCase));
            outCookies.ShouldNotContain(c => c.StartsWith("meshstead.preview=", StringComparison.OrdinalIgnoreCase));

            upstream.LastCookieHeader.ShouldBe("app_session=ok");
        }

        // 2. Proxied POST preserves Content-Length and body.
        using (var postReq = new HttpRequestMessage(HttpMethod.Post, $"https://{previewHost}/echo")
        {
            Content = new StringContent("{\"hello\":\"world\"}", Encoding.UTF8, "application/json"),
        })
        {
            postReq.Headers.Host = previewHost;
            postReq.Headers.Add("Cookie", previewCookie);
            using var resp = await client.SendAsync(postReq);
            resp.StatusCode.ShouldBe(HttpStatusCode.OK);
            (await resp.Content.ReadAsStringAsync()).ShouldBe("{\"hello\":\"world\"}");
        }

        // 3. Proxied redirect rewrites http://localhost:5173/dashboard -> /dashboard.
        using (var redirReq = new HttpRequestMessage(HttpMethod.Get, $"https://{previewHost}/redir"))
        {
            redirReq.Headers.Host = previewHost;
            redirReq.Headers.Add("Cookie", previewCookie);
            using var resp = await client.SendAsync(redirReq);
            resp.StatusCode.ShouldBe(HttpStatusCode.Redirect);
            resp.Headers.Location?.ToString().ShouldBe("/dashboard");
        }

        // 4. Proxied WebSocket (HMR) relays frames bidirectionally.
        var wsClient = f.Host.Server.CreateWebSocketClient();
        wsClient.ConfigureRequest = req =>
        {
            req.Headers.Host = previewHost;
            req.Headers.Cookie = previewCookie;
        };
        using var ws = await wsClient.ConnectAsync(new Uri($"wss://{previewHost}/hmr"), CancellationToken.None);
        var ping = Encoding.UTF8.GetBytes("hmr-ping");
        await ws.SendAsync(ping, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
        var buf = new byte[64];
        var recv = await ws.ReceiveAsync(buf, CancellationToken.None);
        Encoding.UTF8.GetString(buf, 0, recv.Count).ShouldBe("echo:hmr-ping");
        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);

        // 5. Closed port returns 502 HTML with frame-ancestors CSP.
        f.Sandbox.OnOpenTcp = null;
        using (var closedReq = new HttpRequestMessage(HttpMethod.Get, $"https://{previewHost}/down"))
        {
            closedReq.Headers.Host = previewHost;
            closedReq.Headers.Add("Cookie", previewCookie);
            using var resp = await client.SendAsync(closedReq);
            resp.StatusCode.ShouldBe(HttpStatusCode.BadGateway);
            resp.Headers.GetValues("Content-Security-Policy").ShouldHaveSingleItem()
                .ShouldContain("frame-ancestors 'self' https://meshstead.test");
        }
    }

    [Fact]
    public async Task workspace_preview_tool_ports_and_access_checks_enforce_membership()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["workspace_preview"]);
        var roomWsKey = WorkspaceKey.ForRoom(fam.G, "jules");
        f.Sandbox.ListeningPorts[roomWsKey] = new ListeningPorts([5173], Running: true);
        var orgId = await OrgAsync(fam.GThread);

        // 1. Valid port emits Preview part visible via GET /api/threads/{id}/previews.
        var trigger = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "preview");
        var turn = Guid.NewGuid();
        var argsJson = JsonSerializer.Serialize(new { port = 5173, path = "/app", title = "Vite App" });
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Events.Append(fam.GThread,
                new TurnStarted(turn, fam.Jeff, "jules", trigger, At: DateTimeOffset.UtcNow, Audience: [fam.Jeff, fam.Amanda]),
                new TurnStepDecided(turn, 1, trigger, "jules", null,
                    [new RequestedCall("c1", WorkspacePreviewTool.Name, argsJson)], null, DateTimeOffset.UtcNow));
            await s.SaveChangesAsync();
        }
        var okResult = await ExecutedAsync(new ExecuteTool(
            fam.GThread, turn, 1,
            new ToolCall("c1", WorkspacePreviewTool.Name, argsJson),
            new TurnContextWire(orgId, fam.G, fam.GThread, fam.Jeff, [fam.Jeff, fam.Amanda], "jules", turn),
            DateTimeOffset.UtcNow.AddMinutes(1), BudgetSeconds: 60));
        okResult.Outcome.ShouldBe(ToolOutcome.Succeeded, okResult.Content);

        var previewsRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url($"/api/threads/{fam.GThread}/previews");
            s.StatusCodeShouldBe(200);
        });
        var parts = JsonSerializer.Deserialize<List<JsonElement>>(await previewsRes.ReadAsTextAsync(), Json)!;
        parts.ShouldHaveSingleItem();
        parts[0].GetProperty("part").GetProperty("kind").GetString().ShouldBe(TurnPartKinds.Preview);
        parts[0].GetProperty("part").GetProperty("data").GetProperty("port").GetInt32().ShouldBe(5173);

        // 2. Closed port and reserved forwarder port 3128 fail cleanly.
        var closedResult = await ExecutedAsync(new ExecuteTool(
            fam.GThread, turn, 2,
            new ToolCall("c2", WorkspacePreviewTool.Name, JsonSerializer.Serialize(new { port = 9999 })),
            new TurnContextWire(orgId, fam.G, fam.GThread, fam.Jeff, [fam.Jeff, fam.Amanda], "jules", turn),
            DateTimeOffset.UtcNow.AddMinutes(1), BudgetSeconds: 60));
        closedResult.Outcome.ShouldBe(ToolOutcome.Failed);

        var reservedResult = await ExecutedAsync(new ExecuteTool(
            fam.GThread, turn, 3,
            new ToolCall("c3", WorkspacePreviewTool.Name, JsonSerializer.Serialize(new { port = PreviewPort.ForwarderPort })),
            new TurnContextWire(orgId, fam.G, fam.GThread, fam.Jeff, [fam.Jeff, fam.Amanda], "jules", turn),
            DateTimeOffset.UtcNow.AddMinutes(1), BudgetSeconds: 60));
        reservedResult.Outcome.ShouldBe(ToolOutcome.Failed);

        // 3. Create a workspace checkpoint reference by writing a file, then list ports via endpoint.
        var writeTurn = await f.WriteAsync(fam.GThread, fam.Jeff, [fam.Jeff, fam.Amanda], "index.html", "<h1>hi</h1>", Guid.NewGuid());
        var portsRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url($"/api/threads/{fam.GThread}/workspaces/{writeTurn:N}/ports");
            s.StatusCodeShouldBe(200);
        });
        var listed = JsonSerializer.Deserialize<ListeningPorts>(await portsRes.ReadAsTextAsync(), Json)!;
        listed.Running.ShouldBeTrue();
        listed.Ports.ShouldBe([5173]);

        // 4. Non-member (Gus is not in fam.G) is refused with 404 on both /ports and /preview.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Gus);
            s.Get.Url($"/api/threads/{fam.GThread}/workspaces/{writeTurn:N}/ports");
            s.StatusCodeShouldBe(404);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Gus);
            s.Post.Json(new OpenPreviewRequest(null, "jules", 5173, "/")).ToUrl($"/api/threads/{fam.GThread}/preview");
            s.StatusCodeShouldBe(404);
        });
    }

    [Fact]
    public async Task leaving_room_and_signing_out_revoke_active_preview_sessions()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        using var upstream = new LoopbackUpstream();
        f.Sandbox.OnOpenTcp = async (_, _, ct) =>
        {
            var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, upstream.Port, ct);
            return tcp.GetStream();
        };

        using var client = f.Host.Server.CreateClient();

        // 1. Amanda opens a preview in shared room G, then leaves room G -> session revoked (401/403).
        var amandaOpen = await OpenPreviewAsync(fam.Amanda, fam.GThread, "jules", 5173);
        var (amandaHost, amandaTicket, _, _) = ParseEnterUrl(amandaOpen.Url);
        var amandaCookie = await RedeemPreviewCookieAsync(amandaHost, amandaTicket);

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Url($"/api/rooms/{fam.G}/leave");
            s.StatusCodeShouldBe(204);
        });

        using (var req = new HttpRequestMessage(HttpMethod.Get, $"https://{amandaHost}/"))
        {
            req.Headers.Host = amandaHost;
            req.Headers.Add("Cookie", amandaCookie);
            using var resp = await client.SendAsync(req);
            ((int)resp.StatusCode).ShouldBeOneOf(401, 403);
        }

        // 2. Jeff opens a preview, then signs out -> session revoked (401).
        var jeffOpen = await OpenPreviewAsync(fam.Jeff, fam.PJThread, "jules", 5173);
        var (jeffHost, jeffTicket, _, _) = ParseEnterUrl(jeffOpen.Url);
        var jeffCookie = await RedeemPreviewCookieAsync(jeffHost, jeffTicket);

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url("/api/auth/signout");
            s.StatusCodeShouldBe(204);
        });

        using (var req = new HttpRequestMessage(HttpMethod.Get, $"https://{jeffHost}/"))
        {
            req.Headers.Host = jeffHost;
            req.Headers.Add("Cookie", jeffCookie);
            using var resp = await client.SendAsync(req);
            resp.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }
    }

    /// <summary>Minimal loopback HTTP/1.1 + WebSocket upstream server simulating a workspace dev server.</summary>
    private sealed class LoopbackUpstream : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();

        public int Port { get; }
        public string? LastCookieHeader { get; private set; }

        public LoopbackUpstream()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch { break; }
                _ = Task.Run(() => HandleClientAsync(client));
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            using (var stream = client.GetStream())
            {
                var buf = new byte[8192];
                var read = await stream.ReadAsync(buf, _cts.Token);
                if (read <= 0) return;

                var raw = Encoding.Latin1.GetString(buf, 0, read);
                var headerEnd = raw.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (headerEnd < 0) return;

                var headerText = raw[..headerEnd];
                var lines = headerText.Split("\r\n");
                var requestLine = lines[0].Split(' ');
                var method = requestLine[0];
                var path = requestLine[1];

                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var line in lines.Skip(1))
                {
                    var colon = line.IndexOf(':');
                    if (colon > 0) headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
                }

                LastCookieHeader = headers.GetValueOrDefault("Cookie");

                if (headers.TryGetValue("Upgrade", out var up)
                    && string.Equals(up, "websocket", StringComparison.OrdinalIgnoreCase)
                    && headers.TryGetValue("Sec-WebSocket-Key", out var wsKey))
                {
                    var accept = Convert.ToBase64String(SHA1.HashData(
                        Encoding.ASCII.GetBytes(wsKey + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                    var handshake = Encoding.ASCII.GetBytes(
                        "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                        $"Sec-WebSocket-Accept: {accept}\r\n\r\n");
                    await stream.WriteAsync(handshake, _cts.Token);

                    // Handle masked frames from client until Close (opcode 0x8) or EOF.
                    var frame = new byte[256];
                    while (true)
                    {
                        var n = await stream.ReadAsync(frame, _cts.Token);
                        if (n < 6) break;
                        var opcode = frame[0] & 0x0F;
                        if (opcode == 0x08)
                        {
                            await stream.WriteAsync(new byte[] { 0x88, 0x00 }, _cts.Token);
                            break;
                        }
                        var len = frame[1] & 0x7F;
                        var mask = frame.AsSpan(2, 4);
                        var payload = new byte[len];
                        for (var i = 0; i < len; i++) payload[i] = (byte)(frame[6 + i] ^ mask[i % 4]);

                        var replyBytes = Encoding.UTF8.GetBytes("echo:" + Encoding.UTF8.GetString(payload));
                        var outFrame = new byte[2 + replyBytes.Length];
                        outFrame[0] = 0x81;
                        outFrame[1] = (byte)replyBytes.Length;
                        replyBytes.CopyTo(outFrame, 2);
                        await stream.WriteAsync(outFrame, _cts.Token);
                    }
                    return;
                }

                if (path == "/redir")
                {
                    var redir = Encoding.ASCII.GetBytes(
                        "HTTP/1.1 302 Found\r\nLocation: http://localhost:5173/dashboard\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(redir, _cts.Token);
                    return;
                }

                if (method == "POST")
                {
                    var contentLen = int.Parse(headers["Content-Length"]);
                    var already = Encoding.Latin1.GetBytes(raw[(headerEnd + 4)..]);
                    var bodyBytes = new byte[contentLen];
                    var copied = Math.Min(already.Length, contentLen);
                    Array.Copy(already, 0, bodyBytes, 0, copied);
                    while (copied < contentLen)
                        copied += await stream.ReadAsync(bodyBytes.AsMemory(copied, contentLen - copied), _cts.Token);

                    var postResp = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {contentLen}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(postResp, _cts.Token);
                    await stream.WriteAsync(bodyBytes, _cts.Token);
                    return;
                }

                var okBody = Encoding.UTF8.GetBytes($"upstream-ok:{path}");
                var okHead = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\n" +
                    $"Content-Type: text/plain\r\n" +
                    $"Content-Length: {okBody.Length}\r\n" +
                    $"X-Frame-Options: DENY\r\n" +
                    $"Set-Cookie: app_cookie=1; Path=/; Domain=.evil.test\r\n" +
                    $"Set-Cookie: meshstead.auth=forged; Path=/\r\n" +
                    $"Set-Cookie: meshstead.preview=forged; Path=/\r\n" +
                    $"Connection: close\r\n\r\n");
                await stream.WriteAsync(okHead, _cts.Token);
                await stream.WriteAsync(okBody, _cts.Token);
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            _cts.Dispose();
        }
    }
}
