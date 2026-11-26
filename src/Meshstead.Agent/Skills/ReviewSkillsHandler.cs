using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;
using Microsoft.Extensions.Logging;
using Wolverine;

namespace Meshstead.Skills;

/// <summary>
/// Decides, when a review is due, whether there is one to run; claims it, so it runs once; and hands it to <see cref="SkillReviewer"/>.
/// It uses sessions of its own (no transaction of Wolverine's is open across the model calls). Before the claim a database fault is
/// Wolverine's to retry; past it nothing is thrown. A claim a crash left running is spent: that conversation is next reviewed after a
/// later turn, at the earliest a day on.
/// </summary>
public static class ReviewSkillsHandler
{
    /// <summary>A turn whose trigger is older than this is stuck, or parked on a person, and holds no review up.</summary>
    public static readonly TimeSpan OpenTurnCounts = TimeSpan.FromHours(24);

    public static async Task<OutgoingMessages> Handle(ReviewSkills cmd, IDocumentStore store, IOrgSnapshotSource snapshots, IConversationReader reader,
        SkillReviewer reviewer, SkillReviewSettings settings, TimeProvider clock, ILogger<ReviewSkills> logger, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        SkillReviewCase found;
        SkillReview? last;
        IReadOnlyList<TurnRecord> turns;
                await using (var q = store.QuerySession())
        {
            if (await q.LoadAsync<TurnRecord>(cmd.TurnId, ct) is not { } turn || turn.ThreadId != cmd.ThreadId) return [];
            if (await SkillReviewCase.LoadAsync(q, snapshots, cmd.ThreadId, turn.Agent, ct) is not { } live) return [];
            found = live;
            last = await q.LoadAsync<SkillReview>(SkillReview.IdFor(cmd.ThreadId, turn.Agent), ct);
            if (last?.ReviewedTurn == cmd.TurnId) return [];
            turns = await q.Query<TurnRecord>().Where(t => t.ThreadId == cmd.ThreadId).ToListAsync(ct);
        }

        // Only the agent's latest turn keeps a review waiting: an earlier one's message ends here, so a busy chat piles none up.
        var mine = turns.Where(t => t.Agent == found.Agent.Id && t.Status != TurnStatus.Skipped && !Initiators.ByJob(t.InitiatedBy)).ToList();
        // Erased between the two reads, or a job's after all: nothing to review.
        if (mine.FirstOrDefault(t => t.Id == cmd.TurnId) is not { } self) return [];
        if (mine.Any(t => t.Id != self.Id && Began(t) > Began(self))) return [];

        var context = await reader.ReadContextAsync(new ThreadId(cmd.ThreadId), found.Use.Audience, found.Org, ct);
        var triggers = context.Messages.ToDictionary(m => m.Id, m => m.At);
        var busy = turns.Any(t => Open(t) && (triggers.TryGetValue(t.TriggerMessageId, out var at) ? at : t.StartedAt ?? DateTimeOffset.MinValue) > now - OpenTurnCounts);
        var dueAt = busy ? now + settings.Quiet : context.Messages.Count == 0 ? now : context.Messages.Max(m => m.At) + settings.Quiet;
        if (last is not null) dueAt = Later(dueAt, last.LastRunAt + SkillLimits.ReviewInterval);
        if (dueAt > now) return [cmd.ScheduledAt(dueAt)];
        if (!HasSomethingToLearn(context, found.Agent.Id, found.OutsideFrom, last?.UpToVersion ?? 0, found.OffRecordFrom)) return [];

        SkillReview claim;
        try
        {
            await using var session = store.LightweightSession();
            // Read in the session that writes it, which is what keeps the version check.
            var held = last is null ? null : await session.LoadAsync<SkillReview>(last.Id, ct);
            if (last is not null && held?.LastRunAt != last.LastRunAt) return [];
            claim = held ?? new SkillReview { Id = SkillReview.IdFor(cmd.ThreadId, found.Agent.Id), ThreadId = cmd.ThreadId, RoomId = found.Room.Id, Agent = found.Agent.Id };
            claim.LastRunAt = now;
            claim.ReviewedTurn = cmd.TurnId;
            claim.Outcome = SkillReview.Running;
            claim.Changes = 0;
            if (held is null) session.Insert(claim);
            else session.Update(claim);
            await session.SaveChangesAsync(ct);
        }
        catch (Exception e) when (StoreRaces.IsLostRace(e))
        {
            logger.LogInformation("The skills review of thread {ThreadId} by {Agent} was claimed by another delivery", cmd.ThreadId, found.Agent.Id);
            return [];
        }

        await reviewer.RunAsync(claim, found, context, ct);
        return [];
    }

