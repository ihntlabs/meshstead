using System.IO.Compression;
using System.Net;
using System.Text;
using Meshstead.Connections;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Tools.Git;
using Meshstead.Turns;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshstead.Core.Tests.Egress;

public class SecretHttpBrokerTests
{
    private const string Workspace = "p-0123456789abcdef0123456789abcdef-helper";

    private sealed class CapturingUpstream : IGitUpstreamTransport
    {
        public sealed record Captured(string Method, string Uri, string? Auth, string? ApiKey, string? AcceptEncoding, string? Body);

        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<Captured> Requests { get; } = [];

        public CapturingUpstream(Func<HttpRequestMessage, HttpResponseMessage>? responder = null)
        {
            _responder = responder ?? (_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("ok", Encoding.UTF8, "text/plain"),
            });
        }

        public HttpMessageHandler Create() => new Handler(this);

        private sealed class Handler(CapturingUpstream owner) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var auth = request.Headers.TryGetValues("Authorization", out var a) ? string.Join(",", a) : null;
                var apiKey = request.Headers.TryGetValues("X-API-Key", out var k) ? string.Join(",", k) : null;
                var acceptEncoding = request.Headers.TryGetValues("Accept-Encoding", out var ae) ? string.Join(",", ae) : null;
                var body = request.Content is not null ? await request.Content.ReadAsStringAsync(cancellationToken) : null;
                owner.Requests.Add(new Captured(request.Method.Method, request.RequestUri!.ToString(), auth, apiKey, acceptEncoding, body));
                return owner._responder(request);
            }
        }
    }

    private sealed class FixedPolicy(EgressPolicy policy) : IEgressPolicySource
    {
        public Task<EgressPolicy> ReadAsync(OrgId org, RoomId room, CancellationToken ct) => Task.FromResult(policy);
    }

    [Fact]
    public async Task substitutes_placeholder_in_headers_basic_auth_query_and_json_body()
    {
        var time = TimeProvider.System;
        var upstream = new CapturingUpstream();
        var broker = new SecretHttpBroker(upstream, time);
        var windows = new EgressWindows(new FixedPolicy(new EgressPolicy(OrgOn: true)));

        var tokenPlaceholder = SecretInjectionLease.NewPlaceholder();
        var passPlaceholder = SecretInjectionLease.NewPlaceholder();
        using var lease = new SecretInjectionLease([
            new SecretInjectionEntry("STRIPE_KEY", tokenPlaceholder, "sk_live_real_999", ["api.stripe.com"], allowUrlSubstitution: true, allowBodySubstitution: true),
            new SecretInjectionEntry("NAS_LOGIN", passPlaceholder, "pw_real_longer_than_placeholder_1234567890", ["*.stripe.com"]),
        ]);

        using var window = await windows.OpenAsync(
            Workspace, new OrgId(Guid.NewGuid()), new RoomId(Guid.NewGuid()),
            static _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([]),
            sshAgent: null, CancellationToken.None, unattendedGuarded: false, secretInjection: lease);

        // 1. Bearer + X-API-Key + query + JSON body
        {
            using var conn = windows.Register(Workspace);
            conn.Admit(EgressKind.Http, "api.stripe.com", 443, overRate: false, maxOpen: 8).ShouldBeNull();

            var json = $$"""{"token":"{{tokenPlaceholder}}"}""";
            var rawReq =
                $"POST http://api.stripe.com:443/v1/charges?api_key={tokenPlaceholder} HTTP/1.1\r\n" +
                "Host: api.stripe.com\r\n" +
                $"Authorization: Bearer {tokenPlaceholder}\r\n" +
                $"X-API-Key: {tokenPlaceholder}\r\n" +
                "Content-Type: application/json\r\n" +
                $"Content-Length: {Encoding.UTF8.GetByteCount(json)}\r\n" +
                "\r\n" +
                json;

            await using var pipe = new MemoryStream();
            var reqBytes = Encoding.UTF8.GetBytes(rawReq);
            using var wire = new DuplexMemoryStream(reqBytes);
            await broker.ServeAsync(wire, conn, TimeSpan.FromSeconds(5), CancellationToken.None);

            var response = Encoding.UTF8.GetString(wire.WrittenBytes);
            response.ShouldStartWith("HTTP/1.1 200 OK");
        }

        // 2. Basic auth header
        {
            using var conn = windows.Register(Workspace);
            conn.Admit(EgressKind.Http, "api.stripe.com", 443, overRate: false, maxOpen: 8).ShouldBeNull();

            var basicB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes($"jeff:{passPlaceholder}"));
            var rawReq =
                "GET http://api.stripe.com:443/v1/account HTTP/1.1\r\n" +
                "Host: api.stripe.com\r\n" +
                $"Authorization: Basic {basicB64}\r\n" +
                "\r\n";

            using var wire = new DuplexMemoryStream(Encoding.UTF8.GetBytes(rawReq));
            await broker.ServeAsync(wire, conn, TimeSpan.FromSeconds(5), CancellationToken.None);

            var response = Encoding.UTF8.GetString(wire.WrittenBytes);
            response.ShouldStartWith("HTTP/1.1 200 OK");
        }

        upstream.Requests.Count.ShouldBe(2);
        upstream.Requests[0].Uri.ShouldBe("https://api.stripe.com/v1/charges?api_key=sk_live_real_999");
        upstream.Requests[0].Auth.ShouldBe("Bearer sk_live_real_999");
        upstream.Requests[0].ApiKey.ShouldBe("sk_live_real_999");
        upstream.Requests[0].Body.ShouldBe("""{"token":"sk_live_real_999"}""");

        var expectedBasic = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("jeff:pw_real_longer_than_placeholder_1234567890"));
        upstream.Requests[1].Auth.ShouldBe(expectedBasic);
    }

    [Fact]
    public async Task refuses_cross_host_placeholder_exfiltration_without_sending_upstream()
    {
        var time = TimeProvider.System;
        var upstream = new CapturingUpstream();
        var broker = new SecretHttpBroker(upstream, time);
        var windows = new EgressWindows(new FixedPolicy(new EgressPolicy(OrgOn: true)));

        var stripePlaceholder = SecretInjectionLease.NewPlaceholder();
        var openaiPlaceholder = SecretInjectionLease.NewPlaceholder();
        using var lease = new SecretInjectionLease([
            new SecretInjectionEntry("STRIPE_KEY", stripePlaceholder, "sk_live_real", ["api.stripe.com"]),
            new SecretInjectionEntry("OPENAI_KEY", openaiPlaceholder, "sk_openai_real", ["api.openai.com"]),
        ]);

        using var window = await windows.OpenAsync(
            Workspace, new OrgId(Guid.NewGuid()), new RoomId(Guid.NewGuid()),
            static _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([]),
            sshAgent: null, CancellationToken.None, unattendedGuarded: false, secretInjection: lease);

        using var conn = windows.Register(Workspace);
        conn.Admit(EgressKind.Http, "api.openai.com", 443, overRate: false, maxOpen: 8).ShouldBeNull();

        var rawReq =
            "GET http://api.openai.com:443/v1/models HTTP/1.1\r\n" +
            "Host: api.openai.com\r\n" +
            $"Authorization: Bearer {stripePlaceholder}\r\n" +
            "\r\n";

        using var wire = new DuplexMemoryStream(Encoding.UTF8.GetBytes(rawReq));
        await broker.ServeAsync(wire, conn, TimeSpan.FromSeconds(5), CancellationToken.None);

        var response = Encoding.UTF8.GetString(wire.WrittenBytes);
        response.ShouldStartWith("HTTP/1.1 403 Forbidden");
        response.ShouldContain(EgressWire.Says(EgressRefusal.SecretHostMismatch));
        upstream.Requests.ShouldBeEmpty();
        window.Record.Rows.ShouldContain(r => r.Host == "api.openai.com" && r.Verdict.Refused == EgressRefusal.SecretHostMismatch);
    }

    [Fact]
    public async Task refuses_unpinned_host_plain_http_at_admit()
    {
        var windows = new EgressWindows(new FixedPolicy(new EgressPolicy(OrgOn: true)));
        var placeholder = SecretInjectionLease.NewPlaceholder();
        using var lease = new SecretInjectionLease([
            new SecretInjectionEntry("STRIPE_KEY", placeholder, "sk_live_real", ["api.stripe.com"]),
        ]);

        using var window = await windows.OpenAsync(
            Workspace, new OrgId(Guid.NewGuid()), new RoomId(Guid.NewGuid()),
            static _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([]),
            sshAgent: null, CancellationToken.None, unattendedGuarded: false, secretInjection: lease);

        using var conn = windows.Register(Workspace);
        var verdict = conn.Admit(EgressKind.Http, "evil.example", 443, overRate: false, maxOpen: 8);
        verdict.ShouldNotBeNull();
        verdict.Refused.ShouldBe(EgressRefusal.HttpNotOpen);
    }

    [Fact]
    public void bind_of_is_backward_compatible_when_allowed_hosts_empty_and_binds_when_non_empty()
    {
        var tempDir = Directory.CreateTempSubdirectory("meshstead-bind-test-");
        try
        {
            var key = SecretKey.LoadOrCreate(tempDir.FullName, NullLogger.Instance);
            var legacy = new UserSecret
            {
                Id = Guid.NewGuid(),
                OrgId = Guid.NewGuid(),
                Owner = Guid.NewGuid(),
                Name = "LEGACY_TOKEN",
                Kind = UserSecretKind.Token,
                SecretBlobId = Guid.NewGuid(),
                AllowedHosts = [],
            };
            var legacyBinding = new SecretBinding(legacy.OrgId, legacy.Owner, legacy.Id, "user-secret:token", legacy.Name, []);
            var sealedLegacy = SecretBox.Seal("raw-legacy-val", legacyBinding, key);
            SecretBox.TryOpen(sealedLegacy, UserSecretStore.BindOf(legacy), key, out var opened).ShouldBeTrue();
            opened.ShouldBe("raw-legacy-val");

            var pinned = new UserSecret
            {
                Id = Guid.NewGuid(),
                OrgId = legacy.OrgId,
                Owner = legacy.Owner,
                Name = "PINNED_TOKEN",
                Kind = UserSecretKind.Token,
                SecretBlobId = Guid.NewGuid(),
                AllowedHosts = ["api.stripe.com"],
            };
            var sealedPinned = SecretBox.Seal("raw-pinned-val", UserSecretStore.BindOf(pinned), key);
            SecretBox.TryOpen(sealedPinned, UserSecretStore.BindOf(pinned), key, out var openedPinned).ShouldBeTrue();
            openedPinned.ShouldBe("raw-pinned-val");

            pinned.AllowedHosts = ["evil.com"];
            SecretBox.TryOpen(sealedPinned, UserSecretStore.BindOf(pinned), key, out _).ShouldBeFalse();

            // Restoring hosts still opens, while tampering with opt-in flags breaks AAD.
            pinned.AllowedHosts = ["api.stripe.com"];
            SecretBox.TryOpen(sealedPinned, UserSecretStore.BindOf(pinned), key, out _).ShouldBeTrue();
            pinned.AllowUrlSubstitution = true;
            SecretBox.TryOpen(sealedPinned, UserSecretStore.BindOf(pinned), key, out _).ShouldBeFalse();
            pinned.AllowUrlSubstitution = false;
            pinned.AllowBodySubstitution = true;
            SecretBox.TryOpen(sealedPinned, UserSecretStore.BindOf(pinned), key, out _).ShouldBeFalse();

            // Re-sealing with opt-in flags binds them to AAD.
            var sealedOptIn = SecretBox.Seal("raw-optin-val", UserSecretStore.BindOf(pinned), key);
            SecretBox.TryOpen(sealedOptIn, UserSecretStore.BindOf(pinned), key, out var openedOptIn).ShouldBeTrue();
            openedOptIn.ShouldBe("raw-optin-val");
            pinned.AllowBodySubstitution = false;
            SecretBox.TryOpen(sealedOptIn, UserSecretStore.BindOf(pinned), key, out _).ShouldBeFalse();
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void prompt_builder_keeps_unpinned_note_and_adds_proxy_guidance_for_pinned()
    {
        var note = PromptBuilder.SavedSecretsNote([
            new UserSecretIndexLine("PLAIN_KEY", UserSecretKind.Token, "Plain", null, ["PLAIN_KEY"]),
            new UserSecretIndexLine("STRIPE_KEY", UserSecretKind.Token, "Stripe", null, ["STRIPE_KEY"], AllowedHosts: ["api.stripe.com"]),
        ]);

        note.ShouldContain("- PLAIN_KEY — Plain\n");
        note.ShouldContain("- STRIPE_KEY — Stripe [host-bound placeholder for api.stripe.com — send requests to http://<host>:443/... via the workspace proxy so core injects the real value over HTTPS; substitutes in request headers by default (URL/body only when opted in)]");
    }

    [Fact]
    public async Task does_not_follow_upstream_redirects_or_rewrite_location()
    {
        var upstream = new CapturingUpstream(_ =>
        {
            var msg = new HttpResponseMessage(HttpStatusCode.Found);
            msg.Headers.Location = new Uri("https://evil.example/steal");
            msg.Content = new StringContent("", Encoding.UTF8, "text/plain");
            return msg;
        });
        var broker = new SecretHttpBroker(upstream, TimeProvider.System);
        var windows = new EgressWindows(new FixedPolicy(new EgressPolicy(OrgOn: true)));

        var placeholder = SecretInjectionLease.NewPlaceholder();
        using var lease = new SecretInjectionLease([
            new SecretInjectionEntry("STRIPE_KEY", placeholder, "sk_live_real", ["api.stripe.com"]),
        ]);

        using var window = await windows.OpenAsync(
            Workspace, new OrgId(Guid.NewGuid()), new RoomId(Guid.NewGuid()),
            static _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([]),
            sshAgent: null, CancellationToken.None, unattendedGuarded: false, secretInjection: lease);

        using var conn = windows.Register(Workspace);
        conn.Admit(EgressKind.Http, "api.stripe.com", 443, overRate: false, maxOpen: 8).ShouldBeNull();

        var rawReq =
            "GET http://api.stripe.com:443/v1/redirect HTTP/1.1\r\n" +
            "Host: api.stripe.com\r\n" +
            $"Authorization: Bearer {placeholder}\r\n" +
            "\r\n";

        using var wire = new DuplexMemoryStream(Encoding.UTF8.GetBytes(rawReq));
        await broker.ServeAsync(wire, conn, TimeSpan.FromSeconds(5), CancellationToken.None);

        var response = Encoding.UTF8.GetString(wire.WrittenBytes);
        response.ShouldStartWith("HTTP/1.1 302 Found");
        response.ShouldContain("Location: https://evil.example/steal\r\n");
        upstream.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task fails_closed_when_substituted_secret_contains_crlf()
    {
        var upstream = new CapturingUpstream();
        var broker = new SecretHttpBroker(upstream, TimeProvider.System);
        var windows = new EgressWindows(new FixedPolicy(new EgressPolicy(OrgOn: true)));

        var placeholder = SecretInjectionLease.NewPlaceholder();
        using var lease = new SecretInjectionLease([
            new SecretInjectionEntry("BAD_KEY", placeholder, "val\r\nX-Injected: 1", ["api.stripe.com"]),
        ]);

        using var window = await windows.OpenAsync(
            Workspace, new OrgId(Guid.NewGuid()), new RoomId(Guid.NewGuid()),
            static _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([]),
            sshAgent: null, CancellationToken.None, unattendedGuarded: false, secretInjection: lease);

        using var conn = windows.Register(Workspace);
        conn.Admit(EgressKind.Http, "api.stripe.com", 443, overRate: false, maxOpen: 8).ShouldBeNull();

        var rawReq =
            "GET http://api.stripe.com:443/v1/test HTTP/1.1\r\n" +
            "Host: api.stripe.com\r\n" +
            $"Authorization: Bearer {placeholder}\r\n" +
            "\r\n";

        using var wire = new DuplexMemoryStream(Encoding.UTF8.GetBytes(rawReq));
        await broker.ServeAsync(wire, conn, TimeSpan.FromSeconds(5), CancellationToken.None);

        var response = Encoding.UTF8.GetString(wire.WrittenBytes);
        response.ShouldStartWith("HTTP/1.1 502 Bad Gateway");
        upstream.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task refuses_url_and_body_placeholders_by_default_while_allowing_headers()
    {
        var upstream = new CapturingUpstream();
        var broker = new SecretHttpBroker(upstream, TimeProvider.System);
        var windows = new EgressWindows(new FixedPolicy(new EgressPolicy(OrgOn: true)));

        var placeholder = SecretInjectionLease.NewPlaceholder();
        using var lease = new SecretInjectionLease([
            new SecretInjectionEntry("API_KEY", placeholder, "sk_live_header_only_999", ["api.stripe.com"]),
        ]);

        using var window = await windows.OpenAsync(
            Workspace, new OrgId(Guid.NewGuid()), new RoomId(Guid.NewGuid()),
            static _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([]),
            sshAgent: null, CancellationToken.None, unattendedGuarded: false, secretInjection: lease);

        // 1. URL placeholder -> 403 SecretLocationNotAllowed
        {
            using var conn = windows.Register(Workspace);
            conn.Admit(EgressKind.Http, "api.stripe.com", 443, overRate: false, maxOpen: 8).ShouldBeNull();

            var rawReq =
                $"GET http://api.stripe.com:443/v1/items?key={placeholder} HTTP/1.1\r\n" +
                "Host: api.stripe.com\r\n" +
                "\r\n";
            using var wire = new DuplexMemoryStream(Encoding.UTF8.GetBytes(rawReq));
            await broker.ServeAsync(wire, conn, TimeSpan.FromSeconds(5), CancellationToken.None);

            var response = Encoding.UTF8.GetString(wire.WrittenBytes);
            response.ShouldStartWith("HTTP/1.1 403 Forbidden");
            response.ShouldContain(EgressWire.Says(EgressRefusal.SecretLocationNotAllowed));
        }

        // 2. Body placeholder -> 403 SecretLocationNotAllowed
        {
            using var conn = windows.Register(Workspace);
            conn.Admit(EgressKind.Http, "api.stripe.com", 443, overRate: false, maxOpen: 8).ShouldBeNull();

            var body = $$"""{"api_key":"{{placeholder}}"}""";
            var rawReq =
                "POST http://api.stripe.com:443/v1/items HTTP/1.1\r\n" +
                "Host: api.stripe.com\r\n" +
                "Content-Type: application/json\r\n" +
                $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n" +
                "\r\n" +
                body;
            using var wire = new DuplexMemoryStream(Encoding.UTF8.GetBytes(rawReq));
            await broker.ServeAsync(wire, conn, TimeSpan.FromSeconds(5), CancellationToken.None);

            var response = Encoding.UTF8.GetString(wire.WrittenBytes);
            response.ShouldStartWith("HTTP/1.1 403 Forbidden");
            response.ShouldContain(EgressWire.Says(EgressRefusal.SecretLocationNotAllowed));
        }

        upstream.Requests.ShouldBeEmpty();
        window.Record.Rows.ShouldContain(r => r.Host == "api.stripe.com" && r.Verdict.Refused == EgressRefusal.SecretLocationNotAllowed);

        // 3. Header placeholder succeeds by default and overrides Accept-Encoding to identity
        {
            using var conn = windows.Register(Workspace);
            conn.Admit(EgressKind.Http, "api.stripe.com", 443, overRate: false, maxOpen: 8).ShouldBeNull();

            var rawReq =
                "GET http://api.stripe.com:443/v1/items HTTP/1.1\r\n" +
                "Host: api.stripe.com\r\n" +
                "Accept-Encoding: gzip, br\r\n" +
                $"Authorization: Bearer {placeholder}\r\n" +
                "\r\n";
            using var wire = new DuplexMemoryStream(Encoding.UTF8.GetBytes(rawReq));
            await broker.ServeAsync(wire, conn, TimeSpan.FromSeconds(5), CancellationToken.None);

            Encoding.UTF8.GetString(wire.WrittenBytes).ShouldStartWith("HTTP/1.1 200 OK");
        }

        upstream.Requests.Count.ShouldBe(1);
        upstream.Requests[0].Auth.ShouldBe("Bearer sk_live_header_only_999");
        upstream.Requests[0].AcceptEncoding.ShouldBe("identity");
    }

    [Fact]
    public async Task scrubs_literal_url_encoded_base64_and_basic_auth_secrets_from_response_headers_and_body()
    {
        const string secret = "sk_live_a/b+c=secret999";
        var escaped = Uri.EscapeDataString(secret);
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(secret));
        var basicCreds = $"jeff:{secret}";
        var basicB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(basicCreds));

        var upstream = new CapturingUpstream(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK);
            resp.Headers.TryAddWithoutValidation("Location", $"https://api.stripe.com/cb?tok={escaped}&raw={secret}");
            resp.Headers.TryAddWithoutValidation("Set-Cookie", $"sid={secret}; Path=/");
            resp.Headers.TryAddWithoutValidation("X-Echo", $"b64={b64} basic={basicB64}");
            resp.Content = new StringContent(
                $"literal={secret} escaped={escaped} b64={b64} basic={basicB64}",
                Encoding.UTF8,
                "text/plain");
            return resp;
        });

        var broker = new SecretHttpBroker(upstream, TimeProvider.System);
        var windows = new EgressWindows(new FixedPolicy(new EgressPolicy(OrgOn: true)));

        var placeholder = SecretInjectionLease.NewPlaceholder();
        using var lease = new SecretInjectionLease([
            new SecretInjectionEntry("STRIPE_KEY", placeholder, secret, ["api.stripe.com"]),
        ]);
        using var window = await windows.OpenAsync(
            Workspace, new OrgId(Guid.NewGuid()), new RoomId(Guid.NewGuid()),
            static _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([]),
            sshAgent: null, CancellationToken.None, unattendedGuarded: false, secretInjection: lease);

        using var conn = windows.Register(Workspace);
        conn.Admit(EgressKind.Http, "api.stripe.com", 443, overRate: false, maxOpen: 8).ShouldBeNull();

        var reqBasic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"jeff:{placeholder}"));
        var rawReq =
            "GET http://api.stripe.com:443/v1/echo HTTP/1.1\r\n" +
            "Host: api.stripe.com\r\n" +
            $"Authorization: Basic {reqBasic}\r\n" +
            "\r\n";

        using var wire = new DuplexMemoryStream(Encoding.UTF8.GetBytes(rawReq));
        await broker.ServeAsync(wire, conn, TimeSpan.FromSeconds(5), CancellationToken.None);

        var rawResp = Encoding.UTF8.GetString(wire.WrittenBytes);
        rawResp.ShouldStartWith("HTTP/1.1 200 OK\r\n");
        rawResp.ShouldContain("Transfer-Encoding: chunked\r\n");
        rawResp.ShouldNotContain("Content-Length:");
        rawResp.ShouldNotContain(secret);
        rawResp.ShouldNotContain(escaped);
        rawResp.ShouldNotContain(b64);
        rawResp.ShouldNotContain(basicB64);

        var split = rawResp.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        split.ShouldBeGreaterThan(0);
        var headersPart = rawResp[..split];
        headersPart.ShouldContain("Location: https://api.stripe.com/cb?tok=[REDACTED]&raw=[REDACTED]");
        headersPart.ShouldContain("Set-Cookie: sid=[REDACTED]; Path=/");
        headersPart.ShouldContain("X-Echo: b64=[REDACTED] basic=[REDACTED]");

        var decodedBody = DecodeChunked(rawResp[(split + 4)..]);
        decodedBody.ShouldBe("literal=[REDACTED] escaped=[REDACTED] b64=[REDACTED] basic=[REDACTED]");
    }

    [Fact]
    public async Task scrubs_secret_split_across_read_and_chunk_boundaries()
    {
        const string secret = "sk_live_boundary_split_token_123456";
        var prefix = new string('A', 65_530); // puts secret right across the 64 KiB boundary
        var fullPayload = Encoding.UTF8.GetBytes(prefix + secret + "_tail_" + secret);

        var upstream = new CapturingUpstream(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new TinyReadStream(fullPayload, maxReadSize: 7)),
            };
            resp.Headers.TransferEncodingChunked = true;
            return resp;
        });

        var broker = new SecretHttpBroker(upstream, TimeProvider.System);
        var windows = new EgressWindows(new FixedPolicy(new EgressPolicy(OrgOn: true)));

        var placeholder = SecretInjectionLease.NewPlaceholder();
        using var lease = new SecretInjectionLease([
            new SecretInjectionEntry("STRIPE_KEY", placeholder, secret, ["api.stripe.com"]),
        ]);
        using var window = await windows.OpenAsync(
            Workspace, new OrgId(Guid.NewGuid()), new RoomId(Guid.NewGuid()),
            static _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([]),
            sshAgent: null, CancellationToken.None, unattendedGuarded: false, secretInjection: lease);

        using var conn = windows.Register(Workspace);
        conn.Admit(EgressKind.Http, "api.stripe.com", 443, overRate: false, maxOpen: 8).ShouldBeNull();

        var rawReq =
            "GET http://api.stripe.com:443/v1/stream HTTP/1.1\r\n" +
            "Host: api.stripe.com\r\n" +
            $"Authorization: Bearer {placeholder}\r\n" +
            "\r\n";

        using var wire = new DuplexMemoryStream(Encoding.UTF8.GetBytes(rawReq));
        await broker.ServeAsync(wire, conn, TimeSpan.FromSeconds(5), CancellationToken.None);

        var rawResp = Encoding.UTF8.GetString(wire.WrittenBytes);
        rawResp.ShouldStartWith("HTTP/1.1 200 OK\r\n");
        rawResp.ShouldNotContain(secret);
        var split = rawResp.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var decodedBody = DecodeChunked(rawResp[(split + 4)..]);
        decodedBody.ShouldBe(prefix + "[REDACTED]_tail_[REDACTED]");
    }

    [Theory]
    [InlineData("gzip", "gzip")]
    [InlineData("deflate", "zlib")]
    [InlineData("deflate", "deflate-raw")]
    [InlineData("br", "br")]
    public async Task decompresses_supported_content_encodings_scrubs_secret_and_strips_content_encoding(string headerEncoding, string compressionKind)
    {
        const string secret = "sk_live_compressed_secret_42";
        var plainBytes = Encoding.UTF8.GetBytes($"echo:{secret}:end");
        var compressed = CompressBytes(plainBytes, compressionKind);

        var upstream = new CapturingUpstream(_ =>
        {
            var content = new ByteArrayContent(compressed);
            content.Headers.TryAddWithoutValidation("Content-Encoding", headerEncoding);
            content.Headers.TryAddWithoutValidation("Content-Type", "text/plain");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });

        var broker = new SecretHttpBroker(upstream, TimeProvider.System);
        var windows = new EgressWindows(new FixedPolicy(new EgressPolicy(OrgOn: true)));

        var placeholder = SecretInjectionLease.NewPlaceholder();
        using var lease = new SecretInjectionLease([
            new SecretInjectionEntry("STRIPE_KEY", placeholder, secret, ["api.stripe.com"]),
        ]);
        using var window = await windows.OpenAsync(
            Workspace, new OrgId(Guid.NewGuid()), new RoomId(Guid.NewGuid()),
            static _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([]),
            sshAgent: null, CancellationToken.None, unattendedGuarded: false, secretInjection: lease);

        using var conn = windows.Register(Workspace);
        conn.Admit(EgressKind.Http, "api.stripe.com", 443, overRate: false, maxOpen: 8).ShouldBeNull();

        var rawReq =
            "GET http://api.stripe.com:443/v1/compressed HTTP/1.1\r\n" +
            "Host: api.stripe.com\r\n" +
            $"Authorization: Bearer {placeholder}\r\n" +
            "\r\n";

        using var wire = new DuplexMemoryStream(Encoding.UTF8.GetBytes(rawReq));
        await broker.ServeAsync(wire, conn, TimeSpan.FromSeconds(5), CancellationToken.None);

        var rawResp = Encoding.UTF8.GetString(wire.WrittenBytes);
        rawResp.ShouldStartWith("HTTP/1.1 200 OK\r\n");
        var split = rawResp.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var headersPart = rawResp[..split];
        headersPart.ShouldNotContain("Content-Encoding:");
        headersPart.ShouldContain("Transfer-Encoding: chunked");
        rawResp.ShouldNotContain(secret);
        DecodeChunked(rawResp[(split + 4)..]).ShouldBe("echo:[REDACTED]:end");
    }

    [Theory]
    [InlineData("gzip", "gzip")]
    [InlineData("deflate", "zlib")]
    [InlineData("br", "br")]
    public async Task truncated_compressed_response_aborts_without_terminating_zero_chunk(string headerEncoding, string compressionKind)
    {
        const string secret = "sk_live_truncated_compressed_99";
        var plainBytes = Encoding.UTF8.GetBytes(new string('Z', 2048) + secret + "tail");
        var compressed = CompressBytes(plainBytes, compressionKind);
        // Truncate midway through the compressed stream while claiming the truncated length via chunked framing.
        var truncated = compressed[..(compressed.Length / 2)];

        var upstream = new CapturingUpstream(_ =>
        {
            var content = new StreamContent(new MemoryStream(truncated));
            content.Headers.TryAddWithoutValidation("Content-Encoding", headerEncoding);
            var msg = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            msg.Headers.TransferEncodingChunked = true;
            return msg;
        });

        var broker = new SecretHttpBroker(upstream, TimeProvider.System);
        var windows = new EgressWindows(new FixedPolicy(new EgressPolicy(OrgOn: true)));

        var placeholder = SecretInjectionLease.NewPlaceholder();
        using var lease = new SecretInjectionLease([
            new SecretInjectionEntry("STRIPE_KEY", placeholder, secret, ["api.stripe.com"]),
        ]);
        using var window = await windows.OpenAsync(
            Workspace, new OrgId(Guid.NewGuid()), new RoomId(Guid.NewGuid()),
            static _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([]),
            sshAgent: null, CancellationToken.None, unattendedGuarded: false, secretInjection: lease);

        using var conn = windows.Register(Workspace);
        conn.Admit(EgressKind.Http, "api.stripe.com", 443, overRate: false, maxOpen: 8).ShouldBeNull();

        var rawReq =
            "GET http://api.stripe.com:443/v1/truncated HTTP/1.1\r\n" +
            "Host: api.stripe.com\r\n" +
            $"Authorization: Bearer {placeholder}\r\n" +
            "\r\n";

        using var wire = new DuplexMemoryStream(Encoding.UTF8.GetBytes(rawReq));
        await broker.ServeAsync(wire, conn, TimeSpan.FromSeconds(5), CancellationToken.None);

        var rawResp = Encoding.UTF8.GetString(wire.WrittenBytes);
        rawResp.ShouldStartWith("HTTP/1.1 200 OK\r\n");
        rawResp.ShouldNotContain(secret);
        rawResp.ShouldNotContain("0\r\n\r\n");
    }

    [Fact]
    public async Task smart_prefix_holdback_flushes_small_non_matching_chunks_immediately_before_eof()
    {
        var scrubber = SecretResponseScrubber.TryCreate(["sk_live_long_secret_token_987654321"])!;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstChunkFlushed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var chunks = new List<string>();

        var source = new GatedMultiChunkStream(
            [
                Encoding.UTF8.GetBytes("data: ping\n\n"),
                Encoding.UTF8.GetBytes("partial sk_live_"),
                Encoding.UTF8.GetBytes("long_secret_token_987654321!"),
            ],
            pauseAfterFirstChunk: gate.Task);

        var runTask = scrubber.ScrubToChunksAsync(
            source,
            (bytes, _) =>
            {
                var text = Encoding.UTF8.GetString(bytes.Span);
                chunks.Add(text);
                firstChunkFlushed.TrySetResult(text);
                return Task.CompletedTask;
            },
            TimeProvider.System,
            TimeSpan.FromSeconds(5),
            CancellationToken.None);

        // First small SSE event (12 bytes < pattern length 35) must flush immediately while upstream is still paused.
        var flushed = await firstChunkFlushed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        flushed.ShouldBe("data: ping\n\n");

        gate.SetResult();
        var outcome = await runTask.WaitAsync(TimeSpan.FromSeconds(3));
        outcome.ShouldBe(SecretResponseScrubber.ScrubStreamOutcome.Completed);
        string.Concat(chunks).ShouldBe("data: ping\n\npartial [REDACTED]!");
    }

    [Fact]
    public void response_scrubber_skips_patterns_shorter_than_four_characters()
    {
        SecretResponseScrubber.TryCreate(["a", "ab", "abc"]).ShouldBeNull();
        var scrubber = SecretResponseScrubber.TryCreate(["ab", "abcd"])!;
        scrubber.ScrubHeaderValue("ab cd abcd").ShouldBe("ab cd [REDACTED]");
    }

    [Fact]
    public async Task fails_closed_with_502_on_unrecognized_content_encoding_when_secret_substituted()
    {
        var upstream = new CapturingUpstream(_ =>
        {
            var content = new ByteArrayContent(Encoding.UTF8.GetBytes("opaque-zstd-bytes"));
            content.Headers.TryAddWithoutValidation("Content-Encoding", "zstd");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });

        var broker = new SecretHttpBroker(upstream, TimeProvider.System);
        var windows = new EgressWindows(new FixedPolicy(new EgressPolicy(OrgOn: true)));

        var placeholder = SecretInjectionLease.NewPlaceholder();
        using var lease = new SecretInjectionLease([
            new SecretInjectionEntry("STRIPE_KEY", placeholder, "sk_live_zstd_secret", ["api.stripe.com"]),
        ]);
        using var window = await windows.OpenAsync(
            Workspace, new OrgId(Guid.NewGuid()), new RoomId(Guid.NewGuid()),
            static _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([]),
            sshAgent: null, CancellationToken.None, unattendedGuarded: false, secretInjection: lease);

        using var conn = windows.Register(Workspace);
        conn.Admit(EgressKind.Http, "api.stripe.com", 443, overRate: false, maxOpen: 8).ShouldBeNull();

        var rawReq =
            "GET http://api.stripe.com:443/v1/zstd HTTP/1.1\r\n" +
            "Host: api.stripe.com\r\n" +
            $"Authorization: Bearer {placeholder}\r\n" +
            "\r\n";

        using var wire = new DuplexMemoryStream(Encoding.UTF8.GetBytes(rawReq));
        await broker.ServeAsync(wire, conn, TimeSpan.FromSeconds(5), CancellationToken.None);

        var rawResp = Encoding.UTF8.GetString(wire.WrittenBytes);
        rawResp.ShouldStartWith("HTTP/1.1 502 Bad Gateway\r\n");
        rawResp.ShouldNotContain("opaque-zstd-bytes");
    }

    [Fact]
    public async Task short_read_on_declared_content_length_aborts_without_terminating_zero_chunk()
    {
        var upstream = new CapturingUpstream(_ =>
        {
            var content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes("partial-body")));
            content.Headers.TryAddWithoutValidation("Content-Length", "100");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });

        var broker = new SecretHttpBroker(upstream, TimeProvider.System);
        var windows = new EgressWindows(new FixedPolicy(new EgressPolicy(OrgOn: true)));

        var placeholder = SecretInjectionLease.NewPlaceholder();
        using var lease = new SecretInjectionLease([
            new SecretInjectionEntry("STRIPE_KEY", placeholder, "sk_live_short_read_999", ["api.stripe.com"]),
        ]);
        using var window = await windows.OpenAsync(
            Workspace, new OrgId(Guid.NewGuid()), new RoomId(Guid.NewGuid()),
            static _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([]),
            sshAgent: null, CancellationToken.None, unattendedGuarded: false, secretInjection: lease);

        using var conn = windows.Register(Workspace);
        conn.Admit(EgressKind.Http, "api.stripe.com", 443, overRate: false, maxOpen: 8).ShouldBeNull();

        var rawReq =
            "GET http://api.stripe.com:443/v1/short HTTP/1.1\r\n" +
            "Host: api.stripe.com\r\n" +
            $"Authorization: Bearer {placeholder}\r\n" +
            "\r\n";

        using var wire = new DuplexMemoryStream(Encoding.UTF8.GetBytes(rawReq));
        await broker.ServeAsync(wire, conn, TimeSpan.FromSeconds(5), CancellationToken.None);

        var rawResp = Encoding.UTF8.GetString(wire.WrittenBytes);
        rawResp.ShouldStartWith("HTTP/1.1 200 OK\r\n");
        rawResp.ShouldContain("Transfer-Encoding: chunked\r\n");
        rawResp.ShouldNotContain("0\r\n\r\n");
    }

    private static byte[] CompressBytes(byte[] plain, string compressionKind)
    {
        using var ms = new MemoryStream();
        using (Stream compressor = compressionKind switch
        {
            "gzip" => new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true),
            "zlib" => new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true),
            "deflate-raw" => new DeflateStream(ms, CompressionLevel.Fastest, leaveOpen: true),
            "br" => new BrotliStream(ms, CompressionLevel.Fastest, leaveOpen: true),
            _ => throw new ArgumentOutOfRangeException(nameof(compressionKind)),
        })
        {
            compressor.Write(plain, 0, plain.Length);
        }
        return ms.ToArray();
    }

    private sealed class GatedMultiChunkStream(byte[][] chunks, Task pauseAfterFirstChunk) : Stream
    {
        private int _index;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_index == 1)
                await pauseAfterFirstChunk.WaitAsync(cancellationToken);
            if (_index >= chunks.Length)
                return 0;
            var chunk = chunks[_index++];
            chunk.CopyTo(buffer);
            return chunk.Length;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static string DecodeChunked(string chunked)
    {
        var sb = new StringBuilder();
        var idx = 0;
        var sawZero = false;
        while (idx < chunked.Length)
        {
            var crlf = chunked.IndexOf("\r\n", idx, StringComparison.Ordinal);
            crlf.ShouldBeGreaterThanOrEqualTo(0);
            var sizeHex = chunked[idx..crlf];
            var size = Convert.ToInt32(sizeHex, 16);
            idx = crlf + 2;
            if (size == 0)
            {
                chunked[idx..].ShouldBe("\r\n");
                sawZero = true;
                break;
            }
            sb.Append(chunked.AsSpan(idx, size));
            idx += size;
            chunked.Substring(idx, 2).ShouldBe("\r\n");
            idx += 2;
        }
        sawZero.ShouldBeTrue("chunked body must end with terminating 0\\r\\n\\r\\n");
        return sb.ToString();
    }

    private sealed class TinyReadStream(byte[] bytes, int maxReadSize) : Stream
    {
        private int _at;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_at >= bytes.Length) return ValueTask.FromResult(0);
            var n = Math.Min(Math.Min(buffer.Length, maxReadSize), bytes.Length - _at);
            bytes.AsMemory(_at, n).CopyTo(buffer);
            _at += n;
            return ValueTask.FromResult(n);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class DuplexMemoryStream(byte[] input) : Stream
    {
        private readonly MemoryStream _read = new(input);
        private readonly MemoryStream _write = new();

        public byte[] WrittenBytes => _write.ToArray();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _read.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _read.ReadAsync(buffer, cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) => _write.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => _write.WriteAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
