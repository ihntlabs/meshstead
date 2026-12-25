using Marten;
using Meshstead.BrowserProfiles;
using Meshstead.Orgs;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools.BrowserProfiles;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.BrowserProfiles;

public static class DeleteMyBrowserProfileEndpoint
{
    public static async Task<(ProblemDetails, BrowserProfile?)> LoadAsync(
        Guid profileId,
        [NotBody] Person caller,
        IQuerySession session,
        BrowserProfileStore profiles,
        BrowserProfileSessionManager sessionManager,
        CancellationToken ct)
    {
        var profile = await profiles.FindOwnedAsync(session, caller.OrgId, caller.Id, profileId, ct);
        if (profile is null)
            return (Refusals.NotFound(), null);

        if (!string.IsNullOrWhiteSpace(profile.AgentId))
        {
            var scope = profile.ScopeKind == BrowserProfileScopeKind.Job && profile.JobId is { } jobId
                ? BrowserProfileScope.Job(profile.OrgId, profile.Owner, profile.AgentId, jobId)
                : BrowserProfileScope.Personal(profile.OrgId, profile.Owner, profile.AgentId);

            var roomId = await BrowserProfileViews.FindPrivateRoomIdAsync(session, profile, ct);
            if (roomId.Value != Guid.Empty)
            {
                var workspaceKey = WorkspaceKey.ForPerson(profile.Owner, profile.AgentId);
                await sessionManager.ClearContextAsync(scope, roomId, workspaceKey, ct);
            }
        }

        return (WolverineContinue.NoProblems, profile);
    }

    [WolverineDelete("/api/me/browser-profiles/{profileId:guid}"), EmptyResponse]
    public static IMartenOp Delete([NotBody] BrowserProfile profile) =>
        BrowserProfileStore.RemoveOp(profile);
}
