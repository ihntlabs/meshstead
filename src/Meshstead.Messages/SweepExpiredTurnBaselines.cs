using Wolverine.Attributes;

namespace Meshstead.Messages;

/// <summary>
/// Hourly (the <see cref="ScheduleName"/> recurring schedule): delete the turn baselines whose turns never settled and were
/// recorded at least seven days ago (<c>CheckpointStore.SweepExpiredBaselinesAsync</c>). Deleting what is not there is no
/// change, so a duplicate or early delivery is harmless; unexpired baselines are left alone. Not a thread message: it belongs
/// to no chat and must hold none up.
/// </summary>
[MessageIdentity("meshstead.workspace.sweep-expired-turn-baselines.v1")]
public sealed record SweepExpiredTurnBaselines(DateTimeOffset Occurrence)
{
    /// <summary>The recurring schedule's name: an identity, so it must not change once messages are queued under it.</summary>
    public const string ScheduleName = "turn-baseline-expiry";
}
