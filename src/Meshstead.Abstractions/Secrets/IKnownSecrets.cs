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
}
