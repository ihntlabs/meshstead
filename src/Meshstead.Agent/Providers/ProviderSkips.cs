using Meshstead.Agents;

namespace Meshstead.Providers;

/// <summary>
/// The provider-and-model pairs that failed lately and are passed over for <see cref="For"/>, for every agent whose chain names them.
/// Held in memory: a restart forgets them, and the next failure records them again. The provider is matched without regard to case,
/// the model exactly.
/// </summary>
public sealed class ProviderSkips(TimeProvider clock)
{
    public static readonly TimeSpan For = TimeSpan.FromMinutes(10);

    private readonly Dictionary<(string Provider, string Model), (DateTimeOffset Until, FallbackReason Reason)> _skipped =
        new(new Comparer());
    private readonly object _gate = new();

    public void Fail(string provider, string model, FallbackReason reason)
    {
        lock (_gate) _skipped[(provider, model)] = (clock.GetUtcNow() + For, reason);
    }

    /// <summary>Why this provider and model is being passed over, or null when it is not.</summary>
    public FallbackReason? Skipped(string provider, string model)
    {
        lock (_gate)
        {
            if (!_skipped.TryGetValue((provider, model), out var s)) return null;
            if (clock.GetUtcNow() >= s.Until)
            {
                _skipped.Remove((provider, model));
                return null;
            }
            return s.Reason;
        }
    }

    private sealed class Comparer : IEqualityComparer<(string Provider, string Model)>
    {
        public bool Equals((string Provider, string Model) a, (string Provider, string Model) b) =>
            string.Equals(a.Provider, b.Provider, StringComparison.OrdinalIgnoreCase) && string.Equals(a.Model, b.Model, StringComparison.Ordinal);

        public int GetHashCode((string Provider, string Model) k) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(k.Provider), StringComparer.Ordinal.GetHashCode(k.Model));
    }
}
