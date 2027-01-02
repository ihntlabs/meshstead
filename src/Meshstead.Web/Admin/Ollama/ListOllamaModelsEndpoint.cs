using Marten;
using Meshstead.Agents;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Admin.Ollama;

public sealed record ListOllamaModelsLoad(
    ProblemDetails? Problem,
    OllamaProviderTarget? Provider,
    Uri? OllamaBaseUri,
    IReadOnlyList<AgentDefinition> Agents,
    EmbeddingConfig? EmbeddingConfig,
    Organization? Org);

public static class ListOllamaModelsEndpoint
{
    public static async Task<ListOllamaModelsLoad> LoadAsync(
        string name,
        [NotBody] Person caller,
        IQuerySession session,
        ProviderDirectory directory,
        ISecretProtector protector,
        IHostResolver resolver,
        GuardFloor floor,
        CancellationToken ct)
    {
        var trimmed = name?.Trim() ?? "";
        var batch = session.CreateBatchQuery();
        var storedTask = !string.IsNullOrEmpty(trimmed) && !directory.IsConfigured(trimmed)
            ? batch.Load<StoredProvider>(trimmed)
            : null;
        var agentsTask = batch.Query<AgentDefinition>()
            .Where(a => a.OrgId == caller.OrgId && a.ArchivedAt == null)
            .ToList();
        var embeddingTask = batch.Load<EmbeddingConfig>(caller.OrgId);
        var orgTask = batch.Load<Organization>(caller.OrgId);

        await batch.Execute(ct);

        var preloadedStored = storedTask is null ? null : await storedTask;
        var agents = await agentsTask;
        var embeddingConfig = await embeddingTask;
        var org = await orgTask;

        var (problem, provider, ollamaBaseUri) = await OllamaProviderAccess.ResolveNetworkEligibleAsync(
            trimmed,
            caller.OrgId,
            directory,
            session,
            protector,
            resolver,
            floor,
            ct,
            preloadedStored);

        return new ListOllamaModelsLoad(problem, provider, ollamaBaseUri, agents, embeddingConfig, org);
    }

    public static ProblemDetails Validate([NotBody] ListOllamaModelsLoad loaded) =>
        loaded.Problem ?? WolverineContinue.NoProblems;

    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/providers/{name}/ollama/models")]
    public static async Task<OllamaCatalogView> Get(
        [NotBody] ListOllamaModelsLoad loaded,
        IOllamaAdminClient ollama,
        EmbeddingSettings fallbackEmbeddings,
        CancellationToken ct)
    {
        var providerName = loaded.Provider!.Name;
        var catalog = await ollama.ListModelsAsync(loaded.OllamaBaseUri!, loaded.Provider.ApiKey, ct);
        if (catalog.Models.Count == 0)
            return new OllamaCatalogView(providerName, catalog.Status, [], catalog.Error);

        var eligibleAgents = loaded.Agents.Where(a => !a.IsPersonalExternal).ToList();

        (string? Provider, string? Model) activeEmbedding = loaded.EmbeddingConfig is not null
            ? !loaded.EmbeddingConfig.Disabled
              && !string.IsNullOrWhiteSpace(loaded.EmbeddingConfig.Provider)
              && !string.IsNullOrWhiteSpace(loaded.EmbeddingConfig.Model)
                ? (loaded.EmbeddingConfig.Provider, loaded.EmbeddingConfig.Model)
                : (null, null)
            : fallbackEmbeddings.Configured
                ? (fallbackEmbeddings.Provider, fallbackEmbeddings.Model)
                : (null, null);

        (string? Provider, string? Model) activeSkillReview =
            loaded.Org is { SkillReviewOff: false, SkillReviewModel: { } sr }
            && !string.IsNullOrWhiteSpace(sr.Provider)
            && !string.IsNullOrWhiteSpace(sr.Model)
                ? (sr.Provider, sr.Model)
                : (null, null);

        var models = new List<InstalledOllamaModelView>(catalog.Models.Count);
        foreach (var installed in catalog.Models)
        {
            var referencedByAgents = eligibleAgents
                .Where(a => AgentReferencesModel(a, providerName, installed.Model))
                .Select(a => !string.IsNullOrWhiteSpace(a.DisplayName) ? a.DisplayName : a.Id)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();

            var capabilities = new List<string>(2);
            if (activeEmbedding.Provider is not null
                && MatchesChoice(activeEmbedding.Provider, activeEmbedding.Model, providerName, installed.Model))
            {
                capabilities.Add("Semantic embeddings");
            }

            if (activeSkillReview.Provider is not null
                && MatchesChoice(activeSkillReview.Provider, activeSkillReview.Model, providerName, installed.Model))
            {
                capabilities.Add("Skill review model");
            }

            models.Add(new InstalledOllamaModelView(
                installed.Model,
                installed.SizeBytes,
                installed.Digest,
                installed.ModifiedAt,
                installed.Family,
                installed.ParameterSize,
                installed.QuantizationLevel,
                referencedByAgents,
                capabilities));
        }

        return new OllamaCatalogView(providerName, catalog.Status, models, catalog.Error);
    }

    private static bool AgentReferencesModel(AgentDefinition agent, string providerName, string installedModel)
    {
        if (MatchesChoice(agent.Provider, agent.Model, providerName, installedModel))
            return true;

        if (agent.Fallbacks is { Count: > 0 } fallbacks
            && fallbacks.Any(f => MatchesChoice(f.Provider, f.Model, providerName, installedModel)))
        {
            return true;
        }

        return agent.EscalationModel is { } esc
            && MatchesChoice(esc.Provider, esc.Model, providerName, installedModel);
    }

    private static bool MatchesChoice(
        string? choiceProvider,
        string? choiceModel,
        string targetProvider,
        string installedModel) =>
        string.Equals(choiceProvider?.Trim(), targetProvider, StringComparison.OrdinalIgnoreCase)
        && OllamaModelName.Equivalent(choiceModel, installedModel);
}
