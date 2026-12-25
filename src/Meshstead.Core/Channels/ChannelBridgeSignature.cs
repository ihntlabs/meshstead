using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Meshstead.Channels;

/// <summary>
/// Signs and verifies <c>bridge-v1</c> HTTP payloads using HMAC-SHA256 in the format
/// <c>X-Meshstead-Signature: t=&lt;unix-seconds&gt;,v1=&lt;hex-hmac-sha256&gt;</c> over <c>"{t}.{rawBody}"</c>,
/// with constant-time comparison and a strict <c>±300s</c> replay window.
/// </summary>
public static class ChannelBridgeSignature
{
    private const int SignatureBytes = 32;
    private const int SignatureHexLength = SignatureBytes * 2;
    private static readonly byte[] DummyKey = RandomNumberGenerator.GetBytes(32);

    /// <summary>Generates a cryptographically random 32-byte signing secret (URL-safe Base64, no padding).</summary>
    public static string GenerateSecret()
    {
        Span<byte> raw = stackalloc byte[32];
        RandomNumberGenerator.Fill(raw);
        return Convert.ToBase64String(raw)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    /// <summary>Returns the last 4 characters of a secret for masked admin display.</summary>
    public static string Last4(string secret) =>
        string.IsNullOrEmpty(secret) ? "" : secret.Length <= 4 ? secret : secret[^4..];

    /// <summary>Computes the <c>X-Meshstead-Signature</c> header value for <paramref name="rawBody"/>.</summary>
    public static string Sign(string secret, ReadOnlySpan<byte> rawBody, DateTimeOffset now) =>
        Sign(Encoding.UTF8.GetBytes(secret), rawBody, now.ToUnixTimeSeconds());

    /// <summary>Computes the <c>X-Meshstead-Signature</c> header value for <paramref name="rawBody"/> at <paramref name="unixSeconds"/>.</summary>
    public static string Sign(ReadOnlySpan<byte> secret, ReadOnlySpan<byte> rawBody, long unixSeconds)
    {
        Span<byte> mac = stackalloc byte[SignatureBytes];
        ComputeHmac(secret, unixSeconds, rawBody, mac);
        var hex = Convert.ToHexStringLower(mac);
        return $"t={unixSeconds.ToString(CultureInfo.InvariantCulture)},v1={hex}";
    }

    /// <summary>
    /// Verifies <paramref name="headerValue"/> against <paramref name="rawBody"/> and <paramref name="secret"/>
    /// using <see cref="CryptographicOperations.FixedTimeEquals"/> and a replay window of ±<paramref name="maxSkewSeconds"/>.
    /// </summary>
    public static bool TryVerify(
        string? headerValue,
        ReadOnlySpan<byte> rawBody,
        string? secret,
        DateTimeOffset now,
        out string? error,
        int maxSkewSeconds = ChannelBridgeRules.MaxSkewSeconds) =>
        TryVerify(headerValue, rawBody, secret, now, out _, out error, maxSkewSeconds);

    /// <summary>
    /// Verifies <paramref name="headerValue"/> against <paramref name="rawBody"/> and <paramref name="secret"/>
    /// using <see cref="CryptographicOperations.FixedTimeEquals"/> and a replay window of ±<paramref name="maxSkewSeconds"/>,
    /// returning the verified Unix timestamp for canonical replay deduplication.
    /// </summary>
    public static bool TryVerify(
        string? headerValue,
        ReadOnlySpan<byte> rawBody,
        string? secret,
        DateTimeOffset now,
        out long verifiedTimestamp,
        out string? error,
        int maxSkewSeconds = ChannelBridgeRules.MaxSkewSeconds)
    {
        verifiedTimestamp = 0;
        if (string.IsNullOrEmpty(secret))
        {
            DummyVerify(rawBody);
            error = "Missing signing secret.";
            return false;
        }

        if (!TryParseHeader(headerValue, out var timestamp, out var candidates))
        {
            DummyVerify(rawBody);
            error = "Malformed signature header.";
            return false;
        }

        var nowUnix = now.ToUnixTimeSeconds();
        var delta = nowUnix >= timestamp ? nowUnix - timestamp : timestamp - nowUnix;
        if (delta > maxSkewSeconds)
        {
            DummyVerify(rawBody);
            error = "Signature timestamp is outside the allowed replay window.";
            return false;
        }

        var secretBytes = Encoding.UTF8.GetBytes(secret);
        Span<byte> expected = stackalloc byte[SignatureBytes];
        ComputeHmac(secretBytes, timestamp, rawBody, expected);

        var matched = false;
        foreach (var candidate in candidates)
        {
            if (CryptographicOperations.FixedTimeEquals(expected, candidate))
                matched = true;
        }

        if (!matched)
        {
            error = "Invalid signature.";
            return false;
        }

        verifiedTimestamp = timestamp;
        error = null;
        return true;
    }

    /// <summary>Performs a dummy HMAC computation to keep timing uniform when rejecting unknown or disabled bridges.</summary>
    public static void DummyVerify(ReadOnlySpan<byte> rawBody)
    {
        Span<byte> expected = stackalloc byte[SignatureBytes];
        Span<byte> zero = stackalloc byte[SignatureBytes];
        ComputeHmac(DummyKey, 0, rawBody, expected);
        _ = CryptographicOperations.FixedTimeEquals(expected, zero);
    }

    private static bool TryParseHeader(string? headerValue, out long timestamp, out List<byte[]> signatures)
    {
        timestamp = 0;
        signatures = [];
        if (string.IsNullOrWhiteSpace(headerValue))
            return false;

        var hasTimestamp = false;
        var parts = headerValue.Split(',', StringSplitOptions.TrimEntries);
        foreach (var part in parts)
        {
            if (part.Length == 0)
                return false;

            var eq = part.IndexOf('=');
            if (eq <= 0 || eq >= part.Length - 1)
                return false;

            var key = part[..eq].Trim();
            var value = part[(eq + 1)..].Trim();

            if (string.Equals(key, "t", StringComparison.Ordinal))
            {
                if (hasTimestamp)
                    return false;
                // Require strict ASCII digits (no sign, whitespace, or locale quirks).
                if (!value.All(char.IsAsciiDigit)
                    || !long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out timestamp))
                {
                    return false;
                }
                hasTimestamp = true;
            }
            else if (string.Equals(key, "v1", StringComparison.Ordinal))
            {
                if (value.Length != SignatureHexLength)
                    return false;
                try
                {
                    signatures.Add(Convert.FromHexString(value));
                }
                catch (FormatException)
                {
                    return false;
                }
            }
        }

        return hasTimestamp && signatures.Count > 0;
    }

