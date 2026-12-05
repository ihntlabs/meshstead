using Marten;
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
    int? TimeoutSeconds = null)
{
    /// <summary>Leaves the key out so the record never prints it.</summary>
    public override string ToString() =>
        $"{nameof(TestMemoryProviderRequest)} {{ ProviderKind = {ProviderKind}, BaseUrl = {BaseUrl}, TimeoutSeconds = {TimeoutSeconds} }}";
}

/// <summary>Health check result for the admin Test button. Contains only operational booleans and numbers.</summary>
public sealed record ExternalMemoryTestView(bool Configured, bool Reachable, int? StatusCode, long LatencyMs);

public static class TestMemoryProviderEndpoint
{
    public static Task<ExternalMemoryConfig?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<ExternalMemoryConfig>(caller.OrgId, ct);

    public static ProblemDetails Validate(TestMemoryProviderRequest? request, [NotBody] ExternalMemoryConfig? existing)
    {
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

        var baseUrl = !string.IsNullOrWhiteSpace(request?.BaseUrl) ? request.BaseUrl : existing?.BaseUrl;
        if (!PutMemoryProviderEndpoint.ValidBaseUrl(baseUrl))
            return Refusals.BadRequest(PutMemoryProviderEndpoint.InvalidBaseUrl);

        if (!PutMemoryProviderEndpoint.ValidBankPrefix(request?.BankPrefix))
            return Refusals.BadRequest(PutMemoryProviderEndpoint.InvalidBankPrefix);

        if (request?.TimeoutSeconds is { } t && (t < ExternalMemoryConfig.MinTimeoutSeconds || t > ExternalMemoryConfig.MaxTimeoutSeconds))
            return Refusals.BadRequest(PutMemoryProviderEndpoint.InvalidTimeout);

        if (PutMemoryProviderEndpoint.ValidateApiKey(request?.ApiKey) is { } keyError)
            return Refusals.BadRequest(keyError);

        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/memory-provider/test")]
    public static async Task<ExternalMemoryTestView> Post(
        TestMemoryProviderRequest? request,
        [NotBody] ExternalMemoryConfig? existing,
        [NotBody] Person caller,
        ISecretProtector protector,
        IExternalMemoryProvider externalMemory,
        CancellationToken ct)
    {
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
            BaseUrl = baseUrl,
            BankPrefix = request?.BankPrefix ?? existing?.BankPrefix,
            EncryptedApiKey = encryptedKey,
            TimeoutSeconds = timeout,
        };

        var health = await externalMemory.CheckHealthAsync(probeConfig, ct);
        return new ExternalMemoryTestView(health.Configured, health.Reachable, health.StatusCode, health.LatencyMs);
    }
}