    /// <summary>
    /// Since the last review: a call of the agent's that ran, or a person's message that follows something the agent said (a correction
    /// does). A question and its answer alone teach nothing.
    /// </summary>
    internal static bool HasSomethingToLearn(ConversationContext context, string agent, DateTimeOffset? outsideFrom, long reviewedTo,
        DateTimeOffset? offRecordFrom = null)
    {
        var cut = SkillReviewTranscript.Earlier(outsideFrom, offRecordFrom);
        if (SkillReviewTranscript.Calls(context.Messages, context.Steps, agent, cut)
            .Any(s => s.Step.Version > reviewedTo && s.Calls.Any(c => c.Outcome is Tools.ToolOutcome.Succeeded or Tools.ToolOutcome.Failed)))
            return true;
        var said = context.Messages
            .Where(m => m.AuthorKind == AuthorKind.Agent && m.AuthorId == agent && !m.OffRecord && (cut is null || m.At < cut))
            .Select(m => (long?)m.Version).Min();
        return said is { } first && context.Messages.Any(m => m.AuthorKind == AuthorKind.Person && !m.OffRecord && m.Version > reviewedTo && m.Version > first);
    }

    private static bool Open(TurnRecord t) => t.Status is TurnStatus.Queued or TurnStatus.Started or TurnStatus.AwaitingApproval;
    private static DateTimeOffset Began(TurnRecord t) => t.StartedAt ?? DateTimeOffset.MinValue;
    private static DateTimeOffset Later(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;
}

/// <summary>A conversation an agent may review now, read in one session: its thread, its room, the agent, and who is in the room.</summary>
public sealed record SkillReviewCase(ConversationThread Thread, Room Room, AgentDefinition Agent, OrgSnapshot Org, SkillUse Use)
{
    /// <summary>
    /// From when agents' words and calls are left out: a shared room's chat that has read outside content, since they can repeat it. Null
    /// when nothing is left out; a private chat's is read whole, and what its review keeps is marked.
    /// </summary>
    public DateTimeOffset? OutsideFrom =>
        Use.PrivatePerson is null && Thread.ReadOutside ? (Thread.OutsideTracked ? Thread.ReadOutsideAt : null) ?? DateTimeOffset.MinValue : null;

    /// <summary>From when agents' words and calls are left out because the chat went off the record: both private and shared rooms.</summary>
    public DateTimeOffset? OffRecordFrom => Thread.FirstOffRecordAt;

    /// <summary>
    /// Null when there is none: the thread is closed or gone, the room is archived, gone or empty, the agent is gone, not in it, has no
    /// <c>skill_manage</c>, or reviewing is off for it or the org.
    /// </summary>
    public static async Task<SkillReviewCase?> LoadAsync(IQuerySession q, IOrgSnapshotSource snapshots, Guid threadId, string agentName, CancellationToken ct)
    {
        if (await q.LoadAsync<ConversationThread>(threadId, ct) is not { Closed: false } thread) return null;
        if (await q.LoadAsync<Room>(thread.RoomId, ct) is not { Gone: false, Archived: false, People.Count: > 0 } room) return null;
        if (!AgentId.TryParse(agentName, out var agentId) || !room.Agents.Contains(agentName)) return null;
        if (await q.LoadAsync<AgentDefinition>(agentName, ct) is not { SkillReviewOff: false } agent || agent.OrgId != room.OrgId
            || !agent.Tools.Contains(SkillTools.Manage)) return null;
        if (await q.LoadAsync<Organization>(room.OrgId, ct) is not { SkillReviewOff: false }) return null;
        var org = await snapshots.GetAsync(new OrgId(room.OrgId), ct);
        return new SkillReviewCase(thread, room, agent, org,
            new SkillUse(org.Id, agentId, new RoomId(room.Id), room.People.Select(p => new PersonId(p)).ToHashSet()));
    }

    /// <summary>
    /// Whether <paramref name="later"/> is the same conversation, for the same people, who may all still see what was read (its
    /// <paramref name="tags"/>), with the same agent, and has not read outside content or gone off the record since.
    /// </summary>
    public bool SameAs(SkillReviewCase? later, IReadOnlySet<string> tags) =>
        later is not null && later.Room.Id == Room.Id && later.Use.Audience.SetEquals(Use.Audience)
        && VisibilityPolicy.UsableFor(Use.Audience, new Visibility(Scope.Org(Use.Org), tags.ToHashSet(StringComparer.Ordinal), new HashSet<PersonId>()), later.Org)
        && later.Thread.ReadOutside == Thread.ReadOutside
        && later.Thread.FirstOffRecordAt == Thread.FirstOffRecordAt
        && later.Agent.Provider == Agent.Provider && later.Agent.Model == Agent.Model;
}
