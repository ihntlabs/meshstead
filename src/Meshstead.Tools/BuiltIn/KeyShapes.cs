using System.Text;
using System.Text.RegularExpressions;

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
    /// module's <c>ProviderErrors.MinScrubbedLength</c>, repeated here because this module can't reference that one.
    /// </summary>
    public const int MinSecretLength = 8;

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
    /// encoded string too).
    /// </summary>
    public static bool Carries(string url, IEnumerable<string> secrets)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        var forms = Forms(url);
        if (forms.Any(LooksLikeAKey)) return true;

        foreach (var secret in secrets)
        {
            if (secret is not { Length: >= MinSecretLength }) continue;
            var encodings = Encodings(secret);
            foreach (var form in forms)
            {
                if (form.Contains(secret, StringComparison.Ordinal)) return true;
                foreach (var (encoded, comparison) in encodings)
                    if (form.Contains(encoded, comparison)) return true;
            }
        }
        return false;
    }

    /// <summary>
    /// The secret's hex (matched ignoring case, so upper-case hex is found too) and, for each alignment, the base64 and
    /// base64url characters that the secret alone decides, whatever bytes come before or after it.
    /// </summary>
    private static List<(string Text, StringComparison Comparison)> Encodings(string secret)
    {
        var bytes = Encoding.UTF8.GetBytes(secret);
        var encodings = new List<(string, StringComparison)> { (Convert.ToHexStringLower(bytes), StringComparison.OrdinalIgnoreCase) };
        for (var filler = 0; filler < 3; filler++)
        {
            var padded = new byte[filler + bytes.Length];
            bytes.CopyTo(padded, filler);
            var b64 = Convert.ToBase64String(padded).TrimEnd('=');
            // In front: each filler byte puts its own character in, and the next one is shared with the secret.
            var skip = filler switch { 0 => 0, 1 => 2, _ => 3 };
            // Behind: an incomplete last group ends in a character shared with whatever byte follows.
            var drop = padded.Length % 3 == 0 ? 0 : 1;
            var core = b64[skip..^drop];
            encodings.Add((core, StringComparison.Ordinal));
            var url = core.Replace('+', '-').Replace('/', '_');
            if (url != core) encodings.Add((url, StringComparison.Ordinal));
        }
        return encodings;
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
