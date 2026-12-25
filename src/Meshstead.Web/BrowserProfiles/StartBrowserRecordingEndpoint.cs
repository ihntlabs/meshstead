using Marten;
using Meshstead.Orgs;
using Meshstead.Tools.BrowserProfiles;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Attributes;
using Wolverine.Http;

namespace Meshstead.Web.BrowserProfiles;

public static class StartBrowserRecordingEndpoint
{
    public static async Task<(ProblemDetails, BrowserRecordingState?)> LoadAsync(
        Guid threadId,
        StartBrowserRecordingRequest request,
        [NotBody] Person caller,
        IQuerySession session,
        BrowserWorkflowRecorder recorder,
        CancellationToken ct)
    {
        var (problem, target) = await BrowserProfileViews.ResolvePrivateTargetAsync(
            threadId, request.Agent, caller, session, ct);
        if (!ReferenceEquals(problem, WolverineContinue.NoProblems) || target is null)
            return (problem, null);

        var (ok, state, error) = await recorder.StartRecordingAsync(
            target.Scope,
            new RoomId(target.RoomId),
            target.WorkspaceKey,
            ct);
        if (!ok || state is null)
        {
            return (new ProblemDetails
            {
                Status = StatusCodes.Status503ServiceUnavailable,
                Title = error ?? "Could not start browser workflow recording.",
            }, null);
        }

        return (WolverineContinue.NoProblems, state);
    }

    [NonTransactional]
    [WolverinePost("/api/threads/{threadId:guid}/screen/recording/start")]
    public static BrowserRecordingStateView Post(
        Guid threadId,
        StartBrowserRecordingRequest request,
        [NotBody] BrowserRecordingState state) =>
        BrowserProfileViews.ToView(state);
}
