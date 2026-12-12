using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meshstead.Channels.Discord;

/// <summary>
/// Calls the Discord REST API v10 over <see cref="HttpClient"/>. Never includes the bot token or interaction token in errors.
/// </summary>
public sealed class DiscordBotApiClient(Func<HttpClient> clientFactory) : IDiscordBotApi
{
    private const string BaseUrl = "https://discord.com/api/v10";
    private const string UserAgentHeader = "DiscordBot (https://meshstead.local, 1.0)";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public async Task<(bool Ok, DiscordBotInfo? Bot, string? Error)> GetMeAsync(string token, CancellationToken ct)
    {
        try
        {
            using var client = CreateClient(TimeSpan.FromSeconds(15));
            using var req = CreateBotRequest(HttpMethod.Get, "/users/@me", token);
            using var response = await client.SendAsync(req, ct);

            if (response.IsSuccessStatusCode)
            {
                var user = await TryReadJson<DiscordUser>(response, ct);
                if (user is not null && !string.IsNullOrWhiteSpace(user.Id))
                {
                    var handle = user.Username?.Trim() ?? "";
                    var display = !string.IsNullOrWhiteSpace(user.GlobalName)
                        ? user.GlobalName.Trim()
                        : (!string.IsNullOrEmpty(handle) ? handle : "Discord Bot");
                    return (true, new DiscordBotInfo(user.Id, handle, display), null);
                }
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return (false, null, "Discord rejected this bot token.");

            var err = await TryReadErrorMessageAsync(response, ct);
            return (false, null, SafeDescription(err, (int)response.StatusCode));
        }
        catch (HttpRequestException)
        {
            return (false, null, "Could not reach Discord API.");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, null, "Timed out contacting Discord API.");
        }
    }

    public async Task<string> GetGatewayUrlAsync(string token, CancellationToken ct)
    {
        try
        {
            using var client = CreateClient(TimeSpan.FromSeconds(15));
            using var req = CreateBotRequest(HttpMethod.Get, "/gateway/bot", token);
            using var response = await client.SendAsync(req, ct);

            if (response.IsSuccessStatusCode)
            {
                var body = await TryReadJson<DiscordGatewayBotResponse>(response, ct);
                if (!string.IsNullOrWhiteSpace(body?.Url))
                    return body.Url.TrimEnd('/');
            }

            var status = (int)response.StatusCode;
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new InvalidOperationException($"Discord rejected bot token ({status}).");

            var err = await TryReadErrorMessageAsync(response, ct);
            throw new ChannelTransientException(DiscordChannel.Id, status, SafeDescription(err, status));
        }
        catch (HttpRequestException ex)
        {
            throw new ChannelTransientException(DiscordChannel.Id, null, ex.GetType().Name);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ChannelTransientException(DiscordChannel.Id, null, "Timeout");
        }
    }

    public async Task<ChannelOutboundResult> SendMessageAsync(
        string token,
        string channelId,
        string content,
        IReadOnlyList<ChannelActionButton>? buttons,
        string? replyToMessageId,
        CancellationToken ct)
    {
        try
        {
            using var client = CreateClient(TimeSpan.FromSeconds(15));
            var components = BuildButtonComponents(buttons);
            var messageRef = ulong.TryParse(replyToMessageId, out _)
                ? new MessageReferencePayload(replyToMessageId!, false)
                : null;

            var payload = new SendMessagePayload(
                content,
                new AllowedMentionsPayload([]),
                messageRef,
                components);

            using var req = CreateBotRequest(HttpMethod.Post, $"/channels/{Uri.EscapeDataString(channelId)}/messages", token, payload);
            using var response = await client.SendAsync(req, ct);

            if (response.IsSuccessStatusCode)
            {
                var sent = await TryReadJson<DiscordMessage>(response, ct);
                return new ChannelOutboundResult(ChannelSendOutcome.Sent, sent?.Id, (int)response.StatusCode);
            }

            var err = await TryReadErrorMessageAsync(response, ct);
            return MapFailure((int)response.StatusCode, err);
        }
        catch (HttpRequestException ex)
        {
            return new ChannelOutboundResult(ChannelSendOutcome.TransientFailure, null, null, ex.GetType().Name);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ChannelOutboundResult(ChannelSendOutcome.TransientFailure, null, null, "Timeout");
        }
    }

