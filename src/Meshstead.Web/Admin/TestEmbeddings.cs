using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public sealed record TestEmbeddingsRequest(
    string? Provider = null,
    string? Model = null);

public sealed record EmbeddingsTestView(
    bool Ok,
    int? Dimensions,
    string? Key,
    long LatencyMs,
    string? Error);

public static class TestEmbeddingsEndpoint
{
    public static async Task<ProblemDetails> ValidateAsync(
        TestEmbeddingsRequest? req,
        [NotBody] Person caller,
        DynamicEmbedder embedder,
        ProviderDirectory providers,
        CancellationToken ct)
    {
        var (provider, model) = await ResolveTargetAsync(req, caller.OrgId, embedder, ct);
        if (string.IsNullOrWhiteSpace(provider))
            return Refusals.BadRequest(PutEmbeddingsEndpoint.MissingProvider);

        var resolved = await providers.FindAsync(provider, ct);
        if (resolved is null)
            return Refusals.BadRequest($"Provider '{provider}' was not found.");
        if (!string.Equals(resolved.Kind, ProviderKinds.OpenAiCompatible, StringComparison.Ordinal))
            return Refusals.BadRequest($"Provider '{provider}' must be an OpenAI-compatible provider.");
        if (resolved.KeyUnreadable)
            return Refusals.BadRequest(ProviderDirectory.UnreadableKey(resolved.Name));
        if (string.IsNullOrWhiteSpace(resolved.BaseUrl))
            return Refusals.BadRequest($"Provider '{provider}' has no BaseUrl.");

        if (string.IsNullOrWhiteSpace(model)
            || model.Length > EmbeddingConfig.MaxModelLength
            || model.Any(c => c <= ' ' || c >= '\u007f'))
        {
            return Refusals.BadRequest(PutEmbeddingsEndpoint.InvalidModel);
        }

        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/embeddings/test")]
    public static async Task<EmbeddingsTestView> Post(
        TestEmbeddingsRequest? req,
        [NotBody] Person caller,
        DynamicEmbedder embedder,
        CancellationToken ct)
    {
        var (provider, model) = await ResolveTargetAsync(req, caller.OrgId, embedder, ct);
        var result = await embedder.TestAsync(provider!, model!, ct);
        return new EmbeddingsTestView(result.Ok, result.Dimensions, result.Key, result.LatencyMs, result.Error);
    }

    private static async Task<(string? Provider, string? Model)> ResolveTargetAsync(
        TestEmbeddingsRequest? req,
        Guid orgId,
        DynamicEmbedder embedder,
        CancellationToken ct)
    {
        var status = await embedder.ResolveStatusAsync(orgId, ct);
        var provider = !string.IsNullOrWhiteSpace(req?.Provider) ? req.Provider.Trim() : status.Provider;
        var model = !string.IsNullOrWhiteSpace(req?.Model) ? req.Model.Trim() : status.Model;
        return (provider, model);
    }
}
