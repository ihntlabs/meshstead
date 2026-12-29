namespace Meshstead.Rooms;

/// <summary>
/// In-place heartbeat lease document for a running turn (keyed by <see cref="TurnRecord.Id"/>), updated without
/// acquiring the thread stream lock or appending permanent <see cref="TurnLeaseExtended"/> events to <c>mt_events</c>.
/// Per-call tool deadlines stay on-stream via <see cref="ToolCallLeaseExtended"/> so completion clears them atomically.
/// Deleted atomically when the turn settles, on thread erasure, and by daily retention sweeps.
/// </summary>
public sealed class TurnLeaseRecord
{
    public Guid Id { get; set; }
    public Guid ThreadId { get; set; }
    public DateTimeOffset? LastActivityAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