    private static void ComputeHmac(ReadOnlySpan<byte> secret, long unixSeconds, ReadOnlySpan<byte> rawBody, Span<byte> destination)
    {
        var prefix = Encoding.UTF8.GetBytes($"{unixSeconds.ToString(CultureInfo.InvariantCulture)}.");
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, secret);
        hmac.AppendData(prefix);
        hmac.AppendData(rawBody);
        hmac.GetHashAndReset(destination);
    }
}

/// <summary>
/// Encodes the owning organization id alongside the raw bridge signing secret in outbound
/// <see cref="IMessagingChannel"/> calls so singleton <c>ChannelDirectory</c> adapters stay strictly
/// org-isolated without changing the <see cref="IMessagingChannel"/> interface.
/// </summary>
public static class ChannelBridgeSecretEnvelope
{
    private const string Prefix = "msbr1:";

    public static string Pack(Guid orgId, string rawSecret) => $"{Prefix}{orgId:N}:{rawSecret}";

    public static bool TryUnpack(string? packed, out Guid orgId, out string rawSecret)
    {
        orgId = Guid.Empty;
        rawSecret = "";
        if (string.IsNullOrEmpty(packed) || !packed.StartsWith(Prefix, StringComparison.Ordinal))
            return false;

        var rest = packed[Prefix.Length..];
        if (rest.Length < 34 || rest[32] != ':')
            return false;

        if (!Guid.TryParseExact(rest[..32], "N", out orgId))
            return false;

        rawSecret = rest[33..];
        return rawSecret.Length > 0;
    }
}
