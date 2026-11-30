namespace Meshstead.Agents;

/// <summary>
/// Why a provider was passed over for the next entry of an agent's chain. Stored as a number (<c>TurnProviderSwitched</c>, <c>TurnRecord</c>):
/// new members go at the end, and these numbers never change.
/// </summary>
public enum FallbackReason
{
    /// <summary>It stayed down or timed out after the retries allowed.</summary>
    NotAnswering,
    /// <summary>It said its usage limit was reached.</summary>
    UsageLimit,
    /// <summary>It refused the key (HTTP 401 or 403).</summary>
    KeyRefused,
    /// <summary>The model isn't available from it (HTTP 404).</summary>
    ModelMissing,
    /// <summary>It could not be used at all: gone, no key, or a kind that is not supported.</summary>
    Unusable,
}
