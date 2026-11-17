using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

/// <summary>
/// The org's switch for its scheduled jobs: <paramref name="Paused"/> turns every job's runs off (and on again). Nullable so that a
/// body that does not say is told apart from "off" (<see cref="PutJobsPausedEndpoint.Validate"/>).
/// </summary>
public sealed record JobsSwitch(bool? Paused);

public static class PutJobsPausedEndpoint
{
    /// <summary>
    /// The caller's org, which the switch belongs to (the caller is the caller middleware's, <c>[NotBody] Person caller</c>). It always
    /// exists for a signed-in caller; were it gone, the request fails (a 500), as it always has.
    /// </summary>
    public static async Task<Organization> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        await session.LoadAsync<Organization>(caller.OrgId, ct)
        ?? throw new InvalidOperationException("The caller's org does not exist.");

    /// <summary>
    /// A body that does not say which way is a 400 problem with a plain sentence: a missing value must never read as "off", which
    /// would turn every job back on (skill wolverine-http-fundamentals, "ProblemDetails as validation guards").
    /// </summary>
    public static ProblemDetails Validate(JobsSwitch? setting) =>
        setting?.Paused is null ? Refusals.BadRequest("Say whether jobs are paused.") : WolverineContinue.NoProblems;

    /// <summary>
    /// Turns every job of the org off or on, stored in the endpoint's one commit (<see cref="Storage.Store{T}"/>). The tick, a run and
    /// "run now" each check it as it is then, so it takes effect at once; a job that came due while they were off runs once, late, when they
    /// are turned back on. When the value changes it also leaves one <see cref="OrgAudit"/> row (who and when, ids only) in the same commit;
    /// a request that sets it to what it already is changes nothing and leaves none. Admin only. 204.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/jobs-paused"), EmptyResponse]
    public static (Store<Organization>, IStorageAction<OrgAudit>) Put(
        JobsSwitch setting, [NotBody] Organization org, [NotBody] Person caller, TimeProvider clock)
    {
        var paused = setting.Paused!.Value;
        var changed = org.JobsPaused != paused;
        org.JobsPaused = paused;
        return (Storage.Store(org), changed
            ? Storage.Insert(OrgAudit.Of(org.Id, paused ? OrgAuditKind.JobsPaused : OrgAuditKind.JobsResumed, caller.Id, clock.GetUtcNow()))
            : Storage.Nothing<OrgAudit>());
    }
}
