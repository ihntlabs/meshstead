using Marten;
using Meshstead.Providers;
using Meshstead.Secrets;
using Meshstead.Tools;
using Microsoft.AspNetCore.Mvc;

namespace Meshstead.Web.Admin.Ollama;

public sealed record OllamaProviderTarget(
    string Name,
    string Kind,
    string? BaseUrl,
    string? ApiKey,
    string Source,
    bool KeyUnreadable)
{
    public override string ToString() =>
        $"{nameof(OllamaProviderTarget)} {{ Name = {Name}, Kind = {Kind}, BaseUrl = {BaseUrl}, Source = {Source} }}";
}

/// <summary>
/// Org-aware provider lookup and advisory locking helpers shared by all Ollama admin endpoints and
/// <see cref="RunOllamaModelPullHandler"/>. Always checks install-wide configuration before org-scoped
/// <see cref="StoredProvider"/> rows so a colliding stored row in another org never hides a config provider.
/// </summary>
public static class OllamaProviderAccess
{
    public const string InvalidKindMessage = "Only OpenAI-compatible providers can manage Ollama models.";

    public static async Task LockOrgAsync(IDocumentSession session, Guid orgId, CancellationToken ct)
    {
        await session.BeginTransactionAsync(ct);
        await session.QueryAsync<bool>(
            "select true from (select pg_advisory_xact_lock(hashtext(?))) as l",
            ct,
            $"ollama-pulls-org:{orgId}");
    }

    public static Task AcquirePullLockAsync(IDocumentSession session, Guid pullId, CancellationToken ct) =>
        session.QueryAsync<bool>(
            "select true from (select pg_advisory_xact_lock(hashtext(?))) as l",
            ct,
            $"ollama-pull:{pullId}");

    public static async Task LockPullAsync(IDocumentSession session, Guid pullId, CancellationToken ct)
    {
        await session.BeginTransactionAsync(ct);
        await AcquirePullLockAsync(session, pullId, ct);
    }

    public static async Task<(ProblemDetails? Problem, OllamaProviderTarget? Provider)> ResolveIdentityAsync(
        string? routeName,
        Guid orgId,
        ProviderDirectory directory,
        IQuerySession session,
        ISecretProtector protector,
        CancellationToken ct,
        StoredProvider? preloadedStored = null)
    {
        var trimmed = routeName?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return (Refusals.NotFound(), null);

        // 1. Server configuration first (install-wide, case-insensitive). Never inspect StoredProvider when configured.
        if (directory.IsConfigured(trimmed))
        {
            var configured = await directory.FindAsync(trimmed, ct);
            if (configured is null)
                return (Refusals.NotFound(), null);

            if (!string.Equals(configured.Kind, ProviderKinds.OpenAiCompatible, StringComparison.OrdinalIgnoreCase))
                return (Refusals.BadRequest(InvalidKindMessage), null);

            return (
                null,
                new OllamaProviderTarget(
                    configured.Name.ToLowerInvariant(),
                    configured.Kind,
                    configured.BaseUrl,
                    configured.ApiKey,
                    configured.Source,
                    configured.KeyUnreadable));
        }

        // 2. Stored provider second (strictly org-scoped).
        var stored = preloadedStored ?? await session.LoadAsync<StoredProvider>(trimmed, ct);
        if (stored is null || stored.OrgId != orgId)
            return (Refusals.NotFound(), null);

        if (!string.Equals(stored.Kind, ProviderKinds.OpenAiCompatible, StringComparison.OrdinalIgnoreCase))
            return (Refusals.BadRequest(InvalidKindMessage), null);

        string? apiKey = null;
        var keyUnreadable = false;
        if (!string.IsNullOrEmpty(stored.ProtectedKey))
        {
            if (protector.TryUnprotect(stored.ProtectedKey, out var unprotected))
                apiKey = unprotected;
            else
                keyUnreadable = true;
        }

        return (
            null,
            new OllamaProviderTarget(
                stored.Id,
                stored.Kind,
                stored.BaseUrl,
                apiKey,
                ProviderDirectory.FromStore,
                keyUnreadable));
    }

    public static async Task<(ProblemDetails? Problem, OllamaProviderTarget? Provider, Uri? OllamaBaseUri)> ResolveNetworkEligibleAsync(
        string? routeName,
        Guid orgId,
        ProviderDirectory directory,
        IQuerySession session,
        ISecretProtector protector,
        IHostResolver resolver,
        GuardFloor floor,
        CancellationToken ct,
        StoredProvider? preloadedStored = null)
    {
        var (problem, provider) = await ResolveIdentityAsync(
            routeName,
            orgId,
            directory,
            session,
            protector,
            ct,
            preloadedStored);
        if (problem is not null)
            return (problem, null, null);

        if (provider!.KeyUnreadable)
            return (Refusals.BadRequest(ProviderDirectory.UnreadableKey(provider.Name)), null, null);

        if (!OllamaEndpointUrl.TryResolve(provider.Kind, provider.BaseUrl, out var ollamaBaseUri, out var urlError))
            return (Refusals.BadRequest(urlError!), null, null);

        var (_, guardError) = await AdminUrlGuard.ValidateCustomUrlAsync(
            ollamaBaseUri!.ToString(),
            resolver,
            floor,
            allowQuery: false,
            ct);
        if (guardError is not null)
            return (Refusals.BadRequest(guardError), null, null);

        return (null, provider, ollamaBaseUri);
    }
}
