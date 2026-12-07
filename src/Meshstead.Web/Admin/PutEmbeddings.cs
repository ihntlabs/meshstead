using Marten;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

public sealed record PutEmbeddings(
    bool Enabled,
    string? Provider,
    string? Model);

public static class PutEmbeddingsEndpoint
{
    public const string InvalidModel = "Model must be 1 to 128 characters and contain no spaces or control characters.";
    public const string MissingProvider = "Select an OpenAI-compatible model provider.";
    public const string MissingPgVector = "This PostgreSQL server does not have the pgvector extension installed.";

    public static Task<EmbeddingConfig?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<EmbeddingConfig>(caller.OrgId, ct);

    public static async Task<ProblemDetails> ValidateAsync(
        PutEmbeddings? cmd,
        [NotBody] Person caller,
        ProviderDirectory providers,
        IDocumentStore store,
        CancellationToken ct)
    {
        if (cmd is null)
            return Refusals.BadRequest("Embeddings settings payload is required.");

        if (!cmd.Enabled)
            return WolverineContinue.NoProblems;

        var providerName = cmd.Provider?.Trim();
        if (string.IsNullOrWhiteSpace(providerName))
            return Refusals.BadRequest(MissingProvider);

        var resolved = await providers.FindAsync(providerName, ct);
        if (resolved is null)
            return Refusals.BadRequest($"Provider '{providerName}' was not found.");
        if (!string.Equals(resolved.Kind, ProviderKinds.OpenAiCompatible, StringComparison.Ordinal))
            return Refusals.BadRequest($"Provider '{providerName}' must be an OpenAI-compatible provider.");
        if (resolved.KeyUnreadable)
            return Refusals.BadRequest(ProviderDirectory.UnreadableKey(resolved.Name));
        if (string.IsNullOrWhiteSpace(resolved.BaseUrl))
            return Refusals.BadRequest($"Provider '{providerName}' has no BaseUrl.");

        var model = cmd.Model?.Trim();
        if (string.IsNullOrWhiteSpace(model)
            || model.Length > EmbeddingConfig.MaxModelLength
            || model.Any(c => c <= ' ' || c >= '\u007f'))
        {
            return Refusals.BadRequest(InvalidModel);
        }

        try
        {
            await using var conn = store.Storage.Database.CreateConnection();
            await conn.OpenAsync(ct);
            await using var sql = conn.CreateCommand();
            sql.CommandText = "CREATE EXTENSION IF NOT EXISTS vector;";
            await sql.ExecuteNonQueryAsync(ct);
        }
        catch (PostgresException)
        {
            return Refusals.BadRequest(MissingPgVector);
        }

        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/embeddings"), EmptyResponse]
    public static IStorageAction<EmbeddingConfig> Put(
        PutEmbeddings cmd,
        [NotBody] EmbeddingConfig? existing,
        [NotBody] Person caller,
        DynamicEmbedder embedder,
        TimeProvider clock)
    {
        var config = existing ?? new EmbeddingConfig { OrgId = caller.OrgId };
        config.Disabled = !cmd.Enabled;
        config.Provider = cmd.Enabled ? cmd.Provider!.Trim() : null;
        config.Model = cmd.Enabled ? cmd.Model!.Trim() : null;
        config.UpdatedAt = clock.GetUtcNow();
        config.UpdatedBy = caller.Id;

        embedder.InvalidateCache();
        return Storage.Store(config);
    }
}
