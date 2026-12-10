using Marten.Schema;

namespace Meshstead.Mcp;

/// <summary>
/// Per-person OAuth 2.1 credential metadata for an org-level <see cref="McpServer"/>.
/// Plaintext access and refresh tokens live only in a sealed <c>SecretBlob</c> referenced by <see cref="SecretBlobId"/>.
/// </summary>
public sealed class McpOAuthToken
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid PersonId { get; set; }
    public Guid ServerId { get; set; }
    public string ServerSlug { get; set; } = "";
    public Guid SecretBlobId { get; set; }
    public string? GrantedScopes { get; set; }
    public DateTimeOffset? AccessTokenExpiresAt { get; set; }
    public bool HasRefreshToken { get; set; }
    public bool NeedsReconnect { get; set; }
    public DateTimeOffset ConnectedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    [Version]
    public Guid Version { get; set; }
}

/// <summary>Sealed JSON payload stored inside <see cref="McpOAuthToken.SecretBlobId"/>.</summary>
public sealed record McpOAuthTokenPayload(
    string AccessToken,
    string? RefreshToken,
    DateTimeOffset? ExpiresAt,
    string? TokenType = "Bearer");
