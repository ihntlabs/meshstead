using Marten;
using Meshstead.Mcp;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Secrets;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public sealed record TestMemoryProviderRequest(
    string? ProviderKind = null,
    string? BaseUrl = null,
    string? BankPrefix = null,
    string? ApiKey = null,
    int? TimeoutSeconds = null,
    string? McpServerSlug = null,
    string? McpRecallTool = null,
    string? McpRetainTool = null,
    string? McpForgetTool = null)
{
    /// <summary>Leaves the key out so the record never prints it.</summary>
    public override string ToString() =>
        $"{nameof(TestMemoryProviderRequest)} {{ ProviderKind = {ProviderKind}, BaseUrl = {BaseUrl}, TimeoutSeconds = {TimeoutSeconds}, McpServerSlug = {McpServerSlug} }}";
}

/// <summary>Health check result for the admin Test button. Contains only operational booleans and numbers.</summary>
public sealed record ExternalMemoryTestView(bool Configured, bool Reachable, int? StatusCode, long LatencyMs);

public sealed record TestMemoryProviderLoaded(
    ExternalMemoryConfig? Existing,
    IReadOnlyDictionary<string, McpServer> McpServersBySlug);

public static class TestMemoryProviderEndpoint
{
    public static async Task<TestMemoryProviderLoaded> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var existingRead = batch.Load<ExternalMemoryConfig>(caller.OrgId);
        var mcpRead = batch.Query<McpServer>().Where(m => m.OrgId == caller.OrgId).ToList();
        await batch.Execute(ct);

        var mcpMap = new Dictionary<string, McpServer>(StringComparer.OrdinalIgnoreCase);
        foreach (var server in await mcpRead)
            mcpMap[server.Slug] = server;

