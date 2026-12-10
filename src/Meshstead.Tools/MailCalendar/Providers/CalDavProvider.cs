using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Xml.Linq;

namespace Meshstead.MailCalendar;

/// <summary>
/// Standards-first CalDAV (RFC 4791 + RFC 5545 iCalendar) calendar client over <see cref="HttpClient"/> and
/// <see cref="System.Xml.Linq"/> (zero external dependencies).
/// </summary>
public sealed class CalDavProvider : ICalendarProvider
{
    private static readonly XNamespace DavNs = "DAV:";
    private static readonly XNamespace CalDavNs = "urn:ietf:params:xml:ns:caldav";
    private static readonly HttpMethod PropfindMethod = new("PROPFIND");
    private static readonly HttpMethod ReportMethod = new("REPORT");

    private readonly HttpClient _http;
    private readonly Uri _baseUri;
    private readonly AuthenticationHeaderValue _auth;
    private readonly string? _defaultCalendarId;
    private readonly string? _username;
    private readonly string? _accountAddress;
    private bool _discoveredAutoSchedule;
    private string? _discoveredOrganizerAddress;

    public CalDavProvider(
        HttpClient http,
        Uri baseUri,
        string? username,
        string secret,
        bool useBearer = false,
        string? defaultCalendarId = null,
        string? accountAddress = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _baseUri = baseUri ?? throw new ArgumentNullException(nameof(baseUri));
        _defaultCalendarId = defaultCalendarId;
        _username = string.IsNullOrWhiteSpace(username) ? null : username.Trim();
        _accountAddress = string.IsNullOrWhiteSpace(accountAddress) ? null : accountAddress.Trim();
        if (useBearer || string.IsNullOrWhiteSpace(username))
        {
            _auth = new AuthenticationHeaderValue("Bearer", secret);
        }
        else
        {
            var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{secret}"));
            _auth = new AuthenticationHeaderValue("Basic", token);
        }
    }

    public async Task<ProviderVerifyResult> VerifyAsync(CancellationToken ct)
    {
        try
        {
            var calendars = await ListCalendarsAsync(ct);
            var label = calendars.Count > 0 ? $"{calendars.Count} calendar(s)" : "CalDAV";
            return new ProviderVerifyResult(true, label, null);
        }
        catch (MailCalProviderException ex)
        {
            return new ProviderVerifyResult(false, null, ex.Message);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return new ProviderVerifyResult(false, null, "Could not connect to the CalDAV server.");
        }
    }

    public async Task<IReadOnlyList<CalendarSummary>> ListCalendarsAsync(CancellationToken ct)
    {
        var homeUri = await DiscoverCalendarHomeAsync(ct);
        const string propfindBody = """
            <?xml version="1.0" encoding="utf-8" ?>
            <d:propfind xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">
              <d:prop>
                <d:displayname />
                <d:resourcetype />
                <c:supported-calendar-component-set />
              </d:prop>
            </d:propfind>
            """;

        using var resp = await SendDavAsync(PropfindMethod, homeUri, propfindBody, "application/xml; charset=utf-8", depth: "1", ct);
        var xml = await ReadXmlAsync(resp, ct);

        var calendars = new List<CalendarSummary>();
        foreach (var response in xml.Descendants(DavNs + "response"))
        {
            var href = response.Element(DavNs + "href")?.Value?.Trim();
            if (string.IsNullOrWhiteSpace(href)) continue;
            if (!Uri.TryCreate(homeUri, href, out var calUri)) continue;
            if (!IsSameOrigin(calUri)) continue;

            var prop = response.Descendants(DavNs + "prop").FirstOrDefault();
            if (prop is null) continue;
            var resType = prop.Element(DavNs + "resourcetype");
            if (resType?.Element(CalDavNs + "calendar") is null) continue;

            var name = prop.Element(DavNs + "displayname")?.Value?.Trim();
            if (string.IsNullOrWhiteSpace(name)) name = calUri.AbsolutePath.TrimEnd('/').Split('/').LastOrDefault() ?? "Calendar";

            var id = calUri.AbsolutePath;
            var isPrimary = (!string.IsNullOrWhiteSpace(_defaultCalendarId) && string.Equals(id, _defaultCalendarId, StringComparison.OrdinalIgnoreCase))
                || calendars.Count == 0;
            calendars.Add(new CalendarSummary(id, name, isPrimary, ReadOnly: false));
        }
        return calendars;
    }

