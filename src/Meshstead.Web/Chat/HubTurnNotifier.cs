using Marten;
using Microsoft.AspNetCore.SignalR;
using Meshstead.Addressing;
using Meshstead.Agents;
using Meshstead.Artifacts;
using Meshstead.Delivery;
using Meshstead.Mcp;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Turns;
using Meshstead.UiCards;

namespace Meshstead.Web.Chat;

/// <summary>
/// Pushes turn and message events to hub connections. Every send is computed per connection at
/// send time: the connection's person must be a <em>current</em> member of the room, and for a
/// message record must pass <see cref="VisibilityPolicy.CanSee"/>. A turn-scoped send (its bubble, a reset, its tool lines,
/// its end, its failure) goes only to the turn's audience who are still in the room (<see cref="TurnContext.Audience"/>, the
/// set the turn's prompt is read for): someone added while it runs sees nothing of it, an admin included, and sees the next
/// turn as anyone does. Group membership alone is never
/// trusted, so a removed person stops receiving even on an open connection. Every send except
/// <see cref="Delta"/> reads the room afresh, so it stops at once. A streamed delta uses
/// <see cref="RoomMembershipCache"/>, so it can lag removal by up to its <c>MaxAge</c> (1 s) after
/// the change commits, less when the <c>RoomPeopleChanged</c> handler has already evicted the room.
/// </summary>
public sealed class HubTurnNotifier(IHubContext<ChatHub> hub, ConnectionRegistry registry, IDocumentStore store, EngagementSettings engagement, TimeProvider clock, RoomMembershipCache membership) : ITurnNotifier
{
    /// <summary>A turn's bubble, to its audience still in the room. A listening turn's says so (<c>listening: true</c>); a named one's has no such field.</summary>
    public Task TurnStarted(TurnContext ctx, bool listening = false) =>
        SendAsync(ctx.Thread.Value, ctx.Room.Value, ctx.Audience.Contains, "turnStarted", listening
            ? new { turnId = ctx.Turn.Value, threadId = ctx.Thread.Value, agent = ctx.Agent.Value, listening = true }
            : new { turnId = ctx.Turn.Value, threadId = ctx.Thread.Value, agent = ctx.Agent.Value });

    /// <summary>
    /// The only send that uses the cached membership: a reply streams many deltas, and loading the
    /// room for each is wasted work. When a room's people change, the <c>RoomPeopleChanged</c> handler
    /// evicts the room after the change commits; until it runs, an entry may be stale by up to
    /// <see cref="RoomMembershipCache.MaxAge"/>.
    /// </summary>
    public async Task Delta(TurnContext ctx, string text)
    {
        var joined = registry.InThread(ctx.Thread.Value);
        if (joined.Count == 0) return;
        if (await membership.GetAsync(ctx.Room.Value, CancellationToken.None) is not { } people) return;

        // Only the step's audience: someone added since the step began was not who it was speaking to.
        var recipients = joined.Where(c => people.Contains(c.Person.Value) && ctx.Audience.Contains(c.Person)).Select(c => c.ConnectionId).ToList();
        if (recipients.Count > 0)
            await hub.Clients.Clients(recipients).SendAsync("turnDelta", new { turnId = ctx.Turn.Value, text });
    }

    /// <summary>The step will be tried again: clients drop what it streamed so far. To the turn's audience still in the room.</summary>
    public Task StepRetrying(TurnContext ctx) =>
        SendAsync(ctx.Thread.Value, ctx.Room.Value, ctx.Audience.Contains, "turnReset", new { turnId = ctx.Turn.Value });

    /// <summary>A person steered a running turn: pushed to the turn's pinned audience currently in the thread.</summary>
    public Task TurnSteered(BroadcastTurnSteered m) =>
        SendAsync(m.ThreadId, m.RoomId, p => TurnContextBuilder.Pins(m.Audience, p.Value), "turnSteered", new
        {
            threadId = m.ThreadId,
            turnId = m.TurnId,
            by = m.By,
            byName = m.ByName,
            text = m.Text,
            at = m.At,
        });

    /// <summary>A tool call started. To the turn's audience still in the room, like <see cref="TurnStarted"/>.</summary>
    public Task ToolStarted(TurnContext ctx, string callId, string tool) =>
        SendAsync(ctx.Thread.Value, ctx.Room.Value, ctx.Audience.Contains, "toolStarted", new { threadId = ctx.Thread.Value, turnId = ctx.Turn.Value, callId, tool });

