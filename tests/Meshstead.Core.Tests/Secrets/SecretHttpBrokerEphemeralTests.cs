using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Meshstead.Connections;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Tools.Git;
using Meshstead.Turns;

namespace Meshstead.Core.Tests.Secrets;

public class SecretHttpBrokerEphemeralTests
{
    private const string Workspace = "p-0123456789abcdef0123456789abcdef-helper";

    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class FixedPolicy(EgressPolicy policy) : IEgressPolicySource
    {
        public Task<EgressPolicy> ReadAsync(OrgId org, RoomId room, CancellationToken ct) => Task.FromResult(policy);
    }

    private sealed class CapturingUpstream : IGitUpstreamTransport
    {
        public sealed record Captured(string Method, string Uri, string? Auth, string? Body);
        public ConcurrentQueue<Captured> Requests { get; } = new();

        public HttpMessageHandler Create() => new Handler(this);

        private sealed class Handler(CapturingUpstream owner) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var auth = request.Headers.TryGetValues("Authorization", out var a) ? string.Join(",", a) : null;
                var body = request.Content is not null ? await request.Content.ReadAsStringAsync(cancellationToken) : null;
                owner.Requests.Enqueue(new Captured(request.Method.Method, request.RequestUri!.ToString(), auth, body));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("ok", Encoding.UTF8, "text/plain"),
                };
            }
        }
    }

    private sealed class FakeEphemeralSource(
        string key,
        EphemeralSecretRefresher refresher,
        EphemeralSecretValue? seed,
        Func<CancellationToken, Task<EphemeralSecretResult>> refresh) : IEphemeralSecretSource
    {
        public string Key => key;

        public ValueTask<EphemeralSecretResult> ResolveAsync(CancellationToken ct) =>
            refresher.GetOrRefreshAsync(key, seed, refresh, ct);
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

    [Fact]
    public async Task refuses_host_mismatch_before_executing_any_token_refresh()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));
        var refresher = new EphemeralSecretRefresher(clock);
        var refreshCalls = 0;

        var githubPlaceholder = SecretInjectionLease.NewPlaceholder();
        var otherPlaceholder = SecretInjectionLease.NewPlaceholder();
        var githubSource = new FakeEphemeralSource(
            "conn:github",
            refresher,
            new EphemeralSecretValue("gho_expired", clock.GetUtcNow().AddSeconds(10)),
            _ =>
            {
                Interlocked.Increment(ref refreshCalls);
                return Task.FromResult(EphemeralSecretResult.Ok("gho_new", clock.GetUtcNow().AddHours(1)));
            });

        var upstream = new CapturingUpstream();
        var broker = new SecretHttpBroker(upstream, clock);
        var windows = new EgressWindows(new FixedPolicy(new EgressPolicy(OrgOn: true)));

        using var lease = new SecretInjectionLease([
            new SecretInjectionEntry("GITHUB_TOKEN", githubPlaceholder, githubSource, ["api.github.com"]),
            new SecretInjectionEntry("OTHER_TOKEN", otherPlaceholder, "static-other", ["api.other.example"]),
        ]);
        using var window = await windows.OpenAsync(
            Workspace, new OrgId(Guid.NewGuid()), new RoomId(Guid.NewGuid()),
            static _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([]),
            sshAgent: null, CancellationToken.None, unattendedGuarded: false, secretInjection: lease);

        using var conn = windows.Register(Workspace);
        conn.Admit(EgressKind.Http, "api.other.example", 443, overRate: false, maxOpen: 8).ShouldBeNull();

        var rawReq =
            "GET http://api.other.example:443/v1/whoami HTTP/1.1\r\n" +
            "Host: api.other.example\r\n" +
            $"Authorization: Bearer {githubPlaceholder}\r\n" +
            "\r\n";

        using var wire = new DuplexMemoryStream(Encoding.UTF8.GetBytes(rawReq));
        await broker.ServeAsync(wire, conn, TimeSpan.FromSeconds(5), CancellationToken.None);

        var response = Encoding.UTF8.GetString(wire.WrittenBytes);
        response.ShouldStartWith("HTTP/1.1 403 Forbidden");
        response.ShouldContain(EgressWire.Says(EgressRefusal.SecretHostMismatch));
        refreshCalls.ShouldBe(0);
        upstream.Requests.ShouldBeEmpty();
        window.Record.Rows.ShouldContain(r => r.Host == "api.other.example" && r.Verdict.Refused == EgressRefusal.SecretHostMismatch);
    }

    [Fact]
    public async Task skips_refresh_when_request_to_allowed_host_omits_placeholder()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));
        var refresher = new EphemeralSecretRefresher(clock);
        var refreshCalls = 0;

        var placeholder = SecretInjectionLease.NewPlaceholder();
        var source = new FakeEphemeralSource(
            "conn:gh-unmatched",
            refresher,
            new EphemeralSecretValue("gho_expired", clock.GetUtcNow().AddSeconds(5)),
            _ =>
            {
                Interlocked.Increment(ref refreshCalls);
                return Task.FromResult(EphemeralSecretResult.Ok("gho_fresh", clock.GetUtcNow().AddHours(1)));
            });

        var upstream = new CapturingUpstream();
        var broker = new SecretHttpBroker(upstream, clock);
        var windows = new EgressWindows(new FixedPolicy(new EgressPolicy(OrgOn: true)));

        using var lease = new SecretInjectionLease([
            new SecretInjectionEntry("GITHUB_TOKEN", placeholder, source, ["api.github.com"]),
        ]);
        using var window = await windows.OpenAsync(
            Workspace, new OrgId(Guid.NewGuid()), new RoomId(Guid.NewGuid()),
            static _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([]),
            sshAgent: null, CancellationToken.None, unattendedGuarded: false, secretInjection: lease);

        using var conn = windows.Register(Workspace);
        conn.Admit(EgressKind.Http, "api.github.com", 443, overRate: false, maxOpen: 8).ShouldBeNull();

        var rawReq =
            "GET http://api.github.com:443/zen HTTP/1.1\r\n" +
            "Host: api.github.com\r\n" +
            "\r\n";

        using var wire = new DuplexMemoryStream(Encoding.UTF8.GetBytes(rawReq));
        await broker.ServeAsync(wire, conn, TimeSpan.FromSeconds(5), CancellationToken.None);

        Encoding.UTF8.GetString(wire.WrittenBytes).ShouldStartWith("HTTP/1.1 200 OK");
        refreshCalls.ShouldBe(0);
        upstream.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task refreshes_once_under_concurrent_requests_and_substitutes_bearer_and_basic_auth()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));
        var refresher = new EphemeralSecretRefresher(clock);
        var refreshCalls = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var placeholder = SecretInjectionLease.NewPlaceholder();
        var source = new FakeEphemeralSource(
            "conn:gh-concurrent",
            refresher,
            new EphemeralSecretValue("gho_old_expired", clock.GetUtcNow().AddSeconds(15)),
            async _ =>
            {
                Interlocked.Increment(ref refreshCalls);
                entered.TrySetResult();
                await release.Task;
                return EphemeralSecretResult.Ok("gho_refreshed_live_token", clock.GetUtcNow().AddHours(1));
            });

        var upstream = new CapturingUpstream();
        var broker = new SecretHttpBroker(upstream, clock);
        var windows = new EgressWindows(new FixedPolicy(new EgressPolicy(OrgOn: true)));

        using var lease = new SecretInjectionLease([
            new SecretInjectionEntry("GITHUB_TOKEN", placeholder, source, ["api.github.com"]),
        ]);
        using var window = await windows.OpenAsync(
            Workspace, new OrgId(Guid.NewGuid()), new RoomId(Guid.NewGuid()),
            static _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([]),
            sshAgent: null, CancellationToken.None, unattendedGuarded: false, secretInjection: lease);

        async Task<string> SendBearerAsync()
        {
            using var conn = windows.Register(Workspace);
            conn.Admit(EgressKind.Http, "api.github.com", 443, overRate: false, maxOpen: 16).ShouldBeNull();
            var rawReq =
                "GET http://api.github.com:443/user HTTP/1.1\r\n" +
                "Host: api.github.com\r\n" +
                $"Authorization: Bearer {placeholder}\r\n" +
                "\r\n";
            using var wire = new DuplexMemoryStream(Encoding.UTF8.GetBytes(rawReq));
            await broker.ServeAsync(wire, conn, TimeSpan.FromSeconds(5), CancellationToken.None);
            return Encoding.UTF8.GetString(wire.WrittenBytes);
        }

        async Task<string> SendBasicAsync()
        {
            using var conn = windows.Register(Workspace);
            conn.Admit(EgressKind.Http, "api.github.com", 443, overRate: false, maxOpen: 16).ShouldBeNull();
            var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"x-access-token:{placeholder}"));
            var rawReq =
                "GET http://api.github.com:443/repos HTTP/1.1\r\n" +
                "Host: api.github.com\r\n" +
                $"Authorization: Basic {basic}\r\n" +
                "\r\n";
            using var wire = new DuplexMemoryStream(Encoding.UTF8.GetBytes(rawReq));
            await broker.ServeAsync(wire, conn, TimeSpan.FromSeconds(5), CancellationToken.None);
            return Encoding.UTF8.GetString(wire.WrittenBytes);
        }

        var t1 = SendBearerAsync();
        var t2 = SendBearerAsync();
        var t3 = SendBasicAsync();
        await entered.Task;
        await Task.Delay(30);
        refreshCalls.ShouldBe(1);

        release.SetResult();
        var responses = await Task.WhenAll(t1, t2, t3);

        refreshCalls.ShouldBe(1);
        responses.ShouldAllBe(r => r.StartsWith("HTTP/1.1 200 OK", StringComparison.Ordinal));
        upstream.Requests.Count.ShouldBe(3);
        upstream.Requests.Count(r => r.Auth == "Bearer gho_refreshed_live_token").ShouldBe(2);
        var expectedBasic = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:gho_refreshed_live_token"));
        upstream.Requests.Count(r => r.Auth == expectedBasic).ShouldBe(1);
    }

    [Fact]
    public async Task refuses_with_secret_refresh_failed_when_grant_is_revoked()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));
        var refresher = new EphemeralSecretRefresher(clock);

        var placeholder = SecretInjectionLease.NewPlaceholder();
        var source = new FakeEphemeralSource(
            "conn:gh-revoked",
            refresher,
            new EphemeralSecretValue("gho_expired_secret", clock.GetUtcNow().AddSeconds(-10)),
            _ => Task.FromResult(EphemeralSecretResult.Fail("invalid_grant")));

        var upstream = new CapturingUpstream();
        var broker = new SecretHttpBroker(upstream, clock);
        var windows = new EgressWindows(new FixedPolicy(new EgressPolicy(OrgOn: true)));

        using var lease = new SecretInjectionLease([
            new SecretInjectionEntry("GITHUB_TOKEN", placeholder, source, ["api.github.com"]),
        ]);
        using var window = await windows.OpenAsync(
            Workspace, new OrgId(Guid.NewGuid()), new RoomId(Guid.NewGuid()),
            static _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([]),
            sshAgent: null, CancellationToken.None, unattendedGuarded: false, secretInjection: lease);

        using var conn = windows.Register(Workspace);
        conn.Admit(EgressKind.Http, "api.github.com", 443, overRate: false, maxOpen: 8).ShouldBeNull();

        var rawReq =
            "GET http://api.github.com:443/user HTTP/1.1\r\n" +
            "Host: api.github.com\r\n" +
            $"Authorization: Bearer {placeholder}\r\n" +
            "\r\n";

        using var wire = new DuplexMemoryStream(Encoding.UTF8.GetBytes(rawReq));
        await broker.ServeAsync(wire, conn, TimeSpan.FromSeconds(5), CancellationToken.None);

        var response = Encoding.UTF8.GetString(wire.WrittenBytes);
        response.ShouldStartWith("HTTP/1.1 502 Bad Gateway");
        response.ShouldContain(EgressWire.Says(EgressRefusal.SecretRefreshFailed));
        response.ShouldNotContain("gho_expired_secret");
        upstream.Requests.ShouldBeEmpty();
        window.Record.Rows.ShouldContain(r => r.Host == "api.github.com" && r.Verdict.Refused == EgressRefusal.SecretRefreshFailed);
    }

    [Fact]
    public async Task refuses_disallowed_url_or_body_location_for_ephemeral_secret_before_refresh()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));
        var refresher = new EphemeralSecretRefresher(clock);
        var refreshCalls = 0;

        var placeholder = SecretInjectionLease.NewPlaceholder();
        var source = new FakeEphemeralSource(
            "conn:gh-location-guard",
            refresher,
            new EphemeralSecretValue("gho_expired", clock.GetUtcNow().AddSeconds(5)),
            _ =>
            {
                Interlocked.Increment(ref refreshCalls);
                return Task.FromResult(EphemeralSecretResult.Ok("gho_new", clock.GetUtcNow().AddHours(1)));
            });

        // Ephemeral entries remain strictly header-only even if opt-in flags are passed.
        var entry = new SecretInjectionEntry("GITHUB_TOKEN", placeholder, source, ["api.github.com"], allowUrlSubstitution: true, allowBodySubstitution: true);
        entry.AllowUrlSubstitution.ShouldBeFalse();
        entry.AllowBodySubstitution.ShouldBeFalse();

        var upstream = new CapturingUpstream();
        var broker = new SecretHttpBroker(upstream, clock);
        var windows = new EgressWindows(new FixedPolicy(new EgressPolicy(OrgOn: true)));

        using var lease = new SecretInjectionLease([entry]);
        using var window = await windows.OpenAsync(
            Workspace, new OrgId(Guid.NewGuid()), new RoomId(Guid.NewGuid()),
            static _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([]),
            sshAgent: null, CancellationToken.None, unattendedGuarded: false, secretInjection: lease);

        // URL placeholder refused before refresh
        {
            using var conn = windows.Register(Workspace);
            conn.Admit(EgressKind.Http, "api.github.com", 443, overRate: false, maxOpen: 8).ShouldBeNull();
            var rawReq =
                $"GET http://api.github.com:443/user?access_token={placeholder} HTTP/1.1\r\n" +
                "Host: api.github.com\r\n" +
                "\r\n";
            using var wire = new DuplexMemoryStream(Encoding.UTF8.GetBytes(rawReq));
            await broker.ServeAsync(wire, conn, TimeSpan.FromSeconds(5), CancellationToken.None);

            var response = Encoding.UTF8.GetString(wire.WrittenBytes);
            response.ShouldStartWith("HTTP/1.1 403 Forbidden");
            response.ShouldContain(EgressWire.Says(EgressRefusal.SecretLocationNotAllowed));
        }

        // Body placeholder refused before refresh
        {
            using var conn = windows.Register(Workspace);
            conn.Admit(EgressKind.Http, "api.github.com", 443, overRate: false, maxOpen: 8).ShouldBeNull();
            var json = $$"""{"token":"{{placeholder}}"}""";
            var rawReq =
                "POST http://api.github.com:443/user HTTP/1.1\r\n" +
                "Host: api.github.com\r\n" +
                "Content-Type: application/json\r\n" +
                $"Content-Length: {Encoding.UTF8.GetByteCount(json)}\r\n" +
                "\r\n" +
                json;
            using var wire = new DuplexMemoryStream(Encoding.UTF8.GetBytes(rawReq));
            await broker.ServeAsync(wire, conn, TimeSpan.FromSeconds(5), CancellationToken.None);

            var response = Encoding.UTF8.GetString(wire.WrittenBytes);
            response.ShouldStartWith("HTTP/1.1 403 Forbidden");
            response.ShouldContain(EgressWire.Says(EgressRefusal.SecretLocationNotAllowed));
        }

        refreshCalls.ShouldBe(0);
        upstream.Requests.ShouldBeEmpty();
        window.Record.Rows.ShouldContain(r => r.Host == "api.github.com" && r.Verdict.Refused == EgressRefusal.SecretLocationNotAllowed);
    }
}
