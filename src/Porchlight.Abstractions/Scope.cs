namespace Porchlight;

public enum ScopeKind { Person, Room, Circle, Agent }

/// <summary>Where a record lives for visibility purposes: <c>person:</c>, <c>room:</c>, <c>circle:</c> or <c>agent:</c>.</summary>
public readonly record struct Scope(ScopeKind Kind, string Id)
{
    public static Scope Person(PersonId id) => new(ScopeKind.Person, id.Value.ToString());
    public static Scope Room(RoomId id) => new(ScopeKind.Room, id.Value.ToString());
    public static Scope Circle(CircleId id) => new(ScopeKind.Circle, id.Value.ToString());
    public static Scope Agent(AgentId id) => new(ScopeKind.Agent, id.Value);

    public override string ToString() => $"{Prefix(Kind)}:{Id}";

    public static bool TryParse(string? s, out Scope scope)
    {
        scope = default;
        if (string.IsNullOrEmpty(s)) return false;

        var colon = s.IndexOf(':');
        if (colon <= 0) return false;

        var prefix = s[..colon];
        var rest = s[(colon + 1)..];

        switch (prefix)
        {
            case "person" when Guid.TryParseExact(rest, "D", out var g):
                scope = Person(new PersonId(g)); return true;
            case "room" when Guid.TryParseExact(rest, "D", out var g):
                scope = Room(new RoomId(g)); return true;
            case "circle" when Guid.TryParseExact(rest, "D", out var g):
                scope = Circle(new CircleId(g)); return true;
            case "agent" when AgentId.TryParse(rest, out var a):
                scope = Agent(a); return true;
            default:
                return false;
        }
    }

    private static string Prefix(ScopeKind kind) => kind switch
    {
        ScopeKind.Person => "person",
        ScopeKind.Room => "room",
        ScopeKind.Circle => "circle",
        ScopeKind.Agent => "agent",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };
}
