using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Meshstead.MailCalendar;

/// <summary>
/// Standards-first JMAP (RFC 8620 + RFC 8621) mail client implemented directly over <see cref="HttpClient"/> and
/// <see cref="System.Text.Json"/> (zero external dependencies).
/// </summary>
public sealed class JmapMailProvider : IMailProvider
{
    private const string JmapCore = "urn:ietf:params:jmap:core";
    private const string JmapMail = "urn:ietf:params:jmap:mail";
    private const string JmapSubmission = "urn:ietf:params:jmap:submission";

    private readonly HttpClient _http;
    private readonly Uri _baseUri;
    private readonly string _token;

    public JmapMailProvider(HttpClient http, Uri baseUri, string token)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _baseUri = baseUri ?? throw new ArgumentNullException(nameof(baseUri));
        _token = token ?? throw new ArgumentNullException(nameof(token));
    }

    private sealed record JmapSession(string Username, Uri ApiUrl, string MailAccountId, string? SubmissionAccountId);

    public async Task<ProviderVerifyResult> VerifyAsync(CancellationToken ct)
    {
        try
        {
            var session = await GetSessionAsync(ct);
            return new ProviderVerifyResult(true, session.Username, null);
        }
        catch (MailCalProviderException ex)
        {
            return new ProviderVerifyResult(false, null, ex.Message);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return new ProviderVerifyResult(false, null, "Could not connect to the JMAP server.");
        }
    }

    public async Task<IReadOnlyList<MailMessageSummary>> ListMessagesAsync(MailSearchQuery query, CancellationToken ct)
    {
        var session = await GetSessionAsync(ct);
        var limit = Math.Clamp(query.Limit, 1, 100);
        var mailboxes = await GetMailboxesAsync(session, ct);

        var filter = new Dictionary<string, object?>();
        if (!string.IsNullOrWhiteSpace(query.Folder))
        {
            var mb = FindMailbox(mailboxes, query.Folder);
            if (mb is null) return [];
            filter["inMailbox"] = mb.Id;
        }
        if (!string.IsNullOrWhiteSpace(query.Query)) filter["text"] = query.Query;
        if (!string.IsNullOrWhiteSpace(query.From)) filter["from"] = query.From;
        if (!string.IsNullOrWhiteSpace(query.Subject)) filter["subject"] = query.Subject;
        if (query.UnreadOnly == true) filter["notKeyword"] = "$seen";
        if (query.Since is { } since) filter["after"] = since.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        if (query.Before is { } before) filter["before"] = before.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

        var methodCalls = new object[][]
        {
            [
                "Email/query",
                new
                {
                    accountId = session.MailAccountId,
                    filter,
                    sort = new[] { new { property = "receivedAt", isAscending = false } },
                    limit,
                },
                "q0",
            ],
            [
                "Email/get",
                new
                {
                    accountId = session.MailAccountId,
                    idsRef = new { resultOf = "q0", name = "Email/query", path = "/ids" },
                    properties = new[] { "id", "threadId", "mailboxIds", "keywords", "subject", "from", "to", "receivedAt", "preview" },
                },
                "g0",
            ],
        };

        using var respDoc = await CallJmapAsync(session.ApiUrl, BuildMethodRequestJson([JmapCore, JmapMail], methodCalls), ct);
        var list = FindMethodResponse(respDoc.RootElement, "g0", "Email/get");
        if (list is null || !list.Value.TryGetProperty("list", out var items) || items.ValueKind != JsonValueKind.Array)
            return [];

        var byId = mailboxes.ToDictionary(m => m.Id, m => m.Name, StringComparer.Ordinal);
        return [.. items.EnumerateArray().Select(item => ParseSummary(item, byId))];
    }

    public async Task<MailMessageDetail> ReadMessageAsync(string messageId, string? folder, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(messageId))
            throw new MailCalProviderException("message_id is required.");

        var session = await GetSessionAsync(ct);
        var mailboxes = await GetMailboxesAsync(session, ct);
        var json = BuildMethodRequestJson(
            [JmapCore, JmapMail],
            [
                [
                    "Email/get",
                    new
                    {
                        accountId = session.MailAccountId,
                        ids = new[] { messageId.Trim() },
                        properties = new[]
                        {
                            "id", "threadId", "mailboxIds", "keywords", "subject", "from", "to", "cc", "replyTo",
                            "receivedAt", "textBody", "htmlBody", "bodyValues", "attachments",
                        },
                        fetchTextBodyValues = true,
                        fetchHTMLBodyValues = true,
                        maxBodyValueBytes = 131072,
                    },
                    "g0",
                ],
            ]);

        using var respDoc = await CallJmapAsync(session.ApiUrl, json, ct);
        var res = FindMethodResponse(respDoc.RootElement, "g0", "Email/get");
        if (res is null || !res.Value.TryGetProperty("list", out var items) || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() == 0)
            throw new MailCalProviderException($"Email '{messageId}' was not found.");

        var el = items[0];
        var byId = mailboxes.ToDictionary(m => m.Id, m => m.Name, StringComparer.Ordinal);
        var summary = ParseSummary(el, byId);
        var cc = ReadAddressList(el, "cc");
        var replyToList = ReadAddressList(el, "replyTo");
        var replyTo = replyToList.Count > 0 ? replyToList[0] : null;

        var bodyValues = el.TryGetProperty("bodyValues", out var bv) && bv.ValueKind == JsonValueKind.Object ? bv : default;
        var textBody = ReadBodyParts(el, "textBody", bodyValues);
        var htmlBody = ReadBodyParts(el, "htmlBody", bodyValues);

        var attachments = new List<MailAttachmentInfo>();
        if (el.TryGetProperty("attachments", out var attArr) && attArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var att in attArr.EnumerateArray())
            {
                var fname = att.TryGetProperty("name", out var fn) && fn.ValueKind == JsonValueKind.String ? fn.GetString() ?? "attachment" : "attachment";
                var ctype = att.TryGetProperty("type", out var tp) && tp.ValueKind == JsonValueKind.String ? tp.GetString() ?? "application/octet-stream" : "application/octet-stream";
                var size = att.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Number && sz.TryGetInt64(out var l) ? l : 0;
                attachments.Add(new MailAttachmentInfo(fname, ctype, size));
            }
        }

        return new MailMessageDetail(
            summary.Id,
            summary.ThreadId,
            summary.Subject,
            summary.From,
            summary.To,
            cc,
            replyTo,
            summary.Date,
            textBody,
            string.IsNullOrEmpty(htmlBody) ? null : htmlBody,
            summary.IsRead,
            summary.IsFlagged,
            summary.Folders,
            attachments);
    }

    public async Task<MailSendResult> CreateDraftAsync(MailDraftRequest draft, CancellationToken ct)
    {
        var session = await GetSessionAsync(ct);
        var mailboxes = await GetMailboxesAsync(session, ct);
        var drafts = FindMailboxByRole(mailboxes, "drafts")
            ?? throw new MailCalProviderException("No Drafts mailbox was found on this JMAP account.");

        var emailCreate = BuildEmailObject(session.Username, drafts.Id, draft, isDraft: true);
        var json = BuildMethodRequestJson(
            [JmapCore, JmapMail],
            [
                [
                    "Email/set",
                    new
                    {
                        accountId = session.MailAccountId,
                        create = new Dictionary<string, object> { ["d1"] = emailCreate },
                    },
                    "s0",
                ],
            ]);

        using var respDoc = await CallJmapAsync(session.ApiUrl, json, ct);
        var res = FindMethodResponse(respDoc.RootElement, "s0", "Email/set")
            ?? throw new MailCalProviderException("JMAP server returned an invalid response when creating the draft.");
        CheckSetErrors(res, "d1", "create draft");

        var created = res.GetProperty("created").GetProperty("d1");
        var id = created.GetProperty("id").GetString() ?? "";
        var threadId = created.TryGetProperty("threadId", out var tid) && tid.ValueKind == JsonValueKind.String ? tid.GetString() : null;
        return new MailSendResult(id, threadId, IsDraft: true);
    }

    public async Task<MailSendResult> SendMessageAsync(MailDraftRequest message, CancellationToken ct)
    {
        var session = await GetSessionAsync(ct);
        var subAccount = session.SubmissionAccountId
            ?? throw new MailCalProviderException("This JMAP account does not advertise mail submission capability.");
        var mailboxes = await GetMailboxesAsync(session, ct);
        var drafts = FindMailboxByRole(mailboxes, "drafts") ?? FindMailboxByRole(mailboxes, "inbox")
            ?? throw new MailCalProviderException("No mailbox available for outgoing email creation.");
        var sent = FindMailboxByRole(mailboxes, "sent");

        var identityId = await GetDefaultIdentityIdAsync(session, subAccount, ct);
        var emailCreate = BuildEmailObject(session.Username, drafts.Id, message, isDraft: true);

        var onSuccessUpdate = new Dictionary<string, object?> { ["$draft"] = null };
        if (sent is not null)
        {
            onSuccessUpdate["mailboxIds"] = new Dictionary<string, bool> { [sent.Id] = true };
        }

        var json = BuildMethodRequestJson(
            [JmapCore, JmapMail, JmapSubmission],
            [
                [
                    "Email/set",
                    new
                    {
                        accountId = session.MailAccountId,
                        create = new Dictionary<string, object> { ["m1"] = emailCreate },
                    },
                    "e0",
                ],
                [
                    "EmailSubmission/set",
                    new
                    {
                        accountId = subAccount,
                        create = new Dictionary<string, object>
                        {
                            ["sub1"] = new
                            {
                                identityId,
                                emailId = "#m1",
                            },
                        },
                        onSuccessUpdateEmail = new Dictionary<string, object>
                        {
                            ["#sub1"] = onSuccessUpdate,
                        },
                    },
                    "s0",
                ],
            ]);

        using var respDoc = await CallJmapAsync(session.ApiUrl, json, ct);
        var emailRes = FindMethodResponse(respDoc.RootElement, "e0", "Email/set")
            ?? throw new MailCalProviderException("JMAP server failed to create the outgoing message.");
        CheckSetErrors(emailRes, "m1", "create message");

        var subRes = FindMethodResponse(respDoc.RootElement, "s0", "EmailSubmission/set")
            ?? throw new MailCalProviderException("JMAP server failed to submit the outgoing message.");
        CheckSetErrors(subRes, "sub1", "send message");

        var created = emailRes.GetProperty("created").GetProperty("m1");
        var id = created.GetProperty("id").GetString() ?? "";
        var threadId = created.TryGetProperty("threadId", out var tid) && tid.ValueKind == JsonValueKind.String ? tid.GetString() : null;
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
        if (!string.IsNullOrWhiteSpace(cursor) && DateTimeOffset.TryParse(cursor, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedCursor))
            effectiveSince = effectiveSince is null || parsedCursor > effectiveSince ? parsedCursor : effectiveSince;

        var items = await ListMessagesAsync(
            new MailSearchQuery(
                Folder: folder ?? "inbox",
                From: fromFilter,
                Subject: subjectFilter,
                UnreadOnly: unreadOnly,
                Since: effectiveSince,
                Limit: limit),
            ct);

        var latest = items.Select(m => m.Date).Where(d => d.HasValue).Max();
        var nextCursor = latest is { } dt
            ? dt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
            : cursor;
        return new MailArrivalBatch(items, nextCursor);
    }

    private async Task<JmapSession> GetSessionAsync(CancellationToken ct)
    {
        var currentUri = new Uri(_baseUri, "/.well-known/jmap");
        for (var hop = 0; hop <= 2; hop++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var resp = await _http.SendAsync(req, ct);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new MailCalProviderException("JMAP server rejected the access token.");

            if ((int)resp.StatusCode is 301 or 302 or 307 or 308 && resp.Headers.Location is { } loc)
            {
                var next = loc.IsAbsoluteUri ? loc : new Uri(currentUri, loc);
                if (next.Scheme != _baseUri.Scheme || next.Host != _baseUri.Host || next.Port != _baseUri.Port)
                    throw new MailCalProviderException("JMAP discovery redirected to a different origin.");
                currentUri = next;
                continue;
            }

            if (!resp.IsSuccessStatusCode)
                throw new MailCalProviderException($"JMAP session endpoint returned HTTP {(int)resp.StatusCode}.");

            var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            var username = root.TryGetProperty("username", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() ?? "jmap" : "jmap";
            var apiUrlStr = root.TryGetProperty("apiUrl", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
            if (string.IsNullOrWhiteSpace(apiUrlStr) || !Uri.TryCreate(currentUri, apiUrlStr, out var apiUrl))
                throw new MailCalProviderException("JMAP session did not include a valid apiUrl.");

            if (!root.TryGetProperty("primaryAccounts", out var primary) || primary.ValueKind != JsonValueKind.Object)
                throw new MailCalProviderException("JMAP session did not include primaryAccounts.");
            if (!primary.TryGetProperty(JmapMail, out var mailAcc) || mailAcc.ValueKind != JsonValueKind.String)
                throw new MailCalProviderException("JMAP account does not support mail.");

            string? subAcc = primary.TryGetProperty(JmapSubmission, out var sa) && sa.ValueKind == JsonValueKind.String
                ? sa.GetString()
                : null;
            return new JmapSession(username, apiUrl, mailAcc.GetString()!, subAcc);
        }
        throw new MailCalProviderException("Too many redirects during JMAP discovery.");
    }

    private sealed record JmapMailbox(string Id, string Name, string? Role);

    private async Task<IReadOnlyList<JmapMailbox>> GetMailboxesAsync(JmapSession session, CancellationToken ct)
    {
        var json = BuildMethodRequestJson(
            [JmapCore, JmapMail],
            [
                [
                    "Mailbox/get",
                    new { accountId = session.MailAccountId, properties = new[] { "id", "name", "role" } },
                    "m0",
                ],
            ]);
        using var respDoc = await CallJmapAsync(session.ApiUrl, json, ct);
        var res = FindMethodResponse(respDoc.RootElement, "m0", "Mailbox/get");
        if (res is null || !res.Value.TryGetProperty("list", out var items) || items.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<JmapMailbox>();
        foreach (var item in items.EnumerateArray())
        {
            var id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
            var name = item.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
            var role = item.TryGetProperty("role", out var rEl) && rEl.ValueKind == JsonValueKind.String ? rEl.GetString() : null;
            if (!string.IsNullOrEmpty(id))
                list.Add(new JmapMailbox(id, name ?? id, role));
        }
        return list;
    }

    private async Task<string> GetDefaultIdentityIdAsync(JmapSession session, string submissionAccountId, CancellationToken ct)
    {
        var json = BuildMethodRequestJson(
            [JmapCore, JmapSubmission],
            [
                [
                    "Identity/get",
                    new { accountId = submissionAccountId },
                    "i0",
                ],
            ]);
        using var respDoc = await CallJmapAsync(session.ApiUrl, json, ct);
        var res = FindMethodResponse(respDoc.RootElement, "i0", "Identity/get");
        if (res is not null && res.Value.TryGetProperty("list", out var items) && items.ValueKind == JsonValueKind.Array && items.GetArrayLength() > 0)
        {
            var id = items[0].GetProperty("id").GetString();
            if (!string.IsNullOrEmpty(id)) return id;
        }
        throw new MailCalProviderException("No sending identity found on this JMAP account.");
    }

    private async Task<JsonDocument> CallJmapAsync(Uri apiUrl, string jsonBody, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, apiUrl)
        {
            Content = new StringContent(jsonBody, Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        using var resp = await _http.SendAsync(req, ct);
        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new MailCalProviderException("JMAP server rejected the access token.");
        if (!resp.IsSuccessStatusCode)
            throw new MailCalProviderException($"JMAP API returned HTTP {(int)resp.StatusCode}.");

        var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
        return JsonDocument.Parse(bytes);
    }

    private static string BuildMethodRequestJson(IReadOnlyList<string> usingCapabilities, IReadOnlyList<object[]> methodCalls)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("using");
            JsonSerializer.Serialize(writer, usingCapabilities);
            writer.WritePropertyName("methodCalls");
            writer.WriteStartArray();
            foreach (var call in methodCalls)
            {
                writer.WriteStartArray();
                writer.WriteStringValue((string)call[0]);
                WriteArgsWithBackrefFix(writer, call[1]);
                writer.WriteStringValue((string)call[2]);
                writer.WriteEndArray();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static void WriteArgsWithBackrefFix(Utf8JsonWriter writer, object args)
    {
        // Convert idsRef -> #ids per RFC 8620 result reference naming.
        var json = JsonSerializer.Serialize(args);
        if (!json.Contains("\"idsRef\"", StringComparison.Ordinal))
        {
            writer.WriteRawValue(json);
            return;
        }
        writer.WriteRawValue(json.Replace("\"idsRef\"", "\"#ids\"", StringComparison.Ordinal));
    }

    private static JsonElement? FindMethodResponse(JsonElement root, string callId, string expectedName)
    {
        if (!root.TryGetProperty("methodResponses", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var entry in arr.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Array || entry.GetArrayLength() < 3) continue;
            var name = entry[0].GetString();
            var id = entry[2].GetString();
            if (id != callId) continue;
            if (name == "error")
            {
                var desc = entry[1].TryGetProperty("description", out var d) ? d.GetString() : "JMAP error";
                throw new MailCalProviderException($"JMAP request failed: {desc}");
            }
            if (name == expectedName) return entry[1];
        }
        return null;
    }

    private static void CheckSetErrors(JsonElement setResult, string creationId, string action)
    {
        if (setResult.TryGetProperty("notCreated", out var notCreated) && notCreated.ValueKind == JsonValueKind.Object
            && notCreated.TryGetProperty(creationId, out var err))
        {
            var desc = err.TryGetProperty("description", out var d) ? d.GetString() : err.TryGetProperty("type", out var t) ? t.GetString() : "rejected";
            throw new MailCalProviderException($"JMAP could not {action}: {desc}");
        }
    }

    private static object BuildEmailObject(string fromEmail, string mailboxId, MailDraftRequest req, bool isDraft)
    {
        var toList = req.To.Select(a => new { email = a.Trim() }).ToArray();
        var ccList = (req.Cc ?? []).Select(a => new { email = a.Trim() }).ToArray();
        var keywords = isDraft ? new Dictionary<string, bool> { ["$draft"] = true, ["$seen"] = true } : new Dictionary<string, bool> { ["$seen"] = true };
        var dict = new Dictionary<string, object?>
        {
            ["mailboxIds"] = new Dictionary<string, bool> { [mailboxId] = true },
            ["keywords"] = keywords,
            ["from"] = new[] { new { email = fromEmail } },
            ["to"] = toList,
            ["subject"] = req.Subject,
        };
        if (req.CalendarInvite is { } invite)
        {
            var method = string.IsNullOrWhiteSpace(invite.Method) ? "REQUEST" : invite.Method.Trim().ToUpperInvariant();
            var filename = string.IsNullOrWhiteSpace(invite.Filename) ? "invite.ics" : invite.Filename.Trim();
            dict["bodyStructure"] = new Dictionary<string, object>
            {
                ["type"] = "multipart/mixed",
                ["subParts"] = new object[]
                {
                    new Dictionary<string, object>
                    {
                        ["partId"] = "p1",
                        ["type"] = "text/plain",
                    },
                    new Dictionary<string, object>
                    {
                        ["partId"] = "p2",
                        ["type"] = "text/calendar",
                        ["name"] = filename,
                        ["disposition"] = "attachment",
                        ["headers"] = new[]
                        {
                            new Dictionary<string, string>
                            {
                                ["name"] = "Content-Type",
                                ["value"] = $"text/calendar; charset=utf-8; method={method}; name=\"{filename}\"",
                            },
                        },
                    },
                },
            };
            dict["bodyValues"] = new Dictionary<string, object>
            {
                ["p1"] = new { value = req.BodyText },
                ["p2"] = new { value = invite.IcsContent },
            };
        }
        else
        {
            dict["textBody"] = new[] { new { partId = "p1", type = "text/plain" } };
            dict["bodyValues"] = new Dictionary<string, object>
            {
                ["p1"] = new { value = req.BodyText },
            };
        }
        if (ccList.Length > 0) dict["cc"] = ccList;
        if (!string.IsNullOrWhiteSpace(req.InReplyTo)) dict["inReplyTo"] = new[] { req.InReplyTo.Trim() };
        return dict;
    }

    private static JmapMailbox? FindMailbox(IReadOnlyList<JmapMailbox> mailboxes, string folder) =>
        mailboxes.FirstOrDefault(m => string.Equals(m.Role, folder, StringComparison.OrdinalIgnoreCase))
        ?? mailboxes.FirstOrDefault(m => string.Equals(m.Name, folder, StringComparison.OrdinalIgnoreCase))
        ?? mailboxes.FirstOrDefault(m => string.Equals(m.Id, folder, StringComparison.Ordinal));

    private static JmapMailbox? FindMailboxByRole(IReadOnlyList<JmapMailbox> mailboxes, string role) =>
        mailboxes.FirstOrDefault(m => string.Equals(m.Role, role, StringComparison.OrdinalIgnoreCase))
        ?? mailboxes.FirstOrDefault(m => string.Equals(m.Name, role, StringComparison.OrdinalIgnoreCase));

    private static MailMessageSummary ParseSummary(JsonElement el, Dictionary<string, string> mailboxNames)
    {
        var id = el.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
        var threadId = el.TryGetProperty("threadId", out var tidEl) && tidEl.ValueKind == JsonValueKind.String ? tidEl.GetString() : null;
        var subject = el.TryGetProperty("subject", out var subEl) && subEl.ValueKind == JsonValueKind.String ? subEl.GetString() ?? "(no subject)" : "(no subject)";
        var fromList = ReadAddressList(el, "from");
        var from = fromList.Count > 0 ? fromList[0] : "";
        var to = ReadAddressList(el, "to");
        DateTimeOffset? date = el.TryGetProperty("receivedAt", out var dEl) && dEl.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(dEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed.ToUniversalTime()
            : null;
        var preview = el.TryGetProperty("preview", out var pEl) && pEl.ValueKind == JsonValueKind.String ? pEl.GetString() : null;

        var isRead = false;
        var isFlagged = false;
        if (el.TryGetProperty("keywords", out var kw) && kw.ValueKind == JsonValueKind.Object)
        {
            isRead = kw.TryGetProperty("$seen", out var s) && s.ValueKind == JsonValueKind.True;
            isFlagged = kw.TryGetProperty("$flagged", out var f) && f.ValueKind == JsonValueKind.True;
        }

        var folders = new List<string>();
        if (el.TryGetProperty("mailboxIds", out var mbs) && mbs.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in mbs.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.True)
                    folders.Add(mailboxNames.TryGetValue(prop.Name, out var name) ? name : prop.Name);
            }
        }

        return new MailMessageSummary(id, threadId, subject, from, to, date, preview, isRead, isFlagged, folders);
    }

    private static IReadOnlyList<string> ReadAddressList(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var arr) || arr.ValueKind != JsonValueKind.Array) return [];
        var list = new List<string>();
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var email = item.TryGetProperty("email", out var em) && em.ValueKind == JsonValueKind.String ? em.GetString() : null;
            var name = item.TryGetProperty("name", out var nm) && nm.ValueKind == JsonValueKind.String ? nm.GetString() : null;
            if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(email))
                list.Add($"{name} <{email}>");
            else if (!string.IsNullOrWhiteSpace(email))
                list.Add(email);
        }
        return list;
    }

    private static string ReadBodyParts(JsonElement el, string prop, JsonElement bodyValues)
    {
        if (!el.TryGetProperty(prop, out var arr) || arr.ValueKind != JsonValueKind.Array || bodyValues.ValueKind != JsonValueKind.Object)
            return "";
        var sb = new StringBuilder();
        foreach (var part in arr.EnumerateArray())
        {
            var partId = part.TryGetProperty("partId", out var pid) ? pid.GetString() : null;
            if (partId is not null && bodyValues.TryGetProperty(partId, out var valObj)
                && valObj.TryGetProperty("value", out var val) && val.ValueKind == JsonValueKind.String)
            {
                if (sb.Length > 0) sb.AppendLine();
                sb.Append(val.GetString());
            }
        }
        return sb.ToString();
    }
}
