using System.Text;
using Meshstead.Auth;

namespace Meshstead.Core.Tests.Auth;

public class TotpAuthenticatorTests
{
    private static readonly byte[] Rfc6238Sha1Secret = Encoding.ASCII.GetBytes("12345678901234567890");

    [Theory]
    [InlineData(59L, "287082")]
    [InlineData(1111111109L, "081804")]
    [InlineData(1111111111L, "050471")]
    [InlineData(1234567890L, "005924")]
    [InlineData(2000000000L, "279037")]
    [InlineData(20000000000L, "353130")]
    public void compute_code_matches_rfc6238_sha1_test_vectors(long unixSeconds, string expected)
    {
        var step = TotpAuthenticator.GetTimeStep(DateTimeOffset.FromUnixTimeSeconds(unixSeconds));
        TotpAuthenticator.ComputeCode(Rfc6238Sha1Secret, step).ShouldBe(expected);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("f", "MY")]
    [InlineData("fo", "MZXQ")]
    [InlineData("foo", "MZXW6")]
    [InlineData("foob", "MZXW6YQ")]
    [InlineData("fooba", "MZXW6YTB")]
    [InlineData("foobar", "MZXW6YTBOI")]
    public void encode_and_decode_base32_match_unpadded_rfc4648_vectors(string ascii, string expectedBase32)
    {
        var raw = Encoding.ASCII.GetBytes(ascii);
        var encoded = TotpAuthenticator.EncodeBase32(raw);
        encoded.ShouldBe(expectedBase32);

        TotpAuthenticator.TryDecodeBase32(encoded, out var decoded).ShouldBeTrue();
        decoded.ShouldBe(raw);
    }

    [Fact]
    public void generate_secret_produces_20_bytes_and_32_unpadded_base32_chars()
    {
        var s1 = TotpAuthenticator.GenerateSecret();
        var s2 = TotpAuthenticator.GenerateSecret();

        s1.Length.ShouldBe(TotpAuthenticator.SecretByteLength);
        s2.Length.ShouldBe(TotpAuthenticator.SecretByteLength);
        s1.ShouldNotBe(s2);

        var b32 = TotpAuthenticator.EncodeBase32(s1);
        b32.Length.ShouldBe(32);
        b32.ShouldNotContain('=');
        TotpAuthenticator.FormatSecretForDisplay(b32).Split(' ').Length.ShouldBe(8);
    }

    [Theory]
    [InlineData("0", false, "")]
    [InlineData("1", false, "")]
    [InlineData("8", false, "")]
    [InlineData("9", false, "")]
    [InlineData("MZXW6===", true, "foo")]
    public void try_decode_base32_handles_invalid_and_padded_inputs(string input, bool expectedOk, string expectedAscii)
    {
        var ok = TotpAuthenticator.TryDecodeBase32(input, out var bytes);
        ok.ShouldBe(expectedOk);
        if (expectedOk)
        {
            Encoding.ASCII.GetString(bytes).ShouldBe(expectedAscii);
        }
        else
        {
            bytes.ShouldBeEmpty();
        }
    }