    /// <summary>A tool call finished. Carries how it ended, never its content (which has its own visibility). To the turn's audience still in the room.</summary>
    public Task ToolFinished(TurnContext ctx, string callId, ToolOutcome outcome) =>
        SendAsync(ctx.Thread.Value, ctx.Room.Value, ctx.Audience.Contains, "toolFinished", new { threadId = ctx.Thread.Value, turnId = ctx.Turn.Value, callId, outcome });

    /// <summary>A turn's structured checklist changed. To the turn's audience still in the room, like <see cref="ToolStarted"/>.</summary>
    public Task ChecklistUpdated(TurnContext ctx, IReadOnlyList<ChecklistItem> tasks) =>
        SendAsync(ctx.Thread.Value, ctx.Room.Value, ctx.Audience.Contains, ChatHub.TurnChecklistUpdated, new
        {
            threadId = ctx.Thread.Value,
            turnId = ctx.Turn.Value,
            agent = ctx.Agent.Value,
            tasks = tasks.Select(t => new { id = t.Id, title = t.Title, status = t.Status }).ToList(),
        });

    /// <summary>
    /// A part (a shared file, or a skill's change) stored after its call's result. Computed per connection at send time: the
    /// connection's person must be in the room now (<see cref="SendAsync"/>) and pass <see cref="VisibilityPolicy.CanSee"/> for the
    /// part's own visibility (the final visibility of the result that carried it), against the org as it is now: what a fetch and a
    /// reload would decide (<see cref="ChatArtifactStore"/> asks the same rule). Only a file part the projection accepts (<see cref="ChatArtifact.Accepts"/>) or a
    /// skill-change part of version 1 (<see cref="IsSkillChange"/>) is sent. Carries what the chat draws, never the bytes.
    /// </summary>
    public async Task TurnPart(TurnContext ctx, TurnPartAdded part, long seq)
    {
        // Only what a reload would show too: a part the projection rejects has no file to fetch.
        if (!(ChatArtifact.Accepts(part) || IsSkillChange(part) || IsPreview(part) || IsKnowledgeCitation(part) || IsUiCard(part) || IsMcpApp(part))
            || registry.InThread(ctx.Thread.Value).Count == 0)
            return;

        OrgSnapshot org;
        await using (var q = store.QuerySession())
            org = await new MartenOrgSnapshotSource(q).GetAsync(ctx.Org, CancellationToken.None);
        var visibility = RecordVisibility.From(part.Scope);

        await SendAsync(ctx.Thread.Value, ctx.Room.Value, p => VisibilityPolicy.CanSee(p, visibility, org), "turnPart",
            TurnPartView.From(ctx.Thread.Value, part, seq));
    }

    /// <summary>A skill-change part, version 1: the in-turn notice of a save (only skill_manage's result makes one, from its stored version).</summary>
    private static bool IsSkillChange(TurnPartAdded part) =>
        part is { Kind: TurnPartKinds.SkillChange, KindVersion: TurnPartKinds.SkillChangeVersion };

    /// <summary>A live preview part, version 1: points at a workspace server port.</summary>
    private static bool IsPreview(TurnPartAdded part) =>
        part is { Kind: TurnPartKinds.Preview, KindVersion: TurnPartKinds.PreviewVersion }
        && PreviewPartData.TryParse(part.DataJson) is not null;

    /// <summary>A clickable knowledge citation part, version 1.</summary>
    private static bool IsKnowledgeCitation(TurnPartAdded part) =>
        part is { Kind: TurnPartKinds.KnowledgeCitation, KindVersion: TurnPartKinds.KnowledgeCitationVersion }
        && Meshstead.Knowledge.KnowledgeCitationPartData.TryParse(part.DataJson) is not null;

    /// <summary>A structured declarative UI card part, version 1.</summary>
    private static bool IsUiCard(TurnPartAdded part) =>
        part is { Kind: TurnPartKinds.UiCard, KindVersion: TurnPartKinds.UiCardVersion }
        && UiCardPartData.TryParse(part.DataJson) is not null;

    /// <summary>An interactive sandboxed MCP App part, version 1.</summary>
    private static bool IsMcpApp(TurnPartAdded part) =>
        part is { Kind: TurnPartKinds.McpApp, KindVersion: TurnPartKinds.McpAppVersion }
        && McpAppPartData.TryParse(part.DataJson) is not null;

