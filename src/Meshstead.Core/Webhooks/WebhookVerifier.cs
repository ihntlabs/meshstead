using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Meshstead.Mcp;
using Meshstead.Secrets;

namespace Meshstead.Webhooks;

/// <summary>
/// Constant-time HMAC and timestamp verification for inbound webhooks over raw HTTP request bytes.
/// Raw body bytes are always verified BEFORE JSON parsing or provider-specific event handling (including GitHub <c>ping</c>).
/// </summary>
public static class WebhookVerifier
{
    public sealed record VerifyResult(
        bool Verified,
        string? EventType,
        string? DedupKey,
        bool IsPing,
        string? FailureCode,
        TimeSpan ReceiptTtl);

    private static readonly byte[] DummyKey = "meshstead-dummy-webhook-key-v1"u8.ToArray();
    private static readonly byte[] DummySig = new byte[32];

    public static VerifyResult Verify(
        WebhookProviderKind provider,
        IReadOnlyDictionary<string, string?> headers,
        ReadOnlySpan<byte> rawBody,
        IReadOnlyList<string> candidateSecrets,
        int maxSkewSeconds,
        DateTimeOffset now)
    {
        if (candidateSecrets.Count == 0)
        {
            DummyVerify(rawBody);
            return Fail("no-secret");
        }

        return provider switch
        {
            WebhookProviderKind.GitHub => VerifyGitHub(headers, rawBody, candidateSecrets),
            WebhookProviderKind.Linear => VerifyLinear(headers, rawBody, candidateSecrets, maxSkewSeconds, now),
            _ => VerifyGeneric(headers, rawBody, candidateSecrets, maxSkewSeconds, now),
        };
    }

    /// <summary>Performs a constant-time dummy HMAC so unknown/disabled slugs match real verification timing.</summary>
    public static void DummyVerify(ReadOnlySpan<byte> rawBody)
    {
        Span<byte> mac = stackalloc byte[32];
        HMACSHA256.HashData(DummyKey, rawBody, mac);
        _ = CryptographicOperations.FixedTimeEquals(mac, DummySig);
    }

    private static VerifyResult VerifyGeneric(
        IReadOnlyDictionary<string, string?> headers,
        ReadOnlySpan<byte> rawBody,
        IReadOnlyList<string> secrets,
        int maxSkewSeconds,
        DateTimeOffset now)
    {
        var hasMeshstead = HasHeader(headers, "X-Meshstead-Timestamp") || HasHeader(headers, "X-Meshstead-Signature");
        var hasStandard = HasHeader(headers, "webhook-id") || HasHeader(headers, "webhook-timestamp") || HasHeader(headers, "webhook-signature");

        if (hasMeshstead && hasStandard)
        {
            DummyVerify(rawBody);
            return Fail("ambiguous-scheme");
        }

        if (hasStandard)
            return VerifyStandardWebhooks(headers, rawBody, secrets, maxSkewSeconds, now);

        return VerifyMeshsteadGeneric(headers, rawBody, secrets, maxSkewSeconds, now);
    }

    private static VerifyResult VerifyMeshsteadGeneric(
        IReadOnlyDictionary<string, string?> headers,
        ReadOnlySpan<byte> rawBody,
        IReadOnlyList<string> secrets,
        int maxSkewSeconds,
        DateTimeOffset now)
    {
        var tsRaw = GetHeader(headers, "X-Meshstead-Timestamp");
        var sigRaw = GetHeader(headers, "X-Meshstead-Signature");
        if (string.IsNullOrWhiteSpace(tsRaw) || string.IsNullOrWhiteSpace(sigRaw)
            || !long.TryParse(tsRaw.Trim(), out var tsSec)
            || !TryFromUnixSeconds(tsSec, out var ts)
            || !IsWithinSkew(ts, now, maxSkewSeconds))
        {
            DummyVerify(rawBody);
            return Fail("invalid-timestamp");
        }

        if (!TryParseSha256HexPrefix(sigRaw, "sha256=", out var expectedBytes))
        {
            DummyVerify(rawBody);
            return Fail("malformed-signature");
        }

        var prefix = Encoding.ASCII.GetBytes($"{tsRaw.Trim()}.");
        var signedPayload = new byte[prefix.Length + rawBody.Length];
        prefix.CopyTo(signedPayload, 0);
        rawBody.CopyTo(signedPayload.AsSpan(prefix.Length));

        var matched = false;
        Span<byte> computed = stackalloc byte[32];
        foreach (var secret in secrets)
        {
            var key = Encoding.UTF8.GetBytes(secret);
            HMACSHA256.HashData(key, signedPayload, computed);
            if (CryptographicOperations.FixedTimeEquals(computed, expectedBytes))
                matched = true;
        }

        if (!matched) return Fail("bad-signature");

        var ev = NormalizeEvent(GetHeader(headers, "X-Meshstead-Event"), "webhook");
        var dedup = ComputeSha256Hex(signedPayload);
        return new VerifyResult(true, ev, dedup, IsPing: false, FailureCode: null, TimeSpan.FromHours(24));
    }

