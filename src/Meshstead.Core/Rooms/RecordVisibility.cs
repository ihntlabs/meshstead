namespace Meshstead.Rooms;

/// <summary>
/// The visibility a stored record carries, from its stored fields. Messages and tool results use this one rule,
/// so they can't drift apart. Fail closed: a scope that cannot be parsed is visible to nobody, shares included.
/// </summary>
public static class RecordVisibility
{
    /// <summary>Stands in for a scope that cannot be parsed: an agent scope with no shares, which no person can see.</summary>
    private static readonly Scope Unreadable = Scope.Agent(new AgentId("unreadable-scope"));

    public static Visibility From(string? scope, IEnumerable<string> tags, IEnumerable<Guid> sharedWith, bool guestVisible) =>
        Scope.TryParse(scope, out var parsed)
            ? new Visibility(
                parsed,
                tags.ToHashSet(StringComparer.OrdinalIgnoreCase),
                sharedWith.Select(id => new PersonId(id)).ToHashSet(),
                guestVisible)
            : Visibility.Of(Unreadable);
}
