using Meshstead.Rooms;

namespace Meshstead.Web.Chat;

public sealed record MessageAttachmentView(
    string AttachmentId,
    string FileName,
    string MediaType,
    AttachmentKind Kind,
    long Size,
    string? FileExtension = null)
{
    public static IReadOnlyList<MessageAttachmentView>? ListOf(MessageRecord r) =>
        r.Attachments is { Count: > 0 } list
            ? [.. list.Select(a => new MessageAttachmentView(a.AttachmentId, a.FileName, a.MediaType, a.Kind, a.Size, a.FileExtension))]
            : null;
}

/// <summary>
/// A message as the chat shows it. <see cref="Job"/>: for a job's message (<see cref="AuthorKind.Job"/>), which of its messages it is
/// and the job's name when it was posted; null on every other message. <see cref="Fallback"/>: on an agent's reply that a backup answered, the
/// line that says which model answered and why (<see cref="MessageRecord.Fallback"/>); null otherwise.
/// </summary>
public sealed record MessageView(Guid MessageId, Guid ThreadId, AuthorKind AuthorKind, string AuthorId, string AuthorName, string Text, DateTimeOffset At, Guid? TurnId,
    MessageJob? Job = null, string? Fallback = null, IReadOnlyList<MessageAttachmentView>? Attachments = null,
    Guid? InReplyTo = null, int AgentHop = 0, DateTimeOffset? EditedAt = null);

/// <summary>What a job's message carries to the chat: its part and the job's name. Never whom the job acts for.</summary>
public sealed record MessageJob(JobPart Part, string Name)
{
    public static MessageJob? Of(MessageRecord r) => r is { AuthorKind: AuthorKind.Job, Job: { } job } ? new MessageJob(job.Part, job.Name) : null;
}
