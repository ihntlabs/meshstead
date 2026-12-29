using Marten.Schema;

namespace Meshstead.Boards;

/// <summary>Kanban workflow columns. Stored as integers by Marten; new values go at the end.</summary>
public enum CardColumn
{
    Backlog = 0,
    Ready = 1,
    InProgress = 2,
    InReview = 3,
    Blocked = 4,
    Done = 5,
}

/// <summary>Card priority levels. Stored as integers by Marten; new values go at the end.</summary>
public enum CardPriority
{
    Low = 0,
    Medium = 1,
    High = 2,
    Urgent = 3,
}

/// <summary>Whether a card is assigned to an agent or a person. Stored as integers by Marten.</summary>
public enum AssigneeKind
{
    Agent = 0,
    Person = 1,
}

/// <summary>Live autonomous dispatch status of a Kanban card. Stored as integers by Marten; new values go at the end.</summary>
public enum CardDispatchStatus
{
    Idle = 0,
    Queued = 1,
    Running = 2,
    WaitingApproval = 3,
    Failed = 4,
    WaitingSubagents = 5,
}

public sealed record CardAssignee(AssigneeKind Kind, string Id, string DisplayName);

public sealed class AcceptanceCriterion
{
    public Guid Id { get; set; }
    public string Text { get; set; } = "";
    public bool Checked { get; set; }
}

public sealed class CardComment
{
    public Guid Id { get; set; }
    public string AuthorKind { get; set; } = "";
    public string AuthorId { get; set; } = "";
    public string AuthorName { get; set; } = "";
    public string Body { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class CardAuditEntry
{
    public Guid Id { get; set; }
    public string Action { get; set; } = "";
    public string ActorKind { get; set; } = "";
    public string ActorId { get; set; } = "";
    public string ActorName { get; set; } = "";
    public string Summary { get; set; } = "";
    public DateTimeOffset At { get; set; }
}

/// <summary>
/// A Kanban work card with workflow column, assignee (agent or person), priority, labels,
/// acceptance criteria, comments, and an append-only audit trail.
/// </summary>
public sealed class WorkCard
{
    public const int MaxTitleChars = 200;
    public const int MaxDescriptionChars = 16_000;
    public const int MaxLabels = 20;
    public const int MaxLabelChars = 40;
    public const int MaxCriteria = 50;
    public const int MaxCriterionChars = 500;
    public const int MaxCommentChars = 8_000;
    public const int MaxComments = 200;
    public const int MaxAuditEntries = 500;
    public const int MaxBlockedReasonChars = 500;

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid BoardId { get; set; }
    public int Number { get; set; }
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public CardColumn Column { get; set; } = CardColumn.Backlog;
    public int Position { get; set; }
    public CardPriority Priority { get; set; } = CardPriority.Medium;
    public List<string> Labels { get; set; } = [];
    public List<AcceptanceCriterion> AcceptanceCriteria { get; set; } = [];
    public CardAssignee? Assignee { get; set; }
    public string? BlockedReason { get; set; }
    public Guid? LinkedRoomId { get; set; }
    public Guid? LinkedThreadId { get; set; }
    public string? WorkspaceKey { get; set; }
    public CardDispatchStatus DispatchStatus { get; set; } = CardDispatchStatus.Idle;
    public Guid? ActiveDispatchTurnId { get; set; }
    public string? LastDispatchSummary { get; set; }
    public DateTimeOffset? DispatchedAt { get; set; }
    [Version]
    public Guid Version { get; set; }
    public string CreatedByKind { get; set; } = "";
    public string CreatedById { get; set; } = "";
    public string CreatedByName { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    /// <summary>Total number of standalone <see cref="WorkCardCommentRecord"/> rows associated with this card.</summary>
    public int CommentCount { get; set; }
    /// <summary>
    /// Legacy migration carrier for comments embedded before <see cref="WorkCardCommentRecord"/> was introduced.
    /// New comments are never appended here; <c>WorkCardCommentsUpgradeInitialData</c> extracts and clears this list on startup.
    /// </summary>
    public List<CardComment> Comments { get; set; } = [];
    public List<CardAuditEntry> AuditTrail { get; set; } = [];

    public void RecordAudit(string action, CardActor actor, string summary, DateTimeOffset at)
    {
        AuditTrail.Add(new CardAuditEntry
        {
            Id = Guid.NewGuid(),
            Action = action,
            ActorKind = actor.Kind,
            ActorId = actor.Id,
            ActorName = actor.DisplayName,
            Summary = summary,
            At = at,
        });
        if (AuditTrail.Count > MaxAuditEntries)
            AuditTrail.RemoveRange(0, AuditTrail.Count - MaxAuditEntries);
    }
}

public sealed record CardActor(string Kind, string Id, string DisplayName)
{
    public static CardActor Person(Guid id, string name) => new("Person", id.ToString(), name);
    public static CardActor Agent(string id, string name) => new("Agent", id, name);
}
