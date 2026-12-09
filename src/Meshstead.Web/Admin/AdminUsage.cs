using Marten;
using Microsoft.AspNetCore.Authorization;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

/// <summary>One UTC day of one agent's calls to one model, totalled. A count the provider did not report adds nothing.</summary>
public sealed record UsageRow(DateOnly Day, string Agent, string Provider, string Model, int Calls, long InputTokens, long OutputTokens, long CachedInputTokens);

public static class AdminUsageEndpoint
{
    /// <summary>The fewest and most days a request may ask for.</summary>
    public const int MinDays = 1, MaxDays = 366;

    private sealed record CallUsage(DateTimeOffset At, string Agent, string Provider, string Model, long? InputTokens, long? OutputTokens, long? CachedInputTokens);

    /// <summary>
    /// Token usage over the last <paramref name="days"/> days (1 to 366, today included; default 30), one row per
    /// UTC day, agent, provider and model, newest day first, then agent, then model.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/usage")]
    public static async Task<IReadOnlyList<UsageRow>> Get(IQuerySession session, [NotBody] Person caller, CancellationToken ct, int days = 30)
    {
        days = Math.Clamp(days, MinDays, MaxDays);
        var since = new DateTimeOffset(DateTimeOffset.UtcNow.Date, TimeSpan.Zero).AddDays(1 - days);
        var batch = session.CreateBatchQuery();
        var turnCallsTask = batch.Query<ProviderCallRecord>()
            .Where(c => c.OrgId == caller.OrgId && c.At >= since)
            .Select(c => new CallUsage(c.At, c.Agent, c.Provider, c.Model, c.InputTokens, c.OutputTokens, c.CachedInputTokens))
            .ToList();
        var bgCallsTask = batch.Query<BackgroundProviderCallRecord>()
            .Where(c => c.OrgId == caller.OrgId && c.At >= since)
            .Select(c => new CallUsage(c.At, c.Agent, c.Provider, c.Model, c.InputTokens, c.OutputTokens, c.CachedInputTokens))
            .ToList();
        await batch.Execute(ct);

        return (await turnCallsTask).Concat(await bgCallsTask)
            .GroupBy(c => (Day: DateOnly.FromDateTime(c.At.UtcDateTime), c.Agent, c.Provider, c.Model))
            .Select(g => new UsageRow(g.Key.Day, g.Key.Agent, g.Key.Provider, g.Key.Model, g.Count(),
                g.Sum(c => c.InputTokens ?? 0), g.Sum(c => c.OutputTokens ?? 0), g.Sum(c => c.CachedInputTokens ?? 0)))
            .OrderByDescending(r => r.Day).ThenBy(r => r.Agent, StringComparer.Ordinal).ThenBy(r => r.Model, StringComparer.Ordinal)
            .ThenBy(r => r.Provider, StringComparer.Ordinal)
            .ToList();
    }
}
