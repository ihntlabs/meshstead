using Marten;
using Meshstead.Rooms;

namespace Meshstead.Turns;

/// <summary>
/// Making and finding standing rules ("always allow", Task 19), inside a turn's write. The rule is written in the same
/// transaction as the decision that made it, after the thread's lock: the lock order is always thread, then rule.
/// </summary>
public static class StandingRules
{
    /// <summary>
    /// Makes the rule <paramref name="approval"/>'s "always" names, or finds it already made, and returns its id. Its tool,
    /// target, key and label are the card's. A rule already active is left as it is; one revoked is made active again.
    /// The rule's stream is written with its version checked, so two presses at once for the same thing in two threads
    /// (two writes under two thread locks) cannot both make it: the one that loses is a lost race that its write runs again
    /// from the start (<see cref="CommitRetry"/>), and then finds the rule active.
    /// </summary>
    public static async Task<Guid> MakeAsync(IDocumentSession session, ConversationThread thread, PendingApproval approval, string key,
        DateTimeOffset now, CancellationToken ct)
    {
        var id = StandingApprovals.IdFor(approval.Owner, approval.Tool, approval.Target, key);
        var rule = await session.Events.FetchForWriting<StandingApprovalRule>(id, ct);
        if (rule.Aggregate is not { Active: true })
            rule.AppendOne(new StandingApprovalCreated(id, thread.CircleId, approval.Owner, approval.Tool, approval.Target, key,
                approval.StandingLabel ?? "", thread.Id, approval.TurnId, approval.CallId, now, Guid.NewGuid()));
        return id;
    }

    /// <summary>
    /// The active rule of <paramref name="owner"/>'s that covers a call with this tool, target and key in
    /// <paramref name="circleId"/>, or null. One fetch by id, never a query. The rule's stream is held for the rest of the
    /// write (<c>FetchForExclusiveWriting</c>), so a revoke and a use of the rule happen one after the other: a revoke
    /// committing while the rule is used waits for that use, and a use that comes after a revoke finds it revoked. The lock
    /// order stays thread, then rule; a revoke takes only the rule.
    /// </summary>
    public static async Task<StandingApprovalRule?> FindAsync(IDocumentSession session, Guid circleId, Guid owner, string tool, string target,
        string key, CancellationToken ct)
    {
        var rule = (await session.Events.FetchForExclusiveWriting<StandingApprovalRule>(StandingApprovals.IdFor(owner, tool, target, key), ct)).Aggregate;
        return rule is not null && rule.CircleId == circleId && rule.Covers(owner, tool, target, key) ? rule : null;
    }
}
