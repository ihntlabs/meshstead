using System.Globalization;
using System.Text;
using System.Text.Json;
using Meshstead.Connections;
using Meshstead.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.MailCalendar;

public sealed class CalendarListEventsTool : ITool
{
    public const string Name = "calendar_list_events";

    public ToolDefinition Definition { get; } = new(
        Name,
        "List calendars or upcoming/matching calendar events from an eligible CalDAV or Google Calendar account.",
        """{"type":"object","properties":{"account":{"type":"string","description":"Optional account label (e.g. 'family' or 'personal:work') or id."},"calendar_id":{"type":"string","description":"Optional calendar id/path (defaults to primary/default calendar)."},"start":{"type":"string","description":"Optional ISO-8601 start date/time (defaults to start of today UTC)."},"end":{"type":"string","description":"Optional ISO-8601 end date/time (defaults to 7 days after start)."},"query":{"type":"string","description":"Optional search text matched against summary, location, or description."},"list_calendars":{"type":"boolean","description":"When true, lists available calendars instead of events."},"limit":{"type":"integer","minimum":1,"maximum":100,"description":"Maximum events to return (1-100, default 40)."}},"additionalProperties":false}""",
        ToolEffect.Read,
        TimeSpan.FromSeconds(45),
        Group: ToolGroups.Calendar);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var clock = services.GetRequiredService<TimeProvider>();
        if (!TryParseList(call.ArgumentsJson, clock, out var req, out var err))
            return ApprovalNeed.Fails(err!);

        var access = services.GetRequiredService<MailCalAccess>();
        var (account, refusal) = await access.ResolveAccountForSpeakerAsync(req.AccountSel, needMail: false, needCalendar: true, ct);
        if (account is null) return ApprovalNeed.Fails(refusal!);

        if (!MailCalToolSupport.NeedsSharedRoomPersonalApproval(ctx, account))
            return null;

        var desc = req.ListCalendars
            ? $"List calendars on {MailCalToolSupport.AccountDescriptor(ctx, account)}"
            : $"List calendar events on {MailCalToolSupport.AccountDescriptor(ctx, account)} ({req.Start:yyyy-MM-dd} to {req.End:yyyy-MM-dd}"
                + (!string.IsNullOrWhiteSpace(req.Query) ? $", query \"{req.Query}\"" : "") + ")";
        return new ApprovalNeed($"{desc} for this shared room", Scope.Person(ctx.Speaker));
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var vis = MailCalToolSupport.VisibilityFor(ctx);
        var clock = services.GetRequiredService<TimeProvider>();
        if (!TryParseList(call.ArgumentsJson, clock, out var req, out var err))
            return ToolResult.Fail(err!, vis);

        var access = services.GetRequiredService<MailCalAccess>();
        var (opened, refusal) = await access.OpenForSpeakerAsync(req.AccountSel, needMail: false, needCalendar: true, ct);
        if (opened is null) return ToolResult.Fail(refusal!, vis);

