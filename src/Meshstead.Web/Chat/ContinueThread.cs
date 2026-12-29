using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public sealed record ContinueThreadRequest(string? Title = null);

public sealed record ThreadContinuedResponse(
    Guid ThreadId,
    string Title,
    Guid ContinuedFromThreadId,
    bool CarriedSummary) : CreationResponse("/api/threads/" + ThreadId);

public sealed record ContinueThreadMessageSnapshot(Guid Id, DateTimeOffset? EditedAt, string Text);

public sealed record ContinueThreadContext(
    ConversationThread SourceThread,
    Room Room,
    IReadOnlySet<PersonId> Audience,
    string? HandoffText,
    IReadOnlyList<ContinueThreadMessageSnapshot> IncludedMessages);

public static class ContinueThreadEndpoint
{
    public const string MainThreadTitle = "Cannot continue a room's main channel thread.";

    /// <summary>
    /// Member gate (<see cref="RoomAccess.MemberOfThreadAsync"/>) plus Wall-1 filtered context read via
    /// <see cref="IConversationReader"/> ahead of acquiring the exclusive stream lock.
    /// </summary>
    public static async Task<(ProblemDetails, ContinueThreadContext?)> LoadAsync(
        Guid threadId,
        [NotBody] Person caller,
        IQuerySession session,
        IConversationReader reader,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var (gate, thread, room) = await session.MemberOfThreadAsync(threadId, caller, ct);
        if (!ReferenceEquals(gate, WolverineContinue.NoProblems) || thread is null || room is null)
            return (gate, null);

        var org = await snapshots.GetAsync(new OrgId(room.OrgId), ct);
        var audience = room.People.Select(p => new PersonId(p)).ToHashSet();
        var context = await reader.ReadContextAsync(new ThreadId(thread.Id), audience, org, ct);

        // If the source thread was previously off-record and later resumed on-record, drop any prior summary produced
        // at or after FirstOffRecordAt so off-record content compacted into that summary cannot leak into an on-record child.
        if (!thread.OffRecord
            && thread.FirstOffRecordAt is { } offAt
            && context.Summary is { } summary
            && summary.At >= offAt)
        {
            context = context with { Summary = null };
        }

        var names = await AuthorNames.LoadAsync(session, room.OrgId, ct);
        var handoffText = ThreadContinuationSummary.Build(
            thread.Title,
            context,
            names.For,
            includeOffRecord: thread.OffRecord);

        var includedMessages = context.Messages
            .Where(m => (thread.OffRecord || !m.OffRecord) && !string.IsNullOrWhiteSpace(m.Text))
            .TakeLast(ThreadContinuationSummary.MaxRecentMessages)
            .Select(m => new ContinueThreadMessageSnapshot(m.Id, m.EditedAt, m.Text))
            .ToList();

        return (
            WolverineContinue.NoProblems,
            new ContinueThreadContext(thread, room, audience, handoffText, includedMessages));
    }

    /// <summary>Refuses archived rooms and main channel threads with 409, and titles exceeding <see cref="Messages.MaxTitleLength"/> with 400.</summary>
    public static ProblemDetails Validate(ContinueThreadRequest? cmd, [NotBody] ContinueThreadContext ctx)
    {
        if (ctx.Room.Archived) return Refusals.Conflict(RoomAccess.ArchivedTitle);
        if (ctx.Room.MainThreadId == ctx.SourceThread.Id) return Refusals.Conflict(MainThreadTitle);
        if (cmd?.Title?.Trim() is { Length: > Messages.MaxTitleLength })
            return Refusals.BadRequest(StartThreadEndpoint.TitleLengthTitle);
        return WolverineContinue.NoProblems;
    }

