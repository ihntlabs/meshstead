using Marten;
using Marten.Events;
using Marten.Events.Archiving;
using Meshstead.Mcp;
using Meshstead.Orgs;

namespace Meshstead.Rooms;

/// <summary>
/// The one read path for message history, turn steps and thread summaries (guarded by
/// LayoutTests.single_read_path_for_message_records and single_read_path_covers_summaries). SQL narrows the candidates;
/// <see cref="VisibilityPolicy.UsableFor"/> decides every returned row, every call result and every summary.
/// </summary>
public sealed class MartenConversationReader(IQuerySession session) : IConversationReader
{
    /// <summary>The most messages one read returns, a turn's prompt included.</summary>
    public const int MaxLast = 500;
    private const int PageSize = 200;
    private const int SearchPageSize = 50;
    private const int MaxSearchPages = 10;

    public Task<IReadOnlyList<MessageRecord>> ReadAsync(ThreadId thread, IReadOnlySet<PersonId> audience, OrgSnapshot org, int last, CancellationToken ct,
        long? beforeVersion = null) =>
        ReadAfterAsync(thread, audience, org, last, after: null, ct, beforeVersion);

    /// <summary>As <see cref="ReadAsync"/>, keeping only messages after stream version <paramref name="after"/> and before <paramref name="beforeVersion"/> when set.</summary>
    private async Task<IReadOnlyList<MessageRecord>> ReadAfterAsync(ThreadId thread, IReadOnlySet<PersonId> audience, OrgSnapshot org, int last, long? after, CancellationToken ct,
        long? beforeVersion = null)
    {
        if (last <= 0 || audience.Count == 0 || beforeVersion is <= 0) return [];
        last = Math.Min(last, MaxLast);

        var scopes = CandidateScopes(audience, org);

        // Walk back from the newest candidate (or from beforeVersion when paging older history), keeping only what the whole
        // audience may see, until we have `last` of them or run out.
        var visible = new List<MessageRecord>(last);
        var before = beforeVersion;
        while (visible.Count < last)
        {
            var query = session.Query<MessageRecord>()
                .Where(m => m.ThreadId == thread.Value && m.Scope.IsOneOf(scopes) && m.SupersededAt == null);
            if (before is { } b) query = query.Where(m => m.Version < b);
            if (after is { } a) query = query.Where(m => m.Version > a);
            var page = await query.OrderByDescending(m => m.Version).Take(PageSize).ToListAsync(ct);
            if (page.Count == 0) break;

            foreach (var record in page)
            {
                if (VisibilityPolicy.UsableFor(audience, record.ToVisibility(), org))
                {
                    visible.Add(record);
                    if (visible.Count == last) break;
                }
            }
            before = page[^1].Version;
            if (page.Count < PageSize) break;
        }

        visible.Reverse();
        return visible;
    }

    public async Task<IReadOnlyList<MessageRecord>> ReadSinceAsync(ThreadId thread, IReadOnlySet<PersonId> audience, OrgSnapshot org,
        long afterVersion, int max, CancellationToken ct, long? upToVersion = null)
    {
        if (max <= 0 || audience.Count == 0) return [];
        max = Math.Min(max, MaxLast);
        var scopes = CandidateScopes(audience, org);

        var visible = new List<MessageRecord>(max);
        var after = afterVersion;
        while (visible.Count < max)
        {
            var query = session.Query<MessageRecord>()
                .Where(m => m.ThreadId == thread.Value && m.Version > after && m.Scope.IsOneOf(scopes) && m.SupersededAt == null);
            if (upToVersion is { } cap) query = query.Where(m => m.Version <= cap);
            var page = await query
                .OrderBy(m => m.Version)
                .Take(PageSize)
                .ToListAsync(ct);
            if (page.Count == 0) break;

            foreach (var record in page)
            {
                if (VisibilityPolicy.UsableFor(audience, record.ToVisibility(), org))
                {
                    visible.Add(record);
                    if (visible.Count == max) break;
                }
            }
            after = page[^1].Version;
            if (page.Count < PageSize) break;
        }
        return visible;
    }

