using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meshstead.Channels.Slack;

/// <summary>
/// Calls the Slack Web API over <see cref="HttpClient"/>. Never includes bot or app tokens in errors.
/// </summary>
public sealed class SlackApiClient(Func<HttpClient> clientFactory) : ISlackApi
{
    private const string BaseUrl = "https://slack.com/api";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public async Task<(bool Ok, SlackBotInfo? Bot, string? Error)> AuthTestAsync(string botToken, CancellationToken ct)
    {
        try
        {
            using var client = CreateClient(TimeSpan.FromSeconds(15));
            using var req = CreateBearerRequest(HttpMethod.Post, $"{BaseUrl}/auth.test", botToken);
            req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            using var response = await client.SendAsync(req, ct);

            if (response.IsSuccessStatusCode)
            {
                var body = await TryReadJson<SlackAuthTestResponse>(response, ct);
                if (body is { Ok: true } && !string.IsNullOrWhiteSpace(body.UserId))
                {
                    var handle = body.User?.Trim() ?? "";
                    var display = !string.IsNullOrEmpty(handle) ? handle : "Slack Bot";
                    return (true, new SlackBotInfo(body.UserId, handle, display, body.TeamId, body.Team), null);
                }

                if (body is { Ok: false })
                    return (false, null, MapAuthError(body.Error));
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return (false, null, "Slack rejected this bot token.");

            return (false, null, $"Slack API returned HTTP {(int)response.StatusCode}.");
        }
        catch (HttpRequestException)
        {
            return (false, null, "Could not reach Slack API.");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, null, "Timed out contacting Slack API.");
        }
    }

    public async Task<string> OpenSocketConnectionAsync(string appToken, CancellationToken ct)
    {
        try
        {
            using var client = CreateClient(TimeSpan.FromSeconds(15));
            using var req = CreateBearerRequest(HttpMethod.Post, $"{BaseUrl}/apps.connections.open", appToken);
            req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            using var response = await client.SendAsync(req, ct);

            if (response.IsSuccessStatusCode)
            {
                var body = await TryReadJson<SlackConnectionsOpenResponse>(response, ct);
                if (body is { Ok: true } && !string.IsNullOrWhiteSpace(body.Url))
                    return body.Url.Trim();

                if (body is { Ok: false })
                {
                    if (IsFatalAuthError(body.Error))
                        throw new InvalidOperationException($"Slack rejected app-level token ({body.Error}).");

                    throw new ChannelTransientException(SlackChannel.Id, (int)response.StatusCode, body.Error ?? "Slack error");
                }
            }

            var status = (int)response.StatusCode;
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new InvalidOperationException($"Slack rejected app-level token ({status}).");

            throw new ChannelTransientException(SlackChannel.Id, status, $"HTTP {status}");
        }
        catch (HttpRequestException ex)
        {
            throw new ChannelTransientException(SlackChannel.Id, null, ex.GetType().Name);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ChannelTransientException(SlackChannel.Id, null, "Timeout");
        }
    }