    /// <summary>The turn ended: clients drop its bubble. To the turn's audience still in the room.</summary>
    public Task TurnCompleted(TurnContext ctx) =>
        SendAsync(ctx.Thread.Value, ctx.Room.Value, ctx.Audience.Contains, "turnCompleted", new { turnId = ctx.Turn.Value });

    /// <summary>
    /// The turn's audience still in the room gets the plain message; the admins among them also get the provider's own error, to
    /// fix it. An admin added while the turn ran is not in its audience and gets neither.
    /// </summary>
    public async Task TurnFailed(TurnContext ctx, string userMessage, string detail)
    {
        HashSet<PersonId> admins;
        await using (var q = store.QuerySession())
            admins = (await q.Query<Person>()
                    .Where(p => p.OrgId == ctx.Org.Value && p.Role == OrgRole.Admin)
                    .Select(p => p.Id)
                    .ToListAsync())
                .Select(id => new PersonId(id))
                .ToHashSet();

        await SendAsync(ctx.Thread.Value, ctx.Room.Value, p => ctx.Audience.Contains(p) && !admins.Contains(p), "turnFailed",
            new { turnId = ctx.Turn.Value, message = userMessage });
        await SendAsync(ctx.Thread.Value, ctx.Room.Value, p => ctx.Audience.Contains(p) && admins.Contains(p), "turnFailed",
            new { turnId = ctx.Turn.Value, message = userMessage, detail });
    }

    /// <summary>
    /// The thread's checkpoints changed without a turn ending (its files were measured once it had): room members re-read
    /// them, and the endpoint decides what each may see. It carries nothing else.
    /// </summary>
    public Task CheckpointsChanged(Guid threadId, Guid roomId) =>
        SendAsync(threadId, roomId, null, "checkpointsChanged", new { threadId });

    /// <summary>Prompt-cache warm state changed (or cleared on compaction) for a thread.</summary>
    public Task PromptCacheChanged(TurnContext ctx, PromptCacheState? state)
    {
        if (state is null)
        {
            return SendAsync(ctx.Thread.Value, ctx.Room.Value, null, "promptCacheChanged", new
            {
                threadId = ctx.Thread.Value,
                cleared = true,
            });
        }

        var now = clock.GetUtcNow();
        var expiresInSeconds = Math.Max(0, (state.WarmUntil - now).TotalSeconds);
        return SendAsync(ctx.Thread.Value, ctx.Room.Value, null, "promptCacheChanged", new
        {
            threadId = ctx.Thread.Value,
            cleared = false,
            entry = new PromptCacheEntryView(
                state.Agent,
                state.Tier,
                state.TtlSeconds,
                state.WarmUntil,
                expiresInSeconds,
                state.Provider,
                state.Model,
                state.LastCacheCreationTokens,
                state.LastCacheReadTokens),
        });
    }

    /// <summary>The thread's listening agents, pushed to room members (engaged, sent away, or the clock moved).</summary>
    public async Task ListeningChanged(Guid threadId)
    {
        ConversationThread? thread;
        Room? room;
        await using (var q = store.QuerySession())
        {
            thread = await q.LoadAsync<ConversationThread>(threadId);
            room = thread is null ? null : await q.LoadAsync<Room>(thread.RoomId);
        }
        if (thread is null || room is null) return;
        await SendAsync(threadId, room.Id, null, "listeningChanged",
            new { threadId, listening = ListeningView.For(thread, room, engagement, clock.GetUtcNow()) });
    }

