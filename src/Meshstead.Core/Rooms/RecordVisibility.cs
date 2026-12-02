namespace Meshstead.Rooms;

/// <summary>
/// The visibility a stored record carries, from its stored scope. Messages and tool results use this one rule,
/// so they can't drift apart. Fail closed: a scope that cannot be parsed is visible to nobody.
/// </summary>
public static class RecordVisibility
{
    /// <summary>Stands in for a scope that cannot be parsed: an agent scope, which no person can see.</summary>
    private static readonly Scope Unreadable = Scope.Agent(new AgentId("unreadable-scope"));

    public static Visibility From(string? scope) =>
        Scope.TryParse(scope, out var parsed)
            ? Visibility.Of(parsed)
            : Visibility.Of(Unreadable);
}