    public async Task<IReadOnlyList<CalendarEventItem>> ListEventsAsync(
        string? calendarId,
        DateTimeOffset start,
        DateTimeOffset end,
        string? query,
        int limit,
        CancellationToken ct)
    {
        var calUri = await ResolveCalendarUriAsync(calendarId, ct);
        var startStr = start.ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var endStr = end.ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

        var reportBody = $$"""
            <?xml version="1.0" encoding="utf-8" ?>
            <c:calendar-query xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">
              <d:prop>
                <d:getetag />
                <c:calendar-data />
              </d:prop>
              <c:filter>
                <c:comp-filter name="VCALENDAR">
                  <c:comp-filter name="VEVENT">
                    <c:time-range start="{{startStr}}" end="{{endStr}}" />
                  </c:comp-filter>
                </c:comp-filter>
              </c:filter>
            </c:calendar-query>
            """;

        using var resp = await SendDavAsync(ReportMethod, calUri, reportBody, "application/xml; charset=utf-8", depth: "1", ct);
        var xml = await ReadXmlAsync(resp, ct);

        var list = new List<CalendarEventItem>();
        foreach (var response in xml.Descendants(DavNs + "response"))
        {
            var etag = response.Descendants(DavNs + "getetag").FirstOrDefault()?.Value?.Trim();
            var data = response.Descendants(CalDavNs + "calendar-data").FirstOrDefault()?.Value;
            if (string.IsNullOrWhiteSpace(data)) continue;

            foreach (var ev in ICalendarCodec.ParseEvents(data, calUri.AbsolutePath, etag))
            {
                if (!string.IsNullOrWhiteSpace(query))
                {
                    var match = ev.Summary.Contains(query, StringComparison.OrdinalIgnoreCase)
                        || (ev.Location?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
                        || (ev.Description?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);
                    if (!match) continue;
                }
                list.Add(ev);
            }
        }

        return [.. list.OrderBy(e => e.Start).Take(Math.Clamp(limit, 1, 200))];
    }

    public async Task<CalendarEventItem> CreateEventAsync(CalendarEventCreate create, CancellationToken ct)
    {
        var calUri = await ResolveCalendarUriAsync(create.CalendarId, ct);
        var uid = $"{Guid.NewGuid():N}@meshstead.local";
        var effectiveCreate = create;
        if (create.Attendees is { Count: > 0 } && string.IsNullOrWhiteSpace(create.OrganizerEmail))
        {
            var organizer = ResolveOrganizerEmail();
            if (!string.IsNullOrWhiteSpace(organizer))
                effectiveCreate = create with { OrganizerEmail = organizer };
        }
        var ics = ICalendarCodec.BuildVCalendar(effectiveCreate, uid, DateTimeOffset.UtcNow);
        var itemUri = SafeEventUri(calUri, uid);

        using var req = new HttpRequestMessage(HttpMethod.Put, itemUri)
        {
            Content = new StringContent(ics, Encoding.UTF8, "text/calendar"),
        };
        req.Headers.Authorization = _auth;
        req.Headers.TryAddWithoutValidation("If-None-Match", "*");
        using var resp = await _http.SendAsync(req, ct);
        CheckAuthAndStatus(resp, "create calendar event");

        var hasScheduleTag = resp.Headers.Contains("Schedule-Tag");
        var serverHandledInvites = effectiveCreate.Attendees is { Count: > 0 }
            && (_discoveredAutoSchedule || hasScheduleTag || HasAutoScheduleDavHeader(resp));
        var etag = resp.Headers.ETag?.Tag;
        var parsed = ICalendarCodec.ParseEvents(ics, calUri.AbsolutePath, etag).First();
        return parsed with { ServerHandledInvites = serverHandledInvites };
    }

    public async Task<CalendarEventItem> UpdateEventAsync(CalendarEventUpdate update, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(update.Uid))
            throw new MailCalProviderException("Event uid is required.");

        var calUri = await ResolveCalendarUriAsync(update.CalendarId, ct);
        var (itemUri, existingIcs, existingEtag) = await FindEventResourceByUidAsync(calUri, update.Uid.Trim(), ct);
        var parsed = ICalendarCodec.ParseEvents(existingIcs, calUri.AbsolutePath, existingEtag).FirstOrDefault()
            ?? throw new MailCalProviderException($"Event '{update.Uid}' could not be parsed.");

        var updatedIcs = ICalendarCodec.ApplyUpdate(existingIcs, parsed, update, DateTimeOffset.UtcNow);
        using var req = new HttpRequestMessage(HttpMethod.Put, itemUri)
        {
            Content = new StringContent(updatedIcs, Encoding.UTF8, "text/calendar"),
        };
        req.Headers.Authorization = _auth;
        if (!string.IsNullOrWhiteSpace(existingEtag))
            req.Headers.TryAddWithoutValidation("If-Match", existingEtag);

        using var resp = await _http.SendAsync(req, ct);
        CheckAuthAndStatus(resp, "update calendar event");

        var newEtag = resp.Headers.ETag?.Tag ?? existingEtag;
        return ICalendarCodec.ParseEvents(updatedIcs, calUri.AbsolutePath, newEtag).First();
    }

