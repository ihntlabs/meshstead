namespace Meshstead.Providers;

/// <summary>
/// A failed model provider call, as the rest of the app sees it: a message with the key scrubbed out, and
/// the decision already taken from the original error. It deliberately has no inner exception, because the
/// original error's message or response could hold the key.
/// </summary>
public sealed class ProviderException(
    string message,
    ErrorDecision decision,
    int? status,
    bool usageLimit = false,
    bool notSent = false,
    TimeSpan? retryAfter = null)
    : Exception(message)
{
    /// <summary>What the turn should do: retry, compact, or fail.</summary>
    public ErrorDecision Decision { get; } = decision;

    /// <summary>The provider's HTTP status, when it answered with one.</summary>
    public int? Status { get; } = status;

    /// <summary>Whether the provider said its usage limit was reached (a plan's allowance, not a rate limit): the fallback chain moves on.</summary>
    public bool UsageLimit { get; } = usageLimit;

    /// <summary>
    /// Whether the prompt never left: it failed before the provider was asked (the held secrets could not be listed). Not the provider's
    /// failure, so the fallback chain does not move on, and the provider is not passed over.
    /// </summary>
    public bool NotSent { get; } = notSent;

    /// <summary>Server-supplied <c>Retry-After</c> delay, when present on a rate-limit or overloaded response.</summary>
    public TimeSpan? RetryAfter { get; } = retryAfter;
}
