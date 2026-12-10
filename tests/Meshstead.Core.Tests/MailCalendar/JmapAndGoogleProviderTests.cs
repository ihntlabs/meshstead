using System.Net;
using System.Text;
using System.Text.Json;
using Meshstead.MailCalendar;

namespace Meshstead.Core.Tests.MailCalendar;

public class JmapAndGoogleProviderTests
{
    private sealed class StubHttpHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> handler) : HttpMessageHandler
    {
        public List<(HttpMethod Method, Uri Uri, string? Auth, string? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is not null ? await request.Content.ReadAsStringAsync(cancellationToken) : null;
            Requests.Add((request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), body));
            return handler(request, body);
        }
    }

    [Fact]
    public async Task jmap_session_redirect_search_read_draft_send_and_arrival_cursor_work()
    {
        var stub = new StubHttpHandler((req, body) =>
        {
            if (req.RequestUri!.AbsolutePath == "/.well-known/jmap")
            {
                var r = new HttpResponseMessage(HttpStatusCode.MovedPermanently);
                r.Headers.Location = new Uri("/jmap/session", UriKind.Relative);
                return r;
            }
            if (req.RequestUri.AbsolutePath == "/jmap/session")
            {
                return JsonOk(new
                {
                    username = "alice@fastmail.com",
                    apiUrl = "https://api.example.com/jmap/api/",
                    primaryAccounts = new Dictionary<string, string>
                    {
                        ["urn:ietf:params:jmap:mail"] = "acc-mail-1",
                        ["urn:ietf:params:jmap:submission"] = "acc-sub-1",
                    },
                });
            }
            if (req.RequestUri.AbsolutePath == "/jmap/api/")
            {
                using var doc = JsonDocument.Parse(body!);
                var calls = doc.RootElement.GetProperty("methodCalls");
                var responses = new List<object>();
                foreach (var call in calls.EnumerateArray())
                {
                    var name = call[0].GetString();
                    var args = call[1];
                    var callId = call[2].GetString();
                    if (name == "Mailbox/get")
                    {
                        responses.Add(new object[]
                        {
                            "Mailbox/get",
                            new
                            {
                                list = new[]
                                {
                                    new { id = "mb-inbox", name = "Inbox", role = "inbox" },
                                    new { id = "mb-drafts", name = "Drafts", role = "drafts" },
                                    new { id = "mb-sent", name = "Sent", role = "sent" },
                                },
                            },
                            callId!,
                        });
                    }
                    else if (name == "Email/query")
                    {
                        responses.Add(new object[]
                        {
                            "Email/query",
                            new { ids = new[] { "M101" } },
                            callId!,
                        });
                    }
                    else if (name == "Email/get")
                    {
                        responses.Add(new object[]
                        {
                            "Email/get",
                            new
                            {
                                list = new[]
                                {
                                    new
                                    {
                                        id = "M101",
                                        threadId = "T99",
                                        mailboxIds = new Dictionary<string, bool> { ["mb-inbox"] = true },
                                        keywords = new Dictionary<string, bool> { ["$flagged"] = true },
                                        subject = "Quarterly Report",
                                        from = new[] { new { name = "Bob", email = "bob@example.com" } },
                                        to = new[] { new { email = "alice@fastmail.com" } },
                                        cc = Array.Empty<object>(),
                                        replyTo = new[] { new { email = "bob@example.com" } },
                                        receivedAt = "2026-12-03T10:15:00Z",
                                        preview = "Please review Q4 numbers.",
                                        textBody = new[] { new { partId = "p1" } },
                                        htmlBody = Array.Empty<object>(),
                                        bodyValues = new Dictionary<string, object>
                                        {
                                            ["p1"] = new { value = "Hello Alice, please review the Q4 numbers." },
                                        },
                                        attachments = new[] { new { name = "q4.pdf", type = "application/pdf", size = 4096 } },
                                    },
                                },
                            },
                            callId!,
                        });
                    }
                    else if (name == "Identity/get")
                    {
                        responses.Add(new object[]
                        {
                            "Identity/get",
                            new { list = new[] { new { id = "id-1", email = "alice@fastmail.com" } } },
                            callId!,
                        });
                    }
                    else if (name == "Email/set")
                    {
                        var create = args.GetProperty("create");
                        var firstKey = create.EnumerateObject().First().Name;
                        responses.Add(new object[]
                        {
                            "Email/set",
                            new
                            {
                                created = new Dictionary<string, object>
                                {
                                    [firstKey] = new { id = "M-NEW-1", threadId = "T-NEW-1" },
                                },
                            },
                            callId!,
                        });
                    }
                    else if (name == "EmailSubmission/set")
                    {
                        responses.Add(new object[]
                        {
                            "EmailSubmission/set",
                            new { created = new Dictionary<string, object> { ["sub1"] = new { id = "S-1" } } },
                            callId!,
                        });
                    }
                }
                return JsonOk(new { methodResponses = responses });
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(stub);
        var jmap = new JmapMailProvider(http, new Uri("https://api.example.com"), "jmap-tok-123");

        var verify = await jmap.VerifyAsync(CancellationToken.None);
        verify.Ok.ShouldBeTrue();
        verify.AccountDisplay.ShouldBe("alice@fastmail.com");

        var search = await jmap.ListMessagesAsync(new MailSearchQuery(Folder: "inbox", UnreadOnly: true), CancellationToken.None);
        var summary = search.ShouldHaveSingleItem();
        summary.Id.ShouldBe("M101");
        summary.Subject.ShouldBe("Quarterly Report");
        summary.IsRead.ShouldBeFalse();
        summary.IsFlagged.ShouldBeTrue();
        summary.Folders.ShouldContain("Inbox");

        var detail = await jmap.ReadMessageAsync("M101", null, CancellationToken.None);
        detail.BodyText.ShouldContain("Q4 numbers");
        detail.Attachments.ShouldHaveSingleItem().Filename.ShouldBe("q4.pdf");

        var draft = await jmap.CreateDraftAsync(new MailDraftRequest(["bob@example.com"], "Re: Q4", "Looks good."), CancellationToken.None);
        draft.IsDraft.ShouldBeTrue();
        draft.MessageId.ShouldBe("M-NEW-1");

        var sent = await jmap.SendMessageAsync(new MailDraftRequest(["bob@example.com"], "Re: Q4", "Sent."), CancellationToken.None);
        sent.IsDraft.ShouldBeFalse();
        sent.MessageId.ShouldBe("M-NEW-1");

        var arrivals = await jmap.ListNewSinceAsync("inbox", null, null, null, null, unreadOnly: true, 10, CancellationToken.None);
        arrivals.Messages.Count.ShouldBe(1);
        arrivals.NextCursor.ShouldNotBeNullOrWhiteSpace();
        stub.Requests.All(r => r.Auth == "Bearer jmap-tok-123").ShouldBeTrue();
    }

    [Fact]
    public async Task jmap_refuses_cross_origin_discovery_redirect()
    {
        var stub = new StubHttpHandler((_, _) =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.Found);
            r.Headers.Location = new Uri("https://evil.example/jmap/session");
            return r;
        });
        using var http = new HttpClient(stub);
        var jmap = new JmapMailProvider(http, new Uri("https://api.example.com"), "secret");

        var res = await jmap.VerifyAsync(CancellationToken.None);
        res.Ok.ShouldBeFalse();
        res.Error!.ShouldContain("different origin");
    }

    [Fact]
    public async Task google_oauth_refreshes_on_401_and_drives_gmail_and_calendar_rest()
    {
        var refreshCalls = 0;
        var persistedToken = "";
        var stub = new StubHttpHandler((req, body) =>
        {
            if (req.RequestUri!.AbsoluteUri == "https://oauth2.googleapis.com/token")
            {
                refreshCalls++;
                return JsonOk(new { access_token = "fresh-access-token", expires_in = 3600 });
            }
            if (req.RequestUri.Host == "gmail.googleapis.com")
            {
                if (req.Headers.Authorization?.Parameter == "stale-access-token")
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);

                if (req.RequestUri.AbsolutePath.EndsWith("/profile", StringComparison.Ordinal))
                    return JsonOk(new { emailAddress = "alice@gmail.com" });
                if (req.RequestUri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal))
                    return JsonOk(new { messages = new[] { new { id = "gm-1" } } });
                if (req.RequestUri.AbsolutePath.EndsWith("/messages/gm-1", StringComparison.Ordinal))
                {
                    var rawText = Convert.ToBase64String(Encoding.UTF8.GetBytes("Hello from Gmail")).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                    return JsonOk(new
                    {
                        id = "gm-1",
                        threadId = "gt-1",
                        labelIds = new[] { "INBOX", "UNREAD" },
                        snippet = "Hello from Gmail",
                        payload = new
                        {
                            mimeType = "text/plain",
                            headers = new[]
                            {
                                new { name = "Subject", value = "Gmail Hello" },
                                new { name = "From", value = "carol@gmail.com" },
                                new { name = "To", value = "alice@gmail.com" },
                                new { name = "Date", value = "Thu, 03 Dec 2026 09:00:00 +0000" },
                            },
                            body = new { data = rawText },
                        },
                    });
                }
                if (req.RequestUri.AbsolutePath.EndsWith("/messages/send", StringComparison.Ordinal))
                    return JsonOk(new { id = "gm-sent-1", threadId = "gt-1" });
            }
            if (req.RequestUri.Host == "www.googleapis.com")
            {
                if (req.RequestUri.AbsolutePath.EndsWith("/calendarList", StringComparison.Ordinal))
                {
                    return JsonOk(new
                    {
                        items = new[] { new { id = "primary", summary = "Alice Primary", primary = true, accessRole = "owner" } },
                    });
                }
                if (req.Method == HttpMethod.Get && req.RequestUri.AbsolutePath.EndsWith("/events", StringComparison.Ordinal))
                {
                    return JsonOk(new
                    {
                        items = new[]
                        {
                            new
                            {
                                id = "gev-1",
                                summary = "Team Sync",
                                location = "Room A",
                                start = new { dateTime = "2026-12-03T15:00:00Z" },
                                end = new { dateTime = "2026-12-03T15:30:00Z" },
                            },
                        },
                    });
                }
                if (req.Method == HttpMethod.Post && req.RequestUri.AbsolutePath.EndsWith("/events", StringComparison.Ordinal))
                {
                    return JsonOk(new
                    {
                        id = "gev-2",
                        summary = "Lunch",
                        start = new { dateTime = "2026-12-03T12:00:00Z" },
                        end = new { dateTime = "2026-12-03T13:00:00Z" },
                    });
                }
                if (req.Method == HttpMethod.Patch && req.RequestUri.AbsolutePath.EndsWith("/events/gev-2", StringComparison.Ordinal))
                {
                    return JsonOk(new
                    {
                        id = "gev-2",
                        summary = "Lunch Updated",
                        start = new { dateTime = "2026-12-03T12:30:00Z" },
                        end = new { dateTime = "2026-12-03T13:30:00Z" },
                    });
                }
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(stub);
        var clock = new ManualTime();
        var now = clock.GetUtcNow();
        var tokens = new GoogleOAuthTokenSource(
            http,
            new MailCalSecretPayload(BearerToken: "stale-access-token", RefreshToken: "rt-1", ClientId: "cid-1", ClientSecret: "csec-1", TokenExpiresAt: now.AddHours(1)),
            clock,
            onRefreshed: (updated, _) => { persistedToken = updated.BearerToken ?? ""; return Task.CompletedTask; });

        var mail = new GoogleMailProvider(tokens);
        var verify = await mail.VerifyAsync(CancellationToken.None);
        verify.Ok.ShouldBeTrue();
        verify.AccountDisplay.ShouldBe("alice@gmail.com");
        refreshCalls.ShouldBe(1);
        persistedToken.ShouldBe("fresh-access-token");

        var msg = await mail.ReadMessageAsync("gm-1", null, CancellationToken.None);
        msg.BodyText.ShouldBe("Hello from Gmail");
        var sent = await mail.SendMessageAsync(new MailDraftRequest(["carol@gmail.com"], "Hi", "Body"), CancellationToken.None);
        sent.MessageId.ShouldBe("gm-sent-1");

        var cal = new GoogleCalendarProvider(tokens);
        var cals = await cal.ListCalendarsAsync(CancellationToken.None);
        cals.ShouldHaveSingleItem().IsPrimary.ShouldBeTrue();

        var events = await cal.ListEventsAsync(null, now, now.AddDays(1), null, 20, CancellationToken.None);
        events.ShouldHaveSingleItem().Summary.ShouldBe("Team Sync");

        var created = await cal.CreateEventAsync(new CalendarEventCreate(null, "Lunch", now.AddHours(2), now.AddHours(3)), CancellationToken.None);
        created.Uid.ShouldBe("gev-2");

        var updated = await cal.UpdateEventAsync(new CalendarEventUpdate("gev-2", Summary: "Lunch Updated"), CancellationToken.None);
        updated.Summary.ShouldBe("Lunch Updated");
    }

    [Fact]
    public async Task google_calendar_create_event_sets_sendUpdates_all_only_when_attendees_present()
    {
        var stub = new StubHttpHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath.EndsWith("/events", StringComparison.Ordinal))
            {
                return JsonOk(new
                {
                    id = "gev-att-1",
                    summary = "Sync",
                    start = new { dateTime = "2026-12-03T12:00:00Z" },
                    end = new { dateTime = "2026-12-03T13:00:00Z" },
                });
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(stub);
        var clock = new ManualTime();
        var now = clock.GetUtcNow();
        var tokens = new GoogleOAuthTokenSource(
            http,
            new MailCalSecretPayload(BearerToken: "valid-token", TokenExpiresAt: now.AddHours(1)),
            clock);
        var cal = new GoogleCalendarProvider(tokens);

        // 1. Valid attendees -> ?sendUpdates=all and trimmed attendees in JSON.
        await cal.CreateEventAsync(
            new CalendarEventCreate(null, "With Attendees", now, now.AddHours(1), Attendees: [" bob@example.com ", "  ", "carol@example.com"]),
            CancellationToken.None);
        var withAtt = stub.Requests[^1];
        withAtt.Method.ShouldBe(HttpMethod.Post);
        withAtt.Uri.PathAndQuery.ShouldBe("/calendar/v3/calendars/primary/events?sendUpdates=all");
        using (var doc = JsonDocument.Parse(withAtt.Body!))
        {
            var att = doc.RootElement.GetProperty("attendees").EnumerateArray().Select(e => e.GetProperty("email").GetString()).ToArray();
            att.ShouldBe(["bob@example.com", "carol@example.com"]);
        }

        // 2. Null attendees -> no ?sendUpdates=all and no attendees property in JSON.
        await cal.CreateEventAsync(
            new CalendarEventCreate(null, "No Attendees", now, now.AddHours(1), Attendees: null),
            CancellationToken.None);
        var noAtt = stub.Requests[^1];
        noAtt.Uri.PathAndQuery.ShouldBe("/calendar/v3/calendars/primary/events");
        using (var doc = JsonDocument.Parse(noAtt.Body!))
        {
            doc.RootElement.TryGetProperty("attendees", out _).ShouldBeFalse();
        }

        // 3. Whitespace-only attendees -> no ?sendUpdates=all and no attendees property in JSON.
        await cal.CreateEventAsync(
            new CalendarEventCreate(null, "Blank Attendees", now, now.AddHours(1), Attendees: [" ", "\t"]),
            CancellationToken.None);
        var blankAtt = stub.Requests[^1];
        blankAtt.Uri.PathAndQuery.ShouldBe("/calendar/v3/calendars/primary/events");
        using (var doc = JsonDocument.Parse(blankAtt.Body!))
        {
            doc.RootElement.TryGetProperty("attendees", out _).ShouldBeFalse();
        }
    }

    private static HttpResponseMessage JsonOk(object payload) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json") };
}
