using JasperFx.Core;

namespace Meshstead.Rooms;

/// <summary>One stored message, projected from <see cref="MessagePosted"/>. Read only through <see cref="IConversationReader"/>.</summary>
public sealed class MessageRecord
{
    /// <summary>The MessageId.</summary>
    public Guid Id { get; set; }
    public Guid ThreadId { get; set; }
    public Guid RoomId { get; set; }
    public Guid OrgId { get; set; }
    public AuthorKind AuthorKind { get; set; }
    public string AuthorId { get; set; } = "";
    public string Text { get; set; } = "";
    public string Scope { get; set; } = "";
    public DateTimeOffset At { get; set; }
    public Guid? TurnId { get; set; }
    /// <summary>For an agent's reply: the message its turn answered.</summary>
    public Guid? InReplyTo { get; set; }
    /// <summary>For a job's message (<see cref="AuthorKind.Job"/>): which of its messages it is, and whom the job acts for.</summary>
    public JobPost? Job { get; set; }
    /// <summary>For a background process completion (<see cref="AuthorKind.Process"/>): its metadata and whom it acts for.</summary>
    public ProcessPost? Process { get; set; }
    /// <summary>For a delegated subagent completion (<see cref="AuthorKind.Subagent"/>): its metadata and whom it acts for.</summary>
    public SubagentPost? Subagent { get; set; }
    /// <summary>Position in the thread stream; the authoritative order.</summary>
    [JasperFxIgnore]
    public long Version { get; set; }

    /// <summary>Whether the message was posted while the chat was off the record.</summary>
    public bool OffRecord { get; set; }

    /// <summary>For an agent's reply that a backup answered: the line that says so (<see cref="MessagePosted.Fallback"/>); null otherwise.</summary>
    public string? Fallback { get; set; }

    /// <summary>Optional quiet routing note (e.g. auto-selected reasoning effort) attached to an agent reply.</summary>
    public string? RoutingNote { get; set; }

    /// <summary>Multimodal attachments uploaded with this message; null when none.</summary>
    public List<MessageAttachment>? Attachments { get; set; }

    /// <summary>When posted by <c>CardWorkflowSaga</c>, the Kanban card id this turn is executing.</summary>
    public Guid? BoardCardId { get; set; }

    /// <summary>For an agent's message, the person (<see cref="TurnContext.Speaker"/>) the turn acted for.</summary>
    public Guid? ActsFor { get; set; }

    /// <summary>Agent-to-agent hop depth (0 for direct person/job/card turns; incremented on each agent @mention hop).</summary>
    public int AgentHop { get; set; }

    /// <summary>When the author last edited the message text, if ever.</summary>
    public DateTimeOffset? EditedAt { get; set; }

    /// <summary>Emoji reactions on this message; null when none.</summary>
    public List<MessageReaction>? Reactions { get; set; }

    /// <summary>Explicit per-message reasoning effort requested when posted, if any.</summary>
    public Meshstead.Agents.ReasoningEffort? ReasoningEffort { get; set; }

    /// <summary>When this reply was superseded by Regenerate or Edit &amp; resend; null while active.</summary>
    public DateTimeOffset? SupersededAt { get; set; }

    /// <summary>Why this reply was superseded (<see cref="SupersedeKind.Regenerate"/> stays inspectable in UI attempts; <see cref="SupersedeKind.EditResend"/> is redacted).</summary>
    public SupersedeKind? SupersededKind { get; set; }

    /// <summary>Who may see this message. A scope that cannot be parsed is visible to nobody.</summary>
    public Visibility ToVisibility() => RecordVisibility.From(Scope);
}