    [Fact]
    public void verify_accepts_plus_minus_one_step_and_rejects_plus_minus_two()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_700_000_010);
        var step = TotpAuthenticator.GetTimeStep(now);

        foreach (var delta in new[] { -1, 0, 1 })
        {
            var code = TotpAuthenticator.ComputeCode(Rfc6238Sha1Secret, step + delta);
            var outcome = TotpAuthenticator.Verify(Rfc6238Sha1Secret, code, now);
            outcome.Status.ShouldBe(TotpVerifyStatus.Matched);
            outcome.MatchedStep.ShouldBe(step + delta);
        }

        foreach (var delta in new[] { -2, 2 })
        {
            var code = TotpAuthenticator.ComputeCode(Rfc6238Sha1Secret, step + delta);
            var outcome = TotpAuthenticator.Verify(Rfc6238Sha1Secret, code, now);
            outcome.Status.ShouldBe(TotpVerifyStatus.InvalidCode);
            outcome.MatchedStep.ShouldBeNull();
        }
    }

    [Fact]
    public void verify_enforces_monotonic_replay_watermark()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_700_000_010);
        var step = TotpAuthenticator.GetTimeStep(now);
        var prevCode = TotpAuthenticator.ComputeCode(Rfc6238Sha1Secret, step - 1);
        var currentCode = TotpAuthenticator.ComputeCode(Rfc6238Sha1Secret, step);
        var nextCode = TotpAuthenticator.ComputeCode(Rfc6238Sha1Secret, step + 1);

        var sameReplay = TotpAuthenticator.Verify(Rfc6238Sha1Secret, currentCode, now, lastUsedTimeStep: step);
        sameReplay.Status.ShouldBe(TotpVerifyStatus.Replayed);
        sameReplay.MatchedStep.ShouldBe(step);

        var olderReplay = TotpAuthenticator.Verify(Rfc6238Sha1Secret, prevCode, now, lastUsedTimeStep: step);
        olderReplay.Status.ShouldBe(TotpVerifyStatus.Replayed);
        olderReplay.MatchedStep.ShouldBe(step - 1);

        var newerAllowed = TotpAuthenticator.Verify(Rfc6238Sha1Secret, nextCode, now, lastUsedTimeStep: step);
        newerAllowed.Status.ShouldBe(TotpVerifyStatus.Matched);
        newerAllowed.MatchedStep.ShouldBe(step + 1);
    }

    [Theory]
    [InlineData(" 123 456 ")]
    [InlineData("123-456")]
    [InlineData("123456")]
    public void try_normalize_code_accepts_formatted_six_digits(string input)
    {
        TotpAuthenticator.TryNormalizeCode(input, out var normalized).ShouldBeTrue();
        normalized.ShouldBe("123456");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("1234567")]
    [InlineData("12345a")]
    [InlineData("7K4M9-P2W8X")]
    public void verify_rejects_malformed_codes_with_invalid_format(string? input)
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_700_000_010);
        TotpAuthenticator.Verify(Rfc6238Sha1Secret, input, now).Status.ShouldBe(TotpVerifyStatus.InvalidFormat);
    }

    [Fact]
    public void verify_accepts_formatted_valid_code()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_700_000_010);
        var step = TotpAuthenticator.GetTimeStep(now);
        var code = TotpAuthenticator.ComputeCode(Rfc6238Sha1Secret, step);
        var spaced = $"{code[..3]} {code[3..]}";

        var outcome = TotpAuthenticator.Verify(Rfc6238Sha1Secret, spaced, now);
        outcome.IsMatch.ShouldBeTrue();
        outcome.MatchedStep.ShouldBe(step);
    }

    [Fact]
    public void build_otp_auth_uri_escapes_and_sanitizes_labels()
    {
        var b32 = TotpAuthenticator.EncodeBase32(Rfc6238Sha1Secret);

        var uri = TotpAuthenticator.BuildOtpAuthUri("My: Org\r\n", "alice@example.com", b32);
        uri.ShouldBe(
            $"otpauth://totp/My-%20Org:alice%40example.com?secret={b32}&issuer=My-%20Org&algorithm=SHA1&digits=6&period=30");

        var fallbackUri = TotpAuthenticator.BuildOtpAuthUri("  \t\n ", ":", b32);
        fallbackUri.ShouldBe(
            $"otpauth://totp/Meshstead:-?secret={b32}&issuer=Meshstead&algorithm=SHA1&digits=6&period=30");

        var blankAccountUri = TotpAuthenticator.BuildOtpAuthUri(null, "   ", b32);
        blankAccountUri.ShouldBe(
            $"otpauth://totp/Meshstead:account?secret={b32}&issuer=Meshstead&algorithm=SHA1&digits=6&period=30");
    }
}
