using Marten;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Secrets;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Admin.Ollama;

public sealed record CancelOllamaModelPullLoad(
    ProblemDetails? Problem,
    OllamaModelPull? Pull);

public static class CancelOllamaModelPullEndpoint
{
    public static async Task<CancelOllamaModelPullLoad> LoadAsync(
        string name,
        Guid pullId,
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
            return new CancelOllamaModelPullLoad(problem, null);

        var pull = await session.LoadAsync<OllamaModelPull>(pullId, ct);
        if (pull is null
            || pull.OrgId != caller.OrgId
            || !string.Equals(pull.ProviderName, provider!.Name, StringComparison.OrdinalIgnoreCase))
        {
            return new CancelOllamaModelPullLoad(Refusals.NotFound(), null);
        }

        if (pull.Status is OllamaModelPullStatus.Succeeded or OllamaModelPullStatus.Failed)
            return new CancelOllamaModelPullLoad(Refusals.Conflict("This model pull has already finished."), pull);

        return new CancelOllamaModelPullLoad(null, pull);
    }

    public static ProblemDetails Validate([NotBody] CancelOllamaModelPullLoad loaded) =>
        loaded.Problem ?? WolverineContinue.NoProblems;

    [Authorize(Policy = Policies.Admin)]
    [WolverineDelete("/api/admin/providers/{name}/ollama/pulls/{pullId:guid}"), EmptyResponse]
    public static async Task Delete(
        [NotBody] CancelOllamaModelPullLoad loaded,
        [NotBody] Person caller,
        IDocumentSession session,
        OllamaPullCancellationRegistry cancellations,
        TimeProvider clock,
        CancellationToken ct)
    {
        if (loaded.Pull!.Status == OllamaModelPullStatus.Cancelled)
            return;

        // Serialize against RunOllamaModelPullHandler progress ticks and concurrent cancel requests.
        await OllamaProviderAccess.LockPullAsync(session, loaded.Pull.Id, ct);
        var current = await session.LoadAsync<OllamaModelPull>(loaded.Pull.Id, ct);
        if (current is not { IsActive: true })
            return;

        var now = clock.GetUtcNow();
        current.Status = OllamaModelPullStatus.Cancelled;
        current.Phase = "Cancelled";
        current.Error = null;
        current.ActiveKey = OllamaModelPull.TerminalActiveKey(current.ProviderName, current.ModelName, current.Id);
        current.CompletedAt = now;
        current.UpdatedAt = now;

        session.Update(current);
        session.Insert(OrgAudit.Of(caller.OrgId, OrgAuditKind.OllamaModelPullCancelled, caller.Id, now));
        cancellations.RequestCancel(current.Id);
    }
}
