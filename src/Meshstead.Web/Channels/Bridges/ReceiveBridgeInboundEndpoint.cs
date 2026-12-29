using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Meshstead.Channels;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Wolverine.Http;

namespace Meshstead.Web.Channels.Bridges;

/// <summary>
/// Anonymous HMAC-signed ingress for out-of-process <c>bridge-v1</c> channel bridges
/// (<c>POST /api/channels/bridges/{slug}/inbound</c>). Enforces a 256 KiB body cap,
/// constant-time HMAC-SHA256 verification with ±300s replay guard, and uniform <c>401</c>
/// responses on unknown/disabled/unsigned requests. Never logs headers, bodies, or secrets.
/// </summary>
public static class ReceiveBridgeInboundEndpoint
{
    [AllowAnonymous]
    [EnableRateLimiting(PasswordRateLimit.WebhookPolicy)]
    [RequestSizeLimit(ChannelBridgeRules.MaxBodyBytes)]
    [WolverinePost("/api/channels/bridges/{slug}/inbound")]
    public static async Task<IResult> PostAsync(
        string slug,
        HttpContext http,
        ChannelSecretStore secretStore,
        ChannelDirectory channels,
        IChannelInboundSink inboundSink,
        TimeProvider clock,
        CancellationToken ct)
    {
        var maxBodyFeature = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (maxBodyFeature is { IsReadOnly: false })
            maxBodyFeature.MaxRequestBodySize = ChannelBridgeRules.MaxBodyBytes;

        var (tooLarge, rawBody) = await ReadBoundedBodyAsync(http.Request.Body, ChannelBridgeRules.MaxBodyBytes, ct);
        if (tooLarge)
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

        var normalizedSlug = ChannelBridgeRules.NormalizeSlug(slug);
        if (!ChannelBridgeRules.IsValidSlug(normalizedSlug))
        {
            ChannelBridgeSignature.DummyVerify(rawBody);
            return Results.Unauthorized();
        }

        var candidates = await secretStore.ListActiveBridgesBySlugAsync(normalizedSlug, ct);
        if (candidates.Count == 0)
        {
            ChannelBridgeSignature.DummyVerify(rawBody);
            return Results.Unauthorized();
        }

        var sigHeader = http.Request.Headers[ChannelBridgeRules.SignatureHeader].FirstOrDefault();
        var now = clock.GetUtcNow();

        ChannelBridgeConfig? matched = null;
        long verifiedTimestamp = 0;
        foreach (var candidate in candidates)
        {
            if (ChannelBridgeSignature.TryVerify(sigHeader, rawBody, candidate.Secret, now, out verifiedTimestamp, out _))
            {
                matched = candidate.Config;
                break;
            }
        }

        if (matched is null)
            return Results.Unauthorized();

        if (!BridgeInboundGuard.TryAcquireRateLimit(matched.Id, now))
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);

