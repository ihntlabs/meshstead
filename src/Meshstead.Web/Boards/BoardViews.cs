using Meshstead.Boards;

namespace Meshstead.Web.Boards;

public sealed record CardAssigneeView(AssigneeKind Kind, string Id, string DisplayName)
{
    public static CardAssigneeView? Of(CardAssignee? a) => a is null ? null : new(a.Kind, a.Id, a.DisplayName);
}

public sealed record AcceptanceCriterionView(Guid Id, string Text, bool Checked)
{
    public static AcceptanceCriterionView Of(AcceptanceCriterion c) => new(c.Id, c.Text, c.Checked);
}

public sealed record CardCommentView(Guid Id, string AuthorKind, string AuthorId, string AuthorName, string Body, DateTimeOffset CreatedAt)
{
    public static CardCommentView Of(CardComment c) => new(c.Id, c.AuthorKind, c.AuthorId, c.AuthorName, c.Body, c.CreatedAt);
    public static CardCommentView Of(WorkCardCommentRecord c) => new(c.Id, c.AuthorKind, c.AuthorId, c.AuthorName, c.Body, c.CreatedAt);
}

public sealed record CardAuditView(Guid Id, string Action, string ActorKind, string ActorId, string ActorName, string Summary, DateTimeOffset At)
{
    public static CardAuditView Of(CardAuditEntry a) => new(a.Id, a.Action, a.ActorKind, a.ActorId, a.ActorName, a.Summary, a.At);
}

public sealed record WorkCardView(
    Guid Id,
    Guid BoardId,
    int Number,
    string Title,
    string Description,
    CardColumn Column,
    int Position,
    CardPriority Priority,
    IReadOnlyList<string> Labels,
    IReadOnlyList<AcceptanceCriterionView> AcceptanceCriteria,
    CardAssigneeView? Assignee,
    string? BlockedReason,
    Guid? LinkedRoomId,
    Guid? LinkedThreadId,
    string? WorkspaceKey,
    CardDispatchStatus DispatchStatus,
    Guid? ActiveDispatchTurnId,
    string? LastDispatchSummary,
    DateTimeOffset? DispatchedAt,
    string CreatedByKind,
    string CreatedById,
    string CreatedByName,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<CardCommentView> Comments,
    IReadOnlyList<CardAuditView> AuditTrail)
{
    public static WorkCardView Of(WorkCard c, IReadOnlyList<WorkCardCommentRecord>? comments = null) => new(
        c.Id,
        c.BoardId,
        c.Number,
        c.Title,
        c.Description,
        c.Column,
        c.Position,
        c.Priority,
        c.Labels,
        [.. c.AcceptanceCriteria.Select(AcceptanceCriterionView.Of)],
        CardAssigneeView.Of(c.Assignee),
        c.BlockedReason,
        c.LinkedRoomId,
        c.LinkedThreadId,
        c.WorkspaceKey,
        c.DispatchStatus,
        c.ActiveDispatchTurnId,
        c.LastDispatchSummary,
        c.DispatchedAt,
        c.CreatedByKind,
        c.CreatedById,
        c.CreatedByName,
        c.CreatedAt,
        c.UpdatedAt,
        comments is not null
            ? [.. comments.Select(CardCommentView.Of)]
            : c.Comments.Count > 0
                ? [.. c.Comments.Select(CardCommentView.Of)]
                : [],
        [.. c.AuditTrail.Select(CardAuditView.Of)]);
}

public sealed record BoardWorkflowSettingsView(
    bool AutoDispatch,
    string? ReviewerAgentId,
    string? CoordinatorAgentId,
    int MaxConcurrentDispatches,
    int MaxHandoffsPerCard,
    bool DenyAndCarryOn,
    Guid? WorkflowRoomId = null,
    bool AllowCodeShip = false)
{
    public static BoardWorkflowSettingsView Of(WorkBoard b) => new(
        b.AutoDispatch,
        b.ReviewerAgentId,
        b.CoordinatorAgentId,
        b.MaxConcurrentDispatches,
        b.MaxHandoffsPerCard,
        b.DenyAndCarryOn,
        b.WorkflowRoomId,
        b.AllowCodeShip);
}

public sealed record BoardSummaryView(
    Guid Id,
    string Name,
    string Description,
    string Scope,
    Guid? RoomId,
    IReadOnlyDictionary<CardColumn, int> ColumnCounts,
    int TotalCards,
    BoardWorkflowSettingsView Settings,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record AssigneeOptionView(AssigneeKind Kind, string Id, string DisplayName);

public sealed record BoardRoomOptionView(Guid Id, string Name);

public sealed record BoardListResponse(
    IReadOnlyList<BoardSummaryView> Boards,
    IReadOnlyList<AssigneeOptionView> Assignees,
    IReadOnlyList<BoardRoomOptionView> SharedRooms);

public sealed record BoardDetailView(
    Guid Id,
    string Name,
    string Description,
    string Scope,
    Guid? RoomId,
    BoardWorkflowSettingsView Settings,
    IReadOnlyList<WorkCardView> Cards,
    IReadOnlyList<AssigneeOptionView> Assignees,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);
