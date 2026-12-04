namespace Meshstead.Tools;

/// <summary>
/// The key a card for a command with several dangers is widened under: its rules' own keys (<c>danger:reset-hard</c>) in
/// ordinal order, joined by <c>+</c>. It is a key like any other, so "for this reply" and "always" on that card cover that same
/// combination. <see cref="Parts"/> is how a call is also found covered when each of its rules is covered on its own.
/// </summary>
public static class ApprovalKeys
{
    private const char Joiner = '+';
    private const string DangerPrefix = "danger:";
    private const string SecretPrefix = "secret:";

    /// <summary>The one key for <paramref name="ruleKeys"/>, however they are ordered.</summary>
    public static string Join(IEnumerable<string> ruleKeys) => string.Join(Joiner, ruleKeys.Order(StringComparer.Ordinal));

    /// <summary>
    /// The keys <paramref name="key"/> is made of: more than one for a key <see cref="Join"/> made of danger or secret keys,
    /// otherwise <paramref name="key"/> alone, whatever it holds (a host or a list id is never split).
    /// </summary>
    public static IReadOnlyList<string> Parts(string key)
    {
        var parts = key.Split(Joiner);
        return parts.Length > 1 && parts.All(p =>
                p.StartsWith(DangerPrefix, StringComparison.Ordinal) || p.StartsWith(SecretPrefix, StringComparison.Ordinal))
            ? parts
            : [key];
    }
}
