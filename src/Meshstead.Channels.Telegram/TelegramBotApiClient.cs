using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Meshstead.Channels.Telegram;

/// <summary>
/// Calls the Telegram Bot API over <see cref="HttpClient"/>. Never includes the bot token or request URI in errors.
/// </summary>
public sealed partial class TelegramBotApiClient(Func<HttpClient> clientFactory) : ITelegramBotApi
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public async Task<(bool Ok, TelegramBotInfo? Bot, string? Error)> GetMeAsync(string token, CancellationToken ct)
    {
        try
        {
            using var client = CreateClient(TimeSpan.FromSeconds(15));
            using var response = await client.GetAsync(MethodUri(token, "getMe"), ct);
            var envelope = await TryReadEnvelope<TelegramUser>(response, ct);

            if (response.IsSuccessStatusCode && envelope is { Ok: true, Result: { } user })
            {
                var display = string.Join(' ', new[] { user.FirstName?.Trim(), user.LastName?.Trim() }.Where(s => !string.IsNullOrEmpty(s)));
                var info = new TelegramBotInfo(
                    user.Id.ToString(CultureInfo.InvariantCulture),
                    user.Username?.Trim() ?? "",
                    string.IsNullOrEmpty(display) ? (user.Username?.Trim() ?? "Telegram Bot") : display,
                    user.HasTopicsEnabled);
                return (true, info, null);
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.NotFound)
                return (false, null, "Telegram rejected this bot token.");

            return (false, null, SafeDescription(envelope?.Description, (int)response.StatusCode));
        }
        catch (HttpRequestException)
        {
            return (false, null, "Could not reach Telegram Bot API.");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, null, "Timed out contacting Telegram Bot API.");
        }
    }

    public async Task DeleteWebhookAsync(string token, CancellationToken ct)
    {
        try
        {
            using var client = CreateClient(TimeSpan.FromSeconds(15));
            using var response = await client.PostAsJsonAsync(
                MethodUri(token, "deleteWebhook"),
                new { drop_pending_updates = false },
                JsonOptions,
                ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Best-effort before starting long-polling; polling retries handle connectivity.
        }
    }

    public async Task<IReadOnlyList<TelegramUpdate>> GetUpdatesAsync(string token, long offset, int timeoutSeconds, CancellationToken ct)
    {
        using var client = CreateClient(TimeSpan.FromSeconds(Math.Max(10, timeoutSeconds + 15)));
        var payload = new
        {
            offset,
            timeout = timeoutSeconds,
            allowed_updates = new[] { "message", "callback_query" },
        };

        try
        {
            using var response = await client.PostAsJsonAsync(MethodUri(token, "getUpdates"), payload, JsonOptions, ct);
            var envelope = await TryReadEnvelope<TelegramUpdate[]>(response, ct);
            if (response.IsSuccessStatusCode && envelope is { Ok: true, Result: { } updates })
                return updates;

            var status = (int)response.StatusCode;
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new InvalidOperationException($"Telegram rejected bot token ({status}).");
            throw new ChannelTransientException(TelegramChannel.Id, status, SafeDescription(envelope?.Description, status));
        }
        catch (HttpRequestException ex)
        {
            throw new ChannelTransientException(TelegramChannel.Id, null, ex.GetType().Name);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ChannelTransientException(TelegramChannel.Id, null, "Timeout");
        }
    }

    public async Task<ChannelOutboundResult> SendMessageAsync(
        string token,
        string chatId,
        string htmlText,
        IReadOnlyList<ChannelActionButton>? buttons,
        string? replyToMessageId,
        string? messageThreadId,
        CancellationToken ct)
    {
        try
        {
            using var client = CreateClient(TimeSpan.FromSeconds(15));
            object? replyMarkup = buttons is { Count: > 0 }
                ? new
                {
                    inline_keyboard = buttons
                        .Chunk(2)
                        .Select(row => row.Select(b => new { text = b.Label, callback_data = b.Data }).ToArray())
                        .ToArray(),
                }
                : null;

            long? replyId = TryParseLong(replyToMessageId);
            long? threadId = TryParseLong(messageThreadId);

            var body = new SendMessagePayload(chatId, threadId, htmlText, "HTML", true, replyId, replyMarkup);
            using var response = await client.PostAsJsonAsync(MethodUri(token, "sendMessage"), body, JsonOptions, ct);
            var envelope = await TryReadEnvelope<TelegramSentMessage>(response, ct);

            if (response.IsSuccessStatusCode && envelope is { Ok: true, Result: { } sent })
            {
                return new ChannelOutboundResult(
                    ChannelSendOutcome.Sent,
                    sent.MessageId.ToString(CultureInfo.InvariantCulture),
                    (int)response.StatusCode);
            }

            if (response.StatusCode == HttpStatusCode.BadRequest
                && envelope?.Description?.Contains("can't parse entities", StringComparison.OrdinalIgnoreCase) == true)
            {
                var plainBody = new SendMessagePayload(chatId, threadId, StripTags(htmlText), null, true, replyId, replyMarkup);
                using var retry = await client.PostAsJsonAsync(MethodUri(token, "sendMessage"), plainBody, JsonOptions, ct);
                var retryEnv = await TryReadEnvelope<TelegramSentMessage>(retry, ct);
                if (retry.IsSuccessStatusCode && retryEnv is { Ok: true, Result: { } retried })
                {
                    return new ChannelOutboundResult(
                        ChannelSendOutcome.Sent,
                        retried.MessageId.ToString(CultureInfo.InvariantCulture),
                        (int)retry.StatusCode);
                }
                return MapFailure((int)retry.StatusCode, retryEnv?.Description);
            }

            return MapFailure((int)response.StatusCode, envelope?.Description);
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

    public async Task EditMessageTextAsync(string token, string chatId, string messageId, string htmlText, bool clearButtons, CancellationToken ct)
    {
        if (!long.TryParse(messageId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var msgId))
            return;

        try
        {
            using var client = CreateClient(TimeSpan.FromSeconds(15));
            var body = new EditMessageTextPayload(
                chatId,
                msgId,
                htmlText,
                "HTML",
                clearButtons ? new { inline_keyboard = Array.Empty<object[]>() } : null);
            using var response = await client.PostAsJsonAsync(MethodUri(token, "editMessageText"), body, JsonOptions, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Best-effort UI update.
        }
    }

    public async Task AnswerCallbackQueryAsync(string token, string callbackQueryId, string? text, CancellationToken ct)
    {
        try
        {
            using var client = CreateClient(TimeSpan.FromSeconds(10));
            var body = new { callback_query_id = callbackQueryId, text };
            using var response = await client.PostAsJsonAsync(MethodUri(token, "answerCallbackQuery"), body, JsonOptions, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Best-effort callback ack.
        }
    }

    public async Task SendChatActionAsync(string token, string chatId, string action, string? messageThreadId, CancellationToken ct)
    {
        try
        {
            using var client = CreateClient(TimeSpan.FromSeconds(5));
            var body = new SendChatActionPayload(chatId, TryParseLong(messageThreadId), action);
            using var response = await client.PostAsJsonAsync(MethodUri(token, "sendChatAction"), body, JsonOptions, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Best-effort typing indicator.
        }
    }

    public async Task SendMessageDraftAsync(string token, string chatId, int draftId, string text, string? messageThreadId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text) || draftId == 0)
            return;

        try
        {
            using var client = CreateClient(TimeSpan.FromSeconds(5));
            var clipped = text.Length <= TelegramFormatter.MaxChunkChars ? text : text[..TelegramFormatter.MaxChunkChars];
            var body = new SendMessageDraftPayload(chatId, TryParseLong(messageThreadId), draftId, clipped);
            using var response = await client.PostAsJsonAsync(MethodUri(token, "sendMessageDraft"), body, JsonOptions, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Best-effort live streaming draft.
        }
    }

    public async Task<string?> CreateForumTopicAsync(string token, string chatId, string name, CancellationToken ct)
    {
        var trimmed = string.IsNullOrWhiteSpace(name) ? "Conversation" : name.Trim();
        if (trimmed.Length > 128) trimmed = trimmed[..128];

        try
        {
            using var client = CreateClient(TimeSpan.FromSeconds(15));
            var body = new { chat_id = chatId, name = trimmed };
            using var response = await client.PostAsJsonAsync(MethodUri(token, "createForumTopic"), body, JsonOptions, ct);
            var envelope = await TryReadEnvelope<TelegramForumTopic>(response, ct);
            if (response.IsSuccessStatusCode && envelope is { Ok: true, Result: { MessageThreadId: > 0 } topic })
                return topic.MessageThreadId.ToString(CultureInfo.InvariantCulture);
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return null;
        }
    }

    public async Task SetMyCommandsAsync(string token, IReadOnlyList<ChannelCommand> commands, CancellationToken ct)
    {
        try
        {
            using var client = CreateClient(TimeSpan.FromSeconds(10));
            var body = new
            {
                commands = commands.Select(c => new { command = c.Name, description = c.Description }).ToArray(),
            };
            using var response = await client.PostAsJsonAsync(MethodUri(token, "setMyCommands"), body, JsonOptions, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Best-effort bot command menu registration.
        }
    }

    private HttpClient CreateClient(TimeSpan timeout)
    {
        var client = clientFactory();
        client.Timeout = timeout;
        return client;
    }

    private static Uri MethodUri(string token, string method) =>
        new($"https://api.telegram.org/bot{token}/{method}", UriKind.Absolute);

    private static long? TryParseLong(string? value) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;

    private static string StripTags(string html) =>
        WebUtility.HtmlDecode(HtmlTagRegex().Replace(html, ""));

    private static ChannelOutboundResult MapFailure(int statusCode, string? description)
    {
        if (statusCode == (int)HttpStatusCode.Forbidden)
            return new ChannelOutboundResult(ChannelSendOutcome.Unreachable, null, statusCode, SafeDescription(description, statusCode));

        if (statusCode == (int)HttpStatusCode.TooManyRequests || statusCode >= 500)
            return new ChannelOutboundResult(ChannelSendOutcome.TransientFailure, null, statusCode, SafeDescription(description, statusCode));

        return new ChannelOutboundResult(ChannelSendOutcome.PermanentFailure, null, statusCode, SafeDescription(description, statusCode));
    }

    private static string SafeDescription(string? description, int statusCode) =>
        string.IsNullOrWhiteSpace(description) ? $"HTTP {statusCode}" : description.Trim();

    private static async Task<TelegramApiResponse<T>?> TryReadEnvelope<T>(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<TelegramApiResponse<T>>(JsonOptions, ct);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"<[^>]+>", RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTagRegex();

    private sealed record TelegramApiResponse<T>(
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("result")] T? Result,
        [property: JsonPropertyName("description")] string? Description,
        [property: JsonPropertyName("error_code")] int? ErrorCode);

    private sealed record TelegramSentMessage([property: JsonPropertyName("message_id")] long MessageId);

    private sealed record TelegramForumTopic([property: JsonPropertyName("message_thread_id")] long MessageThreadId);

    private sealed record TelegramFileInfo([property: JsonPropertyName("file_path")] string? FilePath);

    public async Task<Stream?> DownloadFileAsync(string token, string fileId, long maxBytes, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(fileId) || maxBytes <= 0)
            return null;

        try
        {
            using var client = CreateClient(TimeSpan.FromSeconds(30));
            using var infoResp = await client.GetAsync(MethodUri(token, $"getFile?file_id={Uri.EscapeDataString(fileId)}"), ct);
            if (!infoResp.IsSuccessStatusCode)
                return null;

            var envelope = await TryReadEnvelope<TelegramFileInfo>(infoResp, ct);
            var filePath = envelope?.Result?.FilePath;
            if (envelope is not { Ok: true }
                || string.IsNullOrWhiteSpace(filePath)
                || filePath.Contains("..", StringComparison.Ordinal)
                || filePath.IndexOfAny(['\\', '?', '#']) >= 0
                || filePath.Any(char.IsControl))
            {
                return null;
            }

            var normalizedPath = filePath.TrimStart('/');
            var downloadUri = $"https://api.telegram.org/file/bot{token}/{normalizedPath}";
            if (!Uri.TryCreate(downloadUri, UriKind.Absolute, out var parsedUri)
                || parsedUri.Scheme != Uri.UriSchemeHttps
                || !parsedUri.Host.Equals("api.telegram.org", StringComparison.OrdinalIgnoreCase)
                || !parsedUri.AbsolutePath.StartsWith($"/file/bot{token}/", StringComparison.Ordinal))
            {
                return null;
            }

            using var fileResp = await client.GetAsync(parsedUri, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!fileResp.IsSuccessStatusCode)
                return null;

            if (fileResp.Content.Headers.ContentLength is { } len && len > maxBytes)
                return null;

            await using var netStream = await fileResp.Content.ReadAsStreamAsync(ct);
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
        string chatId,
        ChannelOutboundFile file,
        string? replyToMessageId,
        string? messageThreadId,
        CancellationToken ct)
    {
        try
        {
            var normalizedMime = NormalizeMime(file.ContentType);
            var isPhoto = normalizedMime is "image/png" or "image/jpeg" or "image/gif" or "image/webp";
            var method = isPhoto ? "sendPhoto" : "sendDocument";
            var fieldName = isPhoto ? "photo" : "document";
            var safeFileName = SanitizeFileName(file.FileName, isPhoto ? "image.png" : "file");

            if (file.Content.CanSeek)
                file.Content.Position = 0;

            using var client = CreateClient(TimeSpan.FromSeconds(60));
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(chatId), "chat_id");

            if (TryParseLong(messageThreadId) is { } tid)
                form.Add(new StringContent(tid.ToString(CultureInfo.InvariantCulture)), "message_thread_id");

            if (TryParseLong(replyToMessageId) is { } rid)
                form.Add(new StringContent(rid.ToString(CultureInfo.InvariantCulture)), "reply_to_message_id");

            if (!string.IsNullOrWhiteSpace(file.Caption))
            {
                var caption = file.Caption.Trim();
                if (caption.Length > 1024)
                    caption = caption[..1024];
                form.Add(new StringContent(caption), "caption");
            }

            var streamContent = new StreamContent(file.Content);
            streamContent.Headers.ContentType = MediaTypeHeaderValue.TryParse(normalizedMime, out var mediaType)
                ? mediaType
                : new MediaTypeHeaderValue("application/octet-stream");
            form.Add(streamContent, fieldName, safeFileName);

            using var response = await client.PostAsync(MethodUri(token, method), form, ct);
            var envelope = await TryReadEnvelope<TelegramSentMessage>(response, ct);
            if (response.IsSuccessStatusCode && envelope is { Ok: true, Result: { } sent })
            {
                return new ChannelOutboundResult(
                    ChannelSendOutcome.Sent,
                    sent.MessageId.ToString(CultureInfo.InvariantCulture),
                    (int)response.StatusCode);
            }

            return MapFailure((int)response.StatusCode, envelope?.Description);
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

    private sealed record SendMessagePayload(
        [property: JsonPropertyName("chat_id")] string ChatId,
        [property: JsonPropertyName("message_thread_id")] long? MessageThreadId,
        [property: JsonPropertyName("text")] string Text,
        [property: JsonPropertyName("parse_mode")] string? ParseMode,
        [property: JsonPropertyName("disable_web_page_preview")] bool DisableWebPagePreview,
        [property: JsonPropertyName("reply_to_message_id")] long? ReplyToMessageId,
        [property: JsonPropertyName("reply_markup")] object? ReplyMarkup);

    private sealed record EditMessageTextPayload(
        [property: JsonPropertyName("chat_id")] string ChatId,
        [property: JsonPropertyName("message_id")] long MessageId,
        [property: JsonPropertyName("text")] string Text,
        [property: JsonPropertyName("parse_mode")] string ParseMode,
        [property: JsonPropertyName("reply_markup")] object? ReplyMarkup);

    private sealed record SendChatActionPayload(
        [property: JsonPropertyName("chat_id")] string ChatId,
        [property: JsonPropertyName("message_thread_id")] long? MessageThreadId,
        [property: JsonPropertyName("action")] string Action);

    private sealed record SendMessageDraftPayload(
        [property: JsonPropertyName("chat_id")] string ChatId,
        [property: JsonPropertyName("message_thread_id")] long? MessageThreadId,
        [property: JsonPropertyName("draft_id")] int DraftId,
        [property: JsonPropertyName("text")] string Text);
}
