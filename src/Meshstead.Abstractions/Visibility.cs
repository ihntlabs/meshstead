namespace Meshstead;

/// <summary>Who may see a record: its scope and explicit shares.</summary>
public sealed record Visibility(
    Scope Scope,
    IReadOnlySet<PersonId> SharedWith)
{
    private static readonly IReadOnlySet<PersonId> NoShares = new HashSet<PersonId>();

    /// <summary>A visibility with no shares.</summary>
    public static Visibility Of(Scope s) => new(s, NoShares);
}
