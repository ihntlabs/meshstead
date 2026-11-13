using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;

namespace Meshstead.Turns;

/// <summary>Everything a step of a turn needs, read afresh for that step.</summary>
public sealed record LoadedTurn(
    TurnRecord Record,
    TurnContext Context,
    MessageRecord Trigger,
    AgentDefinition Agent,
    OrgSnapshot Org,
    IReadOnlyDictionary<PersonId, string> Names,
    IReadOnlyDictionary<string, string> AgentNames,
    IReadOnlyDictionary<PersonId, string> TimeZones)
{
    /// <summary>The org's name as it is now, which the agent's name line says it is in; empty when the org has none.</summary>
    public string OrgName { get; init; } = "";
}

/// <summary>
/// Loads a running turn for its next step. The context is rebuilt from the <em>current</em> room and org
/// every time (<see cref="TurnContextBuilder.Build"/>), so a changed audience takes effect at the next step,
/// not at the next turn. Reads only; whoever writes checks the record again under the thread lock.
/// </summary>
public static class TurnLoader
{
    /// <summary>
    /// Null when the turn has no record (nothing to do). Throws <see cref="TurnCannotRunException"/>,
    /// with a reason fit for <c>TurnFailed</c>, when the turn exists but can no longer run: its trigger,
    /// room or agent is gone, the room is archived (<see cref="Approvals.RoomArchivedReason"/>), or the speaker or agent has
    /// left the room.
    /// </summary>
    public static async Task<LoadedTurn?> LoadAsync(IDocumentStore store, IOrgSnapshotSource snapshots, Guid threadId, Guid turnId, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var record = await q.LoadAsync<TurnRecord>(turnId, ct);
        if (record is null || record.ThreadId != threadId) return null;

        var trigger = await q.LoadAsync<MessageRecord>(record.TriggerMessageId, ct);
        if (trigger is null || trigger.ThreadId != threadId)
            throw new TurnCannotRunException("The message the turn answers is gone.");
        var room = await q.LoadAsync<Room>(trigger.RoomId, ct);
        if (room is null or { Gone: true }) throw new TurnCannotRunException("The room is gone.");
        // An archived room is quiet: a step that has not begun does not begin, and the turn ends with this reason.
        if (room.Archived) throw new TurnCannotRunException(Approvals.RoomArchivedReason);
        var agent = await q.LoadAsync<AgentDefinition>(record.Agent, ct);
        if (agent is null || agent.OrgId != room.OrgId || !AgentId.TryParse(record.Agent, out var agentId))
            throw new TurnCannotRunException("The agent is gone.");

        var org = await snapshots.GetAsync(new OrgId(room.OrgId), ct);
        TurnContext ctx;
        try
        {
            ctx = TurnContextBuilder.Build(trigger, room, org, agentId, record.Audience);
        }
        catch (InvalidOperationException e)
        {
            // Build's own refusals (speaker or agent left the room); nothing here touches the database.
            throw new TurnCannotRunException(e.Message);
        }
        if (ctx.Turn.Value != turnId)
            throw new TurnCannotRunException("The turn does not belong to its trigger.");

        var people = await q.Query<Person>().Where(p => p.OrgId == room.OrgId).ToListAsync(ct);
        var names = people.ToDictionary(p => new PersonId(p.Id), p => p.DisplayName);
        var timeZones = people.ToDictionary(p => new PersonId(p.Id), p => p.TimeZone);
        var agentNames = (await q.Query<AgentDefinition>().Where(a => a.OrgId == room.OrgId).ToListAsync(ct))
            .ToDictionary(a => a.Id, a => a.DisplayName);
        var orgName = (await q.LoadAsync<Organization>(room.OrgId, ct))?.Name ?? "";
        return new LoadedTurn(record, ctx, trigger, agent, org, names, agentNames, timeZones) { OrgName = orgName };
    }

    /// <summary>
    /// A context good enough to announce that a turn ended, for a turn whose full context can no longer be
    /// built. Its audience is the turn's pinned audience still in the room, or empty for a turn from before pinning: every
    /// notifier send checks the room's current members itself.
    /// </summary>
    public static async Task<TurnContext?> NoticeContextAsync(IDocumentStore store, TurnRecord record, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var thread = await q.LoadAsync<ConversationThread>(record.ThreadId, ct);
        if (thread is null || !AgentId.TryParse(record.Agent, out var agent)) return null;
        var speaker = new PersonId(record.Speaker);
        var audience = new HashSet<PersonId>();
        if (record.Audience is { } pinned && await q.LoadAsync<Room>(thread.RoomId, ct) is { } room)
            audience = room.People.Where(pinned.Contains).Select(p => new PersonId(p)).ToHashSet();
        return new TurnContext(new OrgId(thread.OrgId), new RoomId(thread.RoomId), new ThreadId(thread.Id), speaker,
            audience, agent, ActingAgent: null,
            InitiatedBy: [new Initiator(InitiatorKind.Person, speaker.ToString())], new TurnId(record.Id));
    }
}