        channels.UpsertBridge(matched);

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(rawBody);
        }
        catch (JsonException)
        {
            return TypedResults.Problem(Refusals.BadRequest("Invalid JSON payload."));
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return TypedResults.Problem(Refusals.BadRequest("Payload must be a JSON object."));

            var kind = GetString(root, "event") ?? GetString(root, "type");
            if (string.IsNullOrWhiteSpace(kind))
                return TypedResults.Problem(Refusals.BadRequest("Payload must specify 'event' or 'type' ('message', 'action', or 'ping')."));

            switch (kind.Trim().ToLowerInvariant())
            {
                case "ping":
                    return TypedResults.Ok(new BridgeInboundResponse(true, "ping", matched.ChannelId));

                case "message":
                {
                    var externalUserId = GetString(root, "externalUserId");
                    var externalMessageId = GetString(root, "externalMessageId");
                    var text = GetString(root, "text") ?? "";
                    var attachments = ParseAttachments(root);

                    if (string.IsNullOrWhiteSpace(externalUserId))
                        return TypedResults.Problem(Refusals.BadRequest("Message payload requires 'externalUserId'."));
                    if (string.IsNullOrWhiteSpace(externalMessageId))
                        return TypedResults.Problem(Refusals.BadRequest("Message payload requires 'externalMessageId'."));
                    if (string.IsNullOrWhiteSpace(text) && (attachments is null || attachments.Count == 0))
                        return TypedResults.Problem(Refusals.BadRequest("Message payload requires 'text' or at least one attachment."));

                    var externalSpaceId = GetString(root, "externalSpaceId");
                    if (string.IsNullOrWhiteSpace(externalSpaceId))
                        externalSpaceId = externalUserId;

                    var isDm = GetBool(root, "isDirectMessage") ?? true;
                    var receivedAt = GetDateTimeOffset(root, "receivedAt") ?? now;

                    var msg = new ChannelInboundMessage(
                        matched.ChannelId,
                        externalUserId.Trim(),
                        GetString(root, "externalUserDisplay"),
                        externalSpaceId.Trim(),
                        isDm,
                        externalMessageId.Trim(),
                        GetString(root, "replyToExternalMessageId"),
                        text,
                        receivedAt,
                        TargetAgentId: null,
                        ExternalThreadId: GetString(root, "externalThreadId"),
                        Attachments: attachments);

                    if (!BridgeInboundGuard.TryRecordReplay(matched.Id, verifiedTimestamp, rawBody, now))
                        return TypedResults.Ok(new BridgeInboundResponse(true, "message", matched.ChannelId));

                    await inboundSink.HandleMessageAsync(msg, ct);
                    return TypedResults.Ok(new BridgeInboundResponse(true, "message", matched.ChannelId));
                }

                case "action":
                {
                    var interactionId = GetString(root, "interactionId");
                    var externalUserId = GetString(root, "externalUserId");
                    var actionData = GetString(root, "actionData");

                    if (string.IsNullOrWhiteSpace(interactionId))
                        return TypedResults.Problem(Refusals.BadRequest("Action payload requires 'interactionId'."));
                    if (string.IsNullOrWhiteSpace(externalUserId))
                        return TypedResults.Problem(Refusals.BadRequest("Action payload requires 'externalUserId'."));
                    if (string.IsNullOrWhiteSpace(actionData))
                        return TypedResults.Problem(Refusals.BadRequest("Action payload requires 'actionData'."));

                    var externalSpaceId = GetString(root, "externalSpaceId");
                    if (string.IsNullOrWhiteSpace(externalSpaceId))
                        externalSpaceId = externalUserId;

                    var receivedAt = GetDateTimeOffset(root, "receivedAt") ?? now;

                    var action = new ChannelInboundAction(
                        matched.ChannelId,
                        interactionId.Trim(),
                        externalUserId.Trim(),
                        externalSpaceId.Trim(),
                        GetString(root, "externalMessageId"),
                        actionData,
                        receivedAt,
                        TargetAgentId: null,
                        ExternalThreadId: GetString(root, "externalThreadId"));

                    if (!BridgeInboundGuard.TryRecordReplay(matched.Id, verifiedTimestamp, rawBody, now))
                        return TypedResults.Ok(new BridgeInboundResponse(true, "action", matched.ChannelId));

                    await inboundSink.HandleActionAsync(action, ct);
                    return TypedResults.Ok(new BridgeInboundResponse(true, "action", matched.ChannelId));
                }

                default:
                    return TypedResults.Problem(Refusals.BadRequest("Unsupported bridge event type. Expected 'message', 'action', or 'ping'."));
            }
        }
    }

    private static List<ChannelInboundAttachment>? ParseAttachments(JsonElement root)
    {
        if (!TryGetPropertyIgnoreCase(root, "attachments", out var el) || el.ValueKind != JsonValueKind.Array)
            return null;

        var list = new List<ChannelInboundAttachment>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;
            var kind = GetString(item, "kind");
            var fileIdOrUrl = GetString(item, "fileIdOrUrl");
            var fileName = GetString(item, "fileName");
            if (string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(fileIdOrUrl) || string.IsNullOrWhiteSpace(fileName))
                continue;
            long? sizeBytes = TryGetPropertyIgnoreCase(item, "sizeBytes", out var szEl) && szEl.ValueKind == JsonValueKind.Number && szEl.TryGetInt64(out var sz)
                ? sz
                : null;
            list.Add(new ChannelInboundAttachment(kind, fileIdOrUrl, fileName, GetString(item, "contentType"), sizeBytes));
        }
        return list.Count > 0 ? list : null;
    }

    private static string? GetString(JsonElement obj, string name) =>
        TryGetPropertyIgnoreCase(obj, name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static bool? GetBool(JsonElement obj, string name) =>
        TryGetPropertyIgnoreCase(obj, name, out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? el.GetBoolean()
            : null;

    private static DateTimeOffset? GetDateTimeOffset(JsonElement obj, string name) =>
        TryGetPropertyIgnoreCase(obj, name, out var el)
        && el.ValueKind == JsonValueKind.String
        && DateTimeOffset.TryParse(el.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var dto)
            ? dto
            : null;

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value))
            return true;
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static async Task<(bool TooLarge, byte[] Bytes)> ReadBoundedBodyAsync(Stream body, int maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        var total = 0;
        while (true)
        {
            var read = await body.ReadAsync(buffer, ct);
            if (read == 0)
                break;
            total += read;
            if (total > maxBytes)
                return (true, []);
            ms.Write(buffer, 0, read);
        }
        return (false, ms.ToArray());
    }
}