    public async Task<ChannelOutboundResult> PostMessageAsync(
        string botToken,
        string channelId,
        string text,
        object[]? blocks,
        string? threadTs,
        CancellationToken ct)
    {
        try
        {
            using var client = CreateClient(TimeSpan.FromSeconds(15));
            var payload = new PostMessagePayload(
                channelId,
                text,
                blocks,
                string.IsNullOrWhiteSpace(threadTs) ? null : threadTs,
                UnfurlLinks: false,
                UnfurlMedia: false);

            using var req = CreateBearerRequest(HttpMethod.Post, $"{BaseUrl}/chat.postMessage", botToken, payload);
            using var response = await client.SendAsync(req, ct);

            if (response.IsSuccessStatusCode)
            {
                var body = await TryReadJson<SlackPostMessageResponse>(response, ct);
                if (body is { Ok: true })
                    return new ChannelOutboundResult(ChannelSendOutcome.Sent, body.Ts, (int)response.StatusCode);

                return MapSlackApiError(body?.Error, (int)response.StatusCode);
            }

            return MapHttpFailure((int)response.StatusCode, null);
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

    public async Task UpdateMessageAsync(
        string botToken,
        string channelId,
        string ts,
        string text,
        object[]? blocks,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(channelId) || string.IsNullOrWhiteSpace(ts))
            return;

        try
        {
            using var client = CreateClient(TimeSpan.FromSeconds(15));
            var payload = new UpdateMessagePayload(channelId, ts, text, blocks);
            using var req = CreateBearerRequest(HttpMethod.Post, $"{BaseUrl}/chat.update", botToken, payload);
            using var response = await client.SendAsync(req, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Best-effort message edit.
        }
    }

    public async Task PostResponseUrlAsync(string responseUrl, string text, bool ephemeral, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text) || !IsAllowedResponseUrl(responseUrl, out var uri))
            return;

        try
        {
            using var client = CreateClient(TimeSpan.FromSeconds(10));
            var payload = new ResponseUrlPayload(
                text,
                ResponseType: ephemeral ? "ephemeral" : "in_channel",
                ReplaceOriginal: false);
            using var req = new HttpRequestMessage(HttpMethod.Post, uri);
            req.Content = JsonContent.Create(payload, options: JsonOptions);
            using var response = await client.SendAsync(req, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Best-effort response_url ack.
        }
    }

    public async Task<string?> GetUserDisplayNameAsync(string botToken, string userId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return null;

        try
        {
            using var client = CreateClient(TimeSpan.FromSeconds(10));
            using var req = CreateBearerRequest(
                HttpMethod.Get,
                $"{BaseUrl}/users.info?user={Uri.EscapeDataString(userId)}",
                botToken);
            using var response = await client.SendAsync(req, ct);
            if (!response.IsSuccessStatusCode)
                return null;

            var body = await TryReadJson<SlackUserInfoResponse>(response, ct);
            if (body is not { Ok: true, User: not null })
                return null;

            var user = body.User;
            if (!string.IsNullOrWhiteSpace(user.Profile?.DisplayName))
                return user.Profile.DisplayName.Trim();
            if (!string.IsNullOrWhiteSpace(user.RealName))
                return user.RealName.Trim();
            if (!string.IsNullOrWhiteSpace(user.Name))
                return user.Name.Trim();
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return null;
        }
    }

    public async Task<Stream?> DownloadAttachmentAsync(string botToken, string url, long maxBytes, CancellationToken ct)
    {
        if (maxBytes <= 0 || !IsAllowedSlackFileUrl(url, out var uri))
            return null;

        try
        {
            using var client = CreateClient(TimeSpan.FromSeconds(30));
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", botToken);

            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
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

    public async Task<ChannelOutboundResult> UploadFileAsync(
        string botToken,
        string channelId,
        ChannelOutboundFile file,
        string? threadTs,
        CancellationToken ct)
    {
        try
        {
            Stream uploadStream;
            bool disposeTemp = false;
            long length;
            if (file.Content.CanSeek)
            {
                file.Content.Position = 0;
                uploadStream = file.Content;
                length = file.Content.Length;
            }
            else
            {
                var ms = new MemoryStream();
                await file.Content.CopyToAsync(ms, ct);
                ms.Position = 0;
                uploadStream = ms;
                disposeTemp = true;
                length = ms.Length;
            }

            try
            {
                if (length <= 0)
                    return new ChannelOutboundResult(ChannelSendOutcome.PermanentFailure, null, null, "File is empty.");

                var safeFileName = SanitizeFileName(file.FileName, "file");
                using var client = CreateClient(TimeSpan.FromSeconds(60));

                // Step 1: Request an external upload URL and file ID.
                using var step1Req = CreateBearerRequest(HttpMethod.Post, $"{BaseUrl}/files.getUploadURLExternal", botToken);
                step1Req.Content = new FormUrlEncodedContent(
                [
                    new KeyValuePair<string, string>("filename", safeFileName),
                    new KeyValuePair<string, string>("length", length.ToString(CultureInfo.InvariantCulture)),
                ]);

                using var step1Resp = await client.SendAsync(step1Req, ct);
                if (!step1Resp.IsSuccessStatusCode)
                    return MapHttpFailure((int)step1Resp.StatusCode, null);

                var step1Body = await TryReadJson<SlackGetUploadUrlResponse>(step1Resp, ct);
                if (step1Body is not { Ok: true }
                    || string.IsNullOrWhiteSpace(step1Body.UploadUrl)
                    || string.IsNullOrWhiteSpace(step1Body.FileId))
                {
                    return MapSlackApiError(step1Body?.Error, (int)step1Resp.StatusCode);
                }

                if (!IsAllowedSlackUploadUrl(step1Body.UploadUrl, out var uploadUri))
                    return new ChannelOutboundResult(ChannelSendOutcome.PermanentFailure, null, null, "Disallowed Slack upload URL.");

                // Step 2: POST raw file bytes to the signed upload URL (never attach bot Bearer token here).
                using var step2Req = new HttpRequestMessage(HttpMethod.Post, uploadUri);
                var streamContent = new StreamContent(uploadStream);
                streamContent.Headers.ContentLength = length;
                streamContent.Headers.ContentType = MediaTypeHeaderValue.TryParse(NormalizeMime(file.ContentType), out var mediaType)
                    ? mediaType
                    : new MediaTypeHeaderValue("application/octet-stream");
                step2Req.Content = streamContent;

                using var step2Resp = await client.SendAsync(step2Req, ct);
                if (!step2Resp.IsSuccessStatusCode)
                    return MapHttpFailure((int)step2Resp.StatusCode, "Upload transfer failed.");

                // Step 3: Complete the upload and share it into the channel/thread.
                var completePayload = new CompleteUploadExternalPayload(
                    [new CompleteUploadFileItem(step1Body.FileId, safeFileName)],
                    channelId,
                    string.IsNullOrWhiteSpace(threadTs) ? null : threadTs,
                    string.IsNullOrWhiteSpace(file.Caption) ? null : file.Caption.Trim());

                using var step3Req = CreateBearerRequest(
                    HttpMethod.Post,
                    $"{BaseUrl}/files.completeUploadExternal",
                    botToken,
                    completePayload);

                using var step3Resp = await client.SendAsync(step3Req, ct);
                if (!step3Resp.IsSuccessStatusCode)
                    return MapHttpFailure((int)step3Resp.StatusCode, null);

                var step3Body = await TryReadJson<SlackCompleteUploadResponse>(step3Resp, ct);
                if (step3Body is { Ok: true })
                    return new ChannelOutboundResult(ChannelSendOutcome.Sent, step1Body.FileId, (int)step3Resp.StatusCode);

                return MapSlackApiError(step3Body?.Error, (int)step3Resp.StatusCode);
            }
            finally
            {
                if (disposeTemp)
                    await uploadStream.DisposeAsync();
            }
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

    internal static bool IsAllowedSlackUploadUrl(string? url, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(url))
            return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed)
            || parsed.Scheme != Uri.UriSchemeHttps
            || !parsed.IsDefaultPort
            || !string.IsNullOrEmpty(parsed.UserInfo))
        {
            return false;
        }

        if (!parsed.Host.EndsWith(".slack.com", StringComparison.OrdinalIgnoreCase))
            return false;

        uri = parsed;
        return true;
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

    internal static bool IsAllowedSlackFileUrl(string? url, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(url))
            return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed)
            || parsed.Scheme != Uri.UriSchemeHttps
            || !parsed.IsDefaultPort
            || !string.IsNullOrEmpty(parsed.UserInfo))
        {
            return false;
        }

        if (!parsed.Host.Equals("files.slack.com", StringComparison.OrdinalIgnoreCase)
            && !parsed.Host.Equals("files-origin.slack.com", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        uri = parsed;
        return true;
    }

    internal static bool IsAllowedResponseUrl(string? url, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(url))
            return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed)
            || parsed.Scheme != Uri.UriSchemeHttps
            || !parsed.IsDefaultPort
            || !string.IsNullOrEmpty(parsed.UserInfo)
            || !parsed.Host.Equals("hooks.slack.com", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        uri = parsed;
        return true;
    }

    private HttpClient CreateClient(TimeSpan timeout)
    {
        var client = clientFactory();
        client.Timeout = timeout;
        return client;
    }

    private static HttpRequestMessage CreateBearerRequest(HttpMethod method, string url, string token, object? body = null)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
            req.Content = JsonContent.Create(body, options: JsonOptions);
        return req;
    }

