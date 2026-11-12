namespace Meshstead;

/// <summary>
/// Who may see what a turn puts out: its reply, and each tool result. Every output carries the tags of everything the
/// turn has read so far, on top of its own; and once the turn has read a record scoped to something other than its room
/// or circle (a person's own workspace, say), the output is only for the people the turn spoke to.
/// </summary>
public static class TurnOutputs
{
    /// <summary>
    /// Whether a record the turn read is scoped to something other than the turn's own room or circle. A scope that
    /// can't be read counts as one: when in doubt, the output stays with the turn's audience.
    /// </summary>
    public static bool IsPrivate(string? scope, TurnContext ctx) =>
        !Scope.TryParse(scope, out var s) || (s != Scope.Room(ctx.Room) && s != Scope.Circle(ctx.Circle));

    /// <summary>
    /// <paramref name="own"/>, the visibility the output has by itself, with <paramref name="read"/> (the tags of what
    /// the turn has read) added. When <paramref name="readPrivate"/>, an output as wide as the turn's room or its circle
    /// (both hold the whole audience) is narrowed to exactly the turn's audience: the speaker, shared with everyone else
    /// the turn spoke to. Any other scope (a person's, another room's) is kept as the tool gave it, with its shares cut
    /// to the audience. Nothing here widens <paramref name="own"/>.
    /// </summary>
    public static Visibility For(Visibility own, TurnContext ctx, IEnumerable<string> read, bool readPrivate)
    {
        var tags = own.Tags.Concat(read).ToHashSet(StringComparer.Ordinal);
        if (!readPrivate) return own with { Tags = tags };
        if (own.Scope == Scope.Room(ctx.Room) || own.Scope == Scope.Circle(ctx.Circle))
            return new Visibility(Scope.Person(ctx.Speaker), tags, ctx.Audience.Where(p => p != ctx.Speaker).ToHashSet(), false);
        return own with { Tags = tags, SharedWith = own.SharedWith.Where(ctx.Audience.Contains).ToHashSet() };
    }
}