        using (opened)
        {
            if (MailCalToolSupport.NeedsSharedRoomPersonalApproval(ctx, opened.Account) && !access.IsApproved)
                return ToolResult.Fail("Accessing your personal account in a shared room requires your explicit approval.", vis);

            return await MailCalToolSupport.RunSafeAsync(async () =>
            {
                var cal = opened.Session.Calendar!;
                if (req.ListCalendars)
                {
                    var cals = await cal.ListCalendarsAsync(ct);
                    if (cals.Count == 0) return $"No calendars found on '{opened.Account.Label}'.";
                    var csb = new StringBuilder();
                    csb.AppendLine($"Calendars on {opened.Account.Label}:");
                    foreach (var c in cals)
                        csb.AppendLine($"- {c.Name} [id: {c.Id}]{(c.IsPrimary ? " (primary)" : "")}{(c.ReadOnly ? " (read-only)" : "")}");
                    return csb.ToString().TrimEnd();
                }

                var events = await cal.ListEventsAsync(req.CalendarId, req.Start, req.End, req.Query, req.Limit, ct);
                if (events.Count == 0)
                    return $"No events found in '{opened.Account.Label}' between {req.Start:yyyy-MM-dd} and {req.End:yyyy-MM-dd}.";

                var sb = new StringBuilder();
                sb.AppendLine($"Events in {opened.Account.Label} ({events.Count}):");
                foreach (var e in events)
                {
                    var when = e.AllDay
                        ? $"{e.Start:yyyy-MM-dd} (all day)"
                        : $"{e.Start.ToUniversalTime():yyyy-MM-dd HH:mm} - {e.End.ToUniversalTime():HH:mm} UTC";
                    var loc = string.IsNullOrWhiteSpace(e.Location) ? "" : $" @ {e.Location}";
                    sb.AppendLine($"- [{e.Uid}] {when}: {e.Summary}{loc}");
                }
                return sb.ToString().TrimEnd();
            }, access, vis, ct);
        }
    }

    private sealed record ParsedList(
        string? AccountSel,
        string? CalendarId,
        DateTimeOffset Start,
        DateTimeOffset End,
        string? Query,
        bool ListCalendars,
        int Limit);

    private static bool TryParseList(string json, TimeProvider clock, out ParsedList parsed, out string? error)
    {
        parsed = null!;
        error = null;
        if (!MailCalToolSupport.TryParseObject(json, out var root))
        {
            error = "Arguments must be a JSON object.";
            return false;
        }

        var accountSel = MailCalToolSupport.OptionalString(root, "account", out var badAcc);
        var calId = MailCalToolSupport.OptionalString(root, "calendar_id", out var badCal);
        var startRaw = MailCalToolSupport.OptionalString(root, "start", out var badStart);
        var endRaw = MailCalToolSupport.OptionalString(root, "end", out var badEnd);
        var query = MailCalToolSupport.OptionalString(root, "query", out var badQ);
        if (badAcc || badCal || badStart || badEnd || badQ)
        {
            error = "String parameters must be text.";
            return false;
        }

        var listCalendars = false;
        if (root.TryGetProperty("list_calendars", out var lcEl) && lcEl.ValueKind != JsonValueKind.Null)
        {
            if (lcEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                error = "\"list_calendars\" must be a boolean.";
                return false;
            }
            listCalendars = lcEl.GetBoolean();
        }

        var limit = 40;
        if (root.TryGetProperty("limit", out var limEl) && limEl.ValueKind != JsonValueKind.Null)
        {
            if (!limEl.TryGetInt32(out limit) || limit is < 1 or > 100)
            {
                error = "\"limit\" must be an integer between 1 and 100.";
                return false;
            }
        }

        var now = clock.GetUtcNow();
        var start = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        if (startRaw is not null)
        {
            if (!DateTimeOffset.TryParse(startRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out start))
            {
                error = "\"start\" must be a valid ISO-8601 date/time.";
                return false;
            }
        }
        var end = start.AddDays(7);
        if (endRaw is not null)
        {
            if (!DateTimeOffset.TryParse(endRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out end))
            {
                error = "\"end\" must be a valid ISO-8601 date/time.";
                return false;
            }
        }
        if (end <= start)
        {
            error = "\"end\" must be after \"start\".";
            return false;
        }

        parsed = new ParsedList(accountSel, calId, start, end, query, listCalendars, limit);
        return true;
    }
}

public sealed class CalendarCreateEventTool : ITool
{
    public const string Name = "calendar_create_event";

    public ToolDefinition Definition { get; } = new(
        Name,
        "Create a new calendar event on an eligible CalDAV or Google Calendar account.",
        """{"type":"object","properties":{"account":{"type":"string","description":"Optional account label (e.g. 'family' or 'personal:work') or id."},"mail_account":{"type":"string","description":"Optional paired mail account label or id used to email iTIP attendee invites for CalDAV calendars."},"calendar_id":{"type":"string","description":"Optional calendar id/path."},"summary":{"type":"string","maxLength":500,"description":"Event title/summary."},"start":{"type":"string","description":"ISO-8601 start date/time."},"end":{"type":"string","description":"ISO-8601 end date/time (defaults to +1h, or +1d for all-day)."},"all_day":{"type":"boolean","description":"Whether this is an all-day event."},"location":{"type":"string","description":"Optional location."},"description":{"type":"string","description":"Optional description."},"attendees":{"type":"array","items":{"type":"string"},"description":"Optional attendee email addresses."}},"required":["summary","start"],"additionalProperties":false}""",
        ToolEffect.Write,
        TimeSpan.FromSeconds(45),
        Group: ToolGroups.Calendar);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (!TryParseCreate(call.ArgumentsJson, out var create, out var accountSel, out var mailAccountSel, out var err))
            return ApprovalNeed.Fails(err!);

