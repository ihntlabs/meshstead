namespace Meshstead.Sandbox.Protocol;

/// <summary>
/// The one grammar both sides of the Git-transport wire read a provider's canonical Git host with: the core's provider
/// catalog (which decides what a registered Git kind may name) and the sandbox's environment construction (which
/// interpolates the host into fixed <c>GIT_CONFIG_*</c> text). DNS-only: lower-case ASCII letters, digits and hyphens,
/// dot-separated labels of 1 to 63 characters with no leading or trailing hyphen, the last label holding a letter - one
/// spelling of one name, never an address (no IPv4 or IPv6 literal), never a numeric TLD, no underscore, no port, no
/// trailing dot. Lives in the protocol assembly because both the core (Tools) and the sandbox reference it; it is
/// deliberately NOT the connection layer's Origin grammar - Origin keeps its own rules for non-Git connections, and the
/// Git provider contract is the narrower DNS-only name, shared, so a catalog-valid provider is never refused at the
/// sandbox.
/// </summary>
public static class GitHost
{
    /// <summary>Whether <paramref name="host"/> is one spelling of one DNS name, as both sides of the wire read it. False for null.</summary>
    public static bool IsCanonical(string? host)
    {
        if (host is null || host.Length is 0 or > 253) return false;
        var labels = host.Split('.');
        foreach (var label in labels)
        {
            if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-') return false;
            if (!label.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-')) return false;
        }
        return labels[^1].Any(char.IsAsciiLetter);
    }
}
