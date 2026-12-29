using Marten;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Wolverine.Attributes;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public sealed record ExternalMemoryBankMappingView(
    string Id,
    string TargetKind,
    Guid TargetId,
    string? AgentId,
    string BankId,
    bool ReadOnly,
    bool ExcludePrivateWrites = false);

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
    DateTimeOffset? UpdatedAt,
    bool IsolatePrivateByAgent = false,
    IReadOnlyList<ExternalMemoryBankMappingView>? BankMappings = null,
    Guid? OrgId = null,
    string? McpServerSlug = null,
    string? McpRecallTool = null,
    string? McpRecallQueryArg = null,
    string? McpRetainTool = null,
    string? McpRetainTextArg = null,
    string? McpScopeArg = null,
    string? McpForgetTool = null,
    string? McpForgetIdArg = null,
    bool SupportsForget = false);

public static class GetMemoryProviderEndpoint
{
    public static Task<ExternalMemoryConfig?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<ExternalMemoryConfig>(caller.OrgId, ct);

    [Authorize(Policy = Policies.Admin)]
    [NonTransactional]
    [WolverineGet("/api/admin/memory-provider")]
    public static ExternalMemoryProviderView Get([NotBody] ExternalMemoryConfig? config, [NotBody] Person caller) =>
        config is null
            ? new ExternalMemoryProviderView(
                nameof(ExternalMemoryProviderKind.None),
                null,
                null,
                false,
                null,
                nameof(ExternalMemoryMode.Augment),
                ExternalMemoryConfig.DefaultTimeoutSeconds,
                null,
                false,
                [],
                caller.OrgId)
            : new ExternalMemoryProviderView(
                config.ProviderKind.ToString(),
                config.BaseUrl,
                config.BankPrefix,
                !string.IsNullOrEmpty(config.EncryptedApiKey),
                config.ApiKeyLast4,
                config.Mode.ToString(),
                config.TimeoutSeconds,
                config.UpdatedAt,
                config.IsolatePrivateByAgent,
                config.BankMappings.Select(ToView).ToList(),
                caller.OrgId,
                config.McpServerSlug,
                config.McpRecallTool,
                config.McpRecallQueryArg,
                config.McpRetainTool,
                config.McpRetainTextArg,
                config.McpScopeArg,
                config.McpForgetTool,
                config.McpForgetIdArg,
                config.SupportsForget);

    internal static ExternalMemoryBankMappingView ToView(ExternalMemoryBankMapping m) =>
        new(m.Id, m.TargetKind, m.TargetId, m.AgentId, m.BankId, m.ReadOnly, m.ExcludePrivateWrites);
}
