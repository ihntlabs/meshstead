using Marten;
using Meshstead.Agents;
using Meshstead.Jobs;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;
using Microsoft.Extensions.Logging;
using Wolverine;

namespace Meshstead.Memories;

/// <summary>
/// Claims quiet conversations and invokes <see cref="MemoryLearner"/> using short-lived sessions around the model call.
/// </summary>
public static class LearnFromChatHandler
{
    public static readonly TimeSpan OpenTurnCounts = TimeSpan.FromHours(24);

    public static async Task<OutgoingMessages> Handle(LearnFromChat cmd, IDocumentStore store, IOrgSnapshotSource snapshots,
        IConversationReader reader, MemoryLearner learner, MemoryLearningSettings settings, TurnSettings turnSettings,
        TimeProvider clock, ILogger<LearnFromChat> logger, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        MemoryLearnCase found;
        DateTimeOffset selfBegan;
        IReadOnlyList<TurnRecord> openTurns;
        DateTimeOffset? capAt;
        IReadOnlyList<TurnRecord> newer;
        await using (var q = store.QuerySession())
        {
            if (await q.LoadAsync<TurnRecord>(cmd.TurnId, ct) is not { } turn || turn.ThreadId != cmd.ThreadId) return [];
            if (turn.Status == TurnStatus.Skipped || Initiators.ByJob(turn.InitiatedBy)) return [];
            if (await MemoryLearnCase.LoadAsync(q, snapshots, cmd.ThreadId, turn.Agent, ct) is not { } live) return [];
            found = live;
            selfBegan = Began(turn);
            openTurns = await OpenTurnsAsync(q, cmd.ThreadId, ct);
            capAt = await CapAtAsync(q, reader, cmd.ThreadId, found, upToVersion: null, settings, ct);
            newer = await NewerEligibleTurnsAsync(q, cmd.ThreadId, found.Agent.Id, turn.Id, selfBegan, ct);
            if (Superseded(newer, capAt, openTurns, now)) return [];
        }

        var dueAt = DueAt(await QuietDueAtAsync(reader, cmd.ThreadId, found, openTurns, now, settings, ct), capAt, openTurns, now, settings);
        if (dueAt > now) return [cmd.ScheduledAt(dueAt)];

        MemoryLearning claim;
        long snapshotVersion;
        try
        {
            await using var session = store.LightweightSession();
            var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(cmd.ThreadId, ct);
            if (stream.Aggregate is not { Closed: false }) return [];

            // Re-check viability, quietness, and stream version under the lock so new messages posted mid-window
            // are neither learned prematurely nor evaluated against a stale OutsideFrom cutoff.
            if (await MemoryLearnCase.LoadAsync(session, snapshots, cmd.ThreadId, found.Agent.Id, ct) is not { } fresh)
                return [];
            found = fresh;

            if (await session.LoadAsync<TurnRecord>(cmd.TurnId, ct) is not { } lockedTurn
                || lockedTurn.ThreadId != cmd.ThreadId
                || lockedTurn.Status == TurnStatus.Skipped
                || Initiators.ByJob(lockedTurn.InitiatedBy))
                return [];
            selfBegan = Began(lockedTurn);
            snapshotVersion = stream.StartingVersion ?? 0;
            var existing = await session.LoadAsync<MemoryLearning>(MemoryLearning.IdFor(cmd.ThreadId, found.Agent.Id), ct);
            var lockedOpenTurns = await OpenTurnsAsync(session, cmd.ThreadId, ct);
            var lockedReader = new MartenConversationReader(session);
            var lockedCapAt = await OldestUnreadCapAsync(lockedReader, cmd.ThreadId, found, existing?.UpToVersion ?? 0, snapshotVersion, settings, ct);
            newer = await NewerEligibleTurnsAsync(session, cmd.ThreadId, found.Agent.Id, lockedTurn.Id, selfBegan, ct);
            if (Superseded(newer, lockedCapAt, lockedOpenTurns, now))
                return [];

            var lockedDueAt = DueAt(await QuietDueAtAsync(lockedReader, cmd.ThreadId, found, lockedOpenTurns, now, settings, ct),
                lockedCapAt, lockedOpenTurns, now, settings);
            if (lockedDueAt > now) return [cmd.ScheduledAt(lockedDueAt)];

            var lease = MemoryLearningSettings.ExecutionLimit(turnSettings.Timeout) + TimeSpan.FromSeconds(30);
            if (existing is { Outcome: MemoryLearning.Running, RunningSince: { } since } && since + lease > now)
                return newer.Any(t => !IsOpen(t)) ? [] : [cmd.ScheduledAt(since + lease)];

            claim = existing ?? new MemoryLearning
            {
                Id = MemoryLearning.IdFor(cmd.ThreadId, found.Agent.Id),
                ThreadId = cmd.ThreadId,
                Agent = found.Agent.Id,
            };
            claim.Outcome = MemoryLearning.Running;
            claim.RunningSince = now;
            claim.Attempt = Guid.NewGuid();
            claim.Learned = 0;
            if (existing is null) session.Insert(claim);
            else session.Update(claim);
            await session.SaveChangesAsync(ct);
        }
        catch (Exception e) when (StoreRaces.IsLostRace(e))
        {
            logger.LogInformation("Memory learning of thread {ThreadId} by {Agent} raced on claim", cmd.ThreadId, found.Agent.Id);
            return [];
        }

        var hasMore = await learner.RunAsync(claim, found, snapshotVersion, ct);
        var next = new OutgoingMessages();
        // The chat's line for what this run kept: the claim says, as the run committed it.
        await using (var q = store.QuerySession())
            if (await q.LoadAsync<MemoryLearning>(claim.Id, ct) is { Outcome: MemoryLearning.Done, Learned: > 0 } done && done.Attempt == claim.Attempt)
                next.Add(new MemoryAdded(found.Room.Id, cmd.ThreadId));
        if (hasMore) next.Add(new LearnFromChat(cmd.ThreadId, cmd.TurnId));
        return next;
    }