    private static string MapAuthError(string? error) => error switch
    {
        "invalid_auth" or "not_authed" or "token_revoked" or "token_expired" or "account_inactive" =>
            "Slack rejected this bot token.",
        _ => string.IsNullOrWhiteSpace(error) ? "Could not verify Slack bot token." : $"Slack error: {error}",
    };

    private static bool IsFatalAuthError(string? error) => error is
        "invalid_auth" or "not_authed" or "token_revoked" or "token_expired" or "account_inactive" or "missing_scope";

    private static ChannelOutboundResult MapSlackApiError(string? error, int statusCode)
    {
        if (error is "channel_not_found" or "is_archived" or "not_in_channel" or "user_not_found" or "cant_dm_bot")
            return new ChannelOutboundResult(ChannelSendOutcome.Unreachable, null, statusCode, error);

        if (error is "ratelimited" or "internal_error" or "service_unavailable" or "fatal_error")
            return new ChannelOutboundResult(ChannelSendOutcome.TransientFailure, null, statusCode, error);

        return new ChannelOutboundResult(
            ChannelSendOutcome.PermanentFailure,
            null,
            statusCode,
            string.IsNullOrWhiteSpace(error) ? $"HTTP {statusCode}" : error);
    }

    private static ChannelOutboundResult MapHttpFailure(int statusCode, string? message)
    {
        if (statusCode is (int)HttpStatusCode.Forbidden or (int)HttpStatusCode.NotFound)
            return new ChannelOutboundResult(ChannelSendOutcome.Unreachable, null, statusCode, message ?? $"HTTP {statusCode}");

        if (statusCode == (int)HttpStatusCode.TooManyRequests || statusCode >= 500)
            return new ChannelOutboundResult(ChannelSendOutcome.TransientFailure, null, statusCode, message ?? $"HTTP {statusCode}");

        return new ChannelOutboundResult(ChannelSendOutcome.PermanentFailure, null, statusCode, message ?? $"HTTP {statusCode}");
    }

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

