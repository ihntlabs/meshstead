using System.Text;
using Meshstead.Channels;

namespace Meshstead.Core.Tests.Channels;

public class ChannelBridgeSignatureTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
    private const string Secret = "test-bridge-signing-secret-0123456789abcdef";

    [Fact]
    public void sign_and_verify_round_trip_succeeds()
    {
        var body = Encoding.UTF8.GetBytes("""{"event":"message","text":"hello"}""");
        var header = ChannelBridgeSignature.Sign(Secret, body, Now);

        header.ShouldStartWith($"t={Now.ToUnixTimeSeconds()},v1=");
        ChannelBridgeSignature.TryVerify(header, body, Secret, Now, out var error).ShouldBeTrue();
        error.ShouldBeNull();
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(300, true)]
    [InlineData(-300, true)]
    [InlineData(301, false)]
    [InlineData(-301, false)]
    public void replay_window_is_strictly_plus_or_minus_300_seconds(int skewSeconds, bool expectedValid)
    {
        var body = Encoding.UTF8.GetBytes("""{"event":"ping"}""");
        var signedAt = Now.AddSeconds(skewSeconds);
        var header = ChannelBridgeSignature.Sign(Secret, body, signedAt);

        var ok = ChannelBridgeSignature.TryVerify(header, body, Secret, Now, out var error);
        ok.ShouldBe(expectedValid);
        if (expectedValid) error.ShouldBeNull();
        else error.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public void tampered_body_timestamp_or_secret_is_rejected()
    {
        var body = Encoding.UTF8.GetBytes("""{"event":"message","text":"hello"}""");
        var header = ChannelBridgeSignature.Sign(Secret, body, Now);

        var tamperedBody = Encoding.UTF8.GetBytes("""{"event":"message","text":"hello!"}""");
        ChannelBridgeSignature.TryVerify(header, tamperedBody, Secret, Now, out _).ShouldBeFalse();

        var wrongSecret = Secret + "x";
        ChannelBridgeSignature.TryVerify(header, body, wrongSecret, Now, out _).ShouldBeFalse();

        var tamperedTimestamp = header.Replace(
            $"t={Now.ToUnixTimeSeconds()},",
            $"t={Now.ToUnixTimeSeconds() + 1},",
            StringComparison.Ordinal);
        ChannelBridgeSignature.TryVerify(tamperedTimestamp, body, Secret, Now, out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("invalid")]
    [InlineData("t=abc,v1=0000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("t=+123,v1=0000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("t=123,t=123,v1=0000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("t=123,v1=abcd")]
    [InlineData("v1=0000000000000000000000000000000000000000000000000000000000000000")]
    public void malformed_signature_headers_are_rejected(string? header)
    {
        var body = Encoding.UTF8.GetBytes("{}");
        ChannelBridgeSignature.TryVerify(header, body, Secret, Now, out _).ShouldBeFalse();
    }

    [Fact]
    public void generate_secret_is_high_entropy_and_last4_masks_properly()
    {
        var a = ChannelBridgeSignature.GenerateSecret();
        var b = ChannelBridgeSignature.GenerateSecret();
        a.Length.ShouldBe(43); // 32 bytes base64url without padding
        b.ShouldNotBe(a);
        ChannelBridgeSignature.Last4(a).ShouldBe(a[^4..]);
        ChannelBridgeSignature.Last4("").ShouldBe("");
    }

    [Theory]
    [InlineData("mx", true)]
    [InlineData("matrix-home", true)]
    [InlineData("signal2", true)]
    [InlineData("a", false)]
    [InlineData("-bad", false)]
    [InlineData("BadSlug", false)]
    [InlineData("bad_slug", false)]
    [InlineData("a12345678901234567890123456789012", false)] // 33 chars
    public void slug_validation_matches_regex_contract(string slug, bool valid)
    {
        ChannelBridgeRules.IsValidSlug(slug).ShouldBe(valid);
        ChannelBridgeRules.TryParseChannelId($"bridge:{slug}", out var parsed).ShouldBe(valid);
        if (valid) parsed.ShouldBe(slug);
    }

    [Theory]
    [InlineData("https://bridge.example.com/hook", true)]
    [InlineData("http://localhost:8080/bridge", true)]
    [InlineData("ftp://bridge.example.com/hook", false)]
    [InlineData("https://user:pass@bridge.example.com/hook", false)]
    [InlineData("/relative/path", false)]
    [InlineData("", false)]
    public void outbound_url_validation_checks_scheme_and_userinfo(string url, bool valid)
    {
        (ChannelBridgeRules.ValidateOutboundUrl(url) is null).ShouldBe(valid);
    }

    [Fact]
    public void bridge_config_to_string_redacts_secret_and_ids_are_deterministic()
    {
        var orgId = Guid.NewGuid();
        var cfg = new ChannelBridgeConfig
        {
            Id = ChannelIds.BridgeConfigId(orgId, "matrix"),
            OrgId = orgId,
            Slug = "matrix",
            DisplayName = "Matrix Bridge",
            Preset = ChannelBridgePresets.Matrix,
            ProtectedSigningSecret = "PROTECTED_SUPER_SECRET_MATERIAL",
        };

        cfg.ChannelId.ShouldBe("bridge:matrix");
        cfg.ToString().ShouldNotContain("PROTECTED_SUPER_SECRET_MATERIAL");
        cfg.ToString().ShouldContain("[REDACTED]");

        ChannelIds.BridgeConfigId(orgId, "matrix").ShouldBe(cfg.Id);
        ChannelIds.BridgeConfigId(orgId, "signal").ShouldNotBe(cfg.Id);
        ChannelIds.BridgeConfigId(Guid.NewGuid(), "matrix").ShouldNotBe(cfg.Id);
    }
}