    /// <summary>The agent's non-job turns of this chat that began after this delivery's turn.</summary>
    private static async Task<IReadOnlyList<TurnRecord>> NewerEligibleTurnsAsync(IQuerySession session, Guid threadId, string agent,
        Guid selfId, DateTimeOffset selfBegan, CancellationToken ct)
    {
        const int pageSize = 20;
        var newer = new List<TurnRecord>();
        for (var skip = 0; ; skip += pageSize)
        {
            var page = await session.Query<TurnRecord>()
                .Where(t => t.ThreadId == threadId
                    && t.Agent == agent
                    && t.Id != selfId
                    && t.Status != TurnStatus.Skipped
                    && t.StartedAt != null
                    && t.StartedAt > selfBegan)
                .OrderByDescending(t => t.StartedAt)
                .Skip(skip)
                .Take(pageSize)
                .ToListAsync(ct);
            newer.AddRange(page.Where(t => !Initiators.ByJob(t.InitiatedBy)));
            if (page.Count < pageSize) return newer;
        }
    }

    /// <summary>
    /// Before the cap, a newer turn's delivery takes over, as it always has. Past it, in a chat that never goes quiet every
    /// delivery has a newer turn, so with no turn open any of them runs (the claim lets one through); with one open, a delivery
    /// waits only when no newer turn has ended, since an ended one has a delivery of its own, so one keeps waiting per chat.
    /// </summary>
    internal static bool Superseded(IReadOnlyList<TurnRecord> newer, DateTimeOffset? capAt, IReadOnlyList<TurnRecord> openTurns, DateTimeOffset now) =>
        capAt is { } at && at <= now
            ? openTurns.Count > 0 && newer.Any(t => !IsOpen(t))
            : newer.Count > 0;

    private static bool IsOpen(TurnRecord t) => t.Status is TurnStatus.Queued or TurnStatus.Started or TurnStatus.AwaitingApproval;

    private static Task<IReadOnlyList<TurnRecord>> OpenTurnsAsync(IQuerySession session, Guid threadId, CancellationToken ct) =>
        session.Query<TurnRecord>()
            .Where(t => t.ThreadId == threadId
                && (t.Status == TurnStatus.Queued || t.Status == TurnStatus.Started || t.Status == TurnStatus.AwaitingApproval))
            .ToListAsync(ct);

    private static async Task<DateTimeOffset> QuietDueAtAsync(IConversationReader reader, Guid threadId, MemoryLearnCase found,
        IReadOnlyList<TurnRecord> openTurns, DateTimeOffset now, MemoryLearningSettings settings, CancellationToken ct)
    {
        // Quiet check uses newest visible message timestamp (ReadAsync last: 1), not ReadSinceAsync's oldest-first batch.
        var newest = await reader.ReadAsync(new ThreadId(threadId), found.RoomPeopleNow, found.Org, last: 1, ct);
        var triggers = newest.ToDictionary(m => m.Id, m => m.At);
        var openTriggerIds = openTurns.Select(t => t.TriggerMessageId).Where(id => !triggers.ContainsKey(id)).Distinct().ToArray();
        if (openTriggerIds.Length > 0)
        {
            foreach (var msg in await reader.ReadByIdsAsync(openTriggerIds, found.RoomPeopleNow, found.Org, ct))
                triggers[msg.Id] = msg.At;
        }
        var busy = openTurns.Any(t => (triggers.TryGetValue(t.TriggerMessageId, out var at) ? at : t.StartedAt ?? DateTimeOffset.MinValue) > now - OpenTurnCounts);
        return busy ? now + settings.Quiet : newest.Count == 0 ? now : newest[^1].At + settings.Quiet;
    }

