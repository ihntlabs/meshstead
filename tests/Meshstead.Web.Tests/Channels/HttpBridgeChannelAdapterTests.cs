using System.Net;
using System.Text;
using System.Text.Json;
using Meshstead.Channels;
using Meshstead.Tools;
using Meshstead.Web.Channels.Bridges;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshstead.Web.Tests.Channels;

public class HttpBridgeChannelAdapterTests
{
    private const string Secret = "bridge-adapter-test-secret-0123456789abcdef";
    private static readonly DateTimeOffset Now = new(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);

    private static ChannelBridgeConfig MakeConfig(
        bool supportsEdits = true,
        bool supportsButtons = true,
        bool supportsThreads = true,
        bool supportsTyping = true,
        bool supportsFiles = true,
        bool allowPrivateNetwork = false,
        string url = "https://bridge.example.com/outbound") => new()
    {
        Id = Guid.NewGuid(),
        OrgId = Guid.NewGuid(),
        Slug = "matrix",
        DisplayName = "Matrix Bridge",
        Preset = ChannelBridgePresets.Matrix,
        OutboundUrl = url,
        Enabled = true,
        AllowPrivateNetwork = allowPrivateNetwork,
        SupportsEdits = supportsEdits,
        SupportsButtons = supportsButtons,
        SupportsThreads = supportsThreads,
        SupportsTyping = supportsTyping,
        SupportsFiles = supportsFiles,
    };

    private sealed class FakeSender(Func<Uri, bool, byte[], string, BridgeHttpResponse> respond) : IBridgeHttpSender
    {
        public List<(Uri Uri, bool AllowPrivate, byte[] RawBody, string Signature)> Calls { get; } = [];

        public Task<BridgeHttpResponse> PostJsonAsync(Uri uri, bool allowPrivateNetwork, byte[] rawBody, string signatureHeader, CancellationToken ct)
        {
            Calls.Add((uri, allowPrivateNetwork, rawBody, signatureHeader));
            return Task.FromResult(respond(uri, allowPrivateNetwork, rawBody, signatureHeader));
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FakeResolver(params IPAddress[] addresses) : IHostResolver
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) =>
            Task.FromResult(addresses);
    }

    [Fact]
    public async Task send_signs_exact_payload_and_returns_external_message_id()
    {
        var sender = new FakeSender((_, _, _, _) =>
            new BridgeHttpResponse(200, """{"externalMessageId":"ext-42"}""", TimeSpan.FromMilliseconds(18)));
        var adapter = new HttpBridgeChannelAdapter(MakeConfig(), sender, new FixedClock(Now), NullLogger.Instance);

        var result = await adapter.SendAsync(
            Secret,
            new ChannelOutboundMessage(
                Guid.NewGuid(),
                "!room:example.org",
                "Jules",
                "Approve deploy?",
                "https://meshstead.example/rooms/1",
                Actions: [new("Approve", "ap:g:tok1"), new("Deny", "ap:d:tok1")],
                ExternalThreadId: "$thread1"),
            CancellationToken.None);

        result.Outcome.ShouldBe(ChannelSendOutcome.Sent);
        result.ExternalMessageId.ShouldBe("ext-42");

        sender.Calls.Count.ShouldBe(1);
        var call = sender.Calls[0];
        ChannelBridgeSignature.TryVerify(call.Signature, call.RawBody, Secret, Now, out _).ShouldBeTrue();

        using var doc = JsonDocument.Parse(call.RawBody);
        doc.RootElement.GetProperty("protocol").GetString().ShouldBe("bridge-v1");
        doc.RootElement.GetProperty("event").GetString().ShouldBe("send");
        doc.RootElement.GetProperty("externalThreadId").GetString().ShouldBe("$thread1");
        doc.RootElement.GetProperty("actions").GetArrayLength().ShouldBe(2);
    }

