using Marten;
using Meshstead.Decisions;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

/// <summary>
/// One recent System-One decision classifier invocation for admin observability (zero prompt content).
/// <see cref="Fault"/> stays typed as <see cref="DecisionFault"/>? enum (never a string) to preserve admin answer hygiene.
/// </summary>
public sealed record DecisionLogRowView(
    Guid Id,
    DateTimeOffset At,
    string Purpose,
    string Provider,
    string Model,
    bool Succeeded,
    DecisionFault? Fault,
    string? Verdict,
    double? Confidence,
    long LatencyMs);

public static class AdminRecentDecisionsEndpoint
{
    public const int DefaultLimit = 50;

    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/decision-classifier/recent")]
    public static async Task<IReadOnlyList<DecisionLogRowView>> Get(
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var rows = await session.Query<DecisionLogRecord>()
            .Where(r => r.OrgId == caller.OrgId)
            .OrderByDescending(r => r.At)
            .ThenByDescending(r => r.Id)
            .Take(DefaultLimit)
            .ToListAsync(ct);

        return rows
            .Select(r => new DecisionLogRowView(
                r.Id,
                r.At,
                r.Purpose,
                r.Provider,
                r.Model,
                r.Succeeded,
                r.Fault,
                r.Verdict,
                r.Confidence,
                r.LatencyMs))
            .ToList();
    }
}
