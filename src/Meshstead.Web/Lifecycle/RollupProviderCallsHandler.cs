using JasperFx;
using Marten;
using Meshstead.Messages;
using Meshstead.Rooms;
using Microsoft.Extensions.Logging;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Web.Lifecycle;

/// <summary>
/// Daily rollup that aggregates <see cref="ProviderCallRecord"/> and <see cref="BackgroundProviderCallRecord"/>
/// rows older than 90 days into <see cref="ProviderCallDailyRollup"/> documents and deletes the rolled-up raw
/// rows in the same Marten transaction.
/// </summary>
public static class RollupProviderCallsHandler
{
    public static readonly TimeSpan RawRetention = TimeSpan.FromDays(90);
    public const int BatchSize = 2_000;

    public static void Configure(HandlerChain chain) =>
        chain.OnException<DocumentAlreadyExistsException>()
            .RetryWithCooldown(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15));

    private readonly record struct RollupKey(
        Guid OrgId,
        DateOnly Day,
        Guid? PersonId,
        string Agent,
        string Provider,
        string Model);

    private sealed class RollupDelta
    {
        public int Calls;
        public long InputTokens;
        public long OutputTokens;
        public long CachedInputTokens;
    }

    public static async Task<OutgoingMessages> Handle(
        RollupProviderCalls m,
        IDocumentSession session,
        TimeProvider clock,
        ILogger<RollupProviderCalls> log,
        CancellationToken ct)
    {
        var cutoffDay = DateOnly.FromDateTime((clock.GetUtcNow() - RawRetention).UtcDateTime);
        var cutoffUtc = new DateTimeOffset(cutoffDay.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        var batch = session.CreateBatchQuery();
        var turnCallsTask = batch.Query<ProviderCallRecord>()
            .Where(c => c.At < cutoffUtc)
            .OrderBy(c => c.At)
            .Take(BatchSize)
            .ToList();
        var bgCallsTask = batch.Query<BackgroundProviderCallRecord>()
            .Where(c => c.At < cutoffUtc)
            .OrderBy(c => c.At)
            .Take(BatchSize)
            .ToList();
        await batch.Execute(ct);

        var turnCalls = await turnCallsTask;
        var bgCalls = await bgCallsTask;
        if (turnCalls.Count == 0 && bgCalls.Count == 0)
            return [];

        var deltas = new Dictionary<RollupKey, RollupDelta>();

        void Accumulate(
            Guid orgId,
            DateTimeOffset at,
            Guid? personId,
            string? agent,
            string? provider,
            string? model,
            long? inputTokens,
            long? outputTokens,
            long? cachedInputTokens)
        {
            var normalizedPerson = personId is { } p && p != Guid.Empty ? p : (Guid?)null;
            var key = new RollupKey(
                orgId,
                DateOnly.FromDateTime(at.UtcDateTime),
                normalizedPerson,
                agent ?? "",
                provider ?? "",
                model ?? "");
            if (!deltas.TryGetValue(key, out var delta))
            {
                delta = new RollupDelta();
                deltas[key] = delta;
            }
            delta.Calls++;
            delta.InputTokens += inputTokens ?? 0;
            delta.OutputTokens += outputTokens ?? 0;
            delta.CachedInputTokens += cachedInputTokens ?? 0;
        }

        foreach (var r in turnCalls)
            Accumulate(r.OrgId, r.At, r.PersonId, r.Agent, r.Provider, r.Model, r.InputTokens, r.OutputTokens, r.CachedInputTokens);

        foreach (var b in bgCalls)
            Accumulate(b.OrgId, b.At, null, b.Agent, b.Provider, b.Model, b.InputTokens, b.OutputTokens, b.CachedInputTokens);

        var keyMap = new Dictionary<string, (RollupKey Key, RollupDelta Delta)>(deltas.Count, StringComparer.Ordinal);
        foreach (var (key, delta) in deltas)
        {
            var id = ProviderCallDailyRollup.KeyFor(key.OrgId, key.Day, key.PersonId, key.Agent, key.Provider, key.Model);
            keyMap[id] = (key, delta);
        }

        var existingList = await session.LoadManyAsync<ProviderCallDailyRollup>(ct, keyMap.Keys.ToArray());
        var existingById = existingList.ToDictionary(r => r.Id, StringComparer.Ordinal);

        foreach (var (id, (key, delta)) in keyMap)
        {
            if (existingById.TryGetValue(id, out var rollup))
            {
                rollup.Calls += delta.Calls;
                rollup.InputTokens += delta.InputTokens;
                rollup.OutputTokens += delta.OutputTokens;
                rollup.CachedInputTokens += delta.CachedInputTokens;
            }
            else
            {
                rollup = new ProviderCallDailyRollup
                {
                    Id = id,
                    OrgId = key.OrgId,
                    Day = key.Day,
                    DayStartUtc = new DateTimeOffset(key.Day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                    PersonId = key.PersonId,
                    Agent = key.Agent,
                    Provider = key.Provider,
                    Model = key.Model,
                    Calls = delta.Calls,
                    InputTokens = delta.InputTokens,
                    OutputTokens = delta.OutputTokens,
                    CachedInputTokens = delta.CachedInputTokens,
                };
            }
            session.Store(rollup);
        }

        foreach (var r in turnCalls)
            session.Delete<ProviderCallRecord>(r.Id);

        foreach (var b in bgCalls)
            session.Delete<BackgroundProviderCallRecord>(b.Id);

        var hasMore = turnCalls.Count == BatchSize || bgCalls.Count == BatchSize;
        log.LogInformation(
            "Rolled up {TurnCalls} turn calls and {BackgroundCalls} background calls before {CutoffDay} into {RollupBuckets} daily buckets (more={HasMore}).",
            turnCalls.Count, bgCalls.Count, cutoffDay, keyMap.Count, hasMore);

        return hasMore ? [new RollupProviderCalls(m.Occurrence)] : [];
    }
}