    [Fact]
    public async Task capability_flags_degrade_buttons_threads_edits_typing_and_files()
    {
        var sender = new FakeSender((_, _, _, _) =>
            new BridgeHttpResponse(200, "{}", TimeSpan.FromMilliseconds(5)));
        var cfg = MakeConfig(
            supportsEdits: false,
            supportsButtons: false,
            supportsThreads: false,
            supportsTyping: false,
            supportsFiles: false);
        var adapter = new HttpBridgeChannelAdapter(cfg, sender, new FixedClock(Now), NullLogger.Instance);

        // Edits and typing are no-ops
        await adapter.UpdateAsync(Secret, new ChannelMessageUpdate("space", "msg1", "edited"), CancellationToken.None);
        await adapter.SendTypingAsync(Secret, "space", "thread1", CancellationToken.None);
        sender.Calls.ShouldBeEmpty();

        // Files return permanent failure cleanly without sending HTTP request
        await using var fileStream = new MemoryStream(Encoding.UTF8.GetBytes("hello"));
        var fileResult = await adapter.SendFileAsync(
            Secret, "space", new ChannelOutboundFile("a.txt", "text/plain", fileStream), null, "thread1", CancellationToken.None);
        fileResult.Outcome.ShouldBe(ChannelSendOutcome.PermanentFailure);
        sender.Calls.ShouldBeEmpty();

        // Buttons degrade to plain-text fallback and thread id is omitted
        var sendResult = await adapter.SendAsync(
            Secret,
            new ChannelOutboundMessage(
                Guid.NewGuid(),
                "space",
                "Jules",
                "Need approval",
                "https://meshstead.example/r/1",
                Actions: [new("Approve", "ap:g:1"), new("Deny", "ap:d:1")],
                ExternalThreadId: "thread-should-be-omitted"),
            CancellationToken.None);

        sendResult.Outcome.ShouldBe(ChannelSendOutcome.Sent);
        sender.Calls.Count.ShouldBe(1);
        using var doc = JsonDocument.Parse(sender.Calls[0].RawBody);
        doc.RootElement.TryGetProperty("actions", out _).ShouldBeFalse();
        doc.RootElement.TryGetProperty("externalThreadId", out _).ShouldBeFalse();
        var body = doc.RootElement.GetProperty("body").GetString()!;
        body.ShouldContain("Need approval");
        body.ShouldContain("Approve");
        body.ShouldContain("Deny");
        body.ShouldContain("https://meshstead.example/r/1");
    }

    [Theory]
    [InlineData(200, """{"outcome":"unreachable","reason":"user blocked"}""", ChannelSendOutcome.Unreachable)]
    [InlineData(302, "", ChannelSendOutcome.PermanentFailure)]
    [InlineData(400, "", ChannelSendOutcome.PermanentFailure)]
    [InlineData(408, "", ChannelSendOutcome.TransientFailure)]
    [InlineData(429, "", ChannelSendOutcome.TransientFailure)]
    [InlineData(502, "", ChannelSendOutcome.TransientFailure)]
    public async Task status_codes_map_to_expected_outcomes(int status, string body, ChannelSendOutcome expected)
    {
        var sender = new FakeSender((_, _, _, _) => new BridgeHttpResponse(status, body, TimeSpan.FromMilliseconds(10)));
        var adapter = new HttpBridgeChannelAdapter(MakeConfig(), sender, new FixedClock(Now), NullLogger.Instance);

        var result = await adapter.SendAsync(
            Secret,
            new ChannelOutboundMessage(Guid.NewGuid(), "space", "Title", "Body"),
            CancellationToken.None);

        result.Outcome.ShouldBe(expected);
    }

