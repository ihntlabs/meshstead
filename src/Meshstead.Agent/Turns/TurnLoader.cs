using Marten;
using Meshstead.Agents;
using Meshstead.Boards;
using Meshstead.ImageGen;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Meshstead.Providers.ChatGpt;
using Meshstead.Rooms;
using Meshstead.Search;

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

    /// <summary>
    /// The room's other agents: those in the room's own agent list that exist in its org, each once, ordered by id, never
    /// this turn's agent. Never the org's other agents. Empty in a private room or a shared room with one agent.
    /// </summary>
    public IReadOnlyList<AgentDefinition> RoomAgents { get; init; } = [];

    /// <summary>
    /// What each of <see cref="RoomAgents"/> did with this turn's trigger, keyed by agent id: their turns on the same
    /// message in the same thread. Read only for a turn that may pass (the one told it); empty otherwise.
    /// </summary>
    public IReadOnlyDictionary<string, TurnStatus> OnTrigger { get; init; } = new Dictionary<string, TurnStatus>();

    /// <summary>
    /// The agent has <see cref="SearchSetting.ToolName"/> ticked and its org has a search setting: only then is the tool offered.
    /// Read only for an agent with the tool ticked; false for any other.
    /// </summary>
    public bool SearchReady { get; init; }

    /// <summary>
    /// The agent has <see cref="ImageGenSetting.ToolName"/> ticked and its org has an image generation setting: only then is the tool offered.
    /// Read only for an agent with the tool ticked; false for any other.
    /// </summary>
    public bool ImageGenReady { get; init; }

    /// <summary>Whether the room is private or shared.</summary>
    public RoomKind RoomKind { get; init; }

    /// <summary>Profile details for the current speaker, when any non-default profile field is set.</summary>
    public SpeakerProfile? SpeakerProfile { get; init; }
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
    /// room or agent is gone, the room is archived (<see cref="Approvals.RoomArchivedReason"/>), the speaker or agent has
    /// left the room, or a job set it going and the org's jobs are paused (<see cref="JobRuns.PausedReason"/>).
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
            ctx = TurnContextBuilder.Build(trigger, room, org, agentId, record.Audience, record.InitiatedBy, agent);
        }
        catch (InvalidOperationException e)
        {
            // Build's own refusals (speaker or agent left the room); nothing here touches the database.
            throw new TurnCannotRunException(e.Message);
        }
        if (ctx.Turn.Value != turnId)
            throw new TurnCannotRunException("The turn does not belong to its trigger.");
        if (Initiators.BoardCardOf(ctx.InitiatedBy) is { } cardId)
        {
            var card = await q.LoadAsync<WorkCard>(cardId, ct);
            if (!string.IsNullOrWhiteSpace(card?.WorkspaceKey))
                ctx = ctx with { WorkspaceKeyOverride = card.WorkspaceKey };
        }
        // Batch organization + conditional SearchSetting/ImageGenSetting in one round-trip.
        var wantsSearch = agent.Tools.Contains(SearchSetting.ToolName);
        var wantsImageGen = agent.Tools.Contains(ImageGenSetting.ToolName);
        var batch = q.CreateBatchQuery();
        var orgRead = batch.Load<Organization>(room.OrgId);
        var searchRead = wantsSearch ? batch.Load<SearchSetting>(room.OrgId) : null;
        var imageGenRead = wantsImageGen ? batch.Load<ImageGenSetting>(room.OrgId) : null;
        var chatGptRead = wantsImageGen
            ? batch.Query<ChatGptAccountTokens>().Where(t => t.OrgId == room.OrgId && !t.NeedsSignIn).Any()
            : null;
        await batch.Execute(ct);

        var organization = await orgRead;
        if (organization is { JobsPaused: true } && Initiators.ByJob(ctx.InitiatedBy))
            throw new TurnCannotRunException(JobRuns.PausedReason);
        var searchReady = searchRead is not null && await searchRead is not null;
        var imageGenSetting = imageGenRead is not null ? await imageGenRead : null;
        var hasLinkedChatGptAccount = chatGptRead is not null && await chatGptRead;
        var imageGenReady = wantsImageGen
            && (imageGenSetting is { Disabled: false }
                || (imageGenSetting is null && hasLinkedChatGptAccount));

        var people = await q.Query<Person>().Where(p => p.OrgId == room.OrgId).ToListAsync(ct);
        var names = people.ToDictionary(p => new PersonId(p.Id), p => p.DisplayName);
        var timeZones = people.ToDictionary(p => new PersonId(p.Id), p => p.TimeZone);
        var speakerDoc = people.FirstOrDefault(p => p.Id == ctx.Speaker.Value);
        SpeakerProfile? speakerProfile = speakerDoc is not null
            && (!string.IsNullOrWhiteSpace(speakerDoc.Location)
                || speakerDoc.Units != UnitPreference.Auto
                || !string.IsNullOrWhiteSpace(speakerDoc.About))
            ? new SpeakerProfile(speakerDoc.Location, speakerDoc.Units, speakerDoc.About)
            : null;
        var orgAgents = await q.Query<AgentDefinition>().Where(a => a.OrgId == room.OrgId).ToListAsync(ct);
        var agentNames = orgAgents.ToDictionary(a => a.Id, a => a.DisplayName);
        // The roster is the room's own agents, never the whole org. Taken from the org's list (one row per id) and kept
        // when the room lists it, so an id the room lists twice, or that is not an agent of this org, gives no mate.
        var inRoom = room.Agents.ToHashSet(StringComparer.Ordinal);
        var roomAgents = orgAgents
            .Where(a => inRoom.Contains(a.Id))
            .Where(a => a.Id != agent.Id)
            .OrderBy(a => a.Id, StringComparer.Ordinal)
            .ToList();
        // What the others did with this message, for a turn that may pass (the only one told it). Their turn ids derive from
        // the message and the agent, so one batched read; the thread and trigger are checked again, as for the turn itself.
        IReadOnlyDictionary<string, TurnStatus> onTrigger = new Dictionary<string, TurnStatus>();
        if (record.Mode == TurnMode.Optional && roomAgents.Count > 0)
            onTrigger = (await q.LoadManyAsync<TurnRecord>(ct, roomAgents.Select(a => TurnIds.ForTrigger(trigger.Id, a.Id).Value)))
                .Where(r => r.ThreadId == threadId && r.TriggerMessageId == trigger.Id)
                .ToDictionary(r => r.Agent, r => r.Status);
        var orgName = organization?.Name ?? "";
        return new LoadedTurn(record, ctx, trigger, agent, org, names, agentNames, timeZones)
        {
            OrgName = orgName,
            RoomAgents = roomAgents,
            OnTrigger = onTrigger,
            SearchReady = searchReady,
            ImageGenReady = imageGenReady,
            RoomKind = room.Kind,
            SpeakerProfile = speakerProfile,
        };
    }

    /// <summary>
    /// A context good enough to announce that a turn ended, for a turn whose full context can no longer be
    /// built. Its audience is the turn's pinned audience still in the room, or empty for a turn from before pinning: every
    /// notifier send checks the room's current members itself. Who set the turn going is read from its record, so a job's
    /// turn is announced as the job's.
    /// </summary>
    public static async Task<TurnContext?> NoticeContextAsync(IDocumentStore store, TurnRecord record, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var thread = await q.LoadAsync<ConversationThread>(record.ThreadId, ct);
        if (thread is null || !AgentId.TryParse(record.Agent, out var agent)) return null;
        var speaker = new PersonId(record.Speaker);
        var audience = new HashSet<PersonId>();
        if (record.Audience is { } pinned && await q.LoadAsync<Room>(thread.RoomId, ct) is { } room)
            audience = room.People.Where(p => TurnContextBuilder.Pins(pinned, p)).Select(p => new PersonId(p)).ToHashSet();
        return new TurnContext(new OrgId(thread.OrgId), new RoomId(thread.RoomId), new ThreadId(thread.Id), speaker,
            audience, agent, ActingAgent: null,
            InitiatedBy: Initiators.StoredOr(record.InitiatedBy, speaker), new TurnId(record.Id));
    }
}