        var access = services.GetRequiredService<MailCalAccess>();
        var (account, refusal) = await access.ResolveAccountForSpeakerAsync(accountSel, needMail: false, needCalendar: true, ct);
        if (account is null) return ApprovalNeed.Fails(refusal!);

        var hasAttendees = create.Attendees is { Count: > 0 };
        MailCalAccount? inviteMail = null;
        if (hasAttendees && account.Kind == MailCalAccountKind.CalDav)
        {
            var (resolvedMail, mailRefusal) = await ResolveInviteMailAccountAsync(access, ctx, account, mailAccountSel, ct);
            if (mailRefusal is not null) return ApprovalNeed.Fails(mailRefusal);
            inviteMail = resolvedMail;
        }

        var inviteNote = hasAttendees
            ? inviteMail is not null
                ? $" (inviting {string.Join(", ", create.Attendees!)}; may email iTIP invites via {MailCalToolSupport.AccountDescriptor(ctx, inviteMail)})"
                : $" (inviting {string.Join(", ", create.Attendees!)})"
            : "";
        var reason = $"Create calendar event \"{create.Summary}\" on {MailCalToolSupport.AccountDescriptor(ctx, account)} at {create.Start:yyyy-MM-dd HH:mm}{inviteNote}";
        var target = inviteMail is not null && MailCalToolSupport.NeedsSharedRoomPersonalApproval(ctx, inviteMail)
            ? Scope.Person(ctx.Speaker)
            : MailCalToolSupport.WriteApprovalScope(ctx, account);

        // External attendee invitations send email invites; keep those explicitly approved per call.
        if (hasAttendees || !MailCalToolSupport.AllowsWidening(ctx, account))
            return new ApprovalNeed(reason, target);

        return new ApprovalNeed(reason, target)
        {
            TurnKey = $"{account.Id:N}:calendar_create",
            TurnLabel = $"Create events on '{account.Label}' for this reply",
            StandingKey = $"{account.Id:N}:calendar_create",
            StandingLabel = $"Always allow creating events on '{account.Label}'",
        };
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var vis = MailCalToolSupport.VisibilityFor(ctx);
        if (!TryParseCreate(call.ArgumentsJson, out var create, out var accountSel, out var mailAccountSel, out var err))
            return ToolResult.Fail(err!, vis);

        var access = services.GetRequiredService<MailCalAccess>();
        var (opened, refusal) = await access.OpenForSpeakerAsync(accountSel, needMail: false, needCalendar: true, ct);
        if (opened is null) return ToolResult.Fail(refusal!, vis);