    public async Task<IReadOnlyList<MessageRecord>> ReadByIdsAsync(IReadOnlyCollection<Guid> messageIds, IReadOnlySet<PersonId> audience,
        OrgSnapshot org, CancellationToken ct)
    {
        var ids = messageIds.Distinct().ToArray();
        if (ids.Length == 0 || audience.Count == 0) return [];

        var orgId = org.Id.Value;
        var found = await session.Query<MessageRecord>().Where(m => m.Id.IsOneOf(ids) && m.OrgId == orgId && m.SupersededAt == null).ToListAsync(ct);
        if (found.Count == 0) return [];
        // A deleted chat is closed before its messages are erased: from then on they are no one's to read.
        var open = (await session.LoadManyAsync<ConversationThread>(ct, found.Select(m => m.ThreadId).Distinct()))
            .Where(t => !t.Closed).Select(t => t.Id).ToHashSet();
        // Read here only what the chat would show them: a message of a room the whole audience is in now (the gate every history read
        // sits behind), so one scoped to a person, or shared with them, stays unread once they have left its room.
        return [.. found.Where(m => open.Contains(m.ThreadId)
            && org.RoomMembers.TryGetValue(new RoomId(m.RoomId), out var members) && audience.All(members.Contains)
            && VisibilityPolicy.UsableFor(audience, m.ToVisibility(), org))];
    }

    public async Task<IReadOnlySet<Guid>> ExistingMessageIdsAsync(IReadOnlyCollection<Guid> messageIds, OrgId org, CancellationToken ct)
    {
        var ids = messageIds.Distinct().ToArray();
        if (ids.Length == 0) return new HashSet<Guid>();

        var orgId = org.Value;
        var found = await session.Query<MessageRecord>().Where(m => m.Id.IsOneOf(ids) && m.OrgId == orgId && m.SupersededAt == null).ToListAsync(ct);
        if (found.Count == 0) return new HashSet<Guid>();

        var open = (await session.LoadManyAsync<ConversationThread>(ct, found.Select(m => m.ThreadId).Distinct()))
            .Where(t => !t.Closed).Select(t => t.Id).ToHashSet();
        return found.Where(m => open.Contains(m.ThreadId)).Select(m => m.Id).ToHashSet();
    }

    public async Task<ConversationContext> ReadContextAsync(ThreadId thread, IReadOnlySet<PersonId> audience, OrgSnapshot org, CancellationToken ct,
        TurnId? liveTurn = null)
    {
        if (audience.Count == 0) return new ConversationContext([], []);

        // A step and a summary were made in the thread's room, so they are only for an audience that is all in that
        // room now. A thread we cannot find has no room to check against: leave both out.
        var threadDoc = await session.LoadAsync<ConversationThread>(thread.Value, ct);
        var room = threadDoc?.RoomId is { } r ? new RoomId(r) : (RoomId?)null;
        var inRoom = room is { } roomId && VisibilityPolicy.UsableFor(audience, Visibility.Of(Scope.Room(roomId)), org);

        var summary = inRoom ? await UsableSummaryAsync(thread, room!.Value, audience, org, ct) : null;
        var after = summary?.UpToVersion;

        var messages = await ReadAfterAsync(thread, audience, org, MaxLast, after, ct);
        if (messages.Count == 0 || !inRoom) return new ConversationContext(messages, [], summary);

        var replyingTo = messages.Select(m => m.Id).ToArray();
        var stored = await session.Query<TurnStepRecord>()
            .Where(s => s.ThreadId == thread.Value && s.InReplyTo.IsOneOf(replyingTo))
            .ToListAsync(ct);

        // A step is decided after the message it answers, so a step answering a message after the summary is after it too.
        var supersededTurns = threadDoc!.SupersededTurns;
        var steps = stored
            .Where(s => s.TurnId == liveTurn?.Value || !supersededTurns.Contains(s.TurnId))
            .OrderBy(s => s.Version).ThenBy(s => s.TurnId).ThenBy(s => s.Step)
            .Select(s => ForAudience(s, audience, org, s.TurnId == liveTurn?.Value))
            .ToList();
        // A step with a withheld call loses what it said and asked. The turn being decided keeps its own (it is that audience's).
        var withheld = StepWithholding.Apply(steps, exempt: s => s.TurnId == liveTurn?.Value);
        return new ConversationContext(messages, withheld, summary);
    }

