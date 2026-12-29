using System.Net;
using System.Text.Json.Serialization;

namespace Meshstead.Connections;

/// <summary>Result of attempting to revoke an upstream OAuth token or grant.</summary>
public enum OAuthRevocationOutcome
{
    Revoked = 0,
    PermanentFailure = 1,
}

/// <summary>
/// Thrown when an upstream OAuth revocation attempt fails transiently (408, 429, 5xx other than 501,
/// network/IO error, or timeout) so Wolverine's retry schedule re-attempts delivery.
/// Never carries tokens, client secrets, or raw response bodies.
/// </summary>
public sealed class OAuthRevocationTransientException : Exception
{
    public OAuthRevocationTransientException(string message) : base(message) { }

    public OAuthRevocationTransientException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>Shared HTTP status classification for RFC 7009 and GitHub OAuth revocation endpoints.</summary>
public static class OAuthRevocationHttp
{
    public static OAuthRevocationOutcome ClassifyStatus(HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        if (code is >= 200 and <= 299)
            return OAuthRevocationOutcome.Revoked;

        if (statusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests)
            throw new OAuthRevocationTransientException($"OAuth revocation endpoint returned HTTP {code}.");

        if (code >= 500 && statusCode != HttpStatusCode.NotImplemented)
            throw new OAuthRevocationTransientException($"OAuth revocation endpoint returned HTTP {code}.");

        // 400, 401, 403, 404, 405, 422, 501, and any other non-retryable status are permanent failures.
        return OAuthRevocationOutcome.PermanentFailure;
    }
}

/// <summary>
/// Durable queue record representing an upstream OAuth grant revocation staged atomically alongside a disconnect,
/// deletion, deactivation, or account erasure. Holds NO person/room/thread foreign keys and NO plaintext tokens
/// or client secrets — secret material lives exclusively in the sealed <see cref="SecretBlob"/> referenced by
/// <see cref="SecretBlobId"/> with <c>Owner = Guid.Empty</c>.
/// </summary>
public sealed class PendingOAuthRevocation
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid SecretBlobId { get; set; }
    public string ProviderKind { get; set; } = "";
    public OAuthRevocationProtocol Protocol { get; set; } = OAuthRevocationProtocol.Rfc7009;
    public string RevocationEndpoint { get; set; } = "";
    public bool UseGuardedTransport { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    [Marten.Schema.Version, JsonIgnore]
    public Guid Version { get; set; }

    internal SecretBinding Bind() =>
        new(OrgId, Guid.Empty, Id, "oauth-revocation", ProviderKind,
            [RevocationEndpoint, Protocol.ToString(), UseGuardedTransport ? "guarded" : "direct"]);
}

/// <summary>
/// Sealed payload inside a <see cref="PendingOAuthRevocation"/>'s <see cref="SecretBlob"/>.
/// Never serialized into logs, exceptions, or Wolverine message envelopes.
/// </summary>
public sealed record PendingOAuthRevocationPayload(
    string? RefreshToken = null,
    string? AccessToken = null,
    string? ClientId = null,
    string? ClientSecret = null)
{
    public override string ToString() => nameof(PendingOAuthRevocationPayload);
}
