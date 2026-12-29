using Meshstead.Orgs;
using Meshstead.Providers.ChatGpt;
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
        // An agent that names it as a backup uses it too: deleting it would break that backup without a word.
        var users = await session.Query<AgentDefinition>().Where(a => a.Provider == name || a.Fallbacks.Any(f => f.Provider == name))
            .Select(a => a.DisplayName).ToListAsync(ct);
        if (users.Count > 0)
            return new ProblemDetails
            {
                Status = 409,
                Title = $"'{name}' is in use by {string.Join(", ", users.Order(StringComparer.Ordinal))}. Move them to another provider first.",
            };
        return WolverineContinue.NoProblems;
    }

    /// <summary>Deletes a stored provider and its key. A provider an agent uses (as its own or as a backup), or one set in configuration, stays.</summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineDelete("/api/admin/providers/{name}"), EmptyResponse]
    public static async Task Delete(string name, [Entity("name", Required = false)] StoredProvider? existing, [NotBody] Person caller,
        IDocumentSession session, ChatGptAccounts accounts, ChatGptAuth auth, ChatGptSignIns signIns, CancellationToken ct)
    {
        // Under the org lock, with a linked account's tokens in the same commit. The session it held is revoked only once that
        // commit is in, so a failed commit never leaves a removed-looking provider whose account still works, or the reverse.
        var revocation = await accounts.DeleteAsync(session, caller.OrgId, name, ct);
        session.Delete(existing!);
        signIns.DropFor(caller.OrgId, name);
        // Idiom deviation: commits Marten deletion before revoking the upstream ChatGPT account session so a failed commit never revokes an active provider.
        await session.SaveChangesAsync(ct);
        if (revocation is not null) await auth.RevokeAsync(revocation, CancellationToken.None);
    }
}
