namespace Meshstead.MailCalendar;

public sealed record MailAttachmentInfo(string Filename, string ContentType, long SizeBytes);

public sealed record MailMessageSummary(
    string Id,
    string? ThreadId,
    string Subject,
    string From,
    IReadOnlyList<string> To,
    DateTimeOffset? Date,
    string? Snippet,
    bool IsRead,
    bool IsFlagged,
    IReadOnlyList<string> Folders);

public sealed record MailMessageDetail(
    string Id,
    string? ThreadId,
    string Subject,
    string From,
    IReadOnlyList<string> To,
    IReadOnlyList<string> Cc,
    string? ReplyTo,
    DateTimeOffset? Date,
    string BodyText,
    string? BodyHtml,
    bool IsRead,
    bool IsFlagged,
    IReadOnlyList<string> Folders,
    IReadOnlyList<MailAttachmentInfo> Attachments);

public sealed record MailSearchQuery(
    string? Folder = null,
    string? Query = null,
    string? From = null,
    string? Subject = null,
    bool? UnreadOnly = null,
    DateTimeOffset? Since = null,
    DateTimeOffset? Before = null,
    int Limit = 20);

public sealed record MailCalendarInvite(
    string IcsContent,
    string Method = "REQUEST",
    string Filename = "invite.ics");

public sealed record MailDraftRequest(
    IReadOnlyList<string> To,
    string Subject,
    string BodyText,
    IReadOnlyList<string>? Cc = null,
    string? InReplyTo = null,
    string? ThreadId = null,
    MailCalendarInvite? CalendarInvite = null);

public sealed record MailSendResult(string MessageId, string? ThreadId, bool IsDraft);

public sealed record MailArrivalBatch(IReadOnlyList<MailMessageSummary> Messages, string? NextCursor);

public sealed record CalendarSummary(string Id, string Name, bool IsPrimary, bool ReadOnly);

public sealed record CalendarEventItem(
    string Uid,
    string CalendarId,
    string Summary,
    DateTimeOffset Start,
    DateTimeOffset End,
    bool AllDay,
    string? Location,
    string? Description,
    string? Status,
    IReadOnlyList<string> Attendees,
    string? Etag = null,
    DateTimeOffset? LastModified = null,
    string? Organizer = null,
    bool ServerHandledInvites = false);

public sealed record CalendarEventCreate(
    string? CalendarId,
    string Summary,
    DateTimeOffset Start,
    DateTimeOffset End,
    bool AllDay = false,
    string? Location = null,
    string? Description = null,
    IReadOnlyList<string>? Attendees = null,
    string? OrganizerEmail = null);

public sealed record CalendarEventUpdate(
    string Uid,
    string? CalendarId = null,
    string? Summary = null,
    DateTimeOffset? Start = null,
    DateTimeOffset? End = null,
    bool? AllDay = null,
    string? Location = null,
    string? Description = null);

public sealed record ProviderVerifyResult(bool Ok, string? AccountDisplay, string? Error);

/// <summary>Safe user-facing exception thrown by mail/calendar providers (never contains raw credentials).</summary>
public sealed class MailCalProviderException(string message) : Exception(message);

public interface IMailProvider
{
    Task<ProviderVerifyResult> VerifyAsync(CancellationToken ct);
    Task<IReadOnlyList<MailMessageSummary>> ListMessagesAsync(MailSearchQuery query, CancellationToken ct);
    Task<MailMessageDetail> ReadMessageAsync(string messageId, string? folder, CancellationToken ct);
    Task<MailSendResult> CreateDraftAsync(MailDraftRequest draft, CancellationToken ct);
    Task<MailSendResult> SendMessageAsync(MailDraftRequest message, CancellationToken ct);
    Task<MailArrivalBatch> ListNewSinceAsync(string? folder, DateTimeOffset? since, string? cursor, string? fromFilter, string? subjectFilter, bool unreadOnly, int limit, CancellationToken ct);
}

public interface ICalendarProvider
{
    Task<ProviderVerifyResult> VerifyAsync(CancellationToken ct);
    Task<IReadOnlyList<CalendarSummary>> ListCalendarsAsync(CancellationToken ct);
    Task<IReadOnlyList<CalendarEventItem>> ListEventsAsync(string? calendarId, DateTimeOffset start, DateTimeOffset end, string? query, int limit, CancellationToken ct);
    Task<CalendarEventItem> CreateEventAsync(CalendarEventCreate create, CancellationToken ct);
    Task<CalendarEventItem> UpdateEventAsync(CalendarEventUpdate update, CancellationToken ct);
}
