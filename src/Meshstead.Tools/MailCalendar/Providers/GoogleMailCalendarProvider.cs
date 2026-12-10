using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Meshstead.MailCalendar;

/// <summary>
/// Manages Google OAuth2 access tokens and refreshes expired tokens using <c>refresh_token</c> + <c>client_id</c> +
/// <c>client_secret</c> against <c>https://oauth2.googleapis.com/token</c>.
/// </summary>
public sealed class GoogleOAuthTokenSource(
    HttpClient http,
    MailCalSecretPayload payload,
    TimeProvider clock,
    Func<MailCalSecretPayload, CancellationToken, Task>? onRefreshed = null,
    Uri? tokenEndpoint = null)
{
    public static readonly Uri DefaultTokenEndpoint = new("https://oauth2.googleapis.com/token");
    private readonly Uri _tokenEndpoint = tokenEndpoint ?? DefaultTokenEndpoint;
    private MailCalSecretPayload _current = payload;

    public async Task<string> GetAccessTokenAsync(bool forceRefresh, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (!forceRefresh
            && !string.IsNullOrWhiteSpace(_current.BearerToken)
            && (_current.TokenExpiresAt is null || _current.TokenExpiresAt > now.AddMinutes(1)))
        {
            return _current.BearerToken;
        }

        if (string.IsNullOrWhiteSpace(_current.RefreshToken)
            || string.IsNullOrWhiteSpace(_current.ClientId)
            || string.IsNullOrWhiteSpace(_current.ClientSecret))
        {
            if (!string.IsNullOrWhiteSpace(_current.BearerToken) && !forceRefresh)
                return _current.BearerToken;
            throw new MailCalProviderException("Google OAuth access token expired and no refresh token/client credentials are configured.");
        }

        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = _current.RefreshToken,
            ["client_id"] = _current.ClientId,
            ["client_secret"] = _current.ClientSecret,
        });
        using var req = new HttpRequestMessage(HttpMethod.Post, _tokenEndpoint) { Content = form };
        using var resp = await http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
            throw new MailCalProviderException("Google OAuth token refresh was rejected.");

        var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        var accessToken = root.TryGetProperty("access_token", out var at) && at.ValueKind == JsonValueKind.String ? at.GetString() : null;
        if (string.IsNullOrWhiteSpace(accessToken))
            throw new MailCalProviderException("Google OAuth token refresh returned no access_token.");

        var rotatedRefresh = root.TryGetProperty("refresh_token", out var rt) && rt.ValueKind == JsonValueKind.String
            ? rt.GetString()
            : null;
        var expiresIn = root.TryGetProperty("expires_in", out var ex) && ex.TryGetInt32(out var secs) ? secs : 3600;
        _current = _current with
        {
            BearerToken = accessToken,
            RefreshToken = string.IsNullOrWhiteSpace(rotatedRefresh) ? _current.RefreshToken : rotatedRefresh,
            TokenExpiresAt = now.AddSeconds(expiresIn),
        };
        if (onRefreshed is not null)
            await onRefreshed(_current, ct);

        return accessToken;
    }

    public async Task<HttpResponseMessage> SendAuthorizedAsync(Func<HttpRequestMessage> buildRequest, CancellationToken ct)
    {
        var token = await GetAccessTokenAsync(forceRefresh: false, ct);
        using var first = buildRequest();
        first.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var resp = await http.SendAsync(first, ct);
        if (resp.StatusCode != HttpStatusCode.Unauthorized)
            return resp;

        resp.Dispose();
        var refreshed = await GetAccessTokenAsync(forceRefresh: true, ct);
        using var second = buildRequest();
        second.Headers.Authorization = new AuthenticationHeaderValue("Bearer", refreshed);
        return await http.SendAsync(second, ct);
    }
}

