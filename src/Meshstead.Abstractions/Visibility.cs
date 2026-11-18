namespace Meshstead;

/// <summary>Who may see a record: its scope, narrowing tags and explicit shares.</summary>
public sealed record Visibility(
    Scope Scope,
    IReadOnlySet<string> Tags,
    IReadOnlySet<PersonId> SharedWith)
{
    private static readonly IReadOnlySet<string> NoTags = new HashSet<string>();
    private static readonly IReadOnlySet<PersonId> NoShares = new HashSet<PersonId>();

    /// <summary>A visibility with no tags and no shares.</summary>
    public static Visibility Of(Scope s) => new(s, NoTags, NoShares);
}