        return new TestMemoryProviderLoaded(await existingRead, mcpMap);
    }

    public static ProblemDetails Validate(TestMemoryProviderRequest? request, [NotBody] TestMemoryProviderLoaded loaded)
    {
        var existing = loaded.Existing;
        ExternalMemoryProviderKind kind;
        if (!string.IsNullOrWhiteSpace(request?.ProviderKind))
        {
            if (!Enum.TryParse(request.ProviderKind, ignoreCase: true, out kind) || !Enum.IsDefined(kind))
                return Refusals.BadRequest(PutMemoryProviderEndpoint.InvalidProviderKind);
        }
        else
        {
            kind = existing?.ProviderKind ?? ExternalMemoryProviderKind.None;
        }

        if (kind == ExternalMemoryProviderKind.None)
            return WolverineContinue.NoProblems;

        if (kind == ExternalMemoryProviderKind.Mcp)
        {
            var slug = !string.IsNullOrWhiteSpace(request?.McpServerSlug) ? request.McpServerSlug.Trim() : existing?.McpServerSlug;
            if (string.IsNullOrWhiteSpace(slug) || !loaded.McpServersBySlug.TryGetValue(slug, out var server))
                return Refusals.BadRequest(PutMemoryProviderEndpoint.InvalidMcpServer);

            var recallTool = !string.IsNullOrWhiteSpace(request?.McpRecallTool) ? request.McpRecallTool.Trim() : existing?.McpRecallTool;
            if (string.IsNullOrWhiteSpace(recallTool) || !PutMemoryProviderEndpoint.HasTool(server, recallTool))
                return Refusals.BadRequest(PutMemoryProviderEndpoint.InvalidMcpRecallTool);

            var retainTool = !string.IsNullOrWhiteSpace(request?.McpRetainTool) ? request.McpRetainTool.Trim() : existing?.McpRetainTool;
            if (!string.IsNullOrWhiteSpace(retainTool) && !PutMemoryProviderEndpoint.HasTool(server, retainTool))
                return Refusals.BadRequest(PutMemoryProviderEndpoint.InvalidMcpRetainTool);

            var forgetTool = !string.IsNullOrWhiteSpace(request?.McpForgetTool) ? request.McpForgetTool.Trim() : existing?.McpForgetTool;
            if (!string.IsNullOrWhiteSpace(forgetTool) && !PutMemoryProviderEndpoint.HasTool(server, forgetTool))
                return Refusals.BadRequest(PutMemoryProviderEndpoint.InvalidMcpForgetTool);
        }
        else
        {
            var baseUrl = !string.IsNullOrWhiteSpace(request?.BaseUrl) ? request.BaseUrl : existing?.BaseUrl;
            if (!PutMemoryProviderEndpoint.ValidBaseUrl(baseUrl))
                return Refusals.BadRequest(PutMemoryProviderEndpoint.InvalidBaseUrl);

            if (PutMemoryProviderEndpoint.ValidateApiKey(request?.ApiKey) is { } keyError)
                return Refusals.BadRequest(keyError);
        }

        if (!PutMemoryProviderEndpoint.ValidBankPrefix(request?.BankPrefix))
            return Refusals.BadRequest(PutMemoryProviderEndpoint.InvalidBankPrefix);

        if (request?.TimeoutSeconds is { } t && (t < ExternalMemoryConfig.MinTimeoutSeconds || t > ExternalMemoryConfig.MaxTimeoutSeconds))
            return Refusals.BadRequest(PutMemoryProviderEndpoint.InvalidTimeout);

        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/memory-provider/test")]
    public static async Task<ExternalMemoryTestView> Post(
        TestMemoryProviderRequest? request,
        [NotBody] TestMemoryProviderLoaded loaded,
        [NotBody] Person caller,
        ISecretProtector protector,
        IExternalMemoryProvider externalMemory,
        CancellationToken ct)
    {
        var existing = loaded.Existing;
        var kind = !string.IsNullOrWhiteSpace(request?.ProviderKind)
            ? Enum.Parse<ExternalMemoryProviderKind>(request.ProviderKind, ignoreCase: true)
            : (existing?.ProviderKind ?? ExternalMemoryProviderKind.None);

        var baseUrl = !string.IsNullOrWhiteSpace(request?.BaseUrl)
            ? request.BaseUrl.Trim().TrimEnd('/')
            : existing?.BaseUrl;

        string? encryptedKey = null;
        if (PutMemoryProviderEndpoint.TrimmedKey(request?.ApiKey) is { } suppliedKey)
            encryptedKey = protector.Protect(suppliedKey);
        else if (PutMemoryProviderEndpoint.SameOriginAndProvider(existing, kind, baseUrl))
            encryptedKey = existing?.EncryptedApiKey;

        var timeout = request?.TimeoutSeconds is { } t
            ? Math.Clamp(t, ExternalMemoryConfig.MinTimeoutSeconds, ExternalMemoryConfig.MaxTimeoutSeconds)
            : (existing?.TimeoutSeconds ?? ExternalMemoryConfig.DefaultTimeoutSeconds);

        var probeConfig = new ExternalMemoryConfig
        {
            OrgId = caller.OrgId,
            ProviderKind = kind,
            BaseUrl = kind == ExternalMemoryProviderKind.Mcp ? null : baseUrl,
            BankPrefix = request?.BankPrefix ?? existing?.BankPrefix,
            EncryptedApiKey = kind == ExternalMemoryProviderKind.Mcp ? null : encryptedKey,
            TimeoutSeconds = timeout,
            McpServerSlug = kind == ExternalMemoryProviderKind.Mcp
                ? (!string.IsNullOrWhiteSpace(request?.McpServerSlug) ? request.McpServerSlug.Trim() : existing?.McpServerSlug)
                : null,
            McpRecallTool = kind == ExternalMemoryProviderKind.Mcp
                ? (!string.IsNullOrWhiteSpace(request?.McpRecallTool) ? request.McpRecallTool.Trim() : existing?.McpRecallTool)
                : null,
            McpRetainTool = kind == ExternalMemoryProviderKind.Mcp
                ? (!string.IsNullOrWhiteSpace(request?.McpRetainTool) ? request.McpRetainTool.Trim() : existing?.McpRetainTool)
                : null,
            McpForgetTool = kind == ExternalMemoryProviderKind.Mcp
                ? (!string.IsNullOrWhiteSpace(request?.McpForgetTool) ? request.McpForgetTool.Trim() : existing?.McpForgetTool)
                : null,
        };

        var health = await externalMemory.CheckHealthAsync(probeConfig, ct);
        return new ExternalMemoryTestView(health.Configured, health.Reachable, health.StatusCode, health.LatencyMs);
    }
}
