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
        IDocumentStore store,
        ProviderDirectory directory,
        ISecretProtector protector,
        IOllamaAdminClient ollama,
        IHostResolver resolver,
        GuardFloor floor,
        TimeProvider clock,
        CancellationToken ct)
    {
        // Short-lived session for provider resolution and locked active-pull check.
        // Disposed before calling upstream DELETE /api/delete so no DB transaction or advisory lock
        // is held across the 30-second external HTTP request.
        OllamaProviderTarget? provider;
        Uri? ollamaBaseUri;
        string submittedModel;
        string canonicalModel;
        await using (var checkSession = store.LightweightSession())
        {
            ProblemDetails? problem;
            (problem, provider, ollamaBaseUri) = await OllamaProviderAccess.ResolveNetworkEligibleAsync(
                name,
                caller.OrgId,
                directory,
                checkSession,
                protector,
                resolver,
                floor,
                ct);
            if (problem is not null)
                return (problem, null);

            if (!OllamaModelName.TryParse(model, out submittedModel, out canonicalModel, out var modelError))
                return (Refusals.BadRequest(modelError!), null);

            await OllamaProviderAccess.LockOrgAsync(checkSession, caller.OrgId, ct);

            var staleCutoff = clock.GetUtcNow() - OllamaModelPull.StaleActiveCutoff;
            var targetName = provider!.Name;
            var active = await checkSession.Query<OllamaModelPull>()
                .Where(p => p.OrgId == caller.OrgId
                    && p.ProviderName.Equals(targetName, StringComparison.OrdinalIgnoreCase)
                    && (p.Status == OllamaModelPullStatus.Queued || p.Status == OllamaModelPullStatus.Running))
                .ToListAsync(ct);

            if (active.Any(p => p.UpdatedAt > staleCutoff && OllamaModelName.Equivalent(p.ModelName, canonicalModel)))
                return (Refusals.Conflict($"Cancel the active pull for '{canonicalModel}' before removing it."), null);
        }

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
