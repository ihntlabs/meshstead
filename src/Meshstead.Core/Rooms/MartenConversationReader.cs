using Marten;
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
    private static readonly IReadOnlySet<PersonId> NoShares = new HashSet<PersonId>();

    public Task<IReadOnlyList<MessageRecord>> ReadAsync(ThreadId thread, IReadOnlySet<PersonId> audience, OrgSnapshot org, int last, CancellationToken ct) =>
        ReadAfterAsync(thread, audience, org, last, after: null, ct);

    /// <summary>As <see cref="ReadAsync"/>, keeping only messages after stream version <paramref name="after"/> when it is set.</summary>
    private async Task<IReadOnlyList<MessageRecord>> ReadAfterAsync(ThreadId thread, IReadOnlySet<PersonId> audience, OrgSnapshot org, int last, long? after, CancellationToken ct)
    {
        if (last <= 0 || audience.Count == 0) return [];
        last = Math.Min(last, MaxLast);

        var scopes = CandidateScopes(audience, org);

        // Walk back from the newest candidate, keeping only what the whole audience may see, until
        // we have `last` of them or run out. Candidates the policy rejects (shares to someone else,
        // tag rules) are why this can still take more than one page.
        var visible = new List<MessageRecord>(last);
        long? before = null;
        while (visible.Count < last)
        {
            var query = session.Query<MessageRecord>()
                .Where(m => m.ThreadId == thread.Value && (m.Scope.IsOneOf(scopes) || m.SharedWith.Any()));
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
                .Where(m => m.ThreadId == thread.Value && m.Version > after && (m.Scope.IsOneOf(scopes) || m.SharedWith.Any()));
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

    public async Task<IReadOnlyList<MessageRecord>> ReadPlainByIdsAsync(IReadOnlyCollection<Guid> messageIds, OrgSnapshot org, CancellationToken ct)
    {
        var ids = messageIds.Distinct().ToArray();
        if (ids.Length == 0) return [];
        var orgId = org.Id.Value;
        var found = await session.Query<MessageRecord>().Where(m => m.Id.IsOneOf(ids) && m.OrgId == orgId).ToListAsync(ct);
        if (found.Count == 0) return [];
        var open = (await session.LoadManyAsync<ConversationThread>(ct, found.Select(m => m.ThreadId).Distinct()))
            .Where(t => !t.Closed).Select(t => t.Id).ToHashSet();
        return [.. found.Where(m => open.Contains(m.ThreadId) && m.AuthorKind == AuthorKind.Person && m.Tags.Count == 0 && m.SharedWith.Count == 0 && !m.OffRecord)];
    }

    public async Task<IReadOnlyList<MessageRecord>> ReadByIdsAsync(IReadOnlyCollection<Guid> messageIds, IReadOnlySet<PersonId> audience,
        OrgSnapshot org, CancellationToken ct)
    {
        var ids = messageIds.Distinct().ToArray();
        if (ids.Length == 0 || audience.Count == 0) return [];

        var orgId = org.Id.Value;
        var found = await session.Query<MessageRecord>().Where(m => m.Id.IsOneOf(ids) && m.OrgId == orgId).ToListAsync(ct);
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

    public async Task<ConversationContext> ReadContextAsync(ThreadId thread, IReadOnlySet<PersonId> audience, OrgSnapshot org, CancellationToken ct,
        TurnId? liveTurn = null)
    {
        if (audience.Count == 0) return new ConversationContext([], []);

        // A step and a summary were made in the thread's room, so they are only for an audience that is all in that
        // room now. A thread we cannot find has no room to check against: leave both out.
        var room = (await session.LoadAsync<ConversationThread>(thread.Value, ct))?.RoomId is { } r ? new RoomId(r) : (RoomId?)null;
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
        var steps = stored
            .OrderBy(s => s.Version).ThenBy(s => s.TurnId).ThenBy(s => s.Step)
            .Select(s => ForAudience(s, audience, org, s.TurnId == liveTurn?.Value))
            .ToList();
        // A step whose prompt held what this audience may not see loses what it said and asked, as a withheld call's does.
        // So does a step that read something private with a call not yet done: until it is, nothing says who its result is
        // for, and what it asked was written from what it read. The turn being decided keeps its own (it is that audience's).
        var withheld = StepWithholding.Apply(steps, s =>
            (s.SourceTags.Count > 0 && !VisibilityPolicy.UsableFor(audience,
                new Visibility(Scope.Room(room!.Value), s.SourceTags.ToHashSet(StringComparer.OrdinalIgnoreCase), NoShares), org))
            || (s.ReadPrivate && s.TurnId != liveTurn?.Value && s.Calls.Any(c => c.State != StepCallState.Done)),
            exempt: s => s.TurnId == liveTurn?.Value);
        return new ConversationContext(messages, withheld, summary);
    }

    /// <summary>
    /// The newest summary of the thread (highest <see cref="ThreadSummaryRecord.UpToVersion"/>) this audience may
    /// use, or null. Both must hold: everyone in the audience was in the summary's audience; and everyone may see
    /// a record of the thread's room carrying the summary's source tags (so a tag rule added later hides it). A summary
    /// of another room is never used.
    /// </summary>
    private async Task<ThreadSummaryRecord?> UsableSummaryAsync(ThreadId thread, RoomId room, IReadOnlySet<PersonId> audience, OrgSnapshot org, CancellationToken ct)
    {
        var candidates = await session.Query<ThreadSummaryRecord>()
            .Where(s => s.ThreadId == thread.Value)
            .OrderByDescending(s => s.UpToVersion)
            .ToListAsync(ct);

        return candidates.FirstOrDefault(s =>
            s.RoomId == room.Value
            && audience.All(p => s.Audience.Contains(p.Value))
            && VisibilityPolicy.UsableFor(audience,
                new Visibility(Scope.Room(room), s.SourceTags.ToHashSet(StringComparer.OrdinalIgnoreCase), NoShares), org));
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
        SourceTags = [.. step.SourceTags],
        ReadPrivate = step.ReadPrivate,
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
                Tags = [.. c.Tags],
                SharedWith = [.. c.SharedWith],
                Truncated = c.Truncated,
                // Whether the result came from outside is kept even when its content is withheld, as its tool's name is.
                Outside = c.Outside,
                Withheld = withheld,
                ApprovedBy = c.ApprovedBy,
                ApprovedMode = c.ApprovedMode,
            };
        })],
    };

    /// <summary>The visibility a call's result carries. A scope that cannot be parsed is visible to nobody, shares included.</summary>
    private static Visibility CallVisibility(StepCall call) => RecordVisibility.From(call.Scope, call.Tags, call.SharedWith);

    /// <summary>
    /// A superset of the unshared scopes <see cref="VisibilityPolicy.UsableFor"/> can accept for this
    /// audience: the org, every room the whole audience is in, and the person when the audience is
    /// one person. Any shared record is also a candidate. Tags only narrow, so they are left to the policy. Matching is on the canonical spelling, which the projection stores.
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
}
