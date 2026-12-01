using Meshstead.Orgs;

namespace Meshstead;

/// <summary>
/// Who may see what a turn puts out: its reply, and each tool result. Once the turn has read a record scoped to something other than its room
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
    /// <paramref name="own"/>, the visibility the output has by itself. When <paramref name="readPrivate"/>, it is for
    /// exactly those of the turn's audience who may see it by itself (<see cref="VisibilityPolicy.CanSee"/> against
    /// <paramref name="org"/>): the speaker's, or the first such person's when the speaker may not, shared with the rest
    /// of them. When none may, nobody may. Nothing here widens <paramref name="own"/>.
    /// </summary>
    public static Visibility For(Visibility own, TurnContext ctx, bool readPrivate, OrgSnapshot org)
    {
        if (!readPrivate) return own;
        var viewers = ctx.Audience.Where(p => VisibilityPolicy.CanSee(p, own, org)).OrderBy(p => p.Value).ToList();
        if (viewers.Count == 0) return Nobody(ctx);
        var holder = viewers.Contains(ctx.Speaker) ? ctx.Speaker : viewers[0];
        return new Visibility(Scope.Person(holder), viewers.Where(p => p != holder).ToHashSet());
    }

    /// <summary>Visible to no person: an agent's scope with no shares.</summary>
    public static Visibility Nobody(TurnContext ctx) =>
        new(Scope.Agent(ctx.Agent), new HashSet<PersonId>());
}
