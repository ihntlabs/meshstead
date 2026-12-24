using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Marten;
using Meshstead.Channels;
using Meshstead.Tools;
using Microsoft.Extensions.Logging;

namespace Meshstead.Web.Channels.Bridges;

/// <summary>Diagnostic result from sending a signed <c>event: "ping"</c> probe to a bridge outbound URL.</summary>
public sealed record BridgePingResult(bool Ok, int? StatusCode, long LatencyMs, string? Error = null);

/// <summary>
/// Out-of-process <c>bridge-v1</c> messaging channel adapter. Signs outbound JSON events with
/// HMAC-SHA256 (<c>X-Meshstead-Signature</c>), emits <c>X-Meshstead-Bridge-Protocol: bridge-v1</c>,
/// enforces SSRF validation via <see cref="IBridgeHttpSender"/>, and degrades gracefully based on
/// the bridge's capability flags.
/// </summary>
public sealed class HttpBridgeChannelAdapter : IMessagingChannel
{
    private const int MaxOutboundFileBytes = 10 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly Func<CancellationToken, Task<ChannelBridgeConfig?>> _resolveConfig;
    private readonly Func<Guid, CancellationToken, Task<ChannelBridgeConfig?>>? _resolveOrgConfig;
    private readonly IBridgeHttpSender _sender;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;

    public string ChannelId { get; }
    public string DisplayName { get; }

    public HttpBridgeChannelAdapter(
        ChannelBridgeConfig config,
        IBridgeHttpSender sender,
        TimeProvider clock,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(config);
        ChannelId = config.ChannelId;
        DisplayName = string.IsNullOrWhiteSpace(config.DisplayName) ? config.Slug : config.DisplayName;
        _resolveConfig = _ => Task.FromResult<ChannelBridgeConfig?>(config);
        _resolveOrgConfig = null;
        _sender = sender;
        _clock = clock;
        _logger = logger;
    }

    internal HttpBridgeChannelAdapter(
        string channelId,
        string displayName,
        Func<CancellationToken, Task<ChannelBridgeConfig?>> resolveConfig,
        IBridgeHttpSender sender,
        TimeProvider clock,
        ILogger logger)
    {
        ChannelId = channelId;
        DisplayName = displayName;
        _resolveConfig = resolveConfig;
        _resolveOrgConfig = null;
        _sender = sender;
        _clock = clock;
        _logger = logger;
    }

    private HttpBridgeChannelAdapter(
        string channelId,
        string displayName,
        Func<Guid, CancellationToken, Task<ChannelBridgeConfig?>> resolveOrgConfig,
        IBridgeHttpSender sender,
        TimeProvider clock,
        ILogger logger)
    {
        ChannelId = channelId;
        DisplayName = displayName;
        _resolveConfig = _ => Task.FromResult<ChannelBridgeConfig?>(null);
        _resolveOrgConfig = resolveOrgConfig;
        _sender = sender;
        _clock = clock;
        _logger = logger;
    }

    internal static HttpBridgeChannelAdapter CreateOrgScoped(
        string channelId,
        string slug,
        Func<Guid, CancellationToken, Task<ChannelBridgeConfig?>> resolveOrgConfig,
        IBridgeHttpSender sender,
        TimeProvider clock,
        ILogger logger) =>
        new(channelId, $"Bridge ({slug})", resolveOrgConfig, sender, clock, logger);

    private async Task<(ChannelBridgeConfig? Config, string RawSecret)> ResolveConfigAndSecretAsync(string secret, CancellationToken ct)
    {
        if (_resolveOrgConfig is not null)
        {
            if (ChannelBridgeSecretEnvelope.TryUnpack(secret, out var orgId, out var rawSecret))
                return (await _resolveOrgConfig(orgId, ct), rawSecret);

            // Fail closed: never guess an org when an org-scoped adapter receives an unpacked secret.
            return (null, secret);
        }

        var unpacked = ChannelBridgeSecretEnvelope.TryUnpack(secret, out _, out var raw) ? raw : secret;
        return (await _resolveConfig(ct), unpacked);
    }

