using Marten;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Admin.Ollama;

public sealed record StartOllamaModelPullLoad(
    ProblemDetails? Problem,
    OllamaProviderTarget? Provider,
    string? CanonicalModel,
    IReadOnlyList<OllamaModelPull> StaleToReclaim)
{
    public static StartOllamaModelPullLoad Fail(ProblemDetails problem) =>
        new(problem, null, null, []);
}

public static class StartOllamaModelPullEndpoint
{
    public static async Task<StartOllamaModelPullLoad> LoadAsync(
        string name,
        StartOllamaModelPullRequest cmd,
        [NotBody] Person caller,
        IDocumentSession session,
        ProviderDirectory directory,
        ISecretProtector protector,
        IHostResolver resolver,
        GuardFloor floor,
        TimeProvider clock,
        CancellationToken ct)
    {
        var (problem, provider, _) = await OllamaProviderAccess.ResolveNetworkEligibleAsync(
            name,
            caller.OrgId,
            directory,
            session,
            protector,
            resolver,
            floor,
            ct);
        if (problem is not null)
            return StartOllamaModelPullLoad.Fail(problem);

        if (!OllamaModelName.TryParse(cmd?.Model, out _, out var canonicalModel, out var modelError))
            return StartOllamaModelPullLoad.Fail(Refusals.BadRequest(modelError!));

        // Serialize per-org duplicate checks, stale reclaim, and the 3-pull cap.
        // On Validate refusal, Wolverine disposes the session without committing and releases the lock.
        await OllamaProviderAccess.LockOrgAsync(session, caller.OrgId, ct);

        var active = await session.Query<OllamaModelPull>()
            .Where(p => p.OrgId == caller.OrgId
                && (p.Status == OllamaModelPullStatus.Queued || p.Status == OllamaModelPullStatus.Running))
            .ToListAsync(ct);

        var staleCutoff = clock.GetUtcNow() - OllamaModelPull.StaleActiveCutoff;
        var staleToReclaim = new List<OllamaModelPull>();
        var liveRows = new List<OllamaModelPull>();

        foreach (var row in active)
        {
            if (row.UpdatedAt <= staleCutoff)
                staleToReclaim.Add(row);
            else
                liveRows.Add(row);
        }

        var liveKey = OllamaModelPull.LiveActiveKey(provider!.Name, canonicalModel);
        if (liveRows.Any(p => string.Equals(p.ActiveKey, liveKey, StringComparison.Ordinal)))
        {
            return StartOllamaModelPullLoad.Fail(
                Refusals.Conflict($"'{canonicalModel}' is already being pulled on '{provider.Name}'."));
        }

        if (liveRows.Count >= OllamaModelPull.MaxActivePullsPerOrg)
        {
            return StartOllamaModelPullLoad.Fail(
                Refusals.Conflict($"At most {OllamaModelPull.MaxActivePullsPerOrg} models can be pulled at the same time. Wait for an active pull to finish or cancel one first."));
        }

        return new StartOllamaModelPullLoad(null, provider, canonicalModel, staleToReclaim);
    }

    public static ProblemDetails Validate([NotBody] StartOllamaModelPullLoad loaded) =>
        loaded.Problem ?? WolverineContinue.NoProblems;

    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/providers/{name}/ollama/pulls")]
    public static (OllamaModelPullAccepted, IEnumerable<IMartenOp>, OutgoingMessages) Post(
        StartOllamaModelPullRequest cmd,
        [NotBody] StartOllamaModelPullLoad loaded,
        [NotBody] Person caller,
        TimeProvider clock)
    {
        _ = cmd;
        var now = clock.GetUtcNow();
        var ops = new List<IMartenOp>(loaded.StaleToReclaim.Count + 2);

        // Update stale rows first so PostgreSQL frees the unique ActiveKey before inserting newPull.
        foreach (var stale in loaded.StaleToReclaim)
        {
            stale.Status = OllamaModelPullStatus.Failed;
            stale.Phase = "Failed";
            stale.Error = "The pull did not finish before its lease expired.";
            stale.ActiveKey = OllamaModelPull.TerminalActiveKey(stale.ProviderName, stale.ModelName, stale.Id);
            stale.CompletedAt = now;
            stale.UpdatedAt = now;
            ops.Add(MartenOps.Update(stale));
        }

        var newPull = new OllamaModelPull
        {
            Id = Guid.NewGuid(),
            OrgId = caller.OrgId,
            ProviderName = loaded.Provider!.Name,
            ModelName = loaded.CanonicalModel!,
            ActiveKey = OllamaModelPull.LiveActiveKey(loaded.Provider.Name, loaded.CanonicalModel!),
            Status = OllamaModelPullStatus.Queued,
            Phase = "Queued",
            RequestedBy = caller.Id,
            StartedAt = now,
            UpdatedAt = now,
        };

        ops.Add(MartenOps.Insert(newPull));
        ops.Add(MartenOps.Insert(OrgAudit.Of(caller.OrgId, OrgAuditKind.OllamaModelPullStarted, caller.Id, now)));

        var accepted = new OllamaModelPullAccepted(
            newPull.Id,
            newPull.ProviderName,
            newPull.ModelName,
            newPull.Status,
            newPull.Phase,
            newPull.StartedAt);

        return (accepted, ops, [new RunOllamaModelPull(newPull.Id)]);
    }
}