    public async Task MessagePosted(MessageRecord record)
    {
        await using var q = store.QuerySession();
        var batch = q.CreateBatchQuery();
        var orgRead = batch.Load<Organization>(record.OrgId);
        var peopleRead = batch.Query<Person>().Where(p => p.OrgId == record.OrgId && p.DisabledAt == null).ToList();
        var roomsRead = batch.Query<Room>().Where(r => r.OrgId == record.OrgId && r.DeletingAt == null).ToList();
        var groupsRead = batch.Query<OrgGroup>().Where(g => g.OrgId == record.OrgId).ToList();
        var roomRead = batch.Load<Room>(record.RoomId);
        var authorAgentRead = record.AuthorKind == AuthorKind.Agent
            ? batch.Load<AgentDefinition>(record.AuthorId)
            : null;
        var authorPersonRead = record.AuthorKind is not (AuthorKind.Agent or AuthorKind.Job or AuthorKind.Process or AuthorKind.Subagent)
            && Guid.TryParse(record.AuthorId, out var pid)
            ? batch.Load<Person>(pid)
            : null;
        var threadRead = record.AuthorKind == AuthorKind.Agent
            ? batch.Load<ConversationThread>(record.ThreadId)
            : null;
        await batch.Execute(CancellationToken.None);

        var org = MartenOrgSnapshotSource.BuildSnapshot(
            new OrgId(record.OrgId), await orgRead, await peopleRead, await roomsRead, await groupsRead);
        var room = await roomRead;
        var visibility = record.ToVisibility();

        var authorName = record.AuthorKind switch
        {
            AuthorKind.Agent => (await authorAgentRead!)?.DisplayName,
            // From the name the job's message was posted with, never by loading the job.
            AuthorKind.Job => JobPosts.Label(record.Job),
            AuthorKind.Process => ProcessPosts.Label(record.Process),
            AuthorKind.Subagent => SubagentPosts.Label(record.Subagent),
            _ => authorPersonRead is not null ? (await authorPersonRead)?.DisplayName : null,
        };

        object? attempts = null;
        if (record.AuthorKind == AuthorKind.Agent && record.InReplyTo is { } triggerId && room is not null)
        {
            // Wall-1: hydrate live attempts strictly for the whole room audience, never {speaker},
            // so a private attempt is never broadcast to other members of a shared room.
            var roomAudience = room.People.Select(p => new PersonId(p)).ToHashSet();
            var rawAttempts = await new MartenConversationReader(q).ReadRegeneratedAttemptsAsync(
                new ThreadId(record.ThreadId), [triggerId], roomAudience, org, CancellationToken.None);
            var agentAttempts = rawAttempts
                .Where(a => string.Equals(a.AuthorId, record.AuthorId, StringComparison.Ordinal))
                .ToList();
            if (agentAttempts.Count > 1)
            {
                var attemptNames = agentAttempts.Any(a => a.Reactions is { Count: > 0 })
                    ? await AuthorNames.LoadAsync(q, record.OrgId, CancellationToken.None)
                    : null;
                attempts = agentAttempts.Select(a => new MessageAttemptView(
                    a.Id,
                    a.TurnId,
                    a.Text,
                    a.At,
                    a.Fallback,
                    a.RoutingNote,
                    MessageAttachmentView.ListOf(a),
                    attemptNames is not null ? MessageReactionGroupView.ListOf(a, attemptNames) : null,
                    Superseded: a.SupersededAt is not null)).ToList();
            }
        }

        await SendWithRoomAsync(record.ThreadId, room, p => VisibilityPolicy.CanSee(p, visibility, org), "messagePosted", new
        {
            messageId = record.Id,
            threadId = record.ThreadId,
            authorKind = record.AuthorKind,
            authorId = record.AuthorId,
            authorName = authorName ?? "Someone",
            text = record.Text,
            at = record.At,
            turnId = record.TurnId,
            job = MessageJob.Of(record),
            fallback = record.Fallback,
            routingNote = record.RoutingNote,
            attachments = MessageAttachmentView.ListOf(record),
            inReplyTo = record.InReplyTo,
            agentHop = record.AgentHop,
            editedAt = record.EditedAt,
            attempts,
        });

        // An agent's post restarts its idle clock, so clients get the new expiry.
        if (record.AuthorKind == AuthorKind.Agent && await threadRead! is { } thread && room is not null)
        {
            await SendWithRoomAsync(record.ThreadId, room, null, "listeningChanged",
                new { threadId = record.ThreadId, listening = ListeningView.For(thread, room, engagement, clock.GetUtcNow()) });
        }

        await SendMessageAlertsAsync(q, record, room, org, visibility, authorName);
    }

    /// <summary>Tells connections currently in the thread that a message's text was edited.</summary>
    public async Task MessageEdited(MessageRecord record)
    {
        await using var q = store.QuerySession();
        var org = await new MartenOrgSnapshotSource(q).GetAsync(new OrgId(record.OrgId), CancellationToken.None);
        var visibility = record.ToVisibility();

        await SendAsync(record.ThreadId, record.RoomId, p => VisibilityPolicy.CanSee(p, visibility, org), ChatHub.MessageEdited, new
        {
            messageId = record.Id,
            threadId = record.ThreadId,
            text = record.Text,
            editedAt = record.EditedAt,
        });
    }