    public async Task<ChannelOutboundResult> SendAsync(string secret, ChannelOutboundMessage message, CancellationToken ct)
    {
        var (cfg, rawSecret) = await ResolveConfigAndSecretAsync(secret, ct);
        if (cfg is null || !cfg.Enabled)
            return new ChannelOutboundResult(ChannelSendOutcome.PermanentFailure, Reason: "Bridge is disabled or missing.");

        var body = message.Body;
        List<BridgeActionPayload>? actions = null;

        if (message.Actions is { Count: > 0 })
        {
            if (cfg.SupportsButtons)
            {
                actions = [.. message.Actions.Select(a => new BridgeActionPayload(a.Label, a.Data))];
            }
            else
            {
                body = AppendPlainTextActionFallback(body, message.Actions, message.OmitUrl ? null : message.Url);
            }
        }

        var payload = new BridgeSendEvent(
            Protocol: ChannelBridgeRules.ProtocolVersion,
            Event: "send",
            ChannelId: cfg.ChannelId,
            DeliveryId: message.DeliveryId,
            ExternalSpaceId: message.ExternalSpaceId,
            Title: message.Title,
            Body: body,
            Url: message.OmitUrl ? null : message.Url,
            Actions: actions,
            ReplyToExternalMessageId: message.ReplyToExternalMessageId,
            ExternalThreadId: cfg.SupportsThreads ? message.ExternalThreadId : null,
            OmitHeader: message.OmitHeader,
            OmitUrl: message.OmitUrl,
            Timestamp: _clock.GetUtcNow());

        return await SendEnvelopeAsync(cfg, rawSecret, payload, ct);
    }