    private static DateTimeOffset Began(TurnRecord t) => t.StartedAt ?? DateTimeOffset.MinValue;

    /// <summary>When the oldest message the learner has not read reaches <see cref="MemoryLearningSettings.MaxWait"/>; null when none waits.</summary>
    private static async Task<DateTimeOffset?> CapAtAsync(IQuerySession q, IConversationReader reader, Guid threadId, MemoryLearnCase found,
        long? upToVersion, MemoryLearningSettings settings, CancellationToken ct)
    {
        var claim = await q.LoadAsync<MemoryLearning>(MemoryLearning.IdFor(threadId, found.Agent.Id), ct);
        return await OldestUnreadCapAsync(reader, threadId, found, claim?.UpToVersion ?? 0, upToVersion, settings, ct);
    }

    private static async Task<DateTimeOffset?> OldestUnreadCapAsync(IConversationReader reader, Guid threadId, MemoryLearnCase found,
        long cursor, long? upToVersion, MemoryLearningSettings settings, CancellationToken ct)
    {
        var oldest = await reader.ReadSinceAsync(new ThreadId(threadId), found.RoomPeopleNow, found.Org, cursor, 1, ct, upToVersion);
        return oldest.Count == 0 ? null : oldest[0].At + settings.MaxWait;
    }

    /// <summary>The cap runs learning only when no turn of the chat is open, whatever its age: an open turn may still read outside content.</summary>
    private static bool Capped(DateTimeOffset? capAt, IReadOnlyList<TurnRecord> openTurns, DateTimeOffset now) =>
        capAt is { } at && at <= now && openTurns.Count == 0;

    /// <summary>Past the cap: now with no turn open, else again in half the quiet time; before it, the earlier of quiet and the cap.</summary>
    internal static DateTimeOffset DueAt(DateTimeOffset quietDue, DateTimeOffset? capAt, IReadOnlyList<TurnRecord> openTurns, DateTimeOffset now,
        MemoryLearningSettings settings) =>
        Capped(capAt, openTurns, now) ? now
        : capAt is { } reached && reached <= now ? now + settings.Quiet / 2
        : openTurns.Count == 0 && capAt is { } at && at < quietDue ? at
        : quietDue;
}

/// <summary>Snapshot of the conversation and agent checked before and after running the memory learner.</summary>
public sealed record MemoryLearnCase(
    ConversationThread Thread,
    Room Room,
    AgentDefinition Agent,
    OrgSnapshot Org,
    IReadOnlySet<PersonId> RoomPeopleNow)
{
    public string Home =>
        AgentMemoryAccess.ShouldWriteShared(Agent, Room.Kind == RoomKind.Private)
        && AgentMemoryAccess.UsableForAudience(RoomPeopleNow, Agent, Org)
            ? Scope.Agent(new AgentId(Agent.Id)).ToString()
            : Room.Kind == RoomKind.Private
                ? Scope.Person(new PersonId(Room.People[0])).ToString()
                : Scope.Room(new RoomId(Room.Id)).ToString();

    public static async Task<MemoryLearnCase?> LoadAsync(IQuerySession q, IOrgSnapshotSource snapshots, Guid threadId, string agentName, CancellationToken ct)
    {
        if (await q.LoadAsync<ConversationThread>(threadId, ct) is not { Closed: false } thread) return null;
        if (await q.LoadAsync<Room>(thread.RoomId, ct) is not { Gone: false, Archived: false, People.Count: > 0 } room) return null;
        if (!AgentId.TryParse(agentName, out _) || !room.Agents.Contains(agentName)) return null;
        if (await q.LoadAsync<AgentDefinition>(agentName, ct) is not { } agent
            || agent.OrgId != room.OrgId
            || !MemoryTools.LearnsFromChats(agent))
            return null;

        var org = await snapshots.GetAsync(new OrgId(room.OrgId), ct);
        var people = room.People.Select(p => new PersonId(p)).ToHashSet();
        return new MemoryLearnCase(thread, room, agent, org, people);
    }
}
