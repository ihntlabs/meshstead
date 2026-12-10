namespace Meshstead.Auth;

/// <summary>
/// Short-lived OIDC authorization code flow state (10-minute TTL).
/// </summary>
public sealed class OidcFlowState
{
    public string Id { get; set; } = "";
    public Guid OrgId { get; set; }
    public string Nonce { get; set; } = "";
    public string CodeVerifier { get; set; } = "";
    public string CorrelationToken { get; set; } = "";
    public string ReturnUrl { get; set; } = "/";
    public Guid? LinkPersonId { get; set; }
    public Guid? ReauthPersonId { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}
