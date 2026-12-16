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
        PublicUrl publicUrl,
        Organization? org = null) =>
        [
            .. catalog.All
                .Where(descriptor => org is null || org.IsPluginEnabled(descriptor.PluginId))
                .Select(descriptor =>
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
    public sealed record Loaded(OAuthClientsConfig? Config, Organization? Org);

    public static async Task<Loaded> LoadAsync(
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var configTask = batch.Load<OAuthClientsConfig>(caller.OrgId);
        var orgTask = batch.Load<Organization>(caller.OrgId);
        await batch.Execute(ct);
        return new Loaded(await configTask, await orgTask);
    }

    [WolverineGet("/api/admin/oauth-clients")]
    public static IReadOnlyList<OAuthClientAdminView> Get(
        [NotBody] Loaded loaded,
        IOAuthAppCatalog catalog,
        IOptions<OAuthClientFallbackOptions> fallback,
        PublicUrl publicUrl) =>
        OAuthAdminViewBuilder.Build(catalog, loaded.Config, fallback.Value, publicUrl, loaded.Org);
}
