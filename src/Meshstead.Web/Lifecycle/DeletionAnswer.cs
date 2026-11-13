using JasperFx;
using Marten;
using Meshstead.Orgs;

namespace Meshstead.Web.Lifecycle;

/// <summary>What a delete that was asked for again, or that lost a race with another, may answer. Shared by the room and the chat delete.</summary>
public static class DeletionAnswer
{
    /// <summary>The person who asked, or an admin of the record's org: they are answered 202, anyone else 404.</summary>
    public static bool MayHear(Person caller, Guid requestedBy, Guid orgId) =>
        requestedBy == caller.Id || (caller.Role == OrgRole.Admin && caller.OrgId == orgId);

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