    public async Task EditMessageAsync(
        string token,
        string channelId,
        string messageId,
        string content,
        bool clearButtons,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(channelId) || string.IsNullOrWhiteSpace(messageId))
            return;

        try
        {
            using var client = CreateClient(TimeSpan.FromSeconds(15));
            var payload = new EditMessagePayload(
                content,
                clearButtons ? Array.Empty<object>() : null);
            using var req = CreateBotRequest(
                HttpMethod.Patch,
                $"/channels/{Uri.EscapeDataString(channelId)}/messages/{Uri.EscapeDataString(messageId)}",
                token,
                payload);
            using var response = await client.SendAsync(req, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Best-effort message edit.
        }
    }

    public async Task RespondToInteractionAsync(
        string interactionId,
        string interactionToken,
        int callbackType,
        string? content,
        bool ephemeral,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(interactionId) || string.IsNullOrWhiteSpace(interactionToken))
            return;

        try
        {
            using var client = CreateClient(TimeSpan.FromSeconds(10));
            InteractionCallbackData? data = !string.IsNullOrEmpty(content) || (ephemeral && callbackType == 5)
                ? new InteractionCallbackData(content, ephemeral ? 64 : null)
                : null;
            var payload = new InteractionCallbackPayload(callbackType, data);

            using var req = new HttpRequestMessage(
                HttpMethod.Post,
                $"{BaseUrl}/interactions/{Uri.EscapeDataString(interactionId)}/{Uri.EscapeDataString(interactionToken)}/callback");
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgentHeader);
            req.Content = JsonContent.Create(payload, options: JsonOptions);
            using var response = await client.SendAsync(req, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Best-effort interaction ack.
        }
    }

    public async Task DeleteOriginalInteractionResponseAsync(string applicationId, string interactionToken, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(applicationId) || string.IsNullOrWhiteSpace(interactionToken))
            return;

        try
        {
            using var client = CreateClient(TimeSpan.FromSeconds(10));
            using var req = new HttpRequestMessage(
                HttpMethod.Delete,
                $"{BaseUrl}/webhooks/{Uri.EscapeDataString(applicationId)}/{Uri.EscapeDataString(interactionToken)}/messages/@original");
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgentHeader);
            using var response = await client.SendAsync(req, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Best-effort cleanup of deferred interaction placeholder.
        }
    }

    public async Task SendTypingAsync(string token, string channelId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(channelId))
            return;

        try
        {
            using var client = CreateClient(TimeSpan.FromSeconds(5));
            using var req = CreateBotRequest(HttpMethod.Post, $"/channels/{Uri.EscapeDataString(channelId)}/typing", token);
            using var response = await client.SendAsync(req, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Best-effort typing indicator.
        }
    }

    public async Task RegisterGlobalCommandsAsync(string token, string applicationId, IReadOnlyList<ChannelCommand> commands, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(applicationId))
            return;

        try
        {
            using var client = CreateClient(TimeSpan.FromSeconds(15));
            var payload = commands.Select(BuildCommandDefinition).ToArray();
            using var req = CreateBotRequest(
                HttpMethod.Put,
                $"/applications/{Uri.EscapeDataString(applicationId)}/commands",
                token,
                payload);
            using var response = await client.SendAsync(req, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Best-effort slash command registration.
        }
    }

    private HttpClient CreateClient(TimeSpan timeout)
    {
        var client = clientFactory();
        client.Timeout = timeout;
        return client;
    }

    private static HttpRequestMessage CreateBotRequest(HttpMethod method, string path, string token, object? body = null)
    {
        var req = new HttpRequestMessage(method, $"{BaseUrl}{path}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bot", token);
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgentHeader);
        if (body is not null)
            req.Content = JsonContent.Create(body, options: JsonOptions);
        return req;
    }

    private static object[]? BuildButtonComponents(IReadOnlyList<ChannelActionButton>? buttons)
    {
        if (buttons is not { Count: > 0 })
            return null;

        // Discord allows up to 5 Action Rows, each with up to 5 buttons.
        return buttons
            .Take(25)
            .Chunk(5)
            .Select(row => (object)new
            {
                type = 1,
                components = row.Select(b => new
                {
                    type = 2,
                    style = ResolveButtonStyle(b.Data),
                    label = ClipLabel(b.Label),
                    custom_id = b.Data,
                }).ToArray(),
            })
            .ToArray();
    }

    private static int ResolveButtonStyle(string data)
    {
        if (data.StartsWith("ap:g:", StringComparison.Ordinal)) return 3; // Success (green)
        if (data.StartsWith("ap:d:", StringComparison.Ordinal)) return 4; // Danger (red)
        if (data == "cmd:yolo:cancel") return 2; // Secondary (gray)
        return 1; // Primary (blurple)
    }

    private static string ClipLabel(string label)
    {
        var trimmed = string.IsNullOrWhiteSpace(label) ? "Action" : label.Trim();
        return trimmed.Length <= 80 ? trimmed : trimmed[..80];
    }

    private static object BuildCommandDefinition(ChannelCommand cmd)
    {
        var name = cmd.Name.Trim().ToLowerInvariant();
        var description = cmd.Description.Length <= 100 ? cmd.Description : cmd.Description[..100];

        object[]? options = name switch
        {
            "link" => [new { type = 3, name = "code", description = "12-character link code from Account & Channels -> Channels", required = true }],
            "use" => [new { type = 3, name = "agent", description = "Agent name or id", required = true }],
            "yolo" => [new { type = 3, name = "mode", description = "Optional: off", required = false }],
            _ => null,
        };

        return options is not null
            ? new { name, description, type = 1, options }
            : new { name, description, type = 1 };
    }

    private static ChannelOutboundResult MapFailure(int statusCode, string? message)
    {
        if (statusCode is (int)HttpStatusCode.Forbidden or (int)HttpStatusCode.NotFound)
            return new ChannelOutboundResult(ChannelSendOutcome.Unreachable, null, statusCode, SafeDescription(message, statusCode));

        if (statusCode == (int)HttpStatusCode.TooManyRequests || statusCode >= 500)
            return new ChannelOutboundResult(ChannelSendOutcome.TransientFailure, null, statusCode, SafeDescription(message, statusCode));

        return new ChannelOutboundResult(ChannelSendOutcome.PermanentFailure, null, statusCode, SafeDescription(message, statusCode));
    }

    private static string SafeDescription(string? message, int statusCode) =>
        string.IsNullOrWhiteSpace(message) ? $"HTTP {statusCode}" : message.Trim();

    private static async Task<T?> TryReadJson<T>(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, ct);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return default;
        }
    }

    private static async Task<string?> TryReadErrorMessageAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var err = await TryReadJson<DiscordErrorEnvelope>(response, ct);
        return err?.Message;
    }

    private sealed record DiscordErrorEnvelope([property: JsonPropertyName("message")] string? Message);

    private sealed record AllowedMentionsPayload([property: JsonPropertyName("parse")] string[] Parse);

    private sealed record MessageReferencePayload(
        [property: JsonPropertyName("message_id")] string MessageId,
        [property: JsonPropertyName("fail_if_not_exists")] bool FailIfNotExists);

    private sealed record SendMessagePayload(
        [property: JsonPropertyName("content")] string Content,
        [property: JsonPropertyName("allowed_mentions")] AllowedMentionsPayload AllowedMentions,
        [property: JsonPropertyName("message_reference")] MessageReferencePayload? MessageReference,
        [property: JsonPropertyName("components")] object[]? Components);

    private sealed record EditMessagePayload(
        [property: JsonPropertyName("content")] string Content,
        [property: JsonPropertyName("components")] object[]? Components);

    private sealed record InteractionCallbackData(
        [property: JsonPropertyName("content")] string? Content,
        [property: JsonPropertyName("flags")] int? Flags);

    private sealed record InteractionCallbackPayload(
        [property: JsonPropertyName("type")] int Type,
        [property: JsonPropertyName("data")] InteractionCallbackData? Data);

    public async Task<Stream?> DownloadAttachmentAsync(string url, long maxBytes, CancellationToken ct)
    {
        if (maxBytes <= 0
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !uri.IsDefaultPort
            || !string.IsNullOrEmpty(uri.UserInfo)
            || (!uri.Host.Equals("cdn.discordapp.com", StringComparison.OrdinalIgnoreCase)
                && !uri.Host.Equals("media.discordapp.net", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        try
        {
            using var client = CreateClient(TimeSpan.FromSeconds(30));
            using var resp = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
                return null;

            if (resp.Content.Headers.ContentLength is { } len && len > maxBytes)
                return null;

            await using var netStream = await resp.Content.ReadAsStreamAsync(ct);
            var ms = new MemoryStream();
            var buffer = new byte[16 * 1024];
            long total = 0;
            int read;
            while ((read = await netStream.ReadAsync(buffer, ct)) > 0)
            {
                total += read;
                if (total > maxBytes)
                {
                    await ms.DisposeAsync();
                    return null;
                }
                ms.Write(buffer, 0, read);
            }

            ms.Position = 0;
            return ms;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    public async Task<ChannelOutboundResult> SendFileAsync(
        string token,
        string channelId,
        ChannelOutboundFile file,
        string? replyToMessageId,
        CancellationToken ct)
    {
        try
        {
            var safeFileName = SanitizeFileName(file.FileName, "file");
            var caption = string.IsNullOrWhiteSpace(file.Caption) ? "" : file.Caption.Trim();
            if (caption.Length > 2000)
                caption = caption[..2000];

            var messageRef = ulong.TryParse(replyToMessageId, out _)
                ? new MessageReferencePayload(replyToMessageId!, false)
                : null;

            var payloadJson = JsonSerializer.Serialize(
                new SendFilePayload(
                    caption,
                    new AllowedMentionsPayload([]),
                    messageRef,
                    [new DiscordUploadAttachmentMeta(0, safeFileName)]),
                JsonOptions);

            if (file.Content.CanSeek)
                file.Content.Position = 0;

            using var client = CreateClient(TimeSpan.FromSeconds(60));
            using var form = new MultipartFormDataContent();
            var jsonContent = new StringContent(payloadJson, System.Text.Encoding.UTF8, "application/json");
            form.Add(jsonContent, "payload_json");

            var fileContent = new StreamContent(file.Content);
            fileContent.Headers.ContentType = MediaTypeHeaderValue.TryParse(NormalizeMime(file.ContentType), out var mediaType)
                ? mediaType
                : new MediaTypeHeaderValue("application/octet-stream");
            form.Add(fileContent, "files[0]", safeFileName);

            using var req = new HttpRequestMessage(
                HttpMethod.Post,
                $"{BaseUrl}/channels/{Uri.EscapeDataString(channelId)}/messages");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bot", token);
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgentHeader);
            req.Content = form;

            using var response = await client.SendAsync(req, ct);
            if (response.IsSuccessStatusCode)
            {
                var sent = await TryReadJson<DiscordMessage>(response, ct);
                return new ChannelOutboundResult(ChannelSendOutcome.Sent, sent?.Id, (int)response.StatusCode);
            }

            var err = await TryReadErrorMessageAsync(response, ct);
            return MapFailure((int)response.StatusCode, err);
        }
        catch (HttpRequestException ex)
        {
            return new ChannelOutboundResult(ChannelSendOutcome.TransientFailure, null, null, ex.GetType().Name);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ChannelOutboundResult(ChannelSendOutcome.TransientFailure, null, null, "Timeout");
        }
    }

    private static string NormalizeMime(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
            return "application/octet-stream";
        var semi = contentType.IndexOf(';');
        var bare = (semi >= 0 ? contentType[..semi] : contentType).Trim().ToLowerInvariant();
        return bare.Length > 0 ? bare : "application/octet-stream";
    }

    private static string SanitizeFileName(string? fileName, string fallback)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return fallback;
        var cleaned = new string(fileName.Trim().Where(c => c is not ('"' or '\\' or '/' or '\r' or '\n') && !char.IsControl(c)).ToArray());
        return cleaned.Length > 0 ? cleaned : fallback;
    }

    private sealed record DiscordUploadAttachmentMeta(
        [property: JsonPropertyName("id")] int Id,
        [property: JsonPropertyName("filename")] string Filename);

    private sealed record SendFilePayload(
        [property: JsonPropertyName("content")] string Content,
        [property: JsonPropertyName("allowed_mentions")] AllowedMentionsPayload AllowedMentions,
        [property: JsonPropertyName("message_reference")] MessageReferencePayload? MessageReference,
        [property: JsonPropertyName("attachments")] DiscordUploadAttachmentMeta[] Attachments);
}
