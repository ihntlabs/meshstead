using Marten;
using Meshstead.Agents;
using Meshstead.Boards;
using Meshstead.ImageGen;
using Meshstead.Jobs;
using Meshstead.Mcp;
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

    /// <summary>The org document as loaded for this step.</summary>
    public Organization? Organization { get; init; }

    /// <summary>Enabled MCP servers for this org.</summary>
    public IReadOnlyList<McpServer> McpServers { get; init; } = [];

    /// <summary>The thread document as loaded for this step.</summary>
    public ConversationThread? Thread { get; init; }

    /// <summary>The room document as loaded for this step.</summary>
    public Room? Room { get; init; }

    /// <summary>The speaker document as loaded for this step.</summary>
    public Person? Speaker { get; init; }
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
        return await LoadAsync(q, snapshots, threadId, turnId, ct);
    }

    /// <summary>Session-scoped overload of <see cref="LoadAsync(IDocumentStore, IOrgSnapshotSource, Guid, Guid, CancellationToken)"/>.</summary>
    public static async Task<LoadedTurn?> LoadAsync(IQuerySession q, IOrgSnapshotSource snapshots, Guid threadId, Guid turnId, CancellationToken ct)
    {
        var record = await q.LoadAsync<TurnRecord>(turnId, ct);
        if (record is null || record.ThreadId != threadId) return null;

        var cardId = Initiators.BoardCardOf(record.InitiatedBy);
        var batch2 = q.CreateBatchQuery();
        var triggerRead = batch2.Load<MessageRecord>(record.TriggerMessageId);
        var agentRead = batch2.Load<AgentDefinition>(record.Agent);
        var cardRead = cardId is { } cid ? batch2.Load<WorkCard>(cid) : null;
        var chatRead = batch2.Load<ConversationThread>(threadId);
        await batch2.Execute(ct);

        var trigger = await triggerRead;
        if (trigger is null || trigger.ThreadId != threadId)
            throw new TurnCannotRunException("The message the turn answers is gone.");
        var agent = await agentRead;
        var card = cardRead is not null ? await cardRead : null;
        var chat = await chatRead;

        var batch3 = q.CreateBatchQuery();
        var roomRead = batch3.Load<Room>(trigger.RoomId);
        Task<Organization?>? orgRead = null;
        Task<IReadOnlyList<Person>>? peopleRead = null;
        Task<IReadOnlyList<Room>>? orgRoomsRead = null;
        Task<IReadOnlyList<OrgGroup>>? groupsRead = null;
        Task<IReadOnlyList<AgentDefinition>>? orgAgentsRead = null;
        Task<IReadOnlyList<McpServer>>? mcpRead = null;
        Task<SearchSetting?>? searchRead = null;
        Task<ImageGenSetting?>? imageGenRead = null;
        Task<bool>? chatGptRead = null;
        Task<IReadOnlyList<TurnRecord>>? onTriggerRead = null;

        if (agent is not null)
        {
            var orgId = agent.OrgId;
            var wantsSearch = agent.Tools.Contains(SearchSetting.ToolName);
            var wantsImageGen = agent.Tools.Contains(ImageGenSetting.ToolName);
            orgRead = batch3.Load<Organization>(orgId);
            peopleRead = batch3.Query<Person>().Where(p => p.OrgId == orgId).ToList();
            orgRoomsRead = batch3.Query<Room>().Where(r => r.OrgId == orgId && r.DeletingAt == null).ToList();
            groupsRead = batch3.Query<OrgGroup>().Where(g => g.OrgId == orgId).ToList();
            orgAgentsRead = batch3.Query<AgentDefinition>().Where(a => a.OrgId == orgId).ToList();
            mcpRead = batch3.Query<McpServer>().Where(m => m.OrgId == orgId && m.Enabled).ToList();
            searchRead = wantsSearch ? batch3.Load<SearchSetting>(orgId) : null;
            imageGenRead = wantsImageGen ? batch3.Load<ImageGenSetting>(orgId) : null;
            chatGptRead = wantsImageGen
                ? batch3.Query<ChatGptAccountTokens>().Where(t => t.OrgId == orgId && !t.NeedsSignIn).Any()
                : null;
            onTriggerRead = record.Mode == TurnMode.Optional
                ? batch3.Query<TurnRecord>().Where(r => r.ThreadId == threadId && r.TriggerMessageId == trigger.Id).ToList()
                : null;
        }
        await batch3.Execute(ct);

        var room = await roomRead;
        if (room is null or { Gone: true }) throw new TurnCannotRunException("The room is gone.");
        // An archived room is quiet: a step that has not begun does not begin, and the turn ends with this reason.
        if (room.Archived) throw new TurnCannotRunException(Approvals.RoomArchivedReason);
        if (!AgentRules.CanRun(agent, room.OrgId) || !AgentId.TryParse(record.Agent, out var agentId))
            throw new TurnCannotRunException("The agent is gone.");

        var organization = await orgRead!;
        var people = await peopleRead!;
        var orgRooms = await orgRoomsRead!;
        var groups = await groupsRead!;
        var orgAgents = await orgAgentsRead!;
        var mcpServers = await mcpRead!;

        var org = snapshots is MartenOrgSnapshotSource
            ? MartenOrgSnapshotSource.BuildSnapshot(new OrgId(room.OrgId), organization, people, orgRooms, groups)
            : await snapshots.GetAsync(new OrgId(room.OrgId), ct);

        TurnContext ctx;
        try
        {
            ctx = TurnContextBuilder.Build(trigger, room, org, agentId, record.Audience, record.InitiatedBy, agent, turnId: new TurnId(record.Id));
        }
        catch (InvalidOperationException e)
        {
            // Build's own refusals (speaker or agent left the room); nothing here touches the database.
            throw new TurnCannotRunException(e.Message);
        }
        if (ctx.Turn.Value != turnId)
            throw new TurnCannotRunException("The turn does not belong to its trigger.");
        if (!string.IsNullOrWhiteSpace(card?.WorkspaceKey))
            ctx = ctx with { WorkspaceKeyOverride = card.WorkspaceKey };

        if (organization is { JobsPaused: true } && Initiators.ByJob(ctx.InitiatedBy))
            throw new TurnCannotRunException(JobRuns.PausedReason);
        var searchReady = searchRead is not null && await searchRead is not null;
        var imageGenSetting = imageGenRead is not null ? await imageGenRead : null;
        var hasLinkedChatGptAccount = chatGptRead is not null && await chatGptRead;
        var imageGenReady = agent.Tools.Contains(ImageGenSetting.ToolName)
            && (imageGenSetting is { Disabled: false }
                || (imageGenSetting is null && hasLinkedChatGptAccount));

        var names = people.ToDictionary(p => new PersonId(p.Id), p => p.DisplayName);
        var timeZones = people.ToDictionary(p => new PersonId(p.Id), p => p.TimeZone);
        var speakerDoc = people.FirstOrDefault(p => p.Id == ctx.Speaker.Value);
        SpeakerProfile? speakerProfile = speakerDoc is not null
            && (!string.IsNullOrWhiteSpace(speakerDoc.Location)
                || speakerDoc.Units != UnitPreference.Auto
                || !string.IsNullOrWhiteSpace(speakerDoc.About))
            ? new SpeakerProfile(speakerDoc.Location, speakerDoc.Units, speakerDoc.About)
            : null;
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
        if (onTriggerRead is not null && roomAgents.Count > 0)
        {
            var roomAgentIds = roomAgents.Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
            onTrigger = PickLatestOnTrigger(await onTriggerRead, roomAgentIds);
        }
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
            Organization = organization,
            McpServers = mcpServers,
            Thread = chat,
            Room = room,
            Speaker = speakerDoc,
        };
    }

    internal static IReadOnlyDictionary<string, TurnStatus> PickLatestOnTrigger(
        IEnumerable<TurnRecord> turns,
        IReadOnlySet<string> roomAgentIds) =>
        turns
            .Where(r => roomAgentIds.Contains(r.Agent) && r.SupersededAt == null)
            .GroupBy(r => r.Agent, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(r => r.Status == TurnStatus.Queued ? 1 : 0)
                      .ThenByDescending(r => r.StartedAt ?? r.LastActivityAt ?? DateTimeOffset.MinValue)
                      .ThenByDescending(r => r.Id)
                      .First()
                      .Status,
                StringComparer.Ordinal);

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
