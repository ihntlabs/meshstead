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
    /// <summary>The secrets of <paramref name="listed"/> (what <paramref name="source"/> just answered) at or above its <see cref="IKnownSecrets.ContentFloor"/>.</summary>
    public static IEnumerable<string> ForContent(this IKnownSecrets source, IReadOnlyList<string> listed)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(listed);
        var floor = source.ContentFloor;
        return listed.Where(s => s is not null && s.Length >= floor);
    }
}
