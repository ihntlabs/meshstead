using Marten;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

/// <summary>
/// Admin view of the org's external memory provider configuration. Never returns the raw or encrypted API key.
/// </summary>
public sealed record ExternalMemoryProviderView(
    string ProviderKind,
    string? BaseUrl,
    string? BankPrefix,
    bool ApiKeySet,
    string? ApiKeyLast4,
    string Mode,
    int TimeoutSeconds,
    DateTimeOffset? UpdatedAt);

public static class GetMemoryProviderEndpoint
{
    public static Task<ExternalMemoryConfig?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<ExternalMemoryConfig>(caller.OrgId, ct);

    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/memory-provider")]
    public static ExternalMemoryProviderView Get([NotBody] ExternalMemoryConfig? config) =>
        config is null
            ? new ExternalMemoryProviderView(
                nameof(ExternalMemoryProviderKind.None),
                null,
                null,
                false,
                null,
                nameof(ExternalMemoryMode.Augment),
                ExternalMemoryConfig.DefaultTimeoutSeconds,
                null)
            : new ExternalMemoryProviderView(
                config.ProviderKind.ToString(),
                config.BaseUrl,
                config.BankPrefix,
                !string.IsNullOrEmpty(config.EncryptedApiKey),
                config.ApiKeyLast4,
                config.Mode.ToString(),
                config.TimeoutSeconds,
                config.UpdatedAt);
}