    private static VerifyResult VerifyStandardWebhooks(
        IReadOnlyDictionary<string, string?> headers,
        ReadOnlySpan<byte> rawBody,
        IReadOnlyList<string> secrets,
        int maxSkewSeconds,
        DateTimeOffset now)
    {
        var id = GetHeader(headers, "webhook-id")?.Trim();
        var tsRaw = GetHeader(headers, "webhook-timestamp")?.Trim();
        var sigHeader = GetHeader(headers, "webhook-signature");
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(tsRaw) || string.IsNullOrWhiteSpace(sigHeader)
            || !long.TryParse(tsRaw, out var tsSec)
            || !TryFromUnixSeconds(tsSec, out var ts)
            || !IsWithinSkew(ts, now, maxSkewSeconds))
        {
            DummyVerify(rawBody);
            return Fail("invalid-timestamp");
        }

        var tokens = sigHeader.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var candidateSigs = new List<byte[]>();
        foreach (var token in tokens)
        {
            if (!token.StartsWith("v1,", StringComparison.Ordinal)) continue;
            try
            {
                var decoded = Convert.FromBase64String(token[3..]);
                if (decoded.Length == 32) candidateSigs.Add(decoded);
            }
            catch (FormatException)
            {
                // Skip malformed token
            }
        }

        if (candidateSigs.Count == 0)
        {
            DummyVerify(rawBody);
            return Fail("malformed-signature");
        }

        var prefix = Encoding.UTF8.GetBytes($"{id}.{tsRaw}.");
        var signedPayload = new byte[prefix.Length + rawBody.Length];
        prefix.CopyTo(signedPayload, 0);
        rawBody.CopyTo(signedPayload.AsSpan(prefix.Length));

        var matched = false;
        Span<byte> computed = stackalloc byte[32];
        foreach (var secret in secrets)
        {
            var key = DecodeStandardWebhookKey(secret);
            HMACSHA256.HashData(key, signedPayload, computed);
            foreach (var sig in candidateSigs)
            {
                if (CryptographicOperations.FixedTimeEquals(computed, sig))
                    matched = true;
            }
        }

        if (!matched) return Fail("bad-signature");