    private sealed record PostMessagePayload(
        [property: JsonPropertyName("channel")] string Channel,
        [property: JsonPropertyName("text")] string Text,
        [property: JsonPropertyName("blocks")] object[]? Blocks,
        [property: JsonPropertyName("thread_ts")] string? ThreadTs,
        [property: JsonPropertyName("unfurl_links")] bool UnfurlLinks,
        [property: JsonPropertyName("unfurl_media")] bool UnfurlMedia);

    private sealed record UpdateMessagePayload(
        [property: JsonPropertyName("channel")] string Channel,
        [property: JsonPropertyName("ts")] string Ts,
        [property: JsonPropertyName("text")] string Text,
        [property: JsonPropertyName("blocks")] object[]? Blocks);

    private sealed record ResponseUrlPayload(
        [property: JsonPropertyName("text")] string Text,
        [property: JsonPropertyName("response_type")] string ResponseType,
        [property: JsonPropertyName("replace_original")] bool ReplaceOriginal);

    private sealed record CompleteUploadFileItem(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("title")] string Title);

    private sealed record CompleteUploadExternalPayload(
        [property: JsonPropertyName("files")] CompleteUploadFileItem[] Files,
        [property: JsonPropertyName("channel_id")] string ChannelId,
        [property: JsonPropertyName("thread_ts")] string? ThreadTs,
        [property: JsonPropertyName("initial_comment")] string? InitialComment);
}
