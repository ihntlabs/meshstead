using Marten;
using Meshstead.Artifacts;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public sealed record BranchThreadRequest(Guid MessageId, string? Title = null);

public sealed record ThreadBranchedResponse(
    Guid ThreadId,
    string Title,
    Guid BranchedFromThreadId,
    Guid BranchedFromMessageId) : CreationResponse("/api/threads/" + ThreadId);

public static class BranchThreadEndpoint
{
    /// <summary>Member gate (<see cref="RoomAccess.MemberOfThreadAsync"/>) declared before <see cref="Validate"/> so non-members always receive 404.</summary>
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(
        Guid threadId,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    /// <summary>Refuses archived rooms with 409 and invalid message id or oversized titles with 400.</summary>
    public static ProblemDetails Validate(BranchThreadRequest? cmd, [NotBody] Room room)
    {
        if (room.Archived) return Refusals.Conflict(RoomAccess.ArchivedTitle);
        if (cmd is null || cmd.MessageId == Guid.Empty) return Refusals.BadRequest("A source message is required.");
        if (cmd.Title?.Trim() is { Length: > Messages.MaxTitleLength })
            return Refusals.BadRequest(StartThreadEndpoint.TitleLengthTitle);
        return WolverineContinue.NoProblems;
    }

    /// <summary>
    /// Creates a linked child branch thread carrying verbatim visible history up to and including
    /// <see cref="BranchThreadRequest.MessageId"/>. Allowed from any open thread including a room's main channel thread.
    /// </summary>
    [WolverinePost("/api/threads/{threadId}/branch")]
    public static async Task<(IResult, OutgoingMessages)> Post(
        Guid threadId,
        BranchThreadRequest cmd,
        [NotBody] ConversationThread preLockThread,
        [NotBody] Room preLockRoom,
        [NotBody] Person caller,
        IDocumentSession session,
        IOrgSnapshotSource snapshots,
        IArtifactFileStore files,
        ArtifactSettings artifactSettings,
        TimeProvider clock,
        CancellationToken ct)
    {
        var target = await session.LoadAsync<MessageRecord>(cmd.MessageId, ct);
        if (target is null || target.ThreadId != threadId || target.SupersededKind == SupersedeKind.EditResend)
            return (TypedResults.Problem(Refusals.NotFound()), []);

        var org = await snapshots.GetAsync(new OrgId(preLockRoom.OrgId), ct);
        var now = clock.GetUtcNow();
        var reader = new MartenConversationReader(session);
        var preLockRoomAudience = preLockRoom.People.Select(p => new PersonId(p)).ToHashSet();

        var (prepProblem, plan) = await ThreadBrancher.PrepareBranchUpToMessageAsync(
            session,
            reader,
            files,
            artifactSettings,
            preLockThread,
            preLockRoom,
            caller,
            org,
            target,
            cmd.Title,
            ThreadBrancher.PrivateBranchRefusal,
            now,
            ct);
        if (!ReferenceEquals(prepProblem, WolverineContinue.NoProblems) || plan is null)
            return (TypedResults.Problem(prepProblem), []);

        try
        {
            var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(threadId, ct);
            if (stream.Aggregate is not { Closed: false } lockedSource)
            {
                await ThreadBrancher.AbortPlanAsync(plan, files);
                return (TypedResults.Problem(Refusals.NotFound()), []);
            }

            var currentRoom = await session.LoadAsync<Room>(lockedSource.RoomId, ct);
            if (currentRoom is not { Gone: false } || currentRoom.OrgId != caller.OrgId || !currentRoom.People.Contains(caller.Id))
            {
                await ThreadBrancher.AbortPlanAsync(plan, files);
                return (TypedResults.Problem(Refusals.NotFound()), []);
            }
            if (currentRoom.Archived)
            {
                await ThreadBrancher.AbortPlanAsync(plan, files);
                return (TypedResults.Problem(Refusals.Conflict(RoomAccess.ArchivedTitle)), []);
            }

            var recheck = await ThreadBrancher.ValidateLockedAsync(
                session, preLockThread, lockedSource, currentRoom, preLockRoomAudience, plan, ct);
            if (!ReferenceEquals(recheck, WolverineContinue.NoProblems))
            {
                await ThreadBrancher.AbortPlanAsync(plan, files);
                return (TypedResults.Problem(recheck), []);
            }

            var outgoing = new OutgoingMessages();
            ThreadBrancher.CommitBranch(session, stream, plan, currentRoom, caller.Id, now, outgoing);

            return (
                TypedResults.Created(
                    $"/api/threads/{plan.NewThreadId}",
                    new ThreadBranchedResponse(plan.NewThreadId, plan.BranchTitle, lockedSource.Id, plan.SourceMessageId)),
                outgoing);
        }
        catch
        {
            await ThreadBrancher.AbortPlanAsync(plan, files);
            throw;
        }
    }
}
