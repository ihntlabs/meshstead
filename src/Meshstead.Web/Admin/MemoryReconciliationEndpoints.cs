using Marten;
using Meshstead.Memories;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public sealed record MemoryReconciliationRunView(
    DateTimeOffset LastRunAt,
    string Status,
    string Trigger,
    int NotesDeduplicated,
    int LearnedDeduplicated,
    int LearnedSuperseded,
    int ExternalBanksConsolidated,
    int AgentsProcessed,
    string? Error);

public sealed record MemoryReconciliationStatusView(
    string ScheduleName,
    string Cron,
    MemoryReconciliationRunView? LastRun);

public sealed record MemoryReconciliationQueued(bool Queued, DateTimeOffset ScheduledAt)
    : AcceptResponse("/api/admin/memory/reconciliation");

public static class GetMemoryReconciliationEndpoint
{
    public const string CronSchedule = "15 3 * * *";

    public static Task<MemoryReconciliationRun?> LoadAsync(
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct) =>
        session.LoadAsync<MemoryReconciliationRun>(caller.OrgId, ct);

    [Authorize(Policy = Policies.Admin)]
    [NonTransactional]
    [WolverineGet("/api/admin/memory/reconciliation")]
    public static MemoryReconciliationStatusView Get([NotBody] MemoryReconciliationRun? run) =>
        new(
            ReconcileMemories.ScheduleName,
            CronSchedule,
            run is null
                ? null
                : new MemoryReconciliationRunView(
                    run.LastRunAt,
                    run.Status,
                    run.Trigger,
                    run.NotesDeduplicated,
                    run.LearnedDeduplicated,
                    run.LearnedSuperseded,
                    run.ExternalBanksConsolidated,
                    run.AgentsProcessed,
                    run.Error));
}

public static class RunMemoryReconciliationEndpoint
{
    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/memory/reconciliation/run")]
    public static (MemoryReconciliationQueued, OutgoingMessages) Run(
        [NotBody] Person caller,
        TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        return (
            new MemoryReconciliationQueued(true, now),
            [new ReconcileMemories(now, caller.OrgId, Manual: true)]);
    }
}
