using Marten;
using Meshstead.Connections;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using Wolverine.Http;

namespace Meshstead.Web.OAuth;

public sealed record OAuthClientAdminView(
    string Provider,
    string DisplayName,
    string SetupHelp,
    bool Enabled,
    bool Configured,
    string Source,
    string ClientId,
    bool ClientSecretSet,
    string? ClientSecretLast4,
    string CallbackUrl,
    DateTimeOffset? UpdatedAt);

internal static class OAuthAdminViewBuilder
{
    public static IReadOnlyList<OAuthClientAdminView> Build(
        IOAuthAppCatalog catalog,
        OAuthClientsConfig? config,
        OAuthClientFallbackOptions fallback,
        PublicUrl publicUrl) =>
        [
            .. catalog.All.Select(descriptor =>
                BuildOne(descriptor, config?.EntryOf(descriptor.Id), fallback.EntryOf(descriptor.Id), publicUrl)),
        ];

    public static OAuthClientAdminView BuildOne(
        OAuthAppDescriptor descriptor,
        OAuthAppEntry? entry,
        OAuthAppFallbackEntry? fallback,
        PublicUrl publicUrl)
    {
        var callback = OAuthHelpers.CallbackUrl(publicUrl, descriptor);
        if (entry is not null)
        {
            var hasSecret = !string.IsNullOrEmpty(entry.EncryptedClientSecret);
            var configured = entry.Enabled && !string.IsNullOrWhiteSpace(entry.ClientId) && hasSecret;
            return new OAuthClientAdminView(
                descriptor.Id,
                descriptor.DisplayName,
                descriptor.SetupHelp,
                entry.Enabled,
                configured,
                "org",
                entry.ClientId,
                hasSecret,
                entry.ClientSecretLast4,
                callback,
                entry.UpdatedAt);
        }

        if (fallback is not null && !string.IsNullOrWhiteSpace(fallback.ClientId) && !string.IsNullOrWhiteSpace(fallback.ClientSecret))
        {
            return new OAuthClientAdminView(
                descriptor.Id,
                descriptor.DisplayName,
                descriptor.SetupHelp,
                true,
                true,
                "env",
                "",
                true,
                null,
                callback,
                null);
        }

        return new OAuthClientAdminView(
            descriptor.Id,
            descriptor.DisplayName,
            descriptor.SetupHelp,
            false,
            false,
            "none",
            "",
            false,
            null,
            callback,
            null);
    }
}

[Authorize(Policy = Policies.Admin)]
public static class GetAdminOAuthClientsEndpoint
{
    public static Task<OAuthClientsConfig?> LoadAsync(
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct) =>
        session.LoadAsync<OAuthClientsConfig>(caller.OrgId, ct);

    [WolverineGet("/api/admin/oauth-clients")]
    public static IReadOnlyList<OAuthClientAdminView> Get(
        [NotBody] OAuthClientsConfig? config,
        IOAuthAppCatalog catalog,
        IOptions<OAuthClientFallbackOptions> fallback,
        PublicUrl publicUrl) =>
        OAuthAdminViewBuilder.Build(catalog, config, fallback.Value, publicUrl);
}