    /// <summary>Tells connections currently in the thread that a message was deleted.</summary>
    public async Task MessageDeleted(BroadcastMessageDeleted m)
    {
        await using var q = store.QuerySession();
        var org = await new MartenOrgSnapshotSource(q).GetAsync(new OrgId(m.OrgId), CancellationToken.None);
        var visibility = RecordVisibility.From(m.Scope);

        await SendAsync(m.ThreadId, m.RoomId, p => VisibilityPolicy.CanSee(p, visibility, org), ChatHub.MessageDeleted, new
        {
            messageId = m.MessageId,
            threadId = m.ThreadId,
        });
    }

    /// <summary>Tells connections currently in the thread that an agent reply was superseded.</summary>
    public async Task MessageSuperseded(BroadcastMessageSuperseded m)
    {
        await using var q = store.QuerySession();
        var org = await new MartenOrgSnapshotSource(q).GetAsync(new OrgId(m.OrgId), CancellationToken.None);
        var visibility = RecordVisibility.From(m.Scope);

        await SendAsync(m.ThreadId, m.RoomId, p => VisibilityPolicy.CanSee(p, visibility, org), ChatHub.MessageSuperseded, new
        {
            messageId = m.MessageId,
            threadId = m.ThreadId,
            kind = m.Kind,
            replacementTurnId = m.ReplacementTurnId,
        });
    }

    /// <summary>Tells connections currently in the thread that a message's reactions changed.</summary>
    public async Task MessageReactionsChanged(MessageRecord record)
    {
        await using var q = store.QuerySession();
        var org = await new MartenOrgSnapshotSource(q).GetAsync(new OrgId(record.OrgId), CancellationToken.None);
        var names = await AuthorNames.LoadAsync(q, record.OrgId, CancellationToken.None);
        var visibility = record.ToVisibility();

        await SendAsync(record.ThreadId, record.RoomId, p => VisibilityPolicy.CanSee(p, visibility, org), ChatHub.MessageReactionsChanged, new
        {
            messageId = record.Id,
            threadId = record.ThreadId,
            reactions = MessageReactionGroupView.ListOf(record, names) ?? [],
        });
    }

