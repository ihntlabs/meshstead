using Marten;
using Meshstead.Connections;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Secrets;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.OAuth;

public sealed record PutOAuthClientInput(bool Enabled, string ClientId, string? ClientSecret = null)
{
    public override string ToString() => nameof(PutOAuthClientInput);
}

[Authorize(Policy = Policies.Admin)]
public static class PutAdminOAuthClientEndpoint
{
    public sealed record PreparedPut(
        OAuthAppDescriptor Descriptor,
        OAuthClientsConfig Config,
        bool IsNew);

    public static async Task<(ProblemDetails, PreparedPut?)> LoadAsync(
        string provider,
        PutOAuthClientInput? input,
        [NotBody] Person caller,
        IQuerySession session,
        IOAuthAppCatalog catalog,
        ISecretProtector protector,
        TimeProvider clock,
        CancellationToken ct)
    {
        if (!catalog.TryGet(provider, out var descriptor) || descriptor is null)
            return (Refusals.NotFound(), null);

        if (input is null)
            return (Refusals.BadRequest("OAuth client settings are required."), null);

        var clientId = input.ClientId?.Trim() ?? "";
        if (input.Enabled && string.IsNullOrWhiteSpace(clientId))
            return (Refusals.BadRequest("Client ID is required when OAuth is enabled."), null);

        var batch = session.CreateBatchQuery();
        var configTask = batch.Load<OAuthClientsConfig>(caller.OrgId);
        var orgTask = batch.Load<Organization>(caller.OrgId);
        await batch.Execute(ct);
        var existingConfig = await configTask;
        var org = await orgTask;
        if (descriptor.PluginId is not null && org is not null && !org.IsPluginEnabled(descriptor.PluginId))
            return (Refusals.NotFound(), null);
        var isNew = existingConfig is null;
        var config = existingConfig ?? new OAuthClientsConfig { OrgId = caller.OrgId };
        var prior = config.EntryOf(descriptor.Id);

        string? encryptedSecret;
        string? last4;
        if (!string.IsNullOrWhiteSpace(input.ClientSecret))
        {
            var plain = input.ClientSecret.Trim();
            encryptedSecret = protector.Protect(plain);
            last4 = ProviderDirectory.Last4(plain);
        }
        else if (prior is not null && string.Equals(prior.ClientId, clientId, StringComparison.Ordinal))
        {
            encryptedSecret = prior.EncryptedClientSecret;
            last4 = prior.ClientSecretLast4;
        }
        else
        {
            encryptedSecret = null;
            last4 = null;
        }

        if (input.Enabled && string.IsNullOrEmpty(encryptedSecret))
            return (Refusals.BadRequest("Client Secret is required when enabling OAuth or changing the Client ID."), null);

        var now = clock.GetUtcNow();
        config.SetEntry(descriptor.Id, new OAuthAppEntry
        {
            Enabled = input.Enabled,
            ClientId = clientId,
            EncryptedClientSecret = encryptedSecret,
            ClientSecretLast4 = last4,
            UpdatedAt = now,
        });
        config.UpdatedAt = now;

        return (WolverineContinue.NoProblems, new PreparedPut(descriptor, config, isNew));
    }

    [WolverinePut("/api/admin/oauth-clients/{provider}")]
    public static (OAuthClientAdminView, IStorageAction<OAuthClientsConfig>, Insert<OrgAudit>) Put(
        PutOAuthClientInput input,
        [NotBody] Person caller,
        [NotBody] PreparedPut prepared,
        IOptions<OAuthClientFallbackOptions> fallback,
        PublicUrl publicUrl,
        TimeProvider clock)
    {
        var op = prepared.IsNew
            ? (IStorageAction<OAuthClientsConfig>)Storage.Insert(prepared.Config)
            : Storage.Update(prepared.Config);
        var audit = Storage.Insert(OrgAudit.Of(caller.OrgId, OrgAuditKind.OAuthClientsUpdated, caller.Id, clock.GetUtcNow()));
        var view = OAuthAdminViewBuilder.BuildOne(
            prepared.Descriptor,
            prepared.Config.EntryOf(prepared.Descriptor.Id),
            fallback.Value.EntryOf(prepared.Descriptor.Id),
            publicUrl);
        return (view, op, audit);
    }
}
