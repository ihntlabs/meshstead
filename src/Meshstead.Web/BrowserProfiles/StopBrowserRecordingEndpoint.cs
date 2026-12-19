using Marten;
using Meshstead.BrowserProfiles;
using Meshstead.Orgs;
using Meshstead.Secrets;
using Meshstead.Tools.BrowserProfiles;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Attributes;
using Wolverine.Http;

namespace Meshstead.Web.BrowserProfiles;

public static class StopBrowserRecordingEndpoint
{
    public static async Task<(ProblemDetails, CompiledBrowserSkillDraft?)> LoadAsync(
        Guid threadId,
        StopBrowserRecordingRequest request,
        [NotBody] Person caller,
        IQuerySession session,
        BrowserWorkflowRecorder recorder,
        IEnumerable<IKnownSecrets> knownSecrets,
        ILogger<BrowserWorkflowRecorder> logger,
        CancellationToken ct)
    {
        var (problem, target) = await BrowserProfileViews.ResolvePrivateTargetAsync(
            threadId, request.Agent, caller, session, ct);
        if (!ReferenceEquals(problem, WolverineContinue.NoProblems) || target is null)
            return (problem, null);

        HeldSecrets held;
        try
        {
            var listed = new List<string>();
            foreach (var source in knownSecrets)
            {
                var raw = await source.ListAsync(ct);
                listed.AddRange(source.ForContent(raw));
            }
            held = HeldSecrets.Of(listed);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning("Held secrets could not be listed while stopping browser recording ({Error}); failing closed", ex.GetType().Name);
            return (new ProblemDetails
            {
                Status = StatusCodes.Status503ServiceUnavailable,
                Title = BrowserProfileViews.SecretListingFailedTitle,
            }, null);
        }

        var drain = await recorder.StopAndDrainAsync(
            target.Scope,
            new RoomId(target.RoomId),
            target.WorkspaceKey,
            ct);
        if (!drain.Succeeded)
            return (Refusals.BadRequest(drain.Error ?? "Could not stop browser workflow recording."), null);

        if (drain.Steps.Count == 0)
            return (Refusals.BadRequest(BrowserProfileViews.NoStepsCapturedTitle), null);

        var draft = BrowserWorkflowCompiler.Compile(
            drain.Steps,
            held,
            drain.MaskedFieldCount,
            request.SuggestedName);

        return (WolverineContinue.NoProblems, draft);
    }

    [NonTransactional]
    [WolverinePost("/api/threads/{threadId:guid}/screen/recording/stop")]
    public static CompiledBrowserSkillDraft Post(
        Guid threadId,
        StopBrowserRecordingRequest request,
        [NotBody] CompiledBrowserSkillDraft draft) =>
        draft;
}
