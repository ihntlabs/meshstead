using Marten;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin.Ollama;

public sealed record DeleteOllamaModelReady(Guid OrgId);

public static class DeleteOllamaModelEndpoint
{
    public static async Task<(ProblemDetails, DeleteOllamaModelReady?)> LoadAsync(
        string name,
        string? model,
        [NotBody] Person caller,
        IDocumentSession session,
        ProviderDirectory directory,
        ISecretProtector protector,
        IOllamaAdminClient ollama,
        IHostResolver resolver,
        GuardFloor floor,
        TimeProvider clock,
        CancellationToken ct)
    {
        var (problem, provider, ollamaBaseUri) = await OllamaProviderAccess.ResolveNetworkEligibleAsync(
            name,
            caller.OrgId,
            directory,
            session,
            protector,
            resolver,
            floor,
            ct);
        if (problem is not null)
            return (problem, null);

        if (!OllamaModelName.TryParse(model, out var submittedModel, out var canonicalModel, out var modelError))
            return (Refusals.BadRequest(modelError!), null);

        await OllamaProviderAccess.LockOrgAsync(session, caller.OrgId, ct);

        var staleCutoff = clock.GetUtcNow() - OllamaModelPull.StaleActiveCutoff;
        var active = await session.Query<OllamaModelPull>()
            .Where(p => p.OrgId == caller.OrgId
                && p.ProviderName == provider!.Name
                && (p.Status == OllamaModelPullStatus.Queued || p.Status == OllamaModelPullStatus.Running))
            .ToListAsync(ct);

        if (active.Any(p => p.UpdatedAt > staleCutoff && OllamaModelName.Equivalent(p.ModelName, canonicalModel)))
            return (Refusals.Conflict($"Cancel the active pull for '{canonicalModel}' before removing it."), null);

        // External call in LoadAsync so Delete remains a pure synchronous storage action.
        // Non-transactional boundary: upstream delete commits before local OrgAudit insert.
        var outcome = await ollama.DeleteModelAsync(ollamaBaseUri!, provider!.ApiKey, submittedModel, ct);
        return outcome.Outcome switch
        {
            OllamaDeleteOutcome.NotFound => (Refusals.NotFound(), null),
            OllamaDeleteOutcome.Failed => (
                new ProblemDetails
                {
                    Status = StatusCodes.Status502BadGateway,
                    Title = outcome.Error ?? "Ollama could not remove the model.",
                },
                null),
            _ => (WolverineContinue.NoProblems, new DeleteOllamaModelReady(caller.OrgId)),
        };
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverineDelete("/api/admin/providers/{name}/ollama/models"), EmptyResponse]
    public static IStorageAction<OrgAudit> Delete(
        [NotBody] DeleteOllamaModelReady ready,
        [NotBody] Person caller,
        TimeProvider clock) =>
        Storage.Insert(OrgAudit.Of(ready.OrgId, OrgAuditKind.OllamaModelRemoved, caller.Id, clock.GetUtcNow()));
}