        var ev = NormalizeEvent(GetHeader(headers, "webhook-event") ?? GetHeader(headers, "X-Webhook-Event"), "webhook");
        // webhook-id is part of the signed payload, so retries with a new timestamp deduplicate on id.
        var dedup = ComputeSha256Hex(Encoding.UTF8.GetBytes($"stdwh:{id}"));
        return new VerifyResult(true, ev, dedup, IsPing: false, FailureCode: null, TimeSpan.FromHours(24));
    }

    private static VerifyResult VerifyGitHub(
        IReadOnlyDictionary<string, string?> headers,
        ReadOnlySpan<byte> rawBody,
        IReadOnlyList<string> secrets)
    {
        var sigRaw = GetHeader(headers, "X-Hub-Signature-256");
        if (!TryParseSha256HexPrefix(sigRaw, "sha256=", out var expectedBytes))
        {
            DummyVerify(rawBody);
            return Fail("malformed-signature");
        }

        var matched = false;
        Span<byte> computed = stackalloc byte[32];
        foreach (var secret in secrets)
        {
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), rawBody, computed);
            if (CryptographicOperations.FixedTimeEquals(computed, expectedBytes))
                matched = true;
        }

        if (!matched) return Fail("bad-signature");

        // Only read event/ping AFTER cryptographic verification succeeds.
        var ev = NormalizeEvent(GetHeader(headers, "X-GitHub-Event"), "github");
        var isPing = string.Equals(ev, "ping", StringComparison.OrdinalIgnoreCase);
        // Key dedup on raw body SHA-256 so unsigned X-GitHub-Delivery cannot forge/bypass dedup.
        var dedup = ComputeSha256Hex(rawBody);
        return new VerifyResult(true, ev, dedup, isPing, FailureCode: null, TimeSpan.FromDays(90));
    }

    private static VerifyResult VerifyLinear(
        IReadOnlyDictionary<string, string?> headers,
        ReadOnlySpan<byte> rawBody,
        IReadOnlyList<string> secrets,
        int maxSkewSeconds,
        DateTimeOffset now)
    {
        var sigRaw = GetHeader(headers, "Linear-Signature");
        if (!TryParseSha256HexPrefix(sigRaw, "", out var expectedBytes))
        {
            DummyVerify(rawBody);
            return Fail("malformed-signature");
        }

        var matched = false;
        Span<byte> computed = stackalloc byte[32];
        foreach (var secret in secrets)
        {
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), rawBody, computed);
            if (CryptographicOperations.FixedTimeEquals(computed, expectedBytes))
                matched = true;
        }

        if (!matched) return Fail("bad-signature");

        // Only parse JSON AFTER HMAC passes.
        string ev = "linear";
        try
        {
            using var doc = JsonDocument.Parse(rawBody.ToArray());
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("webhookTimestamp", out var tsProp)
                || tsProp.ValueKind != JsonValueKind.Number
                || !tsProp.TryGetInt64(out var tsMs))
            {
                return Fail("missing-timestamp");
            }

            if (!TryFromUnixMilliseconds(tsMs, out var ts) || !IsWithinSkew(ts, now, maxSkewSeconds))
                return Fail("invalid-timestamp");

            var type = root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()?.Trim() : null;
            var action = root.TryGetProperty("action", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString()?.Trim() : null;
            if (!string.IsNullOrEmpty(type) && !string.IsNullOrEmpty(action))
                ev = $"{type}.{action}".ToLowerInvariant();
            else if (!string.IsNullOrEmpty(type))
                ev = type.ToLowerInvariant();
        }
        catch (JsonException)
        {
            return Fail("invalid-json");
        }

        var dedup = ComputeSha256Hex(rawBody);
        return new VerifyResult(true, ev, dedup, IsPing: false, FailureCode: null, TimeSpan.FromHours(24));
    }

    private static readonly JsonSerializerOptions RelaxedIndentedJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string FormatPayload(
        string webhookName,
        WebhookProviderKind provider,
        string eventType,
        string? deliveryId,
        ReadOnlySpan<byte> rawBody,
        HeldSecrets? held = null,
        int maxChars = 14_000)
    {
        var sb = new StringBuilder();
        sb.Append("Inbound webhook: ").AppendLine(McpTextSanitizer.Sanitize(webhookName));
        sb.Append("Provider: ").AppendLine(provider.ToString());
        sb.Append("Event: ").AppendLine(McpTextSanitizer.Sanitize(eventType));
        if (!string.IsNullOrWhiteSpace(deliveryId))
            sb.Append("Delivery: ").AppendLine(McpTextSanitizer.Sanitize(deliveryId));
        sb.AppendLine();

        var bodyText = Encoding.UTF8.GetString(rawBody);
        try
        {
            using var doc = JsonDocument.Parse(bodyText);
            bodyText = JsonSerializer.Serialize(doc.RootElement, RelaxedIndentedJson);
        }
        catch (Exception)
        {
            // Keep raw UTF-8 text when non-JSON or unpaired surrogates fail re-serialization
        }

        var cleanBody = McpTextSanitizer.Sanitize(bodyText);
        var full = sb.Append(cleanBody).ToString();
        if (held is not null)
            full = AnswerText.Clean(full, held, out _, out _);

        if (full.Length <= maxChars) return full;
        const string suffix = "\n...[truncated]";
        return string.Concat(full.AsSpan(0, Math.Max(0, maxChars - suffix.Length)), suffix);
    }

    private static byte[] DecodeStandardWebhookKey(string secret)
    {
        if (secret.StartsWith("whsec_", StringComparison.Ordinal))
        {
            try { return Convert.FromBase64String(secret["whsec_".Length..]); }
            catch (FormatException) { /* fallback to UTF-8 */ }
        }
        return Encoding.UTF8.GetBytes(secret);
    }

    private static bool TryParseSha256HexPrefix(string? headerValue, string prefix, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(headerValue)) return false;
        var v = headerValue.Trim();
        if (prefix.Length > 0)
        {
            if (!v.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            v = v[prefix.Length..].Trim();
        }
        if (v.Length != 64) return false;
        try
        {
            bytes = Convert.FromHexString(v);
            return bytes.Length == 32;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static string ComputeSha256Hex(ReadOnlySpan<byte> data)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(data, hash);
        return Convert.ToHexStringLower(hash);
    }

    private static bool TryFromUnixSeconds(long seconds, out DateTimeOffset value)
    {
        if (seconds < -62135596800L || seconds > 253402300799L)
        {
            value = default;
            return false;
        }
        value = DateTimeOffset.FromUnixTimeSeconds(seconds);
        return true;
    }

    private static bool TryFromUnixMilliseconds(long ms, out DateTimeOffset value)
    {
        if (ms < -62135596800000L || ms > 253402300799999L)
        {
            value = default;
            return false;
        }
        value = DateTimeOffset.FromUnixTimeMilliseconds(ms);
        return true;
    }

    private static bool IsWithinSkew(DateTimeOffset ts, DateTimeOffset now, int maxSkewSeconds) =>
        Math.Abs((now - ts).TotalSeconds) <= maxSkewSeconds;

    private static string NormalizeEvent(string? raw, string fallback) =>
        string.IsNullOrWhiteSpace(raw) ? fallback : raw.Trim().ToLowerInvariant();

    private static bool HasHeader(IReadOnlyDictionary<string, string?> headers, string name) =>
        GetHeader(headers, name) is not null;

    private static string? GetHeader(IReadOnlyDictionary<string, string?> headers, string name)
    {
        if (headers.TryGetValue(name, out var direct)) return direct;
        foreach (var kv in headers)
        {
            if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase))
                return kv.Value;
        }
        return null;
    }

    private static VerifyResult Fail(string code) =>
        new(false, EventType: null, DedupKey: null, IsPing: false, FailureCode: code, TimeSpan.Zero);
}