    /// <summary>
    /// Creates a linked fresh <see cref="ConversationThread"/> stream carrying an audience-scoped handoff summary
    /// (<see cref="ThreadContinuedFrom"/>) and links the source stream via <see cref="ThreadContinued"/>.
    /// </summary>
    [WolverinePost("/api/threads/{threadId}/continue")]
    public static async Task<(IResult, OutgoingMessages)> Post(
        Guid threadId,
        ContinueThreadRequest? cmd,
        [NotBody] ContinueThreadContext ctx,
        [NotBody] Person caller,
        IDocumentSession session,
        TimeProvider clock,
        CancellationToken ct)
    {
        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(threadId, ct);
        if (stream.Aggregate is not { Closed: false } source)
            return (TypedResults.Problem(Refusals.NotFound()), []);

        var currentRoom = await session.LoadAsync<Room>(source.RoomId, ct);
        if (currentRoom is not { Gone: false } || currentRoom.OrgId != caller.OrgId || !currentRoom.People.Contains(caller.Id))
            return (TypedResults.Problem(Refusals.NotFound()), []);
        if (currentRoom.Archived)
            return (TypedResults.Problem(Refusals.Conflict(RoomAccess.ArchivedTitle)), []);
        if (currentRoom.MainThreadId == source.Id)
            return (TypedResults.Problem(Refusals.Conflict(MainThreadTitle)), []);

        var requestedTitle = cmd?.Title?.Trim();
        var title = !string.IsNullOrWhiteSpace(requestedTitle)
            ? requestedTitle
            : ThreadContinuationSummary.DefaultTitleFor(source.Title, Messages.MaxTitleLength);
        var now = clock.GetUtcNow();
        var newThreadId = Guid.NewGuid();

        // Wall-1 race guard: only carry the pre-built summary if off-record state has not changed, no new member
        // joined the room, and none of the included source messages were deleted or edited after LoadAsync.
        var carrySummary = !string.IsNullOrWhiteSpace(ctx.HandoffText)
            && source.OffRecord == ctx.SourceThread.OffRecord
            && source.FirstOffRecordAt == ctx.SourceThread.FirstOffRecordAt
            && currentRoom.People.All(p => ctx.Audience.Contains(new PersonId(p)));

        if (carrySummary && ctx.IncludedMessages.Count > 0)
        {
            var currentMessages = (await session.LoadManyAsync<MessageRecord>(ct, ctx.IncludedMessages.Select(m => m.Id)))
                .ToDictionary(m => m.Id);
            foreach (var snap in ctx.IncludedMessages)
            {
                if (!currentMessages.TryGetValue(snap.Id, out var current)
                    || current.EditedAt != snap.EditedAt
                    || !string.Equals(current.Text, snap.Text, StringComparison.Ordinal))
                {
                    carrySummary = false;
                    break;
                }
            }
        }

        var audienceGuids = currentRoom.People.Distinct().OrderBy(g => g).ToList();

        // Carry live per-agent checklists from the locked source aggregate when their audience covers all current room members.
        Dictionary<string, ActiveChecklist>? carriedChecklists = null;
        if (source.ActiveChecklists.Count > 0)
        {
            foreach (var (agent, checklist) in source.ActiveChecklists)
            {
                if (checklist.Tasks is { Count: > 0 }
                    && checklist.Audience is { Count: > 0 }
                    && currentRoom.People.All(p => checklist.Audience.Contains(p)))
                {
                    carriedChecklists ??= new Dictionary<string, ActiveChecklist>(StringComparer.Ordinal);
                    carriedChecklists[agent] = new ActiveChecklist([.. audienceGuids], [.. checklist.Tasks]);
                }
            }
        }

        var newEvents = new List<object>(3)
        {
            new ThreadStarted(
                newThreadId,
                currentRoom.Id,
                currentRoom.OrgId,
                title,
                caller.Id,
                ContinuedFromThreadId: source.Id,
                ContinuedFromTitle: source.Title),
        };
        if (source.OffRecord)
            newEvents.Add(new RecordingChanged(true, caller.Id, now));
        if (carrySummary)
        {
            newEvents.Add(new ThreadContinuedFrom(
                Guid.NewGuid(),
                newThreadId,
                currentRoom.Id,
                currentRoom.OrgId,
                source.Id,
                source.Title,
                audienceGuids,
                ctx.HandoffText!,
                now,
                ActiveChecklist: null,
                OffRecord: source.OffRecord,
                ActiveChecklists: carriedChecklists));
        }

        session.Events.StartStream<ConversationThread>(newThreadId, newEvents.ToArray());
        stream.AppendOne(new ThreadContinued(newThreadId, title, caller.Id, now));

        return (
            TypedResults.Created(
                $"/api/threads/{newThreadId}",
                new ThreadContinuedResponse(newThreadId, title, source.Id, carrySummary)),
            [LifecycleNotice.ThreadChanged(currentRoom, source.Id), LifecycleNotice.ThreadChanged(currentRoom, newThreadId)]);
    }
}
