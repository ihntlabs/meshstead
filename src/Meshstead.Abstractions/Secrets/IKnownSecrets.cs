namespace Meshstead.Secrets;

/// <summary>
/// A source of secrets this install holds in the clear at run time, such as a provider's API key or the sandbox token.
/// There may be several; whatever must never carry a secret out (<c>web_fetch</c>, for one) asks them all. What they
/// answer is never logged, shown or sent anywhere.
/// </summary>
public interface IKnownSecrets
{
    /// <summary>Every secret this source holds now. Read on every call, so a key saved a moment ago is included.</summary>
    Task<IReadOnlyList<string>> ListAsync(CancellationToken ct);

    /// <summary>
    /// The shortest of this source's secrets taken out of what a tool answers and what a model is sent: <see cref="SecretForms.MinLength"/>,
    /// as for a call's arguments, unless the source holds placeholders a person may type as ordinary words (the provider directory:
    /// <see cref="SecretForms.ContentMinLength"/>).
    /// </summary>
    int ContentFloor => SecretForms.MinLength;
}

/// <summary>Listing every source for what is taken out of an answer or a prompt.</summary>
public static class KnownSecrets
{
    /// <summary>
    /// The secrets of <paramref name="listed"/> (what <paramref name="source"/> just answered) taken out of answers and prompts: one of
    /// <see cref="SecretForms.ContentMinLength"/> characters or more always; a shorter one only from the source's
    /// <see cref="IKnownSecrets.ContentFloor"/> and only when it could not be ordinary text (<see cref="Distinctive"/>), so a short
    /// chosen secret such as <c>sunshine</c>, <c>12345678</c> or <c>https://</c> cannot censor every answer in the install. Lengths and
    /// character counts are taken without the whitespace a secret may be saved with.
    /// </summary>
    public static IEnumerable<string> ForContent(this IKnownSecrets source, IReadOnlyList<string> listed)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(listed);
        var floor = source.ContentFloor;
        foreach (var secret in listed)
        {
            if (secret is null) continue;
            var bare = string.Concat(secret.Where(c => !char.IsWhiteSpace(c)));
            if (bare.Length >= SecretForms.ContentMinLength || (bare.Length >= floor && Distinctive(bare))) yield return secret;
        }
    }

    /// <summary>
    /// Whether a secret under <see cref="SecretForms.ContentMinLength"/> characters is unlike ordinary text: at least six different
    /// characters, and, under sixteen characters, two of lower-case letters, upper-case letters and digits (punctuation does not count,
    /// so <c>https://</c> or <c>&lt;/div&gt;&lt;div</c> is not). Sixteen or more different-enough characters (an app password, lower-case
    /// letters only) are distinctive however they are made.
    /// </summary>
    public static bool Distinctive(string secret)
    {
        ArgumentNullException.ThrowIfNull(secret);
        if (secret.Distinct().Count() < 6) return false;
        if (secret.Length >= 16) return true;
        var classes = (secret.Any(char.IsAsciiLetterLower) ? 1 : 0) + (secret.Any(char.IsAsciiLetterUpper) ? 1 : 0) + (secret.Any(char.IsAsciiDigit) ? 1 : 0);
        return classes >= 2;
    }
}