using JasperFx;
using Marten;
using Meshstead.Orgs;

namespace Meshstead.Web.Lifecycle;

/// <summary>
/// What a delete that was asked for again, or that lost a race with another, may answer, and when it may send its erase again.
/// Shared by the room and the chat delete.
/// </summary>
public static class DeletionAnswer
{
    /// <summary>The person who asked, or an admin of the record's org: they are answered 202, anyone else 404.</summary>
    public static bool MayHear(Person caller, Guid requestedBy, Guid orgId) =>
        requestedBy == caller.Id || (caller.Role == OrgRole.Admin && caller.OrgId == orgId);

    /// <summary>
    /// How long an unfinished erase is left to its own retries before a delete asked for again may send it again: every wait of
    /// <see cref="WorkspaceRemoval.Retries"/>, which the room's and the chat's erase are retried by (24 hours and 11 minutes).
    /// </summary>
    public static readonly TimeSpan ResendAfter = WorkspaceRemoval.Retries.Aggregate(TimeSpan.Zero, (sum, wait) => sum + wait);

    /// <summary>
    /// Whether a delete asked for again at <paramref name="now"/> may send its unfinished erase again: only once more than
    /// <see cref="ResendAfter"/> has passed since it was last sent (<paramref name="resentAt"/>, or the first ask when it has not
    /// been sent again). A rate limit, one re-send per retry budget: it does not stop an erase that is stuck for good from being
    /// sent again once the budget has passed.
    /// </summary>
    public static bool MayResend(DateTimeOffset requestedAt, DateTimeOffset? resentAt, DateTimeOffset now) =>
        now - (resentAt ?? requestedAt) > ResendAfter;

    /// <summary>
    /// Whether a commit failed because another one got in first: a <see cref="ConcurrencyException"/> (a version was taken) or a
    /// <see cref="DocumentAlreadyExistsException"/> (the record was), or an <see cref="AggregateException"/> of only those. Any other
    /// failure is not a lost race, and not ours to answer as a win.
    /// </summary>
    public static bool IsLostRace(Exception e) => e switch
    {
        ConcurrencyException or DocumentAlreadyExistsException => true,
        AggregateException a => a.InnerExceptions.All(IsLostRace),
        _ => false,
    };
}
