using Meshstead.Messages;
using Meshstead.Tools;
using Wolverine.Marten;

namespace Meshstead.Web.Chat;

/// <summary>
/// The hourly expiry sweep for turn baselines: a turn that never settles keeps its before-manifest for seven days, no more.
/// Delivery is idempotent - a duplicate or an early occurrence deletes nothing that should stay.
/// </summary>
public static class SweepExpiredTurnBaselinesHandler
{
    public static IMartenOp Handle(SweepExpiredTurnBaselines m)
    {
        var cutoff = m.Occurrence - TurnBaseline.Retention;
        return MartenOps.DeleteWhere<TurnBaseline>(b => b.CreatedAt <= cutoff);
    }
}
