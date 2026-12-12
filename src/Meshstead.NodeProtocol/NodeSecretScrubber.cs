using System.Text.RegularExpressions;

namespace Meshstead.NodeProtocol;

/// <summary>
/// Wall-3 local secret scrubber run on <c>meshstead-node</c> before any output leaves the user's machine.
/// Redacts Meshstead node/API tokens (<c>msn_...</c>, <c>msk_...</c>), well-known cloud/API tokens,
/// PEM private key blocks, and any explicitly supplied local token.
/// </summary>
public static partial class NodeSecretScrubber
{
    public const string Removed = "[removed: a key]";
    public const string Unchecked = "[removed: could not be checked for keys]";
    public const string OutputNotChecked = "[output not checked]";

    public const string MaskedContent =
        "This text holds [removed: a key] where a secret was hidden when the file was read; writing it would overwrite the real secret on disk with that marker. "
        + "Use device_edit_file to change only the non-secret lines you mean to update, or provide the full non-redacted content.";

    /// <summary>Returns true when <paramref name="text"/> contains a redaction placeholder that must never be written back to disk.</summary>
    public static bool ContainsRedactionMarker(string? text) =>
        !string.IsNullOrEmpty(text)
        && (text.Contains(Removed, StringComparison.Ordinal)
            || text.Contains(Unchecked, StringComparison.Ordinal)
            || text.Contains(OutputNotChecked, StringComparison.Ordinal));

    public static string Scrub(string text, params string?[] knownSecrets)
    {
        if (string.IsNullOrEmpty(text)) return text;

        var result = text;
        foreach (var secret in knownSecrets)
        {
            if (string.IsNullOrEmpty(secret) || secret.Length < 8) continue;
            result = result.Replace(secret, Removed, StringComparison.Ordinal);
        }

        result = PrivateKeyBlockRegex().Replace(result, Removed);
        result = KnownTokenRegex().Replace(result, Removed);
        return result;
    }

    public static bool ContainsSecretShape(string text) =>
        !string.IsNullOrEmpty(text)
        && (PrivateKeyBlockRegex().IsMatch(text) || KnownTokenRegex().IsMatch(text));

    [GeneratedRegex(
        @"-----BEGIN[A-Z ]{0,40}PRIVATE KEY(?:[ ]BLOCK)?-----[\s\S]*?(?:-----END[A-Z ]{0,40}PRIVATE KEY(?:[ ]BLOCK)?-----|$)",
        RegexOptions.CultureInvariant)]
    private static partial Regex PrivateKeyBlockRegex();

    [GeneratedRegex(
        @"(?:msn_[A-Za-z0-9_-]{32,}|msk_[A-Za-z0-9_-]{20,}|(?<![A-Za-z0-9])sk-[A-Za-z0-9_-]{20,}|gh[pousr]_[A-Za-z0-9]{36,}|github_pat_[A-Za-z0-9_]{22,}|xox[abprs]-[A-Za-z0-9-]{10,}|A(?:KIA|SIA)[0-9A-Z]{16}|AIza[0-9A-Za-z_-]{35}|glpat-[A-Za-z0-9_-]{20,}|hf_[A-Za-z0-9]{30,}|[rs]k_(?:live|test)_[A-Za-z0-9]{16,}|npm_[A-Za-z0-9]{36}|AGE-SECRET-KEY-1[0-9A-Z]{20,}|eyJ[A-Za-z0-9_-]{10,}\.eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]*)",
        RegexOptions.CultureInvariant)]
    private static partial Regex KnownTokenRegex();
}