/// <summary>
/// Google Gmail REST API v1 adapter over <see cref="HttpClient"/> + <see cref="System.Text.Json"/>.
/// </summary>
public sealed class GoogleMailProvider(
    GoogleOAuthTokenSource tokens,
    Uri? gmailBaseUri = null) : IMailProvider
{
    public static readonly Uri DefaultGmailBaseUri = new("https://gmail.googleapis.com/gmail/v1/users/me/");
    private readonly Uri _base = gmailBaseUri ?? DefaultGmailBaseUri;

    public async Task<ProviderVerifyResult> VerifyAsync(CancellationToken ct)
    {
        try
        {
            using var resp = await tokens.SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Get, new Uri(_base, "profile")), ct);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return new ProviderVerifyResult(false, null, "Google rejected the OAuth token.");
            if (!resp.IsSuccessStatusCode)
                return new ProviderVerifyResult(false, null, $"Gmail API returned HTTP {(int)resp.StatusCode}.");
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsByteArrayAsync(ct));
            var email = doc.RootElement.TryGetProperty("emailAddress", out var em) ? em.GetString() : "Google";
            return new ProviderVerifyResult(true, email, null);
        }
        catch (MailCalProviderException ex)
        {
            return new ProviderVerifyResult(false, null, ex.Message);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return new ProviderVerifyResult(false, null, "Could not connect to Gmail API.");
        }
    }

    public async Task<IReadOnlyList<MailMessageSummary>> ListMessagesAsync(MailSearchQuery query, CancellationToken ct)
    {
        var qParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(query.Query)) qParts.Add(query.Query);
        if (!string.IsNullOrWhiteSpace(query.From)) qParts.Add($"from:{query.From}");
        if (!string.IsNullOrWhiteSpace(query.Subject)) qParts.Add($"subject:{query.Subject}");
        if (query.UnreadOnly == true) qParts.Add("is:unread");
        if (query.Since is { } since) qParts.Add($"after:{since.ToUnixTimeSeconds()}");
        if (query.Before is { } before) qParts.Add($"before:{before.ToUnixTimeSeconds()}");

        var maxResults = Math.Clamp(query.Limit, 1, 50);
        var url = new StringBuilder($"messages?maxResults={maxResults}");
        if (!string.IsNullOrWhiteSpace(query.Folder))
            url.Append("&labelIds=").Append(Uri.EscapeDataString(query.Folder.Trim().ToUpperInvariant()));
        if (qParts.Count > 0)
            url.Append("&q=").Append(Uri.EscapeDataString(string.Join(' ', qParts)));

        using var listResp = await tokens.SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Get, new Uri(_base, url.ToString())), ct);
        CheckStatus(listResp, "list messages");
        using var listDoc = JsonDocument.Parse(await listResp.Content.ReadAsByteArrayAsync(ct));
        if (!listDoc.RootElement.TryGetProperty("messages", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return [];

        var results = new List<MailMessageSummary>();
        foreach (var item in arr.EnumerateArray())
        {
            var id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(id)) continue;

            using var msgResp = await tokens.SendAuthorizedAsync(
                () => new HttpRequestMessage(HttpMethod.Get, new Uri(_base, $"messages/{Uri.EscapeDataString(id)}?format=metadata&metadataHeaders=Subject&metadataHeaders=From&metadataHeaders=To&metadataHeaders=Date")),
                ct);
            if (!msgResp.IsSuccessStatusCode) continue;
            using var msgDoc = JsonDocument.Parse(await msgResp.Content.ReadAsByteArrayAsync(ct));
            results.Add(ParseGmailSummary(msgDoc.RootElement));
        }
        return results;
    }

    public async Task<MailMessageDetail> ReadMessageAsync(string messageId, string? folder, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(messageId))
            throw new MailCalProviderException("message_id is required.");

        using var resp = await tokens.SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, new Uri(_base, $"messages/{Uri.EscapeDataString(messageId.Trim())}?format=full")),
            ct);
        CheckStatus(resp, "read message");
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsByteArrayAsync(ct));
        var root = doc.RootElement;
        var summary = ParseGmailSummary(root);

        var cc = new List<string>();
        string? replyTo = null;
        if (root.TryGetProperty("payload", out var payload))
        {
            var headers = ReadPayloadHeaders(payload);
            if (headers.TryGetValue("Cc", out var ccRaw)) cc.AddRange(Rfc5322Helper.SplitAddresses(ccRaw));
            headers.TryGetValue("Reply-To", out replyTo);

            var textParts = new List<string>();
            var htmlParts = new List<string>();
            var attachments = new List<MailAttachmentInfo>();
            ExtractGmailPayload(payload, textParts, htmlParts, attachments);

            return new MailMessageDetail(
                summary.Id,
                summary.ThreadId,
                summary.Subject,
                summary.From,
                summary.To,
                cc,
                replyTo,
                summary.Date,
                string.Join("\n\n", textParts),
                htmlParts.Count > 0 ? string.Join("\n", htmlParts) : null,
                summary.IsRead,
                summary.IsFlagged,
                summary.Folders,
                attachments);
        }

        return new MailMessageDetail(summary.Id, summary.ThreadId, summary.Subject, summary.From, summary.To, cc, replyTo, summary.Date, "", null, summary.IsRead, summary.IsFlagged, summary.Folders, []);
    }

    public async Task<MailSendResult> CreateDraftAsync(MailDraftRequest draft, CancellationToken ct)
    {
        var raw = Rfc5322Helper.BuildMessage("me", draft);
        var encoded = Base64UrlEncode(Encoding.UTF8.GetBytes(raw));
        var body = JsonSerializer.Serialize(new { message = new { raw = encoded, threadId = draft.ThreadId } });

        using var resp = await tokens.SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Post, new Uri(_base, "drafts"))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        }, ct);
        CheckStatus(resp, "create draft");

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsByteArrayAsync(ct));
        var id = doc.RootElement.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
        return new MailSendResult(id, draft.ThreadId, IsDraft: true);
    }

    public async Task<MailSendResult> SendMessageAsync(MailDraftRequest message, CancellationToken ct)
    {
        var raw = Rfc5322Helper.BuildMessage("me", message);
        var encoded = Base64UrlEncode(Encoding.UTF8.GetBytes(raw));
        var body = JsonSerializer.Serialize(new { raw = encoded, threadId = message.ThreadId });

        using var resp = await tokens.SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Post, new Uri(_base, "messages/send"))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        }, ct);
        CheckStatus(resp, "send message");

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsByteArrayAsync(ct));
        var id = doc.RootElement.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
        var threadId = doc.RootElement.TryGetProperty("threadId", out var tid) ? tid.GetString() : message.ThreadId;
        return new MailSendResult(id, threadId, IsDraft: false);
    }

    public async Task<MailArrivalBatch> ListNewSinceAsync(
        string? folder,
        DateTimeOffset? since,
        string? cursor,
        string? fromFilter,
        string? subjectFilter,
        bool unreadOnly,
        int limit,
        CancellationToken ct)
    {
        DateTimeOffset? effectiveSince = since;
        if (!string.IsNullOrWhiteSpace(cursor) && DateTimeOffset.TryParse(cursor, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
            effectiveSince = effectiveSince is null || parsed > effectiveSince ? parsed : effectiveSince;

        var items = await ListMessagesAsync(
            new MailSearchQuery(folder ?? "INBOX", null, fromFilter, subjectFilter, unreadOnly, effectiveSince, null, limit),
            ct);
        var latest = items.Select(m => m.Date).Where(d => d.HasValue).Max();
        var nextCursor = latest is { } dt ? dt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) : cursor;
        return new MailArrivalBatch(items, nextCursor);
    }

    private static MailMessageSummary ParseGmailSummary(JsonElement root)
    {
        var id = root.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
        var threadId = root.TryGetProperty("threadId", out var tidEl) ? tidEl.GetString() : null;
        var snippet = root.TryGetProperty("snippet", out var snEl) ? snEl.GetString() : null;
        var labels = root.TryGetProperty("labelIds", out var lbEl) && lbEl.ValueKind == JsonValueKind.Array
            ? lbEl.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList()
            : new List<string>();
        var isRead = !labels.Contains("UNREAD", StringComparer.OrdinalIgnoreCase);
        var isFlagged = labels.Contains("STARRED", StringComparer.OrdinalIgnoreCase);

        var headers = root.TryGetProperty("payload", out var payload)
            ? ReadPayloadHeaders(payload)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var subject = headers.TryGetValue("Subject", out var s) ? s : "(no subject)";
        var from = headers.TryGetValue("From", out var f) ? f : "";
        var to = headers.TryGetValue("To", out var t) ? Rfc5322Helper.SplitAddresses(t) : [];
        var date = headers.TryGetValue("Date", out var d) ? Rfc5322Helper.ParseDate(d) : null;
        if (date is null && root.TryGetProperty("internalDate", out var intEl) && long.TryParse(intEl.GetString(), out var ms))
            date = DateTimeOffset.FromUnixTimeMilliseconds(ms);

        return new MailMessageSummary(id, threadId, subject, from, to, date, snippet, isRead, isFlagged, labels);
    }

    private static Dictionary<string, string> ReadPayloadHeaders(JsonElement payload)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (payload.TryGetProperty("headers", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var h in arr.EnumerateArray())
            {
                var name = h.TryGetProperty("name", out var n) ? n.GetString() : null;
                var val = h.TryGetProperty("value", out var v) ? v.GetString() : null;
                if (!string.IsNullOrEmpty(name) && val is not null)
                    dict[name] = val;
            }
        }
        return dict;
    }

    private static void ExtractGmailPayload(JsonElement part, List<string> textParts, List<string> htmlParts, List<MailAttachmentInfo> attachments)
    {
        var mime = part.TryGetProperty("mimeType", out var mt) ? mt.GetString() ?? "" : "";
        var filename = part.TryGetProperty("filename", out var fn) ? fn.GetString() : null;
        if (!string.IsNullOrEmpty(filename))
        {
            var size = part.TryGetProperty("body", out var ab) && ab.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var s) ? s : 0;
            attachments.Add(new MailAttachmentInfo(filename, mime, size));
            return;
        }

        if (part.TryGetProperty("body", out var bodyEl) && bodyEl.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.String)
        {
            var decoded = Encoding.UTF8.GetString(Base64UrlDecode(dataEl.GetString()!));
            if (mime.Equals("text/html", StringComparison.OrdinalIgnoreCase)) htmlParts.Add(decoded);
            else if (mime.StartsWith("text/", StringComparison.OrdinalIgnoreCase)) textParts.Add(decoded);
        }

        if (part.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in parts.EnumerateArray())
                ExtractGmailPayload(child, textParts, htmlParts, attachments);
        }
    }

    private static void CheckStatus(HttpResponseMessage resp, string action)
    {
        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new MailCalProviderException("Google rejected the OAuth token.");
        if (!resp.IsSuccessStatusCode)
            throw new MailCalProviderException($"Gmail API returned HTTP {(int)resp.StatusCode} for {action}.");
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlDecode(string input)
    {
        var padded = input.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 2: padded += "=="; break;
            case 3: padded += "="; break;
        }
        return Convert.FromBase64String(padded);
    }
}