        using (opened)
        {
            if (MailCalToolSupport.NeedsSharedRoomPersonalApproval(ctx, opened.Account) && !access.IsApproved)
                return ToolResult.Fail("Accessing your personal account in a shared room requires your explicit approval.", vis);

            var hasAttendees = create.Attendees is { Count: > 0 };
            MailCalAccount? inviteMail = null;
            if (hasAttendees && opened.Account.Kind == MailCalAccountKind.CalDav)
            {
                var (resolvedMail, mailRefusal) = await ResolveInviteMailAccountAsync(access, ctx, opened.Account, mailAccountSel, ct);
                if (mailRefusal is not null) return ToolResult.Fail(mailRefusal, vis);
                inviteMail = resolvedMail;
                if (inviteMail is not null && MailCalToolSupport.NeedsSharedRoomPersonalApproval(ctx, inviteMail) && !access.IsApproved)
                    return ToolResult.Fail("Sending invites via your personal mail account in a shared room requires your explicit approval.", vis);
            }

            return await MailCalToolSupport.RunSafeAsync(async () =>
            {
                var effectiveCreate = create;
                if (hasAttendees && string.IsNullOrWhiteSpace(effectiveCreate.OrganizerEmail))
                {
                    var orgAddr = inviteMail?.AccountAddress ?? (opened.Account.AccountAddress.Contains('@', StringComparison.Ordinal) ? opened.Account.AccountAddress : null);
                    if (!string.IsNullOrWhiteSpace(orgAddr))
                        effectiveCreate = create with { OrganizerEmail = orgAddr };
                }

                var created = await opened.Session.Calendar!.CreateEventAsync(effectiveCreate, ct);
                var baseMsg = $"Created event [{created.Uid}] \"{created.Summary}\" on '{opened.Account.Label}' ({created.Start:yyyy-MM-dd HH:mm} - {created.End:yyyy-MM-dd HH:mm} UTC).";
                if (!hasAttendees || opened.Account.Kind != MailCalAccountKind.CalDav)
                    return baseMsg;

                if (created.ServerHandledInvites)
                    return $"{baseMsg} Invites were scheduled by the CalDAV server.";

                if (inviteMail is null)
                    return $"{baseMsg} Attendees were recorded on the event, but no writable mail account was available to email iTIP invites.";

                var (openedMail, mailOpenRefusal) = await access.OpenForSpeakerAsync(MailCalRules.QualifiedLabel(inviteMail), needMail: true, needCalendar: false, ct);
                if (openedMail is null)
                    return $"{baseMsg} Event saved, but iTIP invites could not be emailed: {mailOpenRefusal}";

                using (openedMail)
                {
                    try
                    {
                        var organizer = !string.IsNullOrWhiteSpace(created.Organizer)
                            ? created.Organizer
                            : (effectiveCreate.OrganizerEmail ?? openedMail.Account.AccountAddress);
                        var icsCreate = effectiveCreate with { OrganizerEmail = organizer };
                        var ics = ICalendarCodec.BuildItipRequest(icsCreate, created.Uid, DateTimeOffset.UtcNow);
                        var bodyText = $"Invitation: {created.Summary}\nWhen: {created.Start:yyyy-MM-dd HH:mm} - {created.End:yyyy-MM-dd HH:mm} UTC"
                            + (!string.IsNullOrWhiteSpace(created.Location) ? $"\nWhere: {created.Location}" : "")
                            + (!string.IsNullOrWhiteSpace(created.Description) ? $"\n\n{created.Description}" : "");
                        var attendees = effectiveCreate.Attendees!.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim()).ToList();
                        await openedMail.Session.Mail!.SendMessageAsync(
                            new MailDraftRequest(
                                attendees,
                                $"Invitation: {created.Summary}",
                                bodyText,
                                CalendarInvite: new MailCalendarInvite(ics)),
                            ct);
                        return $"{baseMsg} Emailed iTIP invites via '{openedMail.Account.Label}'.";
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested && ex is MailCalProviderException or FetchRefusedException or ConnectionNotAllowedException or ConnectionFailedException or HttpRequestException or System.IO.IOException)
                    {
                        return $"{baseMsg} Event saved, but emailing iTIP invites failed: {ex.Message}";
                    }
                }
            }, access, vis, ct);
        }
    }

    private static async Task<(MailCalAccount? Account, string? Refusal)> ResolveInviteMailAccountAsync(
        MailCalAccess access,
        TurnContext ctx,
        MailCalAccount calendarAccount,
        string? mailAccountSel,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(mailAccountSel))
        {
            var (explicitMail, refusal) = await access.ResolveAccountForSpeakerAsync(mailAccountSel, needMail: true, needCalendar: false, ct);
            if (explicitMail is null) return (null, refusal);
            if (explicitMail.MailAccessMode != MailAccessMode.Full)
                return (null, $"Mail account '{explicitMail.Label}' is set to {MailCalRules.FormatAccessMode(explicitMail.MailAccessMode)} mode and cannot send iTIP invites.");
            if (explicitMail.Kind == MailCalAccountKind.Imap && string.IsNullOrWhiteSpace(explicitMail.SmtpEndpoint))
                return (null, $"Mail account '{explicitMail.Label}' has no SMTP server configured to send iTIP invites.");
            return (explicitMail, null);
        }

        var (eligible, _) = await access.ListForSpeakerAsync(ct);
        if (eligible is null || eligible.Count == 0) return (null, null);

        var isPrivate = MailCalAccess.IsOwnPrivateTurn(ctx);
        var writable = eligible
            .Where(a => a.SupportsMail
                && a.MailAccessMode == MailAccessMode.Full
                && (a.Kind != MailCalAccountKind.Imap || !string.IsNullOrWhiteSpace(a.SmtpEndpoint))
                && (isPrivate || a.Scope != MailCalAccountScope.Personal))
            .ToList();
        if (writable.Count == 0) return (null, null);

        var sameScopeAndAddress = writable.FirstOrDefault(a =>
            a.Scope == calendarAccount.Scope
            && string.Equals(a.AccountAddress, calendarAccount.AccountAddress, StringComparison.OrdinalIgnoreCase));
        if (sameScopeAndAddress is not null) return (sameScopeAndAddress, null);

        var sameScope = writable.Where(a => a.Scope == calendarAccount.Scope && a.Owner == calendarAccount.Owner).ToList();
        if (sameScope.Count == 1) return (sameScope[0], null);

        return writable.Count == 1 ? (writable[0], null) : (null, null);
    }

    private static bool TryParseCreate(string json, out CalendarEventCreate create, out string? accountSel, out string? mailAccountSel, out string? error)
    {
        create = null!;
        accountSel = null;
        mailAccountSel = null;
        error = null;
        if (!MailCalToolSupport.TryParseObject(json, out var root))
        {
            error = "Arguments must be a JSON object.";
            return false;
        }
        accountSel = MailCalToolSupport.OptionalString(root, "account", out var badAcc);
        mailAccountSel = MailCalToolSupport.OptionalString(root, "mail_account", out var badMailAcc);
        var calId = MailCalToolSupport.OptionalString(root, "calendar_id", out var badCal);
        var summary = MailCalToolSupport.OptionalString(root, "summary", out var badSum);
        var startRaw = MailCalToolSupport.OptionalString(root, "start", out var badStart);
        var endRaw = MailCalToolSupport.OptionalString(root, "end", out var badEnd);
        var location = MailCalToolSupport.OptionalString(root, "location", out var badLoc);
        var description = MailCalToolSupport.OptionalString(root, "description", out var badDesc);
        var attendees = MailCalToolSupport.OptionalStringArray(root, "attendees", out var badAtt);
        if (badAcc || badMailAcc || badCal || badSum || badStart || badEnd || badLoc || badDesc || badAtt)
        {
            error = "Invalid field types in calendar arguments.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(summary))
        {
            error = "\"summary\" is required.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(startRaw) || !DateTimeOffset.TryParse(startRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var start))
        {
            error = "\"start\" must be a valid ISO-8601 date/time.";
            return false;
        }
        var allDay = false;
        if (root.TryGetProperty("all_day", out var adEl) && adEl.ValueKind != JsonValueKind.Null)
        {
            if (adEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                error = "\"all_day\" must be a boolean.";
                return false;
            }
            allDay = adEl.GetBoolean();
        }
        DateTimeOffset end;
        if (endRaw is not null)
        {
            if (!DateTimeOffset.TryParse(endRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out end))
            {
                error = "\"end\" must be a valid ISO-8601 date/time.";
                return false;
            }
        }
        else
        {
            end = allDay ? start.AddDays(1) : start.AddHours(1);
        }
        if (end <= start)
        {
            error = "\"end\" must be after \"start\".";
            return false;
        }

        create = new CalendarEventCreate(calId, summary, start, end, allDay, location, description, attendees);
        return true;
    }
}

public sealed class CalendarUpdateEventTool : ITool
{
    public const string Name = "calendar_update_event";

    public ToolDefinition Definition { get; } = new(
        Name,
        "Update an existing calendar event by uid on an eligible CalDAV or Google Calendar account.",
        """{"type":"object","properties":{"account":{"type":"string","description":"Optional account label (e.g. 'family' or 'personal:work') or id."},"calendar_id":{"type":"string","description":"Optional calendar id/path."},"uid":{"type":"string","description":"Event uid/id from calendar_list_events."},"summary":{"type":"string","maxLength":500,"description":"New title/summary."},"start":{"type":"string","description":"New ISO-8601 start date/time."},"end":{"type":"string","description":"New ISO-8601 end date/time."},"all_day":{"type":"boolean","description":"Whether this is an all-day event."},"location":{"type":"string","description":"New location."},"description":{"type":"string","description":"New description."}},"required":["uid"],"additionalProperties":false}""",
        ToolEffect.Write,
        TimeSpan.FromSeconds(45),
        Group: ToolGroups.Calendar);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (!TryParseUpdate(call.ArgumentsJson, out var update, out var accountSel, out var err))
            return ApprovalNeed.Fails(err!);

        var access = services.GetRequiredService<MailCalAccess>();
        var (account, refusal) = await access.ResolveAccountForSpeakerAsync(accountSel, needMail: false, needCalendar: true, ct);
        if (account is null) return ApprovalNeed.Fails(refusal!);

        var reason = $"Update calendar event [{update.Uid}] on {MailCalToolSupport.AccountDescriptor(ctx, account)}";
        var target = MailCalToolSupport.WriteApprovalScope(ctx, account);
        if (!MailCalToolSupport.AllowsWidening(ctx, account))
            return new ApprovalNeed(reason, target);

        return new ApprovalNeed(reason, target)
        {
            TurnKey = $"{account.Id:N}:calendar_update",
            TurnLabel = $"Update events on '{account.Label}' for this reply",
            StandingKey = $"{account.Id:N}:calendar_update",
            StandingLabel = $"Always allow updating events on '{account.Label}'",
        };
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var vis = MailCalToolSupport.VisibilityFor(ctx);
        if (!TryParseUpdate(call.ArgumentsJson, out var update, out var accountSel, out var err))
            return ToolResult.Fail(err!, vis);

        var access = services.GetRequiredService<MailCalAccess>();
        var (opened, refusal) = await access.OpenForSpeakerAsync(accountSel, needMail: false, needCalendar: true, ct);
        if (opened is null) return ToolResult.Fail(refusal!, vis);

        using (opened)
        {
            if (MailCalToolSupport.NeedsSharedRoomPersonalApproval(ctx, opened.Account) && !access.IsApproved)
                return ToolResult.Fail("Accessing your personal account in a shared room requires your explicit approval.", vis);

            return await MailCalToolSupport.RunSafeAsync(async () =>
            {
                var updated = await opened.Session.Calendar!.UpdateEventAsync(update, ct);
                return $"Updated event [{updated.Uid}] \"{updated.Summary}\" on '{opened.Account.Label}' ({updated.Start:yyyy-MM-dd HH:mm} - {updated.End:yyyy-MM-dd HH:mm} UTC).";
            }, access, vis, ct);
        }
    }

    private static bool TryParseUpdate(string json, out CalendarEventUpdate update, out string? accountSel, out string? error)
    {
        update = null!;
        accountSel = null;
        error = null;
        if (!MailCalToolSupport.TryParseObject(json, out var root))
        {
            error = "Arguments must be a JSON object.";
            return false;
        }
        accountSel = MailCalToolSupport.OptionalString(root, "account", out var badAcc);
        var calId = MailCalToolSupport.OptionalString(root, "calendar_id", out var badCal);
        var uid = MailCalToolSupport.OptionalString(root, "uid", out var badUid);
        var summary = MailCalToolSupport.OptionalString(root, "summary", out var badSum);
        var startRaw = MailCalToolSupport.OptionalString(root, "start", out var badStart);
        var endRaw = MailCalToolSupport.OptionalString(root, "end", out var badEnd);
        var location = MailCalToolSupport.OptionalString(root, "location", out var badLoc);
        var description = MailCalToolSupport.OptionalString(root, "description", out var badDesc);
        if (badAcc || badCal || badUid || badSum || badStart || badEnd || badLoc || badDesc)
        {
            error = "Invalid field types in calendar update arguments.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(uid))
        {
            error = "\"uid\" is required.";
            return false;
        }

        bool? allDay = null;
        if (root.TryGetProperty("all_day", out var adEl) && adEl.ValueKind != JsonValueKind.Null)
        {
            if (adEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                error = "\"all_day\" must be a boolean.";
                return false;
            }
            allDay = adEl.GetBoolean();
        }

        DateTimeOffset? start = null;
        if (startRaw is not null)
        {
            if (!DateTimeOffset.TryParse(startRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var s))
            {
                error = "\"start\" must be a valid ISO-8601 date/time.";
                return false;
            }
            start = s;
        }
        DateTimeOffset? end = null;
        if (endRaw is not null)
        {
            if (!DateTimeOffset.TryParse(endRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var e))
            {
                error = "\"end\" must be a valid ISO-8601 date/time.";
                return false;
            }
            end = e;
        }
        if (start is { } s2 && end is { } e2 && e2 <= s2)
        {
            error = "\"end\" must be after \"start\".";
            return false;
        }

        update = new CalendarEventUpdate(uid, calId, summary, start, end, allDay, location, description);
        return true;
    }
}
