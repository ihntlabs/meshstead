namespace Meshstead.Sandbox.Protocol;

/// <summary>
/// The one rule both sides of the wire read a commit identity with: what a connection kind answered is checked by the core before it
/// is stored, and again by the sandbox before it becomes Git's own <c>user.name</c> and <c>user.email</c>. One line of printable
/// ASCII (0x20 to 0x7E) with no angle bracket, which is how Git writes an identity into a commit; an email also has no space and
/// exactly one at-sign. It says nothing of whose name it is.
/// </summary>
public static class CommitIdentity
{
    /// <summary>The longest commit name, in characters.</summary>
    public const int MaxName = 100;

    /// <summary>The longest commit email, in characters.</summary>
    public const int MaxEmail = 254;

    /// <summary>Whether <paramref name="s"/> may be a commit's name. False for null.</summary>
    public static bool IsName(string? s) => IsLine(s, MaxName);

    /// <summary>Whether <paramref name="s"/> may be a commit's email. False for null.</summary>
    public static bool IsEmail(string? s) => IsLine(s, MaxEmail) && !s!.Contains(' ') && s.Count(c => c == '@') == 1;

    private static bool IsLine(string? s, int max) =>
        s is { Length: > 0 } && s.Length <= max && s.All(c => c is >= ' ' and <= '~' and not ('<' or '>'));
}