    /// <summary>
    /// The newest summary of the thread (highest <see cref="ThreadSummaryRecord.UpToVersion"/>) this audience may
    /// use, or null: everyone in the audience was in the summary's audience. A summary of another room is never used.
    /// </summary>
    private async Task<ThreadSummaryRecord?> UsableSummaryAsync(ThreadId thread, RoomId room, IReadOnlySet<PersonId> audience, OrgSnapshot org, CancellationToken ct)
    {
        var candidates = await session.Query<ThreadSummaryRecord>()
            .Where(s => s.ThreadId == thread.Value)
            .OrderByDescending(s => s.UpToVersion)
            .ToListAsync(ct);

        return candidates.FirstOrDefault(s =>
            s.RoomId == room.Value
            && !string.IsNullOrWhiteSpace(s.Text)
            && audience.All(p => s.Audience.Contains(p.Value)));
    }

    /// <summary>
    /// A copy of <paramref name="step"/> for this audience; the stored record is never changed. A finished
    /// call keeps its content only when the whole audience may see that content under the call's own
    /// visibility. Otherwise the content and the arguments are cleared and the call is marked withheld. A call that has not
    /// finished has no content to show, so it is handed back without any.
    /// </summary>
    private static TurnStepRecord ForAudience(TurnStepRecord step, IReadOnlySet<PersonId> audience, OrgSnapshot org, bool live) => new()
    {
        Id = step.Id,
        ThreadId = step.ThreadId,
        TurnId = step.TurnId,
        Step = step.Step,
        Agent = step.Agent,
        InReplyTo = step.InReplyTo,
        Text = step.Text,
        // Only the turn being decided gets its own reasoning back: no other turn, and no other audience, is ever sent it.
        Reasoning = live ? step.Reasoning : null,
        ReasoningItems = live && step.ReasoningItems is not null ? [.. step.ReasoningItems] : null,
        ReasoningSource = live ? step.ReasoningSource : null,
        Provider = step.Provider,
        Version = step.Version,
        Calls = [.. step.Calls.Select(c =>
        {
            var usable = c.State == StepCallState.Done && VisibilityPolicy.UsableFor(audience, CallVisibility(c), org);
            var withheld = c.State == StepCallState.Done && !usable;
            return new StepCall
            {
                CallId = c.CallId,
                Tool = c.Tool,
                // What a withheld call was asked to do goes with its result: a command or a file's text says as much.
                // The turn being decided keeps its own: it wrote them from what this audience may see.
                ArgumentsJson = withheld && !live ? StepWithholding.NoArguments : c.ArgumentsJson,
                State = c.State,
                Outcome = c.Outcome,
                Content = usable ? c.Content : null,
                Scope = c.Scope,
                Truncated = c.Truncated,
                Withheld = withheld,
                ApprovedBy = c.ApprovedBy,
                ApprovedMode = c.ApprovedMode,
                Images = usable && c.Images is { Count: > 0 } ? [.. c.Images] : null,
                ContentId = usable ? c.ContentId : null,
                ContentLength = usable ? c.ContentLength : null,
                CutAtChars = usable ? c.CutAtChars : null,
            };
        })],
    };

    /// <summary>The visibility a call's result carries. A scope that cannot be parsed is visible to nobody.</summary>
    private static Visibility CallVisibility(StepCall call) => RecordVisibility.From(call.Scope);