internal static class BridgeInboundGuard
{
    private const int MaxRequestsPerMinutePerBridge = 60;
    private static readonly TimeSpan ReplayTtl = TimeSpan.FromSeconds(ChannelBridgeRules.MaxSkewSeconds * 2);

    private static readonly ConcurrentDictionary<Guid, RateBucket> RateBuckets = new();
    private static readonly ConcurrentDictionary<string, DateTimeOffset> SeenReplays = new(StringComparer.Ordinal);

    private sealed class RateBucket
    {
        public readonly Lock Gate = new();
        public long WindowMinute;
        public int Count;
    }

    public static bool TryAcquireRateLimit(Guid bridgeId, DateTimeOffset now)
    {
        var minute = now.ToUnixTimeSeconds() / 60;
        var bucket = RateBuckets.GetOrAdd(bridgeId, _ => new RateBucket());
        lock (bucket.Gate)
        {
            if (bucket.WindowMinute != minute)
            {
                bucket.WindowMinute = minute;
                bucket.Count = 0;
            }

            if (bucket.Count >= MaxRequestsPerMinutePerBridge)
                return false;

            bucket.Count++;
            return true;
        }
    }

    public static bool TryRecordReplay(Guid bridgeId, long verifiedTimestamp, ReadOnlySpan<byte> rawBody, DateTimeOffset now)
    {
        if (SeenReplays.Count > 1024)
        {
            foreach (var kv in SeenReplays)
            {
                if (kv.Value <= now)
                    SeenReplays.TryRemove(kv.Key, out _);
            }
        }

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(Encoding.UTF8.GetBytes(verifiedTimestamp.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        sha.AppendData(":"u8);
        sha.AppendData(rawBody);
        var digest = Convert.ToHexStringLower(sha.GetHashAndReset());
        var key = $"{bridgeId:N}:{digest}";

        while (true)
        {
            if (SeenReplays.TryGetValue(key, out var expiresAt))
            {
                if (expiresAt > now)
                    return false;

                if (SeenReplays.TryUpdate(key, now + ReplayTtl, expiresAt))
                    return true;
            }
            else if (SeenReplays.TryAdd(key, now + ReplayTtl))
            {
                return true;
            }
        }
    }
}
