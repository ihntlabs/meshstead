using System.Text.Json.Serialization;

namespace Meshstead.Auth;

/// <summary>
/// Per-organization OpenID Connect (OIDC) SSO provider configuration.
/// The client secret is encrypted with <see cref="Meshstead.Secrets.ISecretProtector"/> and never exposed to callers.
/// </summary>
public sealed class OidcProviderConfig
{
    public Guid OrgId { get; set; }
    public bool Enabled { get; set; }
    public bool SsoOnly { get; set; }
    public string DisplayName { get; set; } = "Single sign-on";
    public string IssuerUrl { get; set; } = "";
    public string ClientId { get; set; } = "";
    public string? EncryptedClientSecret { get; set; }
    public string? ClientSecretLast4 { get; set; }
    public List<string> Scopes { get; set; } = ["openid", "profile", "email"];
    public List<string> AllowedEmailDomains { get; set; } = [];
    public bool AutoProvisionUsers { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    [JsonIgnore]
    public bool IsEffectiveEnabled =>
        Enabled && !string.IsNullOrWhiteSpace(IssuerUrl) && !string.IsNullOrWhiteSpace(ClientId);

    [JsonIgnore]
    public bool IsEffectiveSsoOnly => IsEffectiveEnabled && SsoOnly;
}
