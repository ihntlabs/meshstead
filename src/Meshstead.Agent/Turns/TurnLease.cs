using Meshstead.Rooms;

namespace Meshstead.Turns;

/// <summary>
/// When a turn's lease ends. Every place that judges whether a running turn has lost its runner asks this, and
/// nothing else: the claim (<see cref="ThreadClaim"/>) and the watchdog (<see cref="CheckTurnHandler"/>).
/// </summary>
public static class TurnLease
{
    /// <summary>
    /// The later of <see cref="TurnSettings.Lease"/> from the turn's last activity (or its start) and the end of the
    /// calls it is running (<see cref="TurnRecord.CallsEndBy"/>), so a long call that is still inside its own time keeps
    /// its turn alive. Null when the record has no time at all: a turn that started before turns had a lease.
    /// </summary>
    public static DateTimeOffset? End(TurnRecord? record, TurnSettings settings)
    {
        if (record is null) return null;
        var end = (record.LastActivityAt ?? record.StartedAt) + TurnSettings.Lease(settings.Timeout);
        if (record.CallsEndBy is { } calls)
            end = end is { } current && current > calls ? current : calls;
        foreach (var open in record.OpenCalls)
        {
            if (open is { AwaitingApproval: true, ExpiresAt: { } expiresAt })
            {
                var approvalEnd = expiresAt + TurnSettings.CallMargin;
                end = end is { } current && current > approvalEnd ? current : approvalEnd;
            }
        }
        return end;
    }
}