    /// <summary>
    /// A superset of the scopes <see cref="VisibilityPolicy.UsableFor"/> can accept for this
    /// audience: the org, every room the whole audience is in, and the person when the audience is
    /// one person. Matching is on the canonical spelling, which the projection stores.
    /// </summary>
    private static string[] CandidateScopes(IReadOnlySet<PersonId> audience, OrgSnapshot org)
    {
        var scopes = new List<string> { Scope.Org(org.Id).ToString() };
        foreach (var (room, members) in org.RoomMembers)
            if (audience.All(members.Contains))
                scopes.Add(Scope.Room(room).ToString());
        if (audience.Count == 1)
            scopes.Add(Scope.Person(audience.First()).ToString());
        return [.. scopes];
    }

    public async Task<IReadOnlyList<ConversationSearchHit>> SearchAsync(ConversationSearchOptions options, IReadOnlySet<PersonId> audience,
        OrgSnapshot org, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (audience.Count == 0 || options.Terms.Count == 0 || options.Limit <= 0) return [];

        var limit = Math.Clamp(options.Limit, 1, 20);
        var contextCount = Math.Clamp(options.ContextMessages, 0, 2);

        var allowedRoomIds = org.RoomMembers
            .Where(kv => audience.All(kv.Value.Contains))
            .Select(kv => kv.Key.Value)
            .Where(id => options.OnlyRoomId is not { } only || id == only)
            .ToArray();
        if (allowedRoomIds.Length == 0) return [];

        var liveRooms = (await session.LoadManyAsync<Room>(ct, allowedRoomIds))
            .Where(r => !r.Gone)
            .ToDictionary(r => r.Id);
        if (liveRooms.Count == 0) return [];

        var liveRoomIds = liveRooms.Keys.ToArray();
        var scopes = CandidateScopes(audience, org);
        var orgId = org.Id.Value;

        IQueryable<MessageRecord> BuildBaseQuery()
        {
            var q = session.Query<MessageRecord>()
                .Where(m => m.OrgId == orgId && m.RoomId.IsOneOf(liveRoomIds) && m.Scope.IsOneOf(scopes) && !m.OffRecord && m.SupersededAt == null);
            if (options.OnlyThreadId is { } onlyThread) q = q.Where(m => m.ThreadId == onlyThread);
            if (options.ExcludeThreadId is { } exclThread) q = q.Where(m => m.ThreadId != exclThread);
            if (options.AuthorKind is { } authorKind) q = q.Where(m => m.AuthorKind == authorKind);
            if (options.After is { } after) q = q.Where(m => m.At >= after);
            if (options.Before is { } before) q = q.Where(m => m.At <= before);
            foreach (var rawTerm in options.Terms)
            {
                var term = rawTerm;
                q = q.Where(m => m.Text.WebStyleSearch(term));
            }
            return q;
        }

        var threads = new Dictionary<Guid, ConversationThread>();
        var matched = new List<MessageRecord>(limit);
        for (var pageIndex = 0; pageIndex < MaxSearchPages && matched.Count < limit; pageIndex++)
        {
            var page = await BuildBaseQuery()
                .OrderByDescending(m => m.At)
                .ThenByDescending(m => m.Version)
                .Skip(pageIndex * SearchPageSize)
                .Take(SearchPageSize)
                .ToListAsync(ct);
            if (page.Count == 0) break;

            var missingThreads = page.Select(m => m.ThreadId).Distinct().Where(id => !threads.ContainsKey(id)).ToArray();
            if (missingThreads.Length > 0)
            {
                foreach (var thread in await session.LoadManyAsync<ConversationThread>(ct, missingThreads))
                    threads[thread.Id] = thread;
            }

            foreach (var msg in page)
            {
                if (!liveRooms.ContainsKey(msg.RoomId)) continue;
                if (!threads.TryGetValue(msg.ThreadId, out var thread) || thread.Closed) continue;
                if (!VisibilityPolicy.UsableFor(audience, msg.ToVisibility(), org)) continue;
                matched.Add(msg);
                if (matched.Count == limit) break;
            }

            if (page.Count < SearchPageSize) break;
        }

        if (matched.Count == 0) return [];

        var prevTasks = new Dictionary<Guid, Task<IReadOnlyList<MessageRecord>>>();
        var nextTasks = new Dictionary<Guid, Task<IReadOnlyList<MessageRecord>>>();
        if (contextCount > 0)
        {
            var fetchCount = contextCount * 3;
            var batch = session.CreateBatchQuery();
            foreach (var msg in matched)
            {
                prevTasks[msg.Id] = batch.Query<MessageRecord>()
                    .Where(m => m.ThreadId == msg.ThreadId && m.Version < msg.Version && !m.OffRecord && m.Scope.IsOneOf(scopes) && m.SupersededAt == null)
                    .OrderByDescending(m => m.Version)
                    .Take(fetchCount)
                    .ToList();
                nextTasks[msg.Id] = batch.Query<MessageRecord>()
                    .Where(m => m.ThreadId == msg.ThreadId && m.Version > msg.Version && !m.OffRecord && m.Scope.IsOneOf(scopes) && m.SupersededAt == null)
                    .OrderBy(m => m.Version)
                    .Take(fetchCount)
                    .ToList();
            }
            await batch.Execute(ct);
        }

        var hits = new List<ConversationSearchHit>(matched.Count);
        foreach (var msg in matched)
        {
            var room = liveRooms[msg.RoomId];
            var thread = threads[msg.ThreadId];
            IReadOnlyList<MessageRecord> beforeCtx = [];
            IReadOnlyList<MessageRecord> afterCtx = [];
            if (contextCount > 0)
            {
                var prevCandidates = await prevTasks[msg.Id];
                var prev = prevCandidates
                    .Where(m => VisibilityPolicy.UsableFor(audience, m.ToVisibility(), org))
                    .Take(contextCount)
                    .ToList();
                prev.Reverse();
                beforeCtx = prev;

                var nextCandidates = await nextTasks[msg.Id];
                afterCtx = nextCandidates
                    .Where(m => VisibilityPolicy.UsableFor(audience, m.ToVisibility(), org))
                    .Take(contextCount)
                    .ToList();
            }
            hits.Add(new ConversationSearchHit(msg, room.Name, room.Kind, thread.Title, beforeCtx, afterCtx));
        }

        return hits;
    }