    private async Task SendMessageAlertsAsync(IQuerySession q, MessageRecord record, Room? room, OrgSnapshot org, Visibility visibility, string? authorName)
    {
        if (record.AuthorKind is AuthorKind.Subagent or AuthorKind.Process) return;

        if (room is null || room.Gone) return;

        Guid? senderId = record.AuthorKind == AuthorKind.Person && Guid.TryParse(record.AuthorId, out var sid) ? sid : null;
        var candidates = new List<Guid>();
        foreach (var personId in room.People)
        {
            if (senderId == personId) continue;
            var pid = new PersonId(personId);
            if (!VisibilityPolicy.CanSee(pid, visibility, org)) continue;
            if (registry.ConnectionsOf(pid).Count == 0) continue;
            if (registry.IsViewingThread(pid, record.ThreadId)) continue;
            candidates.Add(personId);
        }
        if (candidates.Count == 0) return;

        var batch = q.CreateBatchQuery();
        var hiddenRead = batch.Query<HiddenThread>()
            .Where(h => h.ThreadId == record.ThreadId && h.PersonId.IsOneOf(candidates))
            .Select(h => h.PersonId)
            .ToList();
        var threadPrefsRead = batch.Query<ThreadNotificationPref>()
            .Where(p => p.ThreadId == record.ThreadId && p.PersonId.IsOneOf(candidates))
            .ToList();
        var roomPrefsRead = batch.Query<RoomNotificationPref>()
            .Where(p => p.RoomId == record.RoomId && p.PersonId.IsOneOf(candidates))
            .ToList();
        var needsMentionLookup = record.AuthorKind == AuthorKind.Person && room.Kind == RoomKind.Shared;
        var peopleRead = needsMentionLookup
            ? batch.Query<Person>().Where(p => p.Id.IsOneOf(room.People)).ToList()
            : null;
        var agentsRead = needsMentionLookup && room.Agents.Count > 0
            ? batch.Query<AgentDefinition>().Where(a => a.Id.IsOneOf(room.Agents)).ToList()
            : null;
        await batch.Execute(CancellationToken.None);

        var hiddenSet = (await hiddenRead).ToHashSet();
        var threadPrefs = (await threadPrefsRead).ToDictionary(p => p.PersonId);
        var roomPrefs = (await roomPrefsRead).ToDictionary(p => p.PersonId);
        var peopleNames = peopleRead is not null
            ? (await peopleRead).ToDictionary(p => p.Id, p => p.DisplayName)
            : new Dictionary<Guid, string>();
        var roomAgents = agentsRead is not null
            ? (await agentsRead).Select(a => new RoomAgent(a.Id, a.DisplayName)).ToList()
            : new List<RoomAgent>();

        var now = clock.GetUtcNow();
        var preview = DeliveryText.PlainPreview(record.Text, 120);
        var isShared = room.Kind == RoomKind.Shared;

        foreach (var recipientId in candidates)
        {
            if (hiddenSet.Contains(recipientId)) continue;

            var effectiveLevel = NotificationLevel.All;
            if (threadPrefs.TryGetValue(recipientId, out var tp))
            {
                var expired = tp.Level != NotificationLevel.All && tp.MutedUntil is { } until && until <= now;
                if (!expired)
                    effectiveLevel = tp.Level;
                else if (roomPrefs.TryGetValue(recipientId, out var rpFallback))
                    effectiveLevel = rpFallback.EffectiveAt(now).Level;
            }
            else if (roomPrefs.TryGetValue(recipientId, out var rp))
            {
                effectiveLevel = rp.EffectiveAt(now).Level;
            }

            var isMention = false;
            if (needsMentionLookup)
            {
                var recipientName = peopleNames.GetValueOrDefault(recipientId, "");
                var otherPeople = room.People
                    .Where(p => p != senderId)
                    .Select(p => peopleNames.GetValueOrDefault(p, ""))
                    .Where(n => !string.IsNullOrEmpty(n))
                    .ToList();
                isMention = !string.IsNullOrEmpty(recipientName)
                    && Addressing.Addressing.IsPersonMentioned(record.Text, recipientName, roomAgents, otherPeople);
            }

            var notify = effectiveLevel switch
            {
                NotificationLevel.Muted => false,
                NotificationLevel.MentionsOnly => isMention,
                _ => true,
            };

            var title = record.AuthorKind switch
            {
                AuthorKind.Person when isMention => DeliveryText.PersonMentionTitle(authorName, room.Name, isShared),
                AuthorKind.Person => DeliveryText.PersonMessageTitle(authorName, room.Name, isShared),
                AuthorKind.Agent => DeliveryText.AgentReplyTitle(authorName, room.Name, isShared),
                AuthorKind.Job => authorName ?? DeliveryText.JobNoticeTitle(),
                _ => "Meshstead",
            };

            var connections = registry.ConnectionsOf(new PersonId(recipientId));
            if (connections.Count > 0)
            {
                await hub.Clients.Clients(connections).SendAsync(ChatHub.MessageAlert, new
                {
                    roomId = record.RoomId,
                    threadId = record.ThreadId,
                    messageId = record.Id,
                    roomKind = room.Kind.ToString(),
                    isMainThread = room.MainThreadId == record.ThreadId,
                    authorKind = record.AuthorKind.ToString(),
                    authorId = record.AuthorId,
                    authorName = authorName ?? "Someone",
                    title,
                    preview,
                    at = record.At,
                    notify,
                });
            }
        }
    }

