using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Agents;
using Meshstead.Providers;
using Meshstead.Web.Auth;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

public static class DeleteProviderEndpoint
{
    public static async Task<ProblemDetails> ValidateAsync(string name, ProviderDirectory directory,
        [Entity("name", Required = false)] StoredProvider? existing, IQuerySession session, CancellationToken ct)
    {
        if (ProviderRules.NotConfigured(name, directory) is { } configured) return configured;
        if (existing is null) return new ProblemDetails { Status = 404, Title = $"There is no provider named '{name}'." };
        var users = await session.Query<AgentDefinition>().Where(a => a.Provider == name).Select(a => a.DisplayName).ToListAsync(ct);
        if (users.Count > 0)
            return new ProblemDetails
            {
                Status = 409,
                Title = $"'{name}' is in use by {string.Join(", ", users.Order(StringComparer.Ordinal))}. Move them to another provider first.",
            };
        return WolverineContinue.NoProblems;
    }

    /// <summary>Deletes a stored provider and its key. A provider an agent uses, or one set in configuration, stays.</summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineDelete("/api/admin/providers/{name}"), EmptyResponse]
    public static void Delete([Entity("name", Required = false)] StoredProvider? existing, IDocumentSession session) =>
        session.Delete(existing!);
}
