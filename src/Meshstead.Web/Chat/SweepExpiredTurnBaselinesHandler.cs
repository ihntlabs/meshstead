using Meshstead.Messages;
using Meshstead.Tools;

namespace Meshstead.Web.Chat;

/// <summary>
/// The hourly expiry sweep for turn baselines (<see cref="CheckpointStore.SweepExpiredBaselinesAsync"/>): a turn that never
/// settles keeps its before-manifest for seven days, no more. Delivery is idempotent — a duplicate or an early occurrence
/// deletes nothing that should stay.
/// </summary>
public static class SweepExpiredTurnBaselinesHandler
{
    public static Task Handle(SweepExpiredTurnBaselines m, CheckpointStore checkpoints, CancellationToken ct) =>
        checkpoints.SweepExpiredBaselinesAsync(m.Occurrence, ct);
}
