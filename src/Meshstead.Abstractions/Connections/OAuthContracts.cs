namespace Meshstead.Connections;

/// <summary>Protocol used to revoke an upstream OAuth grant on disconnect.</summary>
public enum OAuthRevocationProtocol
{
    Rfc7009 = 0,
    GitHubAppToken = 1,
}

/// <summary>One selectable OAuth scope preset presented to the user before redirecting to the provider.</summary>
public sealed record OAuthScopeOption(string Id, string Label, string Scope);

/// <summary>
/// Declarative descriptor for an OAuth 2.0 app integration (admin client configuration, authorization/token endpoints,
/// callback path, PKCE requirement, and optional scope presets). Core stores client credentials by <see cref="Id"/>
/// without hardcoding any provider.
/// </summary>
public sealed record OAuthAppDescriptor(
    string Id,
    string DisplayName,
    string SetupHelp,
    string AuthorizeEndpoint,
    string TokenEndpoint,
    string CallbackPath,
    bool UsePkce = false,
    IReadOnlyList<OAuthScopeOption>? ScopeOptions = null,
    string? DefaultReturnUrl = null,
    string? PluginId = null,
    string? RevocationEndpoint = null,
    OAuthRevocationProtocol RevocationProtocol = OAuthRevocationProtocol.Rfc7009,
    string? ConnectedAppsUrl = null);

/// <summary>
/// Optional capability implemented by an <see cref="IConnectionKind"/> that supports one-click OAuth 2.0 connection
/// in addition to (or alongside) manual tokens.
/// </summary>
public interface IOAuthConnectionKind : IConnectionKind
{
    OAuthAppDescriptor OAuth { get; }
}

/// <summary>Catalog of all registered <see cref="OAuthAppDescriptor"/> integrations.</summary>
public interface IOAuthAppCatalog
{
    IReadOnlyList<OAuthAppDescriptor> All { get; }
    bool TryGet(string providerId, out OAuthAppDescriptor? descriptor);
}
