using Marten;
using Meshstead.Connections;
using Meshstead.Orgs;
using Meshstead.Tools.BrowserProfiles;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.BrowserProfiles;

public static class SaveThreadBrowserProfileEndpoint
{
    public sealed record SavedProfileMeta(string? AgentName);

    public static async Task<(ProblemDetails, PreparedBrowserProfileUpsert?, SavedProfileMeta?)> LoadAsync(
        Guid threadId,
        SaveThreadBrowserProfileRequest request,
        [NotBody] Person caller,
        IQuerySession session,
        BrowserProfileSessionManager sessionManager,
        SecretKey secretKey,
        CancellationToken ct)
    {
        var (problem, target) = await BrowserProfileViews.ResolvePrivateTargetAsync(
            threadId, request.Agent, caller, session, ct);
        if (!ReferenceEquals(problem, WolverineContinue.NoProblems) || target is null)
            return (problem, null, null);

        if (!secretKey.Present)
        {
            return (new ProblemDetails
            {
                Status = StatusCodes.Status503ServiceUnavailable,
                Title = BrowserProfileViews.SecretsKeyMissingTitle,
            }, null, null);
        }

        var snapshot = await sessionManager.SnapshotAndPrepareUpsertAsync(
            target.Scope,
            new RoomId(target.RoomId),
            target.WorkspaceKey,
            ct);
        if (!snapshot.Succeeded || snapshot.Prepared is null)
        {
            return (new ProblemDetails
            {
                Status = StatusCodes.Status503ServiceUnavailable,
                Title = snapshot.Error ?? "Could not save the browser session.",
            }, null, null);
        }

        return (WolverineContinue.NoProblems, snapshot.Prepared, new SavedProfileMeta(target.AgentName));
    }

    [WolverinePost("/api/threads/{threadId:guid}/browser-session/save")]
    public static (BrowserProfileView, IMartenOp) Post(
        Guid threadId,
        SaveThreadBrowserProfileRequest request,
        [NotBody] PreparedBrowserProfileUpsert prepared,
        [NotBody] SavedProfileMeta meta) =>
        (BrowserProfileViews.ToView(prepared.Profile, meta.AgentName), prepared.ToOp());
}