    private async Task<Uri> DiscoverCalendarHomeAsync(CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(_defaultCalendarId) && _defaultCalendarId.StartsWith('/'))
        {
            // If configured directly with a calendar path, parent or direct probe still works; try standard discovery first.
        }

        const string principalPropfind = """
            <?xml version="1.0" encoding="utf-8" ?>
            <d:propfind xmlns:d="DAV:">
              <d:prop>
                <d:current-user-principal />
              </d:prop>
            </d:propfind>
            """;

        Uri? principalUri = null;
        foreach (var path in new[] { "/.well-known/caldav", "/" })
        {
            var probe = new Uri(_baseUri, path);
            try
            {
                using var resp = await SendDavFollowingSameOriginAsync(PropfindMethod, probe, principalPropfind, "0", ct);
                if (HasAutoScheduleDavHeader(resp)) _discoveredAutoSchedule = true;
                if (!resp.IsSuccessStatusCode && (int)resp.StatusCode != 207) continue;
                var xml = await ReadXmlAsync(resp, ct);
                var href = xml.Descendants(DavNs + "current-user-principal")
                    .Descendants(DavNs + "href")
                    .FirstOrDefault()?.Value?.Trim();
                if (!string.IsNullOrWhiteSpace(href) && Uri.TryCreate(probe, href, out var resolved) && IsSameOrigin(resolved))
                {
                    principalUri = resolved;
                    break;
                }
            }
            catch (MailCalProviderException)
            {
                throw;
            }
            catch
            {
                // Try next discovery URL.
            }
        }

        if (principalUri is null)
            return new Uri(_baseUri, "/");