    [Fact]
    public async Task ping_emits_signed_ping_event_and_rejects_redirects()
    {
        var okSender = new FakeSender((_, _, _, _) => new BridgeHttpResponse(200, """{"ok":true}""", TimeSpan.FromMilliseconds(42)));
        var okAdapter = new HttpBridgeChannelAdapter(MakeConfig(), okSender, new FixedClock(Now), NullLogger.Instance);
        var ok = await okAdapter.PingAsync(Secret, CancellationToken.None);
        ok.Ok.ShouldBeTrue();
        ok.StatusCode.ShouldBe(200);
        ok.LatencyMs.ShouldBe(42);
        using (var doc = JsonDocument.Parse(okSender.Calls[0].RawBody))
            doc.RootElement.GetProperty("event").GetString().ShouldBe("ping");

        var redirectSender = new FakeSender((_, _, _, _) => new BridgeHttpResponse(307, "", TimeSpan.FromMilliseconds(12)));
        var redirectAdapter = new HttpBridgeChannelAdapter(MakeConfig(), redirectSender, new FixedClock(Now), NullLogger.Instance);
        var redirect = await redirectAdapter.PingAsync(Secret, CancellationToken.None);
        redirect.Ok.ShouldBeFalse();
        redirect.StatusCode.ShouldBe(307);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("10.0.0.5")]
    [InlineData("172.16.0.1")]
    [InlineData("192.168.1.10")]
    [InlineData("169.254.169.254")]
    [InlineData("100.100.100.200")]
    [InlineData("168.63.129.16")]
    [InlineData("192.0.0.192")]
    [InlineData("fd00:ec2::254")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::ffff:169.254.169.254")]
    public async Task ssrf_guard_blocks_private_loopback_and_metadata_by_default(string ip)
    {
        using var sender = new GuardedBridgeHttpSender(GuardFloor.None, new FakeResolver(IPAddress.Parse(ip)));
        await Should.ThrowAsync<FetchRefusedException>(
            () => sender.ResolveAndValidateAsync("bridge.example.com", allowPrivateNetwork: false, CancellationToken.None));
    }

    [Fact]
    public async Task ssrf_guard_allows_public_and_rejects_mixed_dns_answers()
    {
        using var publicSender = new GuardedBridgeHttpSender(GuardFloor.None, new FakeResolver(IPAddress.Parse("93.184.216.34")));
        var resolved = await publicSender.ResolveAndValidateAsync("bridge.example.com", allowPrivateNetwork: false, CancellationToken.None);
        resolved.Length.ShouldBe(1);

        using var mixedSender = new GuardedBridgeHttpSender(
            GuardFloor.None,
            new FakeResolver(IPAddress.Parse("93.184.216.34"), IPAddress.Parse("10.0.0.5")));
        await Should.ThrowAsync<FetchRefusedException>(
            () => mixedSender.ResolveAndValidateAsync("bridge.example.com", allowPrivateNetwork: false, CancellationToken.None));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("10.0.0.5")]
    [InlineData("192.168.1.10")]
    [InlineData("fc00::1")]
    [InlineData("93.184.216.34")]
    public async Task ssrf_guard_allows_private_and_loopback_when_opted_in(string ip)
    {
        using var sender = new GuardedBridgeHttpSender(GuardFloor.None, new FakeResolver(IPAddress.Parse(ip)));
        var resolved = await sender.ResolveAndValidateAsync("local-bridge.internal", allowPrivateNetwork: true, CancellationToken.None);
        resolved.Length.ShouldBe(1);
    }

    [Theory]
    [InlineData("169.254.169.254")]
    [InlineData("100.100.100.200")]
    [InlineData("168.63.129.16")]
    [InlineData("192.0.0.192")]
    [InlineData("fd00:ec2::254")]
    [InlineData("fd00:ec2::23")]
    [InlineData("fd20:ce::254")]
    [InlineData("fd00:c1::a9fe:a9fe")]
    [InlineData("0.0.0.0")]
    [InlineData("fe80::1")]
    public async Task ssrf_guard_always_blocks_cloud_metadata_and_link_local_even_with_private_opt_in(string ip)
    {
        using var sender = new GuardedBridgeHttpSender(GuardFloor.None, new FakeResolver(IPAddress.Parse(ip)));
        await Should.ThrowAsync<FetchRefusedException>(
            () => sender.ResolveAndValidateAsync("metadata.local", allowPrivateNetwork: true, CancellationToken.None));
    }
}
