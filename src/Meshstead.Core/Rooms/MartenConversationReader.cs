using Marten;
using Meshstead.Circles;

namespace Meshstead.Rooms;

/// <summary>
/// The one read path for message history and turn steps (guarded by LayoutTests.single_read_path_for_message_records).
/// SQL narrows the candidates; <see cref="VisibilityPolicy.UsableFor"/> decides every returned row and every call result.
/// </summary>
public sealed class MartenConversationReader(IQuerySession session) : IConversationReader
{
    public const int MaxLast = 500;
    private const int PageSize = 200;

    public async Task<IReadOnlyList<MessageRecord>> ReadAsync(ThreadId thread, IReadOnlySet<PersonId> audience, CircleSnapshot circle, int last, CancellationToken ct)
    {
        if (last <= 0 || audience.Count == 0) return [];
        last = Math.Min(last, MaxLast);

        var scopes = CandidateScopes(audience, circle);

        // Walk back from the newest candidate, keeping only what the whole audience may see, until
        // we have `last` of them or run out. Candidates the policy rejects (shares to someone else,
        // tag rules, guests) are why this can still take more than one page.
        var visible = new List<MessageRecord>(last);
        long? before = null;
        while (visible.Count < last)
        {
            var query = session.Query<MessageRecord>()
                .Where(m => m.ThreadId == thread.Value && (m.Scope.IsOneOf(scopes) || m.SharedWith.Any()));
            if (before is { } b) query = query.Where(m => m.Version < b);
            var page = await query.OrderByDescending(m => m.Version).Take(PageSize).ToListAsync(ct);
            if (page.Count == 0) break;

            foreach (var record in page)
            {
                if (VisibilityPolicy.UsableFor(audience, record.ToVisibility(), circle))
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

    public async Task<ConversationContext> ReadContextAsync(ThreadId thread, IReadOnlySet<PersonId> audience, CircleSnapshot circle, CancellationToken ct)
    {
        var messages = await ReadAsync(thread, audience, circle, ConversationContext.HistoryLimit, ct);
        if (messages.Count == 0) return new ConversationContext(messages, []);

        // A step was taken in the thread's room, so it is only for an audience that is all in that room
        // now. A thread we cannot find has no room to check against: leave its steps out.
        var room = (await session.LoadAsync<ConversationThread>(thread.Value, ct))?.RoomId;
        if (room is not { } roomId || !VisibilityPolicy.UsableFor(audience, Visibility.Of(Scope.Room(new RoomId(roomId))), circle))
            return new ConversationContext(messages, []);

        var replyingTo = messages.Select(m => m.Id).ToArray();
        var stored = await session.Query<TurnStepRecord>()
            .Where(s => s.ThreadId == thread.Value && s.InReplyTo.IsOneOf(replyingTo))
            .ToListAsync(ct);

        var steps = stored
            .OrderBy(s => s.Version).ThenBy(s => s.TurnId).ThenBy(s => s.Step)
            .Select(s => ForAudience(s, audience, circle))
            .ToList();
        return new ConversationContext(messages, steps);
    }

    /// <summary>
    /// A copy of <paramref name="step"/> for this audience; the stored record is never changed. A finished
    /// call keeps its content only when the whole audience may see that content under the call's own
    /// visibility. Otherwise the content is cleared and the call is marked withheld. A call that has not
    /// finished has no content to show, so it is handed back without any.
    /// </summary>
    private static TurnStepRecord ForAudience(TurnStepRecord step, IReadOnlySet<PersonId> audience, CircleSnapshot circle) => new()
    {
        Id = step.Id,
        ThreadId = step.ThreadId,
        TurnId = step.TurnId,
        Step = step.Step,
        Agent = step.Agent,
        InReplyTo = step.InReplyTo,
        Text = step.Text,
        Version = step.Version,
        Calls = [.. step.Calls.Select(c =>
        {
            var usable = c.State == StepCallState.Done && VisibilityPolicy.UsableFor(audience, CallVisibility(c), circle);
            return new StepCall
            {
                CallId = c.CallId,
                Tool = c.Tool,
                ArgumentsJson = c.ArgumentsJson,
                State = c.State,
                Outcome = c.Outcome,
                Content = usable ? c.Content : null,
                Scope = c.Scope,
                Tags = [.. c.Tags],
                SharedWith = [.. c.SharedWith],
                GuestVisible = c.GuestVisible,
                Truncated = c.Truncated,
                Withheld = c.State == StepCallState.Done && !usable,
            };
        })],
    };

    /// <summary>Stands in for a call scope that cannot be parsed: an agent scope with no shares, which no person can see.</summary>
    private static readonly Scope Unreadable = Scope.Agent(new AgentId("unreadable-scope"));

    /// <summary>The visibility a call's result carries. A scope that cannot be parsed is visible to nobody, shares included.</summary>
    private static Visibility CallVisibility(StepCall call) =>
        Scope.TryParse(call.Scope, out var scope)
            ? new Visibility(
                scope,
                call.Tags.ToHashSet(StringComparer.OrdinalIgnoreCase),
                call.SharedWith.Select(id => new PersonId(id)).ToHashSet(),
                call.GuestVisible)
            : Visibility.Of(Unreadable);

    /// <summary>
    /// A superset of the unshared scopes <see cref="VisibilityPolicy.UsableFor"/> can accept for this
    /// audience: the circle, every room the whole audience is in, and the person when the audience is
    /// one person. Any shared record is also a candidate. Tags, roles and the guest flag only narrow,
    /// so they are left to the policy. Matching is on the canonical spelling, which the projection stores.
    /// </summary>
    private static string[] CandidateScopes(IReadOnlySet<PersonId> audience, CircleSnapshot circle)
    {
        var scopes = new List<string> { Scope.Circle(circle.Id).ToString() };
        foreach (var (room, members) in circle.RoomMembers)
            if (audience.All(members.Contains))
                scopes.Add(Scope.Room(room).ToString());
        if (audience.Count == 1)
            scopes.Add(Scope.Person(audience.First()).ToString());
        return [.. scopes];
    }
}
