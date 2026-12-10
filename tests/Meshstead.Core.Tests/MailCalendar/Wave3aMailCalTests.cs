using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Meshstead.Jobs;
using Meshstead.MailCalendar;
using Shouldly;

namespace Meshstead.Core.Tests.MailCalendar;

public sealed class Wave3aMailCalTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handle) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (request.Content is not null)
                Bodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            else
                Bodies.Add("");
            return handle(request);
        }
    }

    [Fact]
    public void mail_access_mode_availability_flags_reflect_account_modes()
    {
        var readOnly = new MailCalAccountSummary("ro", MailCalAccountScope.Personal, null, "a@test", true, false, false, MailAccessMode.ReadOnly);
        var draftOnly = new MailCalAccountSummary("do", MailCalAccountScope.Personal, null, "b@test", true, false, false, MailAccessMode.DraftOnly);
        var full = new MailCalAccountSummary("full", MailCalAccountScope.Personal, null, "c@test", true, false, false, MailAccessMode.Full);

        var roOnly = new MailCalAvailability(true, false, [readOnly]);
        roOnly.CanDraftMail.ShouldBeFalse();
        roOnly.CanSendMail.ShouldBeFalse();

        var doAvail = new MailCalAvailability(true, false, [readOnly, draftOnly]);
        doAvail.CanDraftMail.ShouldBeTrue();
        doAvail.CanSendMail.ShouldBeFalse();

        var fullAvail = new MailCalAvailability(true, false, [readOnly, full]);
        fullAvail.CanDraftMail.ShouldBeTrue();
        fullAvail.CanSendMail.ShouldBeTrue();
    }

    [Fact]
    public void icalendar_codec_omits_method_for_caldav_and_includes_request_for_itip()
    {
        var create = new CalendarEventCreate(
            CalendarId: null,
            Summary: "Design Review",
            Start: new DateTimeOffset(2030, 5, 1, 14, 0, 0, TimeSpan.Zero),
            End: new DateTimeOffset(2030, 5, 1, 15, 0, 0, TimeSpan.Zero),
            AllDay: false,
            Location: "Room A",
            Description: "Review specs",
            Attendees: ["alice@example.com", "bob@example.com"],
            OrganizerEmail: "jeff@example.com");

        var calDavPut = ICalendarCodec.BuildVCalendar(create, "uid-1", DateTimeOffset.UtcNow);
        var unfoldedCalDav = calDavPut.Replace("\r\n ", "", StringComparison.Ordinal);
        unfoldedCalDav.ShouldNotContain("METHOD:");
        unfoldedCalDav.ShouldContain("ORGANIZER:mailto:jeff@example.com");
        unfoldedCalDav.ShouldContain("ATTENDEE;CUTYPE=INDIVIDUAL;ROLE=REQ-PARTICIPANT;PARTSTAT=NEEDS-ACTION;RSVP=TRUE:mailto:alice@example.com");
        unfoldedCalDav.ShouldContain("SEQUENCE:0");
        unfoldedCalDav.ShouldContain("STATUS:CONFIRMED");

        var itip = ICalendarCodec.BuildItipRequest(create, "uid-1", DateTimeOffset.UtcNow);
        itip.ShouldContain("METHOD:REQUEST");
        itip.ShouldContain("ORGANIZER:mailto:jeff@example.com");

        var parsed = ICalendarCodec.ParseEvents(calDavPut, "/cal").Single();
        parsed.Organizer.ShouldBe("jeff@example.com");
        parsed.Attendees.ShouldBe(["alice@example.com", "bob@example.com"]);
    }

    [Fact]
    public void rfc5322_helper_builds_multipart_mixed_when_calendar_invite_present()
    {
        var plain = Rfc5322Helper.BuildMessage("jeff@example.com", new MailDraftRequest(["alice@example.com"], "Hello", "Plain body"));
        plain.ShouldContain("Content-Type: text/plain; charset=utf-8");
        plain.ShouldNotContain("multipart/mixed");

        var inviteMsg = Rfc5322Helper.BuildMessage(
            "jeff@example.com",
            new MailDraftRequest(
                ["alice@example.com"],
                "Invitation: Sync",
                "Join us",
                CalendarInvite: new MailCalendarInvite("BEGIN:VCALENDAR\r\nMETHOD:REQUEST\r\nEND:VCALENDAR\r\n")));
        inviteMsg.ShouldContain("Content-Type: multipart/mixed; boundary=\"meshstead-");
        inviteMsg.ShouldContain("Content-Type: text/calendar; charset=utf-8; method=REQUEST; name=\"invite.ics\"");
        inviteMsg.ShouldContain("Content-Disposition: attachment; filename=\"invite.ics\"");
    }

    [Fact]
    public async Task jmap_send_with_calendar_invite_uses_body_structure_without_text_body()
    {
        StubHandler handler = null!;
        handler = new StubHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/.well-known/jmap")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        username = "jeff@example.com",
                        apiUrl = "https://jmap.example.test/api/",
                        primaryAccounts = new Dictionary<string, string>
                        {
                            ["urn:ietf:params:jmap:mail"] = "acc1",
                            ["urn:ietf:params:jmap:submission"] = "sub1",
                        },
                    }), Encoding.UTF8, "application/json"),
                };
            }

            var bodyText = handler.Bodies.LastOrDefault() ?? "";
            var responses = new List<object>();
            if (!string.IsNullOrEmpty(bodyText))
            {
                using var reqDoc = JsonDocument.Parse(bodyText);
                foreach (var call in reqDoc.RootElement.GetProperty("methodCalls").EnumerateArray())
                {
                    var m = call[0].GetString();
                    var cid = call[2].GetString();
                    if (m == "Mailbox/get")
                        responses.Add(new object[] { "Mailbox/get", new { list = new[] { new { id = "sent1", name = "Sent", role = "sent" }, new { id = "drafts1", name = "Drafts", role = "drafts" } } }, cid! });
                    else if (m == "Identity/get")
                        responses.Add(new object[] { "Identity/get", new { list = new[] { new { id = "id1", email = "jeff@example.com" } } }, cid! });
                    else if (m == "Email/set")
                        responses.Add(new object[] { "Email/set", new { created = new Dictionary<string, object> { ["m1"] = new { id = "email-1", threadId = "th-1" } } }, cid! });
                    else if (m == "EmailSubmission/set")
                        responses.Add(new object[] { "EmailSubmission/set", new { created = new Dictionary<string, object> { ["sub1"] = new { id = "sub-1" } } }, cid! });
                }
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { methodResponses = responses }), Encoding.UTF8, "application/json"),
            };
        });

        using var http = new HttpClient(handler);
        var provider = new JmapMailProvider(http, new Uri("https://jmap.example.test"), "tok");
        var res = await provider.SendMessageAsync(
            new MailDraftRequest(
                ["alice@example.com"],
                "Invitation: Sync",
                "Body",
                CalendarInvite: new MailCalendarInvite("BEGIN:VCALENDAR\r\nEND:VCALENDAR\r\n")),
            CancellationToken.None);

        res.MessageId.ShouldBe("email-1");
        var apiBody = handler.Bodies.Last();
        apiBody.ShouldContain("bodyStructure");
        apiBody.ShouldContain("multipart/mixed");
        apiBody.ShouldContain("text/calendar");
        apiBody.ShouldNotContain("\"textBody\"");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task caldav_create_event_reports_server_handled_invites_from_dav_or_schedule_tag(bool autoSchedule)
    {
        StubHandler handler = null!;
        handler = new StubHandler(req =>
        {
            if (req.Method.Method == "PROPFIND" && req.RequestUri!.AbsolutePath == "/.well-known/caldav")
            {
                var resp = new HttpResponseMessage((HttpStatusCode)207)
                {
                    Content = new StringContent("""
                        <d:multistatus xmlns:d="DAV:">
                          <d:response><d:propstat><d:prop><d:current-user-principal><d:href>/principals/jeff/</d:href></d:current-user-principal></d:prop></d:propstat></d:response>
                        </d:multistatus>
                        """, Encoding.UTF8, "application/xml"),
                };
                if (autoSchedule) resp.Headers.TryAddWithoutValidation("DAV", "1, 2, calendar-access, calendar-auto-schedule");
                return resp;
            }
            if (req.Method.Method == "PROPFIND" && req.RequestUri!.AbsolutePath == "/principals/jeff/")
            {
                return new HttpResponseMessage((HttpStatusCode)207)
                {
                    Content = new StringContent("""
                        <d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">
                          <d:response><d:propstat><d:prop>
                            <c:calendar-home-set><d:href>/calendars/jeff/</d:href></c:calendar-home-set>
                            <c:calendar-user-address-set><d:href>mailto:jeff@example.com</d:href></c:calendar-user-address-set>
                          </d:prop></d:propstat></d:response>
                        </d:multistatus>
                        """, Encoding.UTF8, "application/xml"),
                };
            }
            if (req.Method.Method == "PROPFIND" && req.RequestUri!.AbsolutePath == "/calendars/jeff/")
            {
                return new HttpResponseMessage((HttpStatusCode)207)
                {
                    Content = new StringContent("""
                        <d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">
                          <d:response>
                            <d:href>/calendars/jeff/work/</d:href>
                            <d:propstat><d:prop><d:resourcetype><d:collection/><c:calendar/></d:resourcetype><d:displayname>Work</d:displayname></d:prop></d:propstat>
                          </d:response>
                        </d:multistatus>
                        """, Encoding.UTF8, "application/xml"),
                };
            }
            var putResp = new HttpResponseMessage(HttpStatusCode.Created);
            putResp.Headers.ETag = new EntityTagHeaderValue("\"e1\"");
            if (autoSchedule) putResp.Headers.TryAddWithoutValidation("Schedule-Tag", "\"s1\"");
            return putResp;
        });

        using var http = new HttpClient(handler);
        var caldav = new CalDavProvider(http, new Uri("https://cal.example.test"), "jeff", "pw", accountAddress: "jeff@example.com");
        var ev = await caldav.CreateEventAsync(
            new CalendarEventCreate(
                null,
                "Team Sync",
                new DateTimeOffset(2030, 5, 1, 14, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2030, 5, 1, 15, 0, 0, TimeSpan.Zero),
                Attendees: ["alice@example.com"]),
            CancellationToken.None);

        ev.ServerHandledInvites.ShouldBe(autoSchedule);
        ev.Organizer.ShouldBe("jeff@example.com");
    }

    [Fact]
    public async Task google_oauth_token_source_persists_rotated_refresh_token()
    {
        MailCalSecretPayload? saved = null;
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                {
                  "access_token": "new-access",
                  "refresh_token": "rotated-refresh",
                  "expires_in": 3600
                }
                """, Encoding.UTF8, "application/json"),
        });

        using var http = new HttpClient(handler);
        var source = new GoogleOAuthTokenSource(
            http,
            new MailCalSecretPayload(null, null, "expired", "old-refresh", "cid", "csec", DateTimeOffset.UtcNow.AddMinutes(-5)),
            TimeProvider.System,
            (updated, _) =>
            {
                saved = updated;
                return Task.CompletedTask;
            });

        var token = await source.GetAccessTokenAsync(forceRefresh: false, CancellationToken.None);
        token.ShouldBe("new-access");
        saved.ShouldNotBeNull();
        saved!.RefreshToken.ShouldBe("rotated-refresh");
    }

    [Fact]
    public void job_input_validation_enforces_limits()
    {
        JobInputValidation.ValidateName("  Morning Brief  ").Name.ShouldBe("Morning Brief");
        JobInputValidation.ValidateName(" ").Refusal.ShouldNotBeNull();
        JobInputValidation.ValidateName(new string('a', 81)).Refusal.ShouldNotBeNull();
        JobInputValidation.ValidateName("Bad\u202Ename").Refusal.ShouldNotBeNull();

        JobInputValidation.ValidateInstruction("Do work", required: true).Instruction.ShouldBe("Do work");
        JobInputValidation.ValidateInstruction("", required: true).Refusal.ShouldNotBeNull();
        JobInputValidation.ValidateInstruction(new string('x', 4001), required: true).Refusal.ShouldNotBeNull();
    }
}
