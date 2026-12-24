namespace Meshstead.Secrets;

/// <summary>
/// A resolved ephemeral secret value with optional expiry, returned by <see cref="IEphemeralSecretSource"/>.
/// Not a record, so <see cref="ToString"/> never prints <see cref="Value"/>.
/// </summary>
public sealed class EphemeralSecretValue
{
    public EphemeralSecretValue(string value, DateTimeOffset? expiresAt = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(value);
        Value = value;
        ExpiresAt = expiresAt;
    }

    internal string Value { get; }
    public DateTimeOffset? ExpiresAt { get; }

    public override string ToString() => "EphemeralSecretValue([redacted])";
}

/// <summary>
/// Outcome of resolving or refreshing an ephemeral secret. Never contains secret material in <see cref="Error"/> or <see cref="ToString"/>.
/// </summary>
public sealed class EphemeralSecretResult
{
    private EphemeralSecretResult(EphemeralSecretValue? secret, string? error)
    {
        Secret = secret;
        Error = error;
    }

    public bool Succeeded => Secret is not null;
    public EphemeralSecretValue? Secret { get; }
    public string? Error { get; }

    public static EphemeralSecretResult Ok(string value, DateTimeOffset? expiresAt = null) =>
        new(new EphemeralSecretValue(value, expiresAt), null);

    public static EphemeralSecretResult Ok(EphemeralSecretValue secret)
    {
        ArgumentNullException.ThrowIfNull(secret);
        return new(secret, null);
    }

    public static EphemeralSecretResult Fail(string error) =>
        new(null, string.IsNullOrWhiteSpace(error) ? "Token refresh failed." : error.Trim());

    public override string ToString() => Succeeded ? "EphemeralSecretResult(Ok)" : $"EphemeralSecretResult(Fail: {Error})";
}

/// <summary>
/// Supplies an ephemeral secret (such as an OAuth access token) on demand, refreshing lazily when near expiry.
/// </summary>
public interface IEphemeralSecretSource
{
    /// <summary>Stable key identifying this secret for single-flight refresh deduplication.</summary>
    string Key { get; }

    /// <summary>Returns the current usable secret value, refreshing only when expired or within the refresh skew window.</summary>
    ValueTask<EphemeralSecretResult> ResolveAsync(CancellationToken ct);
}
