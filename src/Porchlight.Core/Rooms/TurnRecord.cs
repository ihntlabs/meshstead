using JasperFx.Events;
using Marten.Events.Projections;

namespace Porchlight.Rooms;

public enum TurnStatus { Queued, Started, Completed, Failed, Passed, Skipped }

/// <summary>
/// One turn's state, keyed by turn id: the O(1) idempotency check a turn makes when it claims its
/// thread. Written inline with the thread's events, so whoever holds the thread lock reads it current.
/// Turns that ended before this document existed have none.
/// </summary>
public sealed class TurnRecord
{
    /// <summary>The turn id.</summary>
    public Guid Id { get; set; }
    public Guid ThreadId { get; set; }
    public string Agent { get; set; } = "";
    public TurnStatus Status { get; set; }
    /// <summary>When the turn claimed its thread; null when it has not, or when it started before turns had a lease.</summary>
    public DateTimeOffset? StartedAt { get; set; }
    /// <summary>Who hears of the turn failing depends on this; null when no event that carries it was seen.</summary>
    public TurnMode? Mode { get; set; }
}

/// <summary>Inline: one <see cref="TurnRecord"/> per turn id, from every <see cref="ITurnEvent"/>.</summary>
public sealed partial class TurnRecordProjection : MultiStreamProjection<TurnRecord, Guid>
{
    public TurnRecordProjection() => Identity<ITurnEvent>(e => e.TurnId);

    public override TurnRecord Evolve(TurnRecord? snapshot, Guid id, IEvent e)
    {
        snapshot ??= new TurnRecord { Id = id, ThreadId = e.StreamId };

        switch (e.Data)
        {
            case TurnQueued q:
                snapshot.Agent = q.Agent;
                snapshot.Mode = q.Mode;
                snapshot.Status = TurnStatus.Queued;
                break;
            case TurnStarted s:
                snapshot.Agent = s.Agent;
                snapshot.Mode = s.Mode;
                snapshot.StartedAt = s.At;
                snapshot.Status = TurnStatus.Started;
                break;
            case TurnCompleted:
                snapshot.Status = TurnStatus.Completed;
                break;
            case TurnFailed:
                snapshot.Status = TurnStatus.Failed;
                break;
            case TurnPassed:
                snapshot.Status = TurnStatus.Passed;
                break;
            case TurnSkipped k:
                snapshot.Agent = k.Agent;
                snapshot.Status = TurnStatus.Skipped;
                break;
        }

        return snapshot;
    }
}
