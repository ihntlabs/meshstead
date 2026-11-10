namespace Porchlight;

/// <summary>Who may see a record: its scope, narrowing tags, explicit shares and the guest flag.</summary>
public sealed record Visibility(
    Scope Scope,
    IReadOnlySet<string> Tags,
    IReadOnlySet<PersonId> SharedWith,
    bool GuestVisible)
{
    private static readonly IReadOnlySet<string> NoTags = new HashSet<string>();
    private static readonly IReadOnlySet<PersonId> NoShares = new HashSet<PersonId>();

    /// <summary>A visibility with no tags, no shares and not guest-visible.</summary>
    public static Visibility Of(Scope s) => new(s, NoTags, NoShares, false);
}
