using System.Net;
using System.Text;
using Meshstead.MailCalendar;

namespace Meshstead.Core.Tests.MailCalendar;

public class CalDavProviderTests
{
    private sealed class StubHttpHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> handler) : HttpMessageHandler
    {
        public List<(string Method, string Path, string? IfMatch, string? IfNoneMatch, string? Auth)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is not null ? await request.Content.ReadAsStringAsync(cancellationToken) : null;
            Requests.Add((
                request.Method.Method,
                request.RequestUri!.AbsolutePath,
                request.Headers.TryGetValues("If-Match", out var im) ? string.Join(",", im) : null,
                request.Headers.TryGetValues("If-None-Match", out var inm) ? string.Join(",", inm) : null,
                request.Headers.Authorization?.Scheme));
            return handler(request, body);
        }
    }

    [Fact]
    public void icalendar_codec_parses_folded_lines_all_day_dates_escapes_and_preserves_extra_properties_on_update()
    {
        const string ics =
            "BEGIN:VCALENDAR\r\n" +
            "VERSION:2.0\r\n" +
            "BEGIN:VEVENT\r\n" +
            "UID:ev-100\r\n" +
            "DTSTART:20261204T140000Z\r\n" +
            "DURATION:PT1H30M\r\n" +
            "SUMMARY:Design\\, Review\\; Session\r\n" +
            "DESCRIPTION:Line 1\\nLine \r\n" +
            " 2\r\n" +
            "LOCATION:Room 4B\r\n" +
            "RRULE:FREQ=WEEKLY\r\n" +
            "ATTENDEE:mailto:bob@example.com\r\n" +
            "END:VEVENT\r\n" +
            "BEGIN:VEVENT\r\n" +
            "UID:ev-allday\r\n" +
            "DTSTART;VALUE=DATE:20261225\r\n" +
            "SUMMARY:Holiday\r\n" +
            "END:VEVENT\r\n" +
            "END:VCALENDAR\r\n";

        var events = ICalendarCodec.ParseEvents(ics, "/cal/work/", "\"etag-1\"");
        events.Count.ShouldBe(2);

        var first = events[0];
        first.Uid.ShouldBe("ev-100");
        first.Summary.ShouldBe("Design, Review; Session");
        first.Description.ShouldBe("Line 1\nLine 2");
        first.Location.ShouldBe("Room 4B");
        first.End.ShouldBe(first.Start.AddMinutes(90));
        first.Attendees.ShouldBe(["bob@example.com"]);
        first.Etag.ShouldBe("\"etag-1\"");

        var allDay = events[1];
        allDay.AllDay.ShouldBeTrue();
        allDay.Start.ShouldBe(new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero));
        allDay.End.ShouldBe(new DateTimeOffset(2026, 12, 26, 0, 0, 0, TimeSpan.Zero));

        var singleIcs = ICalendarCodec.BuildVCalendar(
            new CalendarEventCreate("/cal/work/", "Sync", first.Start, first.End, false, "HQ", "Notes"),
            "ev-100",
            first.Start)
            .Replace("END:VEVENT", "RRULE:FREQ=WEEKLY\r\nEND:VEVENT", StringComparison.Ordinal);
        var updatedIcs = ICalendarCodec.ApplyUpdate(
            singleIcs,
            first,
            new CalendarEventUpdate("ev-100", Summary: "Updated Sync"),
            first.Start.AddMinutes(5));
        updatedIcs.ShouldContain("RRULE:FREQ=WEEKLY");
        updatedIcs.ShouldContain("SUMMARY:Updated Sync");
        ICalendarCodec.ParseEvents(updatedIcs, "/cal/work/").ShouldHaveSingleItem().Summary.ShouldBe("Updated Sync");
    }

    [Fact]
    public async Task caldav_discovers_calendars_lists_events_creates_and_updates_with_etag()
    {
        var storedIcs = "";
        var etag = "\"v1\"";
        var stub = new StubHttpHandler((req, body) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method.Method == "PROPFIND" && path == "/.well-known/caldav")
            {
                return XmlMultiStatus("""
                    <d:multistatus xmlns:d="DAV:">
                      <d:response>
                        <d:propstat><d:prop><d:current-user-principal><d:href>/principals/alice/</d:href></d:current-user-principal></d:prop></d:propstat>
                      </d:response>
                    </d:multistatus>
                    """);
            }
            if (req.Method.Method == "PROPFIND" && path == "/principals/alice/")
            {
                return XmlMultiStatus("""
                    <d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">
                      <d:response>
                        <d:propstat><d:prop><c:calendar-home-set><d:href>/calendars/alice/</d:href></c:calendar-home-set></d:prop></d:propstat>
                      </d:response>
                    </d:multistatus>
                    """);
            }
            if (req.Method.Method == "PROPFIND" && path == "/calendars/alice/")
            {
                return XmlMultiStatus("""
                    <d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">
                      <d:response>
                        <d:href>/calendars/alice/personal/</d:href>
                        <d:propstat>
                          <d:prop>
                            <d:displayname>Personal</d:displayname>
                            <d:resourcetype><d:collection /><c:calendar /></d:resourcetype>
                          </d:prop>
                        </d:propstat>
                      </d:response>
                    </d:multistatus>
                    """);
            }
            if (req.Method.Method == "REPORT" && path == "/calendars/alice/personal/")
            {
                var uid = body!.Contains("ev-created", StringComparison.Ordinal) || !string.IsNullOrEmpty(storedIcs)
                    ? ICalendarCodec.ParseEvents(storedIcs, path).FirstOrDefault()?.Uid ?? "ev-1"
                    : "ev-1";
                var data = !string.IsNullOrEmpty(storedIcs)
                    ? storedIcs
                    : "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VEVENT\r\nUID:ev-1\r\nDTSTART:20261204T100000Z\r\nDTEND:20261204T110000Z\r\nSUMMARY:Dentist\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";
                return XmlMultiStatus($$"""
                    <d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">
                      <d:response>
                        <d:href>/calendars/alice/personal/{{uid}}.ics</d:href>
                        <d:propstat>
                          <d:prop>
                            <d:getetag>{{etag}}</d:getetag>
                            <c:calendar-data><![CDATA[{{data}}]]></c:calendar-data>
                          </d:prop>
                        </d:propstat>
                      </d:response>
                    </d:multistatus>
                    """);
            }
            if (req.Method == HttpMethod.Put && path.StartsWith("/calendars/alice/personal/", StringComparison.Ordinal))
            {
                storedIcs = body!;
                etag = "\"v2\"";
                var resp = new HttpResponseMessage(HttpStatusCode.Created);
                resp.Headers.TryAddWithoutValidation("ETag", etag);
                return resp;
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(stub);
        var caldav = new CalDavProvider(http, new Uri("https://cal.example.com"), "alice", "cal-pass");

        var verify = await caldav.VerifyAsync(CancellationToken.None);
        verify.Ok.ShouldBeTrue();

        var cals = await caldav.ListCalendarsAsync(CancellationToken.None);
        cals.ShouldHaveSingleItem().Name.ShouldBe("Personal");

        var start = new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero);
        var events = await caldav.ListEventsAsync(null, start, start.AddDays(2), "Dentist", 10, CancellationToken.None);
        events.ShouldHaveSingleItem().Summary.ShouldBe("Dentist");

        var created = await caldav.CreateEventAsync(
            new CalendarEventCreate(null, "Coffee Chat", start.AddHours(14), start.AddHours(15), Location: "Cafe"),
            CancellationToken.None);
        created.Summary.ShouldBe("Coffee Chat");
        stub.Requests.Any(r => r.Method == "PUT" && r.IfNoneMatch == "*").ShouldBeTrue();

        var updated = await caldav.UpdateEventAsync(
            new CalendarEventUpdate(created.Uid, Summary: "Coffee Rescheduled"),
            CancellationToken.None);
        updated.Summary.ShouldBe("Coffee Rescheduled");
        stub.Requests.Any(r => r.Method == "PUT" && r.IfMatch == "\"v2\"").ShouldBeTrue();
        stub.Requests.All(r => r.Auth == "Basic").ShouldBeTrue();
    }

    [Theory]
    [InlineData("alice@example.com\r\nSUMMARY:Injected")]
    [InlineData("alice@example.com\nATTENDEE:mailto:evil@b.test")]
    [InlineData("alice@example.com\0")]
    public void icalendar_codec_rejects_control_characters_in_attendee_and_uid(string malicious)
    {
        var start = new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);
        Should.Throw<MailCalProviderException>(() => ICalendarCodec.BuildVCalendar(
            new CalendarEventCreate(null, "Meeting", start, start.AddHours(1), Attendees: [malicious]),
            "safe-uid-1",
            start));

        Should.Throw<MailCalProviderException>(() => ICalendarCodec.BuildVCalendar(
            new CalendarEventCreate(null, "Meeting", start, start.AddHours(1)),
            malicious,
            start));
    }

    [Fact]
    public async Task caldav_escapes_uid_to_prevent_path_traversal_on_fallback_get()
    {
        var seenUris = new List<Uri>();
        var handler = new PathCaptureHandler(seenUris);
        var caldav = new CalDavProvider(
            new HttpClient(handler),
            new Uri("https://cal.example/dav/"),
            "user",
            "pass",
            defaultCalendarId: "/dav/calendars/work/");

        var safe = caldav.SafeEventUri(new Uri("https://cal.example/dav/calendars/work/"), "../secret/item?a=1#frag");
        safe.Scheme.ShouldBe("https");
        safe.Host.ShouldBe("cal.example");
        safe.AbsoluteUri.ShouldBe("https://cal.example/dav/calendars/work/..%2Fsecret%2Fitem%3Fa%3D1%23frag.ics");

        // Trigger UpdateEventAsync where REPORT returns empty so it exercises the fallback GET with traversal UID.
        await caldav.UpdateEventAsync(
            new CalendarEventUpdate("../secret/ev1", CalendarId: "/dav/calendars/work/", Summary: "Patched"),
            CancellationToken.None);

        var icsUris = seenUris.Where(u => u.AbsoluteUri.EndsWith(".ics", StringComparison.Ordinal)).ToList();
        icsUris.Count.ShouldBe(2); // fallback GET + update PUT
        icsUris.ShouldAllBe(u => u.AbsoluteUri == "https://cal.example/dav/calendars/work/..%2Fsecret%2Fev1.ics");
    }

    private sealed class PathCaptureHandler(List<Uri> seenUris) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            seenUris.Add(request.RequestUri!);
            if (request.Method.Method == "REPORT")
            {
                return Task.FromResult(XmlMultiStatus("""
                    <?xml version="1.0" encoding="utf-8" ?>
                    <d:multistatus xmlns:d="DAV:" />
                    """));
            }
            if (request.Method == HttpMethod.Get)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        BEGIN:VCALENDAR
                        VERSION:2.0
                        BEGIN:VEVENT
                        UID:../secret/ev1
                        DTSTART:20260601T100000Z
                        DTEND:20260601T110000Z
                        SUMMARY:Original
                        END:VEVENT
                        END:VCALENDAR
                        """, Encoding.UTF8, "text/calendar")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        }
    }

    private static HttpResponseMessage XmlMultiStatus(string xml) =>
        new((HttpStatusCode)207) { Content = new StringContent(xml.Trim(), Encoding.UTF8, "application/xml") };
}
