using System.Globalization;
using System.Text;

namespace Meshstead.MailCalendar;

/// <summary>
/// Pure-C# RFC 5545 iCalendar (<c>VCALENDAR</c>/<c>VEVENT</c>) parser and writer for CalDAV.
/// </summary>
internal static class ICalendarCodec
{
    public static IReadOnlyList<CalendarEventItem> ParseEvents(string ics, string calendarId, string? etag = null)
    {
        var unfolded = UnfoldLines(ics);
        var events = new List<CalendarEventItem>();

        var inEvent = false;
        string? uid = null;
        string summary = "";
        DateTimeOffset? dtStart = null;
        DateTimeOffset? dtEnd = null;
        TimeSpan? duration = null;
        var allDay = false;
        string? location = null;
        string? description = null;
        string? status = null;
        string? organizer = null;
        DateTimeOffset? lastModified = null;
        var attendees = new List<string>();

        foreach (var line in unfolded)
        {
            if (string.Equals(line, "BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                inEvent = true;
                uid = null;
                summary = "";
                dtStart = null;
                dtEnd = null;
                duration = null;
                allDay = false;
                location = null;
                description = null;
                status = null;
                organizer = null;
                lastModified = null;
                attendees.Clear();
                continue;
            }

            if (string.Equals(line, "END:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                if (inEvent && !string.IsNullOrWhiteSpace(uid) && dtStart is { } start)
                {
                    var end = dtEnd ?? (duration is { } d ? start.Add(d) : (allDay ? start.AddDays(1) : start.AddHours(1)));
                    events.Add(new CalendarEventItem(
                        uid,
                        calendarId,
                        summary,
                        start,
                        end,
                        allDay,
                        location,
                        description,
                        status,
                        [.. attendees],
                        etag,
                        lastModified,
                        organizer));
                }
                inEvent = false;
                continue;
            }

            if (!inEvent) continue;
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;

            var propPart = line[..colon];
            var value = line[(colon + 1)..];
            var semi = propPart.IndexOf(';');
            var propName = (semi >= 0 ? propPart[..semi] : propPart).Trim().ToUpperInvariant();
            var paramPart = semi >= 0 ? propPart[(semi + 1)..] : "";

            switch (propName)
            {
                case "UID":
                    uid = value.Trim();
                    break;
                case "SUMMARY":
                    summary = UnescapeText(value);
                    break;
                case "LOCATION":
                    location = UnescapeText(value);
                    break;
                case "DESCRIPTION":
                    description = UnescapeText(value);
                    break;
                case "STATUS":
                    status = value.Trim();
                    break;
                case "ORGANIZER":
                    var orgAddr = value.Trim();
                    if (orgAddr.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) orgAddr = orgAddr[7..];
                    if (orgAddr.Length > 0) organizer = orgAddr;
                    break;
                case "ATTENDEE":
                    var addr = value.Trim();
                    if (addr.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) addr = addr[7..];
                    if (addr.Length > 0) attendees.Add(addr);
                    break;
                case "DTSTART":
                    if (TryParseIcalDateTime(value, paramPart, out var s, out var isDate))
                    {
                        dtStart = s;
                        allDay = isDate;
                    }
                    break;
                case "DTEND":
                    if (TryParseIcalDateTime(value, paramPart, out var e, out _))
                        dtEnd = e;
                    break;
                case "DURATION":
                    if (TryParseDuration(value.Trim(), out var dur))
                        duration = dur;
                    break;
                case "LAST-MODIFIED":
                    if (TryParseIcalDateTime(value, paramPart, out var lm, out _))
                        lastModified = lm;
                    break;
            }
        }

        return events;
    }

    public static string BuildVCalendar(CalendarEventCreate create, string uid, DateTimeOffset nowUtc, string? method = null)
    {
        var sb = new StringBuilder();
        sb.Append("BEGIN:VCALENDAR\r\n");
        sb.Append("VERSION:2.0\r\n");
        sb.Append("PRODID:-//Meshstead//MailCalendar//EN\r\n");
        if (!string.IsNullOrWhiteSpace(method))
            AppendFolded(sb, $"METHOD:{RejectControlChars(method.Trim().ToUpperInvariant(), "METHOD")}");
        sb.Append("BEGIN:VEVENT\r\n");
        AppendFolded(sb, $"UID:{RejectControlChars(uid, "UID")}");
        AppendFolded(sb, $"DTSTAMP:{nowUtc.ToUniversalTime():yyyyMMdd'T'HHmmss'Z'}");
        AppendFolded(sb, $"LAST-MODIFIED:{nowUtc.ToUniversalTime():yyyyMMdd'T'HHmmss'Z'}");
        AppendFolded(sb, "SEQUENCE:0");
        AppendFolded(sb, "STATUS:CONFIRMED");
        if (create.AllDay)
        {
            AppendFolded(sb, $"DTSTART;VALUE=DATE:{create.Start.UtcDateTime:yyyyMMdd}");
            var end = create.End <= create.Start ? create.Start.AddDays(1) : create.End;
            AppendFolded(sb, $"DTEND;VALUE=DATE:{end.UtcDateTime:yyyyMMdd}");
        }
        else
        {
            AppendFolded(sb, $"DTSTART:{create.Start.ToUniversalTime():yyyyMMdd'T'HHmmss'Z'}");
            var end = create.End <= create.Start ? create.Start.AddHours(1) : create.End;
            AppendFolded(sb, $"DTEND:{end.ToUniversalTime():yyyyMMdd'T'HHmmss'Z'}");
        }
        AppendFolded(sb, $"SUMMARY:{EscapeText(create.Summary)}");
        if (!string.IsNullOrWhiteSpace(create.Location))
            AppendFolded(sb, $"LOCATION:{EscapeText(create.Location)}");
        if (!string.IsNullOrWhiteSpace(create.Description))
            AppendFolded(sb, $"DESCRIPTION:{EscapeText(create.Description)}");
        if (!string.IsNullOrWhiteSpace(create.OrganizerEmail))
            AppendFolded(sb, $"ORGANIZER:mailto:{RejectControlChars(create.OrganizerEmail.Trim(), "organizer")}");
        if (create.Attendees is { Count: > 0 })
        {
            foreach (var attendee in create.Attendees.Where(a => !string.IsNullOrWhiteSpace(a)))
                AppendFolded(sb, $"ATTENDEE;CUTYPE=INDIVIDUAL;ROLE=REQ-PARTICIPANT;PARTSTAT=NEEDS-ACTION;RSVP=TRUE:mailto:{RejectControlChars(attendee.Trim(), "attendee")}");
        }
        sb.Append("END:VEVENT\r\n");
        sb.Append("END:VCALENDAR\r\n");
        return sb.ToString();
    }

    public static string BuildItipRequest(CalendarEventCreate create, string uid, DateTimeOffset nowUtc) =>
        BuildVCalendar(create, uid, nowUtc, method: "REQUEST");

    public static string ApplyUpdate(string existingIcs, CalendarEventItem current, CalendarEventUpdate update, DateTimeOffset nowUtc)
    {
        var summary = update.Summary ?? current.Summary;
        var allDay = update.AllDay ?? current.AllDay;
        var start = update.Start ?? current.Start;
        var end = update.End ?? current.End;
        var location = update.Location ?? current.Location;
        var description = update.Description ?? current.Description;

        // If we have existing ICS, preserve extra properties (RRULE, VALARM, etc.) and replace updated fields cleanly.
        var unfolded = UnfoldLines(existingIcs);
        if (unfolded.Count == 0)
            return BuildVCalendar(new CalendarEventCreate(current.CalendarId, summary, start, end, allDay, location, description, current.Attendees), current.Uid, nowUtc);

        var sb = new StringBuilder();
        var inEvent = false;
        var wroteSummary = false;
        var wroteStart = false;
        var wroteEnd = false;
        var wroteLoc = false;
        var wroteDesc = false;
        var wroteLastMod = false;

        foreach (var line in unfolded)
        {
            if (string.Equals(line, "BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                inEvent = true;
                sb.Append(line).Append("\r\n");
                continue;
            }
            if (string.Equals(line, "END:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                if (inEvent)
                {
                    if (!wroteSummary) AppendFolded(sb, $"SUMMARY:{EscapeText(summary)}");
                    if (!wroteStart) AppendFolded(sb, allDay ? $"DTSTART;VALUE=DATE:{start.UtcDateTime:yyyyMMdd}" : $"DTSTART:{start.ToUniversalTime():yyyyMMdd'T'HHmmss'Z'}");
                    if (!wroteEnd) AppendFolded(sb, allDay ? $"DTEND;VALUE=DATE:{end.UtcDateTime:yyyyMMdd}" : $"DTEND:{end.ToUniversalTime():yyyyMMdd'T'HHmmss'Z'}");
                    if (!wroteLoc && !string.IsNullOrWhiteSpace(location)) AppendFolded(sb, $"LOCATION:{EscapeText(location)}");
                    if (!wroteDesc && !string.IsNullOrWhiteSpace(description)) AppendFolded(sb, $"DESCRIPTION:{EscapeText(description)}");
                    if (!wroteLastMod) AppendFolded(sb, $"LAST-MODIFIED:{nowUtc.ToUniversalTime():yyyyMMdd'T'HHmmss'Z'}");
                }
                inEvent = false;
                sb.Append(line).Append("\r\n");
                continue;
            }

            if (!inEvent)
            {
                AppendFolded(sb, line);
                continue;
            }

            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                AppendFolded(sb, line);
                continue;
            }
            var propPart = line[..colon];
            var semi = propPart.IndexOf(';');
            var prop = (semi >= 0 ? propPart[..semi] : propPart).Trim().ToUpperInvariant();

            switch (prop)
            {
                case "SUMMARY":
                    wroteSummary = true;
                    AppendFolded(sb, $"SUMMARY:{EscapeText(summary)}");
                    break;
                case "DTSTART":
                    wroteStart = true;
                    AppendFolded(sb, allDay ? $"DTSTART;VALUE=DATE:{start.UtcDateTime:yyyyMMdd}" : $"DTSTART:{start.ToUniversalTime():yyyyMMdd'T'HHmmss'Z'}");
                    break;
                case "DTEND":
                    wroteEnd = true;
                    AppendFolded(sb, allDay ? $"DTEND;VALUE=DATE:{end.UtcDateTime:yyyyMMdd}" : $"DTEND:{end.ToUniversalTime():yyyyMMdd'T'HHmmss'Z'}");
                    break;
                case "DURATION":
                    // Replaced by explicit DTEND above.
                    break;
                case "LOCATION":
                    wroteLoc = true;
                    if (!string.IsNullOrWhiteSpace(location))
                        AppendFolded(sb, $"LOCATION:{EscapeText(location)}");
                    break;
                case "DESCRIPTION":
                    wroteDesc = true;
                    if (!string.IsNullOrWhiteSpace(description))
                        AppendFolded(sb, $"DESCRIPTION:{EscapeText(description)}");
                    break;
                case "LAST-MODIFIED":
                    wroteLastMod = true;
                    AppendFolded(sb, $"LAST-MODIFIED:{nowUtc.ToUniversalTime():yyyyMMdd'T'HHmmss'Z'}");
                    break;
                default:
                    AppendFolded(sb, line);
                    break;
            }
        }
        return sb.ToString();
    }

    private static List<string> UnfoldLines(string ics)
    {
        var rawLines = ics.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var result = new List<string>();
        foreach (var raw in rawLines)
        {
            if (raw.Length > 0 && (raw[0] == ' ' || raw[0] == '\t') && result.Count > 0)
                result[^1] += raw[1..];
            else if (raw.Length > 0)
                result.Add(raw);
        }
        return result;
    }

    private static string RejectControlChars(string value, string field)
    {
        if (value.IndexOfAny(['\r', '\n', '\0']) >= 0)
            throw new MailCalProviderException($"Calendar {field} contains invalid line break or control characters.");
        return value;
    }

    private static void AppendFolded(StringBuilder sb, string line)
    {
        line = line.Replace("\r", "", StringComparison.Ordinal)
            .Replace("\n", "", StringComparison.Ordinal)
            .Replace("\0", "", StringComparison.Ordinal);
        const int maxRun = 72;
        if (line.Length <= maxRun)
        {
            sb.Append(line).Append("\r\n");
            return;
        }
        var offset = 0;
        var first = true;
        while (offset < line.Length)
        {
            var len = Math.Min(first ? maxRun : maxRun - 1, line.Length - offset);
            if (!first) sb.Append(' ');
            sb.Append(line, offset, len).Append("\r\n");
            offset += len;
            first = false;
        }
    }

    private static bool TryParseIcalDateTime(string raw, string paramsPart, out DateTimeOffset result, out bool isDate)
    {
        result = default;
        var val = raw.Trim();
        isDate = paramsPart.Contains("VALUE=DATE", StringComparison.OrdinalIgnoreCase) && !paramsPart.Contains("VALUE=DATE-TIME", StringComparison.OrdinalIgnoreCase);

        if (isDate || (val.Length == 8 && val.All(char.IsAsciiDigit)))
        {
            isDate = true;
            if (DateTime.TryParseExact(val, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            {
                result = new DateTimeOffset(d, TimeSpan.Zero);
                return true;
            }
            return false;
        }

        if (val.EndsWith('Z'))
        {
            if (DateTimeOffset.TryParseExact(val, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var utc))
            {
                result = utc;
                return true;
            }
        }

        if (DateTime.TryParseExact(val, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
        {
            var tzId = ExtractTzId(paramsPart);
            if (tzId is not null && TimeZoneInfo.TryFindSystemTimeZoneById(tzId, out var tz))
            {
                result = new DateTimeOffset(local, tz.GetUtcOffset(local)).ToUniversalTime();
                return true;
            }
            result = new DateTimeOffset(local, TimeSpan.Zero);
            return true;
        }

        return DateTimeOffset.TryParse(val, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out result);
    }

    private static string? ExtractTzId(string paramsPart)
    {
        foreach (var part in paramsPart.Split(';'))
        {
            if (part.StartsWith("TZID=", StringComparison.OrdinalIgnoreCase))
                return part[5..].Trim().Trim('"');
        }
        return null;
    }

    private static bool TryParseDuration(string val, out TimeSpan duration)
    {
        duration = default;
        try
        {
            duration = System.Xml.XmlConvert.ToTimeSpan(val);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string EscapeText(string s) => s
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("\r\n", "\\n", StringComparison.Ordinal)
        .Replace("\n", "\\n", StringComparison.Ordinal)
        .Replace(";", "\\;", StringComparison.Ordinal)
        .Replace(",", "\\,", StringComparison.Ordinal);

    private static string UnescapeText(string s) => s
        .Replace("\\n", "\n", StringComparison.Ordinal)
        .Replace("\\N", "\n", StringComparison.Ordinal)
        .Replace("\\;", ";", StringComparison.Ordinal)
        .Replace("\\,", ",", StringComparison.Ordinal)
        .Replace("\\\\", "\\", StringComparison.Ordinal);
}
