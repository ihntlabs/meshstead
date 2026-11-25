using Meshstead.Orgs;

namespace Meshstead;

/// <summary>
/// Who may see what a turn puts out: its reply, and each tool result. Every output carries the tags of everything the
/// turn has read so far, on top of its own; and once the turn has read a record scoped to something other than its room
/// or org (a person's own workspace, say), the output is only for those people the turn spoke to who may see it.
/// </summary>
public static class TurnOutputs
{
    /// <summary>
    /// Whether a record the turn read is scoped to something other than the turn's own room or org. A scope that
    /// can't be read counts as one: when in doubt, the output stays with the turn's audience.
    /// </summary>
    public static bool IsPrivate(string? scope, TurnContext ctx) => IsPrivate(scope, ctx.Room, ctx.Org);

    /// <summary>The same, for a reader that is not a turn.</summary>
    public static bool IsPrivate(string? scope, RoomId room, OrgId org) =>
        !Scope.TryParse(scope, out var s) || (s != Scope.Room(room) && s != Scope.Org(org));

    /// <summary>
    /// <paramref name="own"/>, the visibility the output has by itself, with <paramref name="read"/> (the tags of what
    /// the turn has read) added. When <paramref name="readPrivate"/>, it is for exactly those of the turn's audience who
    /// may see it by itself (<see cref="VisibilityPolicy.CanSee"/> against <paramref name="org"/>): the speaker's,
    /// or the first such person's when the speaker may not, shared with the rest of them. When none may, nobody may.
    /// So another room's output is shared only with those of the audience in that room. Nothing here widens <paramref name="own"/>.
    /// </summary>
    public static Visibility For(Visibility own, TurnContext ctx, IEnumerable<string> read, bool readPrivate, OrgSnapshot org)
    {
        var tagged = own with { Tags = own.Tags.Concat(read).ToHashSet(StringComparer.Ordinal) };
        if (!readPrivate) return tagged;
        var viewers = ctx.Audience.Where(p => VisibilityPolicy.CanSee(p, tagged, org)).OrderBy(p => p.Value).ToList();
        if (viewers.Count == 0) return Nobody(ctx, tagged.Tags);
        var holder = viewers.Contains(ctx.Speaker) ? ctx.Speaker : viewers[0];
        return new Visibility(Scope.Person(holder), tagged.Tags, viewers.Where(p => p != holder).ToHashSet());
    }

    /// <summary>Visible to no person: an agent's scope with no shares.</summary>
    public static Visibility Nobody(TurnContext ctx, IEnumerable<string> tags) =>
        new(Scope.Agent(ctx.Agent), tags.ToHashSet(StringComparer.Ordinal), new HashSet<PersonId>());
}