    /// <summary>
    /// Computes a bounded Mode B retention pruning plan for <paramref name="locked"/> under its exclusive stream lock.
    /// Protects active, parked, waiting (including <c>TurnWaiting</c> without a <see cref="TurnRecord"/>), queued,
    /// and active/paused-subagent parent turns as well as slow turns whose reply messages remain unpruned.
    /// Extracts MCP App bundle blob ids from raw <see cref="TurnPartAdded"/> events before event masking runs.
    /// </summary>
    public static async Task<RetentionPrunePlan> PlanRetentionPruneAsync(
        IQuerySession session,
        ConversationThread locked,
        DateTimeOffset cutoff,
        int maxMessages,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(locked);
        if (maxMessages <= 0) return RetentionPrunePlan.Empty;

        var threadId = locked.Id;
        var activeTurns = await session.Query<TurnRecord>()
            .Where(t => t.ThreadId == threadId
                && (t.Status == TurnStatus.Queued
                    || t.Status == TurnStatus.Started
                    || t.Status == TurnStatus.AwaitingApproval))
            .ToListAsync(ct);
        var activeSubagentParentTurnIds = await ThreadActivityReader.ActiveSubagentParentTurnIdsAsync(session, threadId, ct);

        var openTurnIds = new HashSet<Guid>();
        var activeTurnIds = new HashSet<Guid>();
        foreach (var t in activeTurns)
        {
            openTurnIds.Add(t.Id);
            activeTurnIds.Add(t.Id);
        }
        if (locked.ActiveTurn is { } activeTurnId) openTurnIds.Add(activeTurnId);
        foreach (var k in locked.ParkedTurns.Keys) openTurnIds.Add(k);
        foreach (var p in locked.PendingApprovals.Values) openTurnIds.Add(p.TurnId);
        foreach (var w in locked.Waiting) openTurnIds.Add(w.TurnId);
        foreach (var k in locked.PendingRequiredTurns.Keys) openTurnIds.Add(k);
        foreach (var id in activeSubagentParentTurnIds) openTurnIds.Add(id);

        var missingOpenTurnIds = openTurnIds.Where(id => !activeTurnIds.Contains(id)).ToArray();
        var extraOpenTurns = missingOpenTurnIds.Length > 0
            ? await session.LoadManyAsync<TurnRecord>(ct, missingOpenTurnIds)
            : [];

        var protectedTriggerIds = new HashSet<Guid>();
        foreach (var t in activeTurns)
            if (t.TriggerMessageId != Guid.Empty) protectedTriggerIds.Add(t.TriggerMessageId);
        foreach (var t in extraOpenTurns)
            if (t.TriggerMessageId != Guid.Empty) protectedTriggerIds.Add(t.TriggerMessageId);
        foreach (var w in locked.Waiting)
            if (w.TriggerMessageId != Guid.Empty) protectedTriggerIds.Add(w.TriggerMessageId);

        long? openFloorVersion = null;
        if (protectedTriggerIds.Count > 0)
        {
            var triggers = await session.LoadManyAsync<MessageRecord>(ct, protectedTriggerIds);
            openFloorVersion = triggers
                .Where(m => m.ThreadId == threadId)
                .Select(m => (long?)m.Version)
                .Min();
            if (triggers.Count < protectedTriggerIds.Count && openFloorVersion is null)
                return RetentionPrunePlan.Empty;
        }

        var prunableMessages = new List<MessageRecord>(maxMessages);
        var pageSize = Math.Max(maxMessages * 2, 100);
        long? lastSeenVersion = null;
        while (prunableMessages.Count < maxMessages)
        {
            var candidateQuery = session.Query<MessageRecord>()
                .Where(m => m.ThreadId == threadId && m.At <= cutoff);
            if (openFloorVersion is { } floor)
                candidateQuery = candidateQuery.Where(m => m.Version < floor);
            if (lastSeenVersion is { } afterVersion)
                candidateQuery = candidateQuery.Where(m => m.Version > afterVersion);

            var page = await candidateQuery
                .OrderBy(m => m.Version)
                .Take(pageSize)
                .ToListAsync(ct);
            if (page.Count == 0) break;

            foreach (var m in page)
            {
                if (!protectedTriggerIds.Contains(m.Id)
                    && (m.TurnId is null || !openTurnIds.Contains(m.TurnId.Value)))
                {
                    prunableMessages.Add(m);
                    if (prunableMessages.Count == maxMessages) break;
                }
            }

            lastSeenVersion = page[^1].Version;
            if (page.Count < pageSize) break;
        }

        var expiredMessageIds = prunableMessages.Select(m => m.Id).ToHashSet();
        long? minPrunedVersion = prunableMessages.Count > 0 ? prunableMessages[0].Version : null;

        var summaries = await session.Query<ThreadSummaryRecord>()
            .Where(s => s.ThreadId == threadId)
            .Select(s => new { s.Id, s.UpToVersion, s.At })
            .ToListAsync(ct);
        var invalidatedSummaryIds = summaries
            .Where(s => (minPrunedVersion.HasValue && s.UpToVersion >= minPrunedVersion.Value)
                || (s.UpToVersion == 0 && s.At <= cutoff))
            .Select(s => s.Id)
            .ToList();

        if (prunableMessages.Count == 0 && invalidatedSummaryIds.Count == 0)
            return RetentionPrunePlan.Empty;

        var candidateTurnIds = new HashSet<Guid>();
        foreach (var m in prunableMessages)
        {
            if (m.TurnId is { } tid && !openTurnIds.Contains(tid))
                candidateTurnIds.Add(tid);
        }

        if (expiredMessageIds.Count > 0)
        {
            var expiredMessageIdArray = expiredMessageIds.ToArray();
            var triggeredTurnIds = await session.Query<TurnRecord>()
                .Where(t => t.ThreadId == threadId && t.TriggerMessageId.IsOneOf(expiredMessageIdArray))
                .Select(t => t.Id)
                .ToListAsync(ct);
            foreach (var turnId in triggeredTurnIds)
            {
                if (!openTurnIds.Contains(turnId))
                    candidateTurnIds.Add(turnId);
            }
        }

        var expiredTurnIds = new List<Guid>();
        if (candidateTurnIds.Count > 0)
        {
            var candidateTurnIdArray = candidateTurnIds.ToArray();
            var messagesWithTurns = await session.Query<MessageRecord>()
                .Where(m => m.ThreadId == threadId && m.TurnId != null && m.TurnId.Value.IsOneOf(candidateTurnIdArray))
                .Select(m => new { m.Id, m.TurnId })
                .ToListAsync(ct);
            var survivingTurnIds = messagesWithTurns
                .Where(m => m.TurnId is { } tid && !expiredMessageIds.Contains(m.Id))
                .Select(m => m.TurnId!.Value)
                .ToHashSet();

            foreach (var turnId in candidateTurnIds)
            {
                if (!survivingTurnIds.Contains(turnId))
                    expiredTurnIds.Add(turnId);
            }
        }

        var stepBlobIds = new HashSet<string>(StringComparer.Ordinal);
        var mcpBundleBlobIds = new HashSet<string>(StringComparer.Ordinal);
        if (expiredTurnIds.Count > 0)
        {
            var expiredTurnIdSet = expiredTurnIds.ToHashSet();
            var expiredTurnIdArray = expiredTurnIds.ToArray();

            var steps = await session.Query<TurnStepRecord>()
                .Where(s => s.ThreadId == threadId && s.TurnId.IsOneOf(expiredTurnIdArray))
                .ToListAsync(ct);
            foreach (var step in steps)
            {
                foreach (var call in step.Calls)
                {
                    if (call.Images is not { Count: > 0 }) continue;
                    foreach (var img in call.Images)
                    {
                        if (!string.IsNullOrWhiteSpace(img.ArtifactId))
                            stepBlobIds.Add(img.ArtifactId);
                    }
                }
            }

            var mcpEvents = await session.Events.QueryAllRawEvents()
                .Where(e => e.MaybeArchived()
                    && e.StreamId == threadId
                    && e.EventTypesAre(typeof(TurnPartAdded)))
                .ToListAsync(ct);
            foreach (var ev in mcpEvents)
            {
                if (ev.Data is TurnPartAdded part
                    && part.Kind == TurnPartKinds.McpApp
                    && expiredTurnIdSet.Contains(part.TurnId)
                    && McpAppPartData.TryParse(part.DataJson)?.ArtifactId is { Length: > 0 } artifactId)
                {
                    mcpBundleBlobIds.Add(artifactId);
                }
            }
        }

        return new RetentionPrunePlan(
            prunableMessages,
            expiredTurnIds,
            invalidatedSummaryIds,
            [.. stepBlobIds],
            [.. mcpBundleBlobIds]);
    }