    /// <summary>
    /// An approval card, computed per connection: only a connection whose person may see the card
    /// (<see cref="ApprovalAuthority.CanSeeCard"/>, against the org as it is now) gets it, each with its own
    /// <c>canApprove</c>, <c>canDeny</c>, <c>canAllowTurn</c> and <c>canAlwaysAllow</c>, and the card's keys. <c>listening</c> says the
    /// turn is a listening one (<paramref name="listening"/>), so the card offers Send away.
    /// </summary>
    public async Task ApprovalRequested(TurnContext ctx, PendingApproval approval, bool listening = false)
    {
        var joined = registry.InThread(ctx.Thread.Value);
        if (joined.Count == 0) return;

        await using var q = store.QuerySession();
        var org = await new MartenOrgSnapshotSource(q).GetAsync(ctx.Org, CancellationToken.None);
        var ownerName = (await q.LoadAsync<Person>(approval.Owner))?.DisplayName ?? "Someone";
        foreach (var (connection, person) in joined)
        {
            if (ApprovalView.For(person, approval, ctx.Room, org, ownerName, listening) is not { } view) continue;
            await hub.Clients.Client(connection).SendAsync("approvalRequested", new
            {
                threadId = ctx.Thread.Value,
                view.TurnId,
                view.CallId,
                view.Agent,
                view.Tool,
                view.Arguments,
                view.Reason,
                view.Owner,
                view.OwnerName,
                view.Target,
                view.CanApprove,
                view.CanDeny,
                view.RequestedAt,
                view.ExpiresAt,
                view.TurnKey,
                view.StandingKey,
                view.StandingLabel,
                view.CanAllowTurn,
                view.CanAlwaysAllow,
                view.TurnLabel,
                view.Listening,
                view.YoloEligible,
            });
        }
    }

    /// <summary>
    /// How an approval ended, to the connections whose person may see the card now. When someone other than its owner
    /// decided it ("by X for Y"), every connection of the owner is told too, whether or not it has joined the thread.
    /// </summary>
    public async Task ApprovalResolved(TurnContext ctx, PendingApproval approval, bool granted, string reason, Guid? by)
    {
        await using var q = store.QuerySession();
        var byName = by is { } who ? (await q.LoadAsync<Person>(who))?.DisplayName ?? "Someone" : null;

        var joined = registry.InThread(ctx.Thread.Value);
        if (joined.Count > 0)
        {
            var org = await new MartenOrgSnapshotSource(q).GetAsync(ctx.Org, CancellationToken.None);
            var recipients = joined.Where(c => ApprovalAuthority.CanSeeCard(c.Person, approval, ctx.Room, org)).Select(c => c.ConnectionId).ToList();
            if (recipients.Count > 0)
                await hub.Clients.Clients(recipients).SendAsync("approvalResolved", new
                {
                    threadId = ctx.Thread.Value,
                    turnId = approval.TurnId,
                    callId = approval.CallId,
                    granted,
                    reason,
                    by,
                    byName,
                });
        }

        if (by is { } decider && decider != approval.Owner)
        {
            var owner = registry.ConnectionsOf(new PersonId(approval.Owner));
            if (owner.Count > 0)
                await hub.Clients.Clients(owner).SendAsync("approvalDecidedForYou",
                    new { threadId = ctx.Thread.Value, tool = approval.Tool, granted, byName });
        }
    }

    /// <summary>
    /// Tells every connection of a rule's owner that someone else took it back, so an open settings page reloads. The rule's
    /// id only: what it covered is read back from <c>GET /api/me/standing-approvals</c>, which keeps the notice.
    /// </summary>
    public async Task StandingApprovalTakenBack(Guid owner, Guid ruleId)
    {
        var connections = registry.ConnectionsOf(new PersonId(owner));
        if (connections.Count > 0)
            await hub.Clients.Clients(connections).SendAsync("standingApprovalTakenBack", new { ruleId });
    }

    private async Task SendAsync(Guid thread, Guid roomId, Func<PersonId, bool>? canSee, string method, object payload)
    {
        var joined = registry.InThread(thread);
        if (joined.Count == 0) return;

        await using var q = store.QuerySession();
        var room = await q.LoadAsync<Room>(roomId);
        await SendToJoinedAsync(joined, room, canSee, method, payload);
    }

    private Task SendWithRoomAsync(Guid thread, Room? room, Func<PersonId, bool>? canSee, string method, object payload)
    {
        var joined = registry.InThread(thread);
        return joined.Count == 0 ? Task.CompletedTask : SendToJoinedAsync(joined, room, canSee, method, payload);
    }

    private async Task SendToJoinedAsync(IReadOnlyList<(string ConnectionId, PersonId Person)> joined, Room? room, Func<PersonId, bool>? canSee, string method, object payload)
    {
        if (room is null) return;

        var recipients = joined
            .Where(c => room.People.Contains(c.Person.Value) && (canSee?.Invoke(c.Person) ?? true))
            .Select(c => c.ConnectionId)
            .ToList();
        if (recipients.Count > 0)
            await hub.Clients.Clients(recipients).SendAsync(method, payload);
    }
}
