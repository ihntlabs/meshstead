using Marten;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Secrets;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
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
        var kind = existing?.ProviderKind ?? ExternalMemoryProviderKind.None;
        if (!string.IsNullOrWhiteSpace(request?.ProviderKind)
            && Enum.TryParse<ExternalMemoryProviderKind>(request.ProviderKind, ignoreCase: true, out var parsedKind)
            && Enum.IsDefined(parsedKind))
        {
            kind = parsedKind;
        }

        var baseUrl = !string.IsNullOrWhiteSpace(request?.BaseUrl)
            ? request.BaseUrl.Trim().TrimEnd('/')
            : existing?.BaseUrl;

        var encryptedKey = !string.IsNullOrWhiteSpace(request?.ApiKey)
            ? protector.Protect(request.ApiKey.Trim())
            : existing?.EncryptedApiKey;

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
