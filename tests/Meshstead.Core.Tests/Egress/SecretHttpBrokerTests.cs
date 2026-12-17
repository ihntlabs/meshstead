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
        public sealed record Captured(string Method, string Uri, string? Auth, string? ApiKey, string? Body);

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
                var body = request.Content is not null ? await request.Content.ReadAsStringAsync(cancellationToken) : null;
                owner.Requests.Add(new Captured(request.Method.Method, request.RequestUri!.ToString(), auth, apiKey, body));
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
            new SecretInjectionEntry("STRIPE_KEY", tokenPlaceholder, "sk_live_real_999", ["api.stripe.com"]),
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
        note.ShouldContain("- STRIPE_KEY — Stripe [host-bound placeholder for api.stripe.com — send requests to http://<host>:443/... via the workspace proxy so core injects the real value over HTTPS]");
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
