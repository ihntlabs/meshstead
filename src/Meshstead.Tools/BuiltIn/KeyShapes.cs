using System.Text.RegularExpressions;
using Meshstead.Secrets;

namespace Meshstead.Tools;

/// <summary>
/// Whether a web address carries a key: something shaped like one, or one of the secrets this install holds, as it is
/// or encoded. Every form of the address is checked (<see cref="Forms"/>), so %-encoding it, even twice, hides nothing.
/// Nothing here says what it found, or where: a caller can only say that it found something.
/// </summary>
public static partial class KeyShapes
{
    /// <summary>
    /// The shortest secret looked for exactly; a shorter one would match ordinary text. The same floor as the agent
    /// module's <c>ProviderErrors.MinScrubbedLength</c>, and the one <see cref="SecretForms"/> scrubs stored arguments by.
    /// </summary>
    public const int MinSecretLength = SecretForms.MinLength;

    private const int MaxDecodes = 3;

    /// <summary>
    /// The address as given; its <see cref="Uri.AbsoluteUri"/> when it parses; and each of those %-decoded again and
    /// again until it stops changing, at most three times. No form appears twice.
    /// </summary>
    public static IReadOnlyList<string> Forms(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        var forms = new List<string>();
        Add(forms, url);
        if (Uri.TryCreate(url, UriKind.Absolute, out var parsed)) Add(forms, parsed.AbsoluteUri);
        foreach (var start in forms.ToList())
        {
            var current = start;
            for (var i = 0; i < MaxDecodes; i++)
            {
                var decoded = Uri.UnescapeDataString(current);
                if (decoded == current) break;
                Add(forms, decoded);
                current = decoded;
            }
        }
        return forms;
    }

    /// <summary>True when <paramref name="text"/> holds anything shaped like a well-known kind of key or token.</summary>
    public static bool LooksLikeAKey(string text) => Shapes().IsMatch(text);

    /// <summary>
    /// True when any form of <paramref name="url"/> holds something shaped like a key, or any of
    /// <paramref name="secrets"/> of <see cref="MinSecretLength"/> characters or more: as it is, as lower-case hex of
    /// its UTF-8 bytes, or in base64 or base64url at any of the three byte alignments (so it is found inside a longer
    /// encoded string too). The encodings are <see cref="SecretForms.Encodings"/>, which the agent module also scrubs a call's
    /// arguments of before it is sent; so an address holding <see cref="SecretForms.Removed"/> (or
    /// <see cref="SecretForms.Unchecked"/>) counts as carrying a key, and is refused as one.
    /// </summary>
    public static bool Carries(string url, IEnumerable<string> secrets)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        var forms = Forms(url);
        if (forms.Any(LooksLikeAKey)) return true;
        // Where the agent module took a held key out (SecretForms.Scrub), the call is sent with its marker: that is a key too.
        if (forms.Any(f => f.Contains(SecretForms.Removed, StringComparison.Ordinal) || f.Contains(SecretForms.Unchecked, StringComparison.Ordinal)))
            return true;

        foreach (var secret in secrets)
        {
            if (secret is not { Length: >= MinSecretLength }) continue;
            var encodings = SecretForms.Encodings(secret);
            foreach (var form in forms)
            {
                if (form.Contains(secret, StringComparison.Ordinal)) return true;
                foreach (var (encoded, comparison) in encodings)
                    if (form.Contains(encoded, comparison)) return true;
            }
        }
        return false;
    }

    private static void Add(List<string> forms, string form)
    {
        if (!forms.Contains(form, StringComparer.Ordinal)) forms.Add(form);
    }

    // Only "sk-" must start a word: inside one ("mask-your-data-...", "task-...", "risk-...") it is ordinary text. Every
    // other prefix counts wherever it appears, so a character glued in front ("xAKIA...") hides nothing.
    [GeneratedRegex("""
        (?:
            (?<![A-Za-z0-9])sk-[A-Za-z0-9_-]{20,}
          | gh[pousr]_[A-Za-z0-9]{36,}
          | github_pat_[A-Za-z0-9_]{22,}
          | xox[abprs]-[A-Za-z0-9-]{10,}
          | AKIA[0-9A-Z]{16}
          | AIza[0-9A-Za-z_-]{35}
          | glpat-[A-Za-z0-9_-]{20,}
          | hf_[A-Za-z0-9]{30,}
          | eyJ[A-Za-z0-9_-]{10,}\.eyJ[A-Za-z0-9_-]{10,}\.
        )
        """, RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant)]
    private static partial Regex Shapes();
}
