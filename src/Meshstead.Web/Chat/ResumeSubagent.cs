using Marten;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Subagents;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public sealed record ResumeSubagentAccepted(Guid RunId) : AcceptResponse("/api/threads");

public static class ResumeSubagentEndpoint
{
    /// <summary>
    /// Strict room-membership gate (<see cref="RoomAccess.MemberOfThreadAsync"/>): refuses outsiders, closed threads,
    /// cross-org callers, and runs belonging to another thread with 404.
    /// </summary>
    public static async Task<(ProblemDetails, ConversationThread?, Room?, SubagentRun?)> LoadAsync(
        Guid threadId,
        Guid runId,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var (gate, thread, room) = await session.MemberOfThreadAsync(threadId, caller, ct);
        if (gate.Status is not null)
            return (gate, null, null, null);

        var run = await session.LoadAsync<SubagentRun>(runId, ct);
        if (run is null || run.ParentThreadId != threadId || run.OrgId != thread!.OrgId)
            return (Refusals.NotFound(), null, null, null);

        return (WolverineContinue.NoProblems, thread, room, run);
    }

    public static ProblemDetails Validate(
        [NotBody] Room room,
        [NotBody] SubagentRun run,
        [NotBody] Person caller,
        SubagentSettings settings)
    {
        if (room.Archived)
            return Refusals.Conflict(RoomAccess.ArchivedTitle);

        if (run.SpeakerId != caller.Id && room.Owner != caller.Id && caller.Role != OrgRole.Admin)
            return Refusals.Forbidden();

        if (!run.CanResume)
            return Refusals.Conflict("This subagent run is not paused or failed.");

        if (run.ResumeCount >= settings.MaxManualResumes)
            return Refusals.Conflict($"This subagent run has reached the maximum resume limit ({settings.MaxManualResumes}).");

        return WolverineContinue.NoProblems;
    }

    [WolverinePost("/api/threads/{threadId}/subagents/{runId}/resume")]
    public static (ResumeSubagentAccepted, OutgoingMessages) Post(
        Guid threadId,
        Guid runId,
        [FromQuery] int additionalSteps = 0)
    {
        var clampedSteps = Math.Clamp(additionalSteps, 0, SubagentSettings.MaxAllowedStepBudget);
        return (
            new ResumeSubagentAccepted(runId),
            [new ResumeSubagentRun(runId, clampedSteps)]);
    }
}
