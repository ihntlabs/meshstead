using System.Text.Json.Serialization;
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

public sealed record MessageReactorView(AuthorKind Kind, string Id, string Name);

public sealed record MessageReactionGroupView(string Emoji, IReadOnlyList<MessageReactorView> Reactors)
{
    public static IReadOnlyList<MessageReactionGroupView>? ListOf(MessageRecord r, AuthorNames names) =>
        ListOf(r.Reactions, names);

    public static IReadOnlyList<MessageReactionGroupView>? ListOf(IReadOnlyList<MessageReaction>? list, AuthorNames names)
    {
        if (list is not { Count: > 0 }) return null;

        return list
            .GroupBy(rx => rx.Emoji, StringComparer.Ordinal)
            .Select(g => new MessageReactionGroupView(
                g.Key,
                [.. g.Select(rx => new MessageReactorView(rx.ReactorKind, rx.ReactorId, ResolveName(rx, names)))]))
            .ToList();
    }

    private static string ResolveName(MessageReaction rx, AuthorNames names) => rx.ReactorKind switch
    {
        AuthorKind.Person when Guid.TryParse(rx.ReactorId, out var id) => names.Person(id),
        AuthorKind.Agent => names.Agent(rx.ReactorId),
        _ => "Someone",
    };
}

public sealed record MessageAttemptView(
    Guid MessageId,
    Guid? TurnId,
    string Text,
    DateTimeOffset At,
    string? Fallback = null,
    string? RoutingNote = null,
    IReadOnlyList<MessageAttachmentView>? Attachments = null,
    IReadOnlyList<MessageReactionGroupView>? Reactions = null,
    bool Superseded = false);

public sealed record StoppedTurnView(Guid TurnId, string Agent, string AgentName);

/// <summary>
/// A message as the chat shows it. <see cref="Job"/>: for a job's message (<see cref="AuthorKind.Job"/>), which of its messages it is
/// and the job's name when it was posted; null on every other message. <see cref="Fallback"/>: on an agent's reply that a backup answered, the
/// line that says which model answered and why (<see cref="MessageRecord.Fallback"/>); null otherwise.
/// </summary>
public sealed record MessageView(Guid MessageId, Guid ThreadId, AuthorKind AuthorKind, string AuthorId, string AuthorName, string Text, DateTimeOffset At, Guid? TurnId,
    MessageJob? Job = null, string? Fallback = null, IReadOnlyList<MessageAttachmentView>? Attachments = null,
    Guid? InReplyTo = null, int AgentHop = 0, DateTimeOffset? EditedAt = null,
    IReadOnlyList<MessageReactionGroupView>? Reactions = null, long? Version = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RoutingNote = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<MessageAttemptView>? Attempts = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Superseded = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<StoppedTurnView>? StoppedTurns = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<MessageView>? FallbackReplies = null);

/// <summary>What a job's message carries to the chat: its part and the job's name. Never whom the job acts for.</summary>
public sealed record MessageJob(JobPart Part, string Name)
{
    public static MessageJob? Of(MessageRecord r) => r is { AuthorKind: AuthorKind.Job, Job: { } job } ? new MessageJob(job.Part, job.Name) : null;
}