/// <summary>
/// Google Calendar REST API v3 adapter over <see cref="HttpClient"/> + <see cref="System.Text.Json"/>.
/// </summary>
public sealed class GoogleCalendarProvider(
    GoogleOAuthTokenSource tokens,
    string? defaultCalendarId = null,
    Uri? calendarBaseUri = null) : ICalendarProvider
{
    public static readonly Uri DefaultCalendarBaseUri = new("https://www.googleapis.com/calendar/v3/");
    private readonly Uri _base = calendarBaseUri ?? DefaultCalendarBaseUri;
    private readonly string _defaultCalendarId = string.IsNullOrWhiteSpace(defaultCalendarId) ? "primary" : defaultCalendarId;

    public async Task<ProviderVerifyResult> VerifyAsync(CancellationToken ct)
    {
        try
        {
            var cals = await ListCalendarsAsync(ct);
            return new ProviderVerifyResult(true, $"{cals.Count} Google calendar(s)", null);
        }
        catch (MailCalProviderException ex)
        {
            return new ProviderVerifyResult(false, null, ex.Message);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return new ProviderVerifyResult(false, null, "Could not connect to Google Calendar API.");
        }
    }

    public async Task<IReadOnlyList<CalendarSummary>> ListCalendarsAsync(CancellationToken ct)
    {
        using var resp = await tokens.SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Get, new Uri(_base, "users/me/calendarList")), ct);
        CheckStatus(resp, "list calendars");
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsByteArrayAsync(ct));
        if (!doc.RootElement.TryGetProperty("items", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<CalendarSummary>();
        foreach (var item in arr.EnumerateArray())
        {
            var id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
            if (string.IsNullOrEmpty(id)) continue;
            var summary = item.TryGetProperty("summary", out var sEl) ? sEl.GetString() ?? id : id;
            var primary = item.TryGetProperty("primary", out var pEl) && pEl.ValueKind == JsonValueKind.True;
            var role = item.TryGetProperty("accessRole", out var rEl) ? rEl.GetString() : null;
            list.Add(new CalendarSummary(id, summary, primary, role is "reader" or "freeBusyReader"));
        }
        return list;
    }

    public async Task<IReadOnlyList<CalendarEventItem>> ListEventsAsync(
        string? calendarId,
        DateTimeOffset start,
        DateTimeOffset end,
        string? query,
        int limit,
        CancellationToken ct)
    {
        var calId = string.IsNullOrWhiteSpace(calendarId) ? _defaultCalendarId : calendarId.Trim();
        var sb = new StringBuilder($"calendars/{Uri.EscapeDataString(calId)}/events?singleEvents=true&orderBy=startTime");
        sb.Append("&timeMin=").Append(Uri.EscapeDataString(start.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)));
        sb.Append("&timeMax=").Append(Uri.EscapeDataString(end.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)));
        sb.Append("&maxResults=").Append(Math.Clamp(limit, 1, 200));
        if (!string.IsNullOrWhiteSpace(query))
            sb.Append("&q=").Append(Uri.EscapeDataString(query));

        using var resp = await tokens.SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Get, new Uri(_base, sb.ToString())), ct);
        CheckStatus(resp, "list events");
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsByteArrayAsync(ct));
        if (!doc.RootElement.TryGetProperty("items", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return [];

        return [.. arr.EnumerateArray().Select(item => ParseEvent(item, calId)).OfType<CalendarEventItem>()];
    }

    public async Task<CalendarEventItem> CreateEventAsync(CalendarEventCreate create, CancellationToken ct)
    {
        var calId = string.IsNullOrWhiteSpace(create.CalendarId) ? _defaultCalendarId : create.CalendarId.Trim();
        var payload = new Dictionary<string, object?>
        {
            ["summary"] = create.Summary,
            ["start"] = create.AllDay
                ? new Dictionary<string, string> { ["date"] = create.Start.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) }
                : new Dictionary<string, string> { ["dateTime"] = create.Start.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) },
            ["end"] = create.AllDay
                ? new Dictionary<string, string> { ["date"] = create.End.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) }
                : new Dictionary<string, string> { ["dateTime"] = create.End.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) },
        };
        if (!string.IsNullOrWhiteSpace(create.Location)) payload["location"] = create.Location;
        if (!string.IsNullOrWhiteSpace(create.Description)) payload["description"] = create.Description;
        var attendees = create.Attendees?.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => new { email = a.Trim() }).ToArray() ?? [];
        if (attendees.Length > 0)
            payload["attendees"] = attendees;

        var json = JsonSerializer.Serialize(payload);
        var path = attendees.Length > 0
            ? $"calendars/{Uri.EscapeDataString(calId)}/events?sendUpdates=all"
            : $"calendars/{Uri.EscapeDataString(calId)}/events";
        using var resp = await tokens.SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Post, new Uri(_base, path))
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        }, ct);
        CheckStatus(resp, "create event");
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsByteArrayAsync(ct));
        return ParseEvent(doc.RootElement, calId)
            ?? throw new MailCalProviderException("Google Calendar returned an invalid created event.");
    }

    public async Task<CalendarEventItem> UpdateEventAsync(CalendarEventUpdate update, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(update.Uid))
            throw new MailCalProviderException("Event uid is required.");

        var calId = string.IsNullOrWhiteSpace(update.CalendarId) ? _defaultCalendarId : update.CalendarId.Trim();
        var payload = new Dictionary<string, object?>();
        if (update.Summary is not null) payload["summary"] = update.Summary;
        if (update.Location is not null) payload["location"] = update.Location;
        if (update.Description is not null) payload["description"] = update.Description;
        var allDay = update.AllDay ?? false;
        if (update.Start is { } s)
        {
            payload["start"] = allDay
                ? new Dictionary<string, string> { ["date"] = s.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) }
                : new Dictionary<string, string> { ["dateTime"] = s.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) };
        }
        if (update.End is { } e)
        {
            payload["end"] = allDay
                ? new Dictionary<string, string> { ["date"] = e.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) }
                : new Dictionary<string, string> { ["dateTime"] = e.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) };
        }

        var json = JsonSerializer.Serialize(payload);
        using var resp = await tokens.SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Patch, new Uri(_base, $"calendars/{Uri.EscapeDataString(calId)}/events/{Uri.EscapeDataString(update.Uid.Trim())}"))
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        }, ct);
        CheckStatus(resp, "update event");
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsByteArrayAsync(ct));
        return ParseEvent(doc.RootElement, calId)
            ?? throw new MailCalProviderException("Google Calendar returned an invalid updated event.");
    }

    private static CalendarEventItem? ParseEvent(JsonElement item, string calendarId)
    {
        var id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
        if (string.IsNullOrWhiteSpace(id)) return null;
        var summary = item.TryGetProperty("summary", out var sEl) ? sEl.GetString() ?? "(no title)" : "(no title)";
        var location = item.TryGetProperty("location", out var lEl) ? lEl.GetString() : null;
        var description = item.TryGetProperty("description", out var dEl) ? dEl.GetString() : null;
        var status = item.TryGetProperty("status", out var stEl) ? stEl.GetString() : null;
        var etag = item.TryGetProperty("etag", out var etEl) ? etEl.GetString() : null;

        var (start, allDay) = ParseGoogleTime(item, "start");
        var (end, _) = ParseGoogleTime(item, "end");
        DateTimeOffset? updated = item.TryGetProperty("updated", out var upEl) && upEl.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(upEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var up)
            ? up.ToUniversalTime()
            : null;

        var attendees = new List<string>();
        if (item.TryGetProperty("attendees", out var attArr) && attArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in attArr.EnumerateArray())
            {
                if (a.TryGetProperty("email", out var em) && em.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(em.GetString()))
                    attendees.Add(em.GetString()!);
            }
        }

        return new CalendarEventItem(id, calendarId, summary, start, end, allDay, location, description, status, attendees, etag, updated);
    }

    private static (DateTimeOffset Time, bool AllDay) ParseGoogleTime(JsonElement item, string prop)
    {
        if (!item.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.Object)
            return (DateTimeOffset.UtcNow, false);
        if (el.TryGetProperty("dateTime", out var dtEl) && dtEl.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(dtEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
            return (dt.ToUniversalTime(), false);
        if (el.TryGetProperty("date", out var dEl) && dEl.ValueKind == JsonValueKind.String
            && DateTime.TryParseExact(dEl.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return (new DateTimeOffset(date, TimeSpan.Zero), true);
        return (DateTimeOffset.UtcNow, false);
    }

    private static void CheckStatus(HttpResponseMessage resp, string action)
    {
        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new MailCalProviderException("Google rejected the OAuth token.");
        if (!resp.IsSuccessStatusCode)
            throw new MailCalProviderException($"Google Calendar API returned HTTP {(int)resp.StatusCode} for {action}.");
    }
}
