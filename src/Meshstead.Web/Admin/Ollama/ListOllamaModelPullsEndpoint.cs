using Marten;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Secrets;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Admin.Ollama;

public sealed record ListOllamaModelPullsLoad(
    ProblemDetails? Problem,
    IReadOnlyList<OllamaModelPull> Pulls);

public static class ListOllamaModelPullsEndpoint
{
    public static async Task<ListOllamaModelPullsLoad> LoadAsync(
        string name,
        [NotBody] Person caller,
        IQuerySession session,
        ProviderDirectory directory,
        ISecretProtector protector,
        CancellationToken ct)
    {
        var (problem, provider) = await OllamaProviderAccess.ResolveIdentityAsync(
            name,
            caller.OrgId,
            directory,
            session,
            protector,
            ct);
        if (problem is not null)
            return new ListOllamaModelPullsLoad(problem, []);

        var targetName = provider!.Name;
        var pulls = await session.Query<OllamaModelPull>()
            .Where(p => p.OrgId == caller.OrgId && p.ProviderName.Equals(targetName, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p => p.UpdatedAt)
            .Take(50)
            .ToListAsync(ct);

        return new ListOllamaModelPullsLoad(null, pulls);
    }

    public static ProblemDetails Validate([NotBody] ListOllamaModelPullsLoad loaded) =>
        loaded.Problem ?? WolverineContinue.NoProblems;

    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/providers/{name}/ollama/pulls")]
    public static IReadOnlyList<OllamaModelPullView> Get([NotBody] ListOllamaModelPullsLoad loaded) =>
        loaded.Pulls
            .OrderBy(p => p.Status switch
            {
                OllamaModelPullStatus.Running => 0,
                OllamaModelPullStatus.Queued => 1,
                _ => 2,
            })
            .ThenByDescending(p => p.UpdatedAt)
            .Take(20)
            .Select(OllamaModelPullView.From)
            .ToList();
}