        const string homePropfind = """
            <?xml version="1.0" encoding="utf-8" ?>
            <d:propfind xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">
              <d:prop>
                <c:calendar-home-set />
                <c:calendar-user-address-set />
                <c:schedule-outbox-URL />
              </d:prop>
            </d:propfind>
            """;
        using var homeResp = await SendDavFollowingSameOriginAsync(PropfindMethod, principalUri, homePropfind, "0", ct);
        if (HasAutoScheduleDavHeader(homeResp)) _discoveredAutoSchedule = true;
        var homeXml = await ReadXmlAsync(homeResp, ct);
        var userAddr = homeXml.Descendants(CalDavNs + "calendar-user-address-set")
            .Descendants(DavNs + "href")
            .Select(x => x.Value?.Trim())
            .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v) && v.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(userAddr))
            _discoveredOrganizerAddress = userAddr[7..].Trim();
        var outboxHref = homeXml.Descendants(CalDavNs + "schedule-outbox-URL")
            .Descendants(DavNs + "href")
            .FirstOrDefault()?.Value?.Trim();
        if (!string.IsNullOrWhiteSpace(outboxHref) && !_discoveredAutoSchedule)
        {
            // Keep explicit auto-schedule signal based on DAV header / Schedule-Tag, while surfacing principal user address.
        }
        var homeHref = homeXml.Descendants(CalDavNs + "calendar-home-set")
            .Descendants(DavNs + "href")
            .FirstOrDefault()?.Value?.Trim();

        if (!string.IsNullOrWhiteSpace(homeHref) && Uri.TryCreate(principalUri, homeHref, out var homeUri) && IsSameOrigin(homeUri))
            return homeUri;

        return principalUri;
    }

    private string? ResolveOrganizerEmail()
    {
        if (!string.IsNullOrWhiteSpace(_accountAddress) && _accountAddress.Contains('@', StringComparison.Ordinal))
            return _accountAddress;
        if (!string.IsNullOrWhiteSpace(_discoveredOrganizerAddress) && _discoveredOrganizerAddress.Contains('@', StringComparison.Ordinal))
            return _discoveredOrganizerAddress;
        if (!string.IsNullOrWhiteSpace(_username) && _username.Contains('@', StringComparison.Ordinal))
            return _username;
        return null;
    }

    private static bool HasAutoScheduleDavHeader(HttpResponseMessage resp)
    {
        if (!resp.Headers.TryGetValues("DAV", out var values)) return false;
        foreach (var raw in values)
        {
            if (raw.Contains("calendar-auto-schedule", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private async Task<Uri> ResolveCalendarUriAsync(string? calendarId, CancellationToken ct)
    {
        var requested = !string.IsNullOrWhiteSpace(calendarId) ? calendarId.Trim() : _defaultCalendarId;
        if (!string.IsNullOrWhiteSpace(requested))
        {
            if (Uri.TryCreate(_baseUri, requested, out var direct) && IsSameOrigin(direct))
                return direct;
        }

        var calendars = await ListCalendarsAsync(ct);
        if (calendars.Count == 0)
            throw new MailCalProviderException("No calendars were found on this CalDAV account.");

        var chosen = !string.IsNullOrWhiteSpace(requested)
            ? calendars.FirstOrDefault(c => string.Equals(c.Id, requested, StringComparison.OrdinalIgnoreCase)
                || string.Equals(c.Name, requested, StringComparison.OrdinalIgnoreCase))
            : calendars.FirstOrDefault(c => c.IsPrimary) ?? calendars[0];

        if (chosen is null)
            throw new MailCalProviderException($"Calendar '{requested}' was not found on this CalDAV account.");

        return new Uri(_baseUri, chosen.Id);
    }

    private async Task<(Uri ItemUri, string Ics, string? Etag)> FindEventResourceByUidAsync(Uri calendarUri, string uid, CancellationToken ct)
    {
        var safeUid = System.Security.SecurityElement.Escape(uid) ?? uid;
        var reportBody = $$"""
            <?xml version="1.0" encoding="utf-8" ?>
            <c:calendar-query xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">
              <d:prop>
                <d:getetag />
                <c:calendar-data />
              </d:prop>
              <c:filter>
                <c:comp-filter name="VCALENDAR">
                  <c:comp-filter name="VEVENT">
                    <c:prop-filter name="UID">
                      <c:text-match collation="i;octet">{{safeUid}}</c:text-match>
                    </c:prop-filter>
                  </c:comp-filter>
                </c:comp-filter>
              </c:filter>
            </c:calendar-query>
            """;

        using var resp = await SendDavAsync(ReportMethod, calendarUri, reportBody, "application/xml; charset=utf-8", depth: "1", ct);
        var xml = await ReadXmlAsync(resp, ct);

        foreach (var response in xml.Descendants(DavNs + "response"))
        {
            var href = response.Element(DavNs + "href")?.Value?.Trim();
            var etag = response.Descendants(DavNs + "getetag").FirstOrDefault()?.Value?.Trim();
            var data = response.Descendants(CalDavNs + "calendar-data").FirstOrDefault()?.Value;
            if (!string.IsNullOrWhiteSpace(href) && !string.IsNullOrWhiteSpace(data)
                && Uri.TryCreate(calendarUri, href, out var itemUri) && IsSameOrigin(itemUri))
            {
                return (itemUri, data, etag);
            }
        }

        // Fallback to direct {escapedUid}.ics GET.
        var fallbackUri = SafeEventUri(calendarUri, uid);
        using var getReq = new HttpRequestMessage(HttpMethod.Get, fallbackUri);
        getReq.Headers.Authorization = _auth;
        using var getResp = await _http.SendAsync(getReq, ct);
        if (!getResp.IsSuccessStatusCode)
            throw new MailCalProviderException($"Calendar event '{uid}' was not found.");
        var ics = await getResp.Content.ReadAsStringAsync(ct);
        return (fallbackUri, ics, getResp.Headers.ETag?.Tag);
    }

    private async Task<HttpResponseMessage> SendDavFollowingSameOriginAsync(HttpMethod method, Uri uri, string body, string depth, CancellationToken ct)
    {
        var current = uri;
        for (var hop = 0; hop <= 2; hop++)
        {
            var resp = await SendDavAsync(method, current, body, "application/xml; charset=utf-8", depth, ct, checkStatus: false);
            if ((int)resp.StatusCode is 301 or 302 or 307 or 308 && resp.Headers.Location is { } loc)
            {
                resp.Dispose();
                var next = loc.IsAbsoluteUri ? loc : new Uri(current, loc);
                if (!IsSameOrigin(next))
                    throw new MailCalProviderException("CalDAV discovery redirected to a different origin.");
                current = next;
                continue;
            }
            CheckAuthAndStatus(resp, "discover CalDAV");
            return resp;
        }
        throw new MailCalProviderException("Too many redirects during CalDAV discovery.");
    }

    private async Task<HttpResponseMessage> SendDavAsync(
        HttpMethod method,
        Uri uri,
        string body,
        string contentType,
        string depth,
        CancellationToken ct,
        bool checkStatus = true)
    {
        using var req = new HttpRequestMessage(method, uri)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/xml"),
        };
        req.Headers.Authorization = _auth;
        req.Headers.TryAddWithoutValidation("Depth", depth);
        var resp = await _http.SendAsync(req, ct);
        if (checkStatus) CheckAuthAndStatus(resp, method.Method);
        return resp;
    }

    private static void CheckAuthAndStatus(HttpResponseMessage resp, string action)
    {
        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            resp.Dispose();
            throw new MailCalProviderException("CalDAV server rejected the credentials.");
        }
        if (!resp.IsSuccessStatusCode && (int)resp.StatusCode != 207)
        {
            var code = (int)resp.StatusCode;
            resp.Dispose();
            throw new MailCalProviderException($"CalDAV server returned HTTP {code} for {action}.");
        }
    }

    private static async Task<XDocument> ReadXmlAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        var text = await resp.Content.ReadAsStringAsync(ct);
        try
        {
            return XDocument.Parse(text);
        }
        catch (Exception)
        {
            throw new MailCalProviderException("CalDAV server returned malformed XML.");
        }
    }

    private bool IsSameOrigin(Uri uri) =>
        uri.Scheme == _baseUri.Scheme && uri.Host == _baseUri.Host && uri.Port == _baseUri.Port;

    internal Uri SafeEventUri(Uri calendarUri, string uid)
    {
        if (string.IsNullOrWhiteSpace(uid))
            throw new MailCalProviderException("Calendar event UID cannot be empty.");
        var escapedUid = Uri.EscapeDataString(uid);
        var eventUri = AppendSegment(calendarUri, $"{escapedUid}.ics");
        var dirPath = calendarUri.AbsolutePath.EndsWith('/') ? calendarUri.AbsolutePath : calendarUri.AbsolutePath + "/";
        if (!IsSameOrigin(eventUri) || !eventUri.AbsolutePath.StartsWith(dirPath, StringComparison.Ordinal))
            throw new MailCalProviderException("Calendar event UID resolved outside the calendar collection.");
        return eventUri;
    }

    private static Uri AppendSegment(Uri directoryUri, string segment)
    {
        var s = directoryUri.ToString();
        if (!s.EndsWith('/')) s += "/";
        return new Uri(s + segment);
    }
}