    public async Task UpdateAsync(string secret, ChannelMessageUpdate update, CancellationToken ct)
    {
        var (cfg, rawSecret) = await ResolveConfigAndSecretAsync(secret, ct);
        if (cfg is null || !cfg.Enabled || !cfg.SupportsEdits)
            return;

        var payload = new BridgeUpdateEvent(
            Protocol: ChannelBridgeRules.ProtocolVersion,
            Event: "update",
            ChannelId: cfg.ChannelId,
            ExternalSpaceId: update.ExternalSpaceId,
            ExternalMessageId: update.ExternalMessageId,
            Text: update.Text,
            ClearActions: update.ClearActions,
            Timestamp: _clock.GetUtcNow());

        try
        {
            await SendEnvelopeAsync(cfg, rawSecret, payload, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Bridge update event failed for {ChannelId}.", cfg.ChannelId);
        }
    }

    public async Task AnswerInteractionAsync(string secret, string interactionId, string? text, CancellationToken ct)
    {
        var (cfg, rawSecret) = await ResolveConfigAndSecretAsync(secret, ct);
        if (cfg is null || !cfg.Enabled)
            return;

        var payload = new BridgeActionAckEvent(
            Protocol: ChannelBridgeRules.ProtocolVersion,
            Event: "action_ack",
            ChannelId: cfg.ChannelId,
            InteractionId: interactionId,
            Text: text,
            Timestamp: _clock.GetUtcNow());

        try
        {
            await SendEnvelopeAsync(cfg, rawSecret, payload, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Bridge action_ack event failed for {ChannelId}.", cfg.ChannelId);
        }
    }

    public async Task SendTypingAsync(string secret, string externalSpaceId, string? externalThreadId, CancellationToken ct)
    {
        var (cfg, rawSecret) = await ResolveConfigAndSecretAsync(secret, ct);
        if (cfg is null || !cfg.Enabled || !cfg.SupportsTyping)
            return;

        var payload = new BridgeTypingEvent(
            Protocol: ChannelBridgeRules.ProtocolVersion,
            Event: "typing",
            ChannelId: cfg.ChannelId,
            ExternalSpaceId: externalSpaceId,
            ExternalThreadId: cfg.SupportsThreads ? externalThreadId : null,
            Timestamp: _clock.GetUtcNow());

        try
        {
            await SendEnvelopeAsync(cfg, rawSecret, payload, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Bridge typing event failed for {ChannelId}.", cfg.ChannelId);
        }
    }

    public Task SendDraftAsync(string secret, string externalSpaceId, int draftId, string text, string? externalThreadId, CancellationToken ct) =>
        Task.CompletedTask;

    public Task<string?> CreateTopicAsync(string secret, string externalSpaceId, string title, CancellationToken ct) =>
        Task.FromResult<string?>(null);

    public Task SetCommandsAsync(string secret, IReadOnlyList<ChannelCommand> commands, CancellationToken ct) =>
        Task.CompletedTask;

    public async Task<ChannelOutboundResult> SendFileAsync(
        string secret,
        string externalSpaceId,
        ChannelOutboundFile file,
        string? replyToExternalMessageId,
        string? externalThreadId,
        CancellationToken ct)
    {
        var (cfg, rawSecret) = await ResolveConfigAndSecretAsync(secret, ct);
        if (cfg is null || !cfg.Enabled)
            return new ChannelOutboundResult(ChannelSendOutcome.PermanentFailure, Reason: "Bridge is disabled or missing.");

        if (!cfg.SupportsFiles)
            return new ChannelOutboundResult(ChannelSendOutcome.PermanentFailure, Reason: "File sending is not supported by this bridge.");

        byte[] contentBytes;
        try
        {
            contentBytes = await ReadBoundedBytesAsync(file.Content, MaxOutboundFileBytes, ct);
        }
        catch (InvalidOperationException ex)
        {
            return new ChannelOutboundResult(ChannelSendOutcome.PermanentFailure, Reason: ex.Message);
        }

        var payload = new BridgeSendFileEvent(
            Protocol: ChannelBridgeRules.ProtocolVersion,
            Event: "send",
            ChannelId: cfg.ChannelId,
            ExternalSpaceId: externalSpaceId,
            ReplyToExternalMessageId: replyToExternalMessageId,
            ExternalThreadId: cfg.SupportsThreads ? externalThreadId : null,
            File: new BridgeFilePayload(
                file.FileName,
                file.ContentType,
                file.Caption,
                Convert.ToBase64String(contentBytes)),
            Timestamp: _clock.GetUtcNow());

        return await SendEnvelopeAsync(cfg, rawSecret, payload, ct);
    }

    /// <summary>Sends a signed <c>event: "ping"</c> payload to the bridge outbound URL and reports diagnostic latency.</summary>
    public async Task<BridgePingResult> PingAsync(string secret, CancellationToken ct)
    {
        var (cfg, rawSecret) = await ResolveConfigAndSecretAsync(secret, ct);
        if (cfg is null)
            return new BridgePingResult(false, null, 0, "Bridge configuration not found.");

        var urlError = ChannelBridgeRules.ValidateOutboundUrl(cfg.OutboundUrl);
        if (urlError is not null || !Uri.TryCreate(cfg.OutboundUrl, UriKind.Absolute, out var uri))
            return new BridgePingResult(false, null, 0, urlError ?? "Invalid outbound URL.");

        var payload = new BridgePingEvent(
            Protocol: ChannelBridgeRules.ProtocolVersion,
            Event: "ping",
            ChannelId: cfg.ChannelId,
            Timestamp: _clock.GetUtcNow());

        var rawBody = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        var signature = ChannelBridgeSignature.Sign(rawSecret, rawBody, _clock.GetUtcNow());

        try
        {
            var resp = await _sender.PostJsonAsync(uri, cfg.AllowPrivateNetwork, rawBody, signature, ct);
            var latencyMs = (long)Math.Round(resp.Latency.TotalMilliseconds);
            if (resp.StatusCode is >= 200 and < 300)
                return new BridgePingResult(true, resp.StatusCode, latencyMs);
            if (resp.StatusCode is >= 300 and < 400)
                return new BridgePingResult(false, resp.StatusCode, latencyMs, "Bridge endpoint returned a redirect (3xx), which is not allowed.");
            return new BridgePingResult(false, resp.StatusCode, latencyMs, $"Bridge returned HTTP {resp.StatusCode}.");
        }
        catch (FetchRefusedException ex)
        {
            return new BridgePingResult(false, null, 0, ex.Message);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new BridgePingResult(false, null, 0, "Timed out waiting for bridge response.");
        }
        catch (HttpRequestException ex)
        {
            return new BridgePingResult(false, null, 0, $"Could not reach bridge endpoint: {ex.Message}");
        }
    }

    private async Task<ChannelOutboundResult> SendEnvelopeAsync<TPayload>(
        ChannelBridgeConfig cfg,
        string secret,
        TPayload payload,
        CancellationToken ct)
    {
        var urlError = ChannelBridgeRules.ValidateOutboundUrl(cfg.OutboundUrl);
        if (urlError is not null || !Uri.TryCreate(cfg.OutboundUrl, UriKind.Absolute, out var uri))
            return new ChannelOutboundResult(ChannelSendOutcome.PermanentFailure, Reason: urlError ?? "Invalid outbound URL.");

        var rawBody = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        var signature = ChannelBridgeSignature.Sign(secret, rawBody, _clock.GetUtcNow());

        try
        {
            var resp = await _sender.PostJsonAsync(uri, cfg.AllowPrivateNetwork, rawBody, signature, ct);
            if (resp.StatusCode is >= 200 and < 300)
            {
                var (outcome, externalMessageId, reason) = ParseSuccessResponse(resp.Body);
                return new ChannelOutboundResult(outcome, externalMessageId, resp.StatusCode, reason);
            }

            if (resp.StatusCode is >= 300 and < 400)
                return new ChannelOutboundResult(ChannelSendOutcome.PermanentFailure, null, resp.StatusCode, "Bridge endpoint returned a redirect (3xx), which is not allowed.");

            if (resp.StatusCode is 408 or 429 || resp.StatusCode >= 500)
                return new ChannelOutboundResult(ChannelSendOutcome.TransientFailure, null, resp.StatusCode, $"Bridge returned HTTP {resp.StatusCode}.");

            return new ChannelOutboundResult(ChannelSendOutcome.PermanentFailure, null, resp.StatusCode, $"Bridge returned HTTP {resp.StatusCode}.");
        }
        catch (FetchRefusedException ex)
        {
            return new ChannelOutboundResult(ChannelSendOutcome.PermanentFailure, null, null, ex.Message);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ChannelOutboundResult(ChannelSendOutcome.TransientFailure, null, null, "Timed out waiting for bridge response.");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogDebug(ex, "Bridge HTTP request failed for {ChannelId}.", cfg.ChannelId);
            return new ChannelOutboundResult(ChannelSendOutcome.TransientFailure, null, null, "Could not reach bridge endpoint.");
        }
    }

    private static (ChannelSendOutcome Outcome, string? ExternalMessageId, string? Reason) ParseSuccessResponse(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return (ChannelSendOutcome.Sent, null, null);

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return (ChannelSendOutcome.Sent, null, null);

            if (doc.RootElement.TryGetProperty("outcome", out var outcomeEl)
                && outcomeEl.ValueKind == JsonValueKind.String
                && string.Equals(outcomeEl.GetString(), "unreachable", StringComparison.OrdinalIgnoreCase))
            {
                var reason = doc.RootElement.TryGetProperty("reason", out var reasonEl) && reasonEl.ValueKind == JsonValueKind.String
                    ? reasonEl.GetString()
                    : "Bridge reported recipient unreachable.";
                return (ChannelSendOutcome.Unreachable, null, reason);
            }

            string? externalId = null;
            if (doc.RootElement.TryGetProperty("externalMessageId", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                externalId = idEl.GetString();
            else if (doc.RootElement.TryGetProperty("messageId", out var midEl) && midEl.ValueKind == JsonValueKind.String)
                externalId = midEl.GetString();

            return (ChannelSendOutcome.Sent, string.IsNullOrWhiteSpace(externalId) ? null : externalId, null);
        }
        catch (JsonException)
        {
            return (ChannelSendOutcome.Sent, null, null);
        }
    }

    private static string AppendPlainTextActionFallback(
        string body,
        IReadOnlyList<ChannelActionButton> actions,
        string? url)
    {
        var sb = new StringBuilder(body);
        sb.Append("\n\nActions:");
        foreach (var action in actions)
            sb.Append("\n- ").Append(action.Label);

        if (!string.IsNullOrWhiteSpace(url))
            sb.Append("\nRespond in Meshstead: ").Append(url);
        else
            sb.Append("\nOpen Meshstead to respond.");

        return sb.ToString();
    }

    private static async Task<byte[]> ReadBoundedBytesAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        var total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read == 0)
                break;
            total += read;
            if (total > maxBytes)
                throw new InvalidOperationException($"File exceeds the {maxBytes / (1024 * 1024)} MiB bridge upload limit.");
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    internal static HttpBridgeChannelAdapter CreateLazy(
        string channelId,
        string slug,
        IDocumentStore store,
        IBridgeHttpSender sender,
        TimeProvider clock,
        ILogger logger) =>
        new(
            channelId,
            $"Bridge ({slug})",
            async ct =>
            {
                await using var q = store.QuerySession();
                return await q.Query<ChannelBridgeConfig>()
                    .FirstOrDefaultAsync(b => b.Slug == slug && b.Enabled, ct);
            },
            sender,
            clock,
            logger);

    private sealed record BridgeActionPayload(string Label, string Data);

    private sealed record BridgeFilePayload(string FileName, string ContentType, string? Caption, string ContentBase64);

    private sealed record BridgeSendEvent(
        string Protocol,
        string Event,
        string ChannelId,
        Guid DeliveryId,
        string ExternalSpaceId,
        string Title,
        string Body,
        string? Url,
        IReadOnlyList<BridgeActionPayload>? Actions,
        string? ReplyToExternalMessageId,
        string? ExternalThreadId,
        bool OmitHeader,
        bool OmitUrl,
        DateTimeOffset Timestamp);

    private sealed record BridgeSendFileEvent(
        string Protocol,
        string Event,
        string ChannelId,
        string ExternalSpaceId,
        string? ReplyToExternalMessageId,
        string? ExternalThreadId,
        BridgeFilePayload File,
        DateTimeOffset Timestamp);

    private sealed record BridgeUpdateEvent(
        string Protocol,
        string Event,
        string ChannelId,
        string ExternalSpaceId,
        string ExternalMessageId,
        string Text,
        bool ClearActions,
        DateTimeOffset Timestamp);

    private sealed record BridgeActionAckEvent(
        string Protocol,
        string Event,
        string ChannelId,
        string InteractionId,
        string? Text,
        DateTimeOffset Timestamp);

    private sealed record BridgeTypingEvent(
        string Protocol,
        string Event,
        string ChannelId,
        string ExternalSpaceId,
        string? ExternalThreadId,
        DateTimeOffset Timestamp);

    private sealed record BridgePingEvent(
        string Protocol,
        string Event,
        string ChannelId,
        DateTimeOffset Timestamp);
}
