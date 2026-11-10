using JasperFx.Events;

namespace Porchlight.Rooms;

/// <summary>Inline snapshot of a thread stream (stream id = ThreadId).</summary>
public sealed class ConversationThread
{
    public Guid Id { get; set; }
    public Guid RoomId { get; set; }
    public Guid CircleId { get; set; }
    public string Title { get; set; } = "";
    public DateTimeOffset StartedAt { get; set; }
    public Guid? ActiveTurn { get; set; }

    public static ConversationThread Create(IEvent<ThreadStarted> e) => new()
    {
        Id = e.Data.ThreadId,
        RoomId = e.Data.RoomId,
        CircleId = e.Data.CircleId,
        Title = e.Data.Title,
        StartedAt = e.Timestamp,
    };

    public void Apply(TurnStarted e) => ActiveTurn = e.TurnId;
    public void Apply(TurnCompleted e) { if (ActiveTurn == e.TurnId) ActiveTurn = null; }
    public void Apply(TurnFailed e) { if (ActiveTurn == e.TurnId) ActiveTurn = null; }
}
