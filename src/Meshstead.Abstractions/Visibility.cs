namespace Meshstead;

/// <summary>Who may see a record: its scope.</summary>
public sealed record Visibility(Scope Scope)
{
    /// <summary>A visibility for <paramref name="s"/>.</summary>
    public static Visibility Of(Scope s) => new(s);
}
