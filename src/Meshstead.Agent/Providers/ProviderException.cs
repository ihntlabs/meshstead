namespace Meshstead.Providers;

/// <summary>
/// A failed model provider call, as the rest of the app sees it: a message with the key scrubbed out, and
/// the decision already taken from the original error. It deliberately has no inner exception, because the
/// original error's message or response could hold the key.
/// </summary>
public sealed class ProviderException(string message, ErrorDecision decision, int? status) : Exception(message)
{
    /// <summary>What the turn should do: retry, compact, or fail.</summary>
    public ErrorDecision Decision { get; } = decision;

    /// <summary>The provider's HTTP status, when it answered with one.</summary>
    public int? Status { get; } = status;
}
