namespace Meshstead.Boards;

/// <summary>Canonical change kinds emitted on Kanban board notifications.</summary>
public static class BoardChangeKinds
{
    public const string BoardCreated = "board.created";
    public const string BoardUpdated = "board.updated";
    public const string BoardArchived = "board.archived";
    public const string CardCreated = "card.created";
    public const string CardUpdated = "card.updated";
    public const string CardMoved = "card.moved";
    public const string CardAssigned = "card.assigned";
    public const string CardCommented = "card.commented";
    public const string CardDeleted = "card.deleted";
}

/// <summary>
/// Best-effort real-time notification sink for Kanban board and card changes scoped to an organization.
/// Implementations push only non-sensitive identifiers so clients refetch through visibility-gated endpoints.
/// </summary>
public interface IBoardChangeNotifier
{
    Task BoardChangedAsync(Guid orgId, Guid boardId, string kind, Guid? cardId = null, CancellationToken ct = default);
}

public sealed class NullBoardChangeNotifier : IBoardChangeNotifier
{
    public Task BoardChangedAsync(Guid orgId, Guid boardId, string kind, Guid? cardId = null, CancellationToken ct = default) =>
        Task.CompletedTask;
}