    /// <summary>
    /// Returns the newest surviving message id and timestamp on <paramref name="threadId"/> excluding
    /// <paramref name="excludedMessageIds"/>, or <c>(null, null)</c> when no messages remain.
    /// </summary>
    public static async Task<(Guid? MessageId, DateTimeOffset? At)> LatestSurvivingMessageAsync(
        IQuerySession session,
        Guid threadId,
        IReadOnlyCollection<Guid> excludedMessageIds,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);
        var excluded = excludedMessageIds as IReadOnlySet<Guid> ?? excludedMessageIds.ToHashSet();
        var take = Math.Max(1, excludedMessageIds.Count + 1);
        var latest = await session.Query<MessageRecord>()
            .Where(m => m.ThreadId == threadId)
            .OrderByDescending(m => m.Version)
            .Take(take)
            .Select(m => new { m.Id, m.At })
            .ToListAsync(ct);

        foreach (var row in latest)
        {
            if (!excluded.Contains(row.Id))
                return (row.Id, row.At);
        }

        return (null, null);
    }

    public async Task<IReadOnlyList<MessageRecord>> ReadRegeneratedAttemptsAsync(
        ThreadId thread,
        IReadOnlyCollection<Guid> triggerMessageIds,
        IReadOnlySet<PersonId> audience,
        OrgSnapshot org,
        CancellationToken ct)
    {
        var ids = triggerMessageIds.Distinct().ToArray();
        if (ids.Length == 0 || audience.Count == 0) return [];

        var scopes = CandidateScopes(audience, org);
        var rows = await session.Query<MessageRecord>()
            .Where(m => m.ThreadId == thread.Value
                && m.AuthorKind == AuthorKind.Agent
                && m.InReplyTo != null
                && ids.Contains(m.InReplyTo.Value)
                && m.Scope.IsOneOf(scopes)
                && (m.SupersededAt == null || m.SupersededKind != SupersedeKind.EditResend))
            .OrderByDescending(m => m.Version)
            .Take(IConversationReader.MaxAttemptsQueryRows)
            .ToListAsync(ct);

        return [.. rows
            .Where(r => VisibilityPolicy.UsableFor(audience, r.ToVisibility(), org))
            .OrderBy(r => r.Version)];
    }

    public async Task<IReadOnlyList<TailMessageShape>> ReadTailShapeAsync(
        ThreadId thread,
        long afterVersion,
        CancellationToken ct)
    {
        var rows = await session.Query<MessageRecord>()
            .Where(m => m.ThreadId == thread.Value && m.Version > afterVersion && m.SupersededAt == null)
            .OrderBy(m => m.Version)
            .Select(m => new { m.Id, m.Version, m.AuthorKind, m.AuthorId, m.InReplyTo })
            .ToListAsync(ct);

        return [.. rows.Select(r => new TailMessageShape(r.Id, r.Version, r.AuthorKind, r.AuthorId, r.InReplyTo))];
    }

    public async Task<IReadOnlyList<AttemptRetirementTarget>> ReadAttemptGroupForRetirementAsync(
        ThreadId thread,
        Guid triggerMessageId,
        string? onlyAgentAuthorId,
        CancellationToken ct)
    {
        var query = session.Query<MessageRecord>()
            .Where(m => m.ThreadId == thread.Value
                && m.AuthorKind == AuthorKind.Agent
                && m.InReplyTo == triggerMessageId
                && (m.SupersededAt == null || m.SupersededKind != SupersedeKind.EditResend));
        if (onlyAgentAuthorId is not null)
            query = query.Where(m => m.AuthorId == onlyAgentAuthorId);

        var rows = await query
            .OrderBy(m => m.Version)
            .Take(IConversationReader.MaxAttemptsQueryRows)
            .ToListAsync(ct);

        return [.. rows.Select(r => new AttemptRetirementTarget(
            r.Id,
            r.TurnId,
            r.AuthorId,
            r.Scope,
            r.SupersededAt is not null,
            r.Attachments is { Count: > 0 } ? r.Attachments.Select(a => a.AttachmentId).ToList() : null))];
    }

    public async Task<BranchHistorySlice> ReadBranchSliceAsync(
        ThreadId thread,
        RoomId room,
        long upToVersionInclusive,
        IReadOnlySet<PersonId> audience,
        OrgSnapshot org,
        int maxMessages,
        CancellationToken ct)
    {
        if (upToVersionInclusive <= 0 || maxMessages <= 0 || audience.Count == 0)
            return new BranchHistorySlice([], null);

        var beforeVersion = upToVersionInclusive == long.MaxValue ? (long?)null : upToVersionInclusive + 1;
        var messages = await ReadAfterAsync(thread, audience, org, Math.Min(maxMessages, MaxLast), after: null, ct, beforeVersion: beforeVersion);
        var oldestIncludedVersion = messages.Count > 0 ? messages[0].Version : beforeVersion ?? long.MaxValue;

        var candidates = await session.Query<ThreadSummaryRecord>()
            .Where(s => s.ThreadId == thread.Value && s.UpToVersion < oldestIncludedVersion)
            .OrderByDescending(s => s.UpToVersion)
            .ToListAsync(ct);
        var summary = candidates.FirstOrDefault(s =>
            s.RoomId == room.Value
            && audience.All(p => s.Audience.Contains(p.Value)));

        return new BranchHistorySlice(messages, summary);
    }
}
