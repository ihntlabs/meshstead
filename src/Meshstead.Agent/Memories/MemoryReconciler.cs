using System.Globalization;
using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Turns;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Meshstead.Memories;

/// <summary>
/// Performs nightly or manual memory reconciliation for one or all organizations:
/// deterministic exact-duplicate cleanup, LLM-assisted supersession of outdated learned memories,
/// and external Hindsight bank consolidation.
/// </summary>
public sealed class MemoryReconciler(
    IDocumentStore store,
    IAgentChatClientFactory providers,
    TurnSettings settings,
    IEnumerable<IKnownSecrets> secrets,
    IExternalMemoryProvider externalMemory,
    TimeProvider clock,
    ProviderSkips skips,
    ILogger<MemoryReconciler> logger,
    ISpendCapEnforcer? spendCaps = null)
{
    public const int MaxClusterSize = 60;
    public const int MaxClustersPerAgent = 10;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task ReconcileAsync(DateTimeOffset scheduledAt, Guid? orgId, bool manual, CancellationToken ct)
    {
        IReadOnlyList<Guid> orgIds;
        if (orgId is { } singleOrg)
        {
            orgIds = [singleOrg];
        }
        else
        {
            await using var q = store.QuerySession();
            orgIds = await q.Query<Organization>().Select(o => o.Id).ToListAsync(ct);
        }

        foreach (var id in orgIds)
        {
            ct.ThrowIfCancellationRequested();
            await ReconcileOrgAsync(id, scheduledAt, manual, ct);
        }
    }

    private async Task ReconcileOrgAsync(Guid orgId, DateTimeOffset scheduledAt, bool manual, CancellationToken ct)
    {
        var trigger = manual ? MemoryReconciliationRun.TriggerManual : MemoryReconciliationRun.TriggerScheduled;
        var run = new MemoryReconciliationRun
        {
            Id = orgId,
            LastRunAt = clock.GetUtcNow(),
            Status = MemoryReconciliationRun.StatusRunning,
            Trigger = trigger,
        };

        await using (var session = store.LightweightSession())
        {
            session.Store(run);
            await session.SaveChangesAsync(ct);
        }

        try
        {
            int notesDeduplicated;
            int learnedDeduplicated;
            int learnedSuperseded = 0;
            int externalBanksConsolidated = 0;
            int agentsProcessed = 0;

            // 1. Read all inputs in a read-only IQuerySession (no open write session across LLM / Hindsight HTTP I/O).
            IReadOnlyList<Memory> notes;
            IReadOnlyList<LearnedMemory> activeLearned;
            IReadOnlyList<AgentDefinition> activeAgents;
            ExternalMemoryConfig? extConfig;
            IReadOnlyList<string> bankKeys = [];
            await using (var query = store.QuerySession())
            {
                notes = await MemoryStore.AllForOrgAsync(query, orgId, ct);
                activeLearned = await LearnedStore.AllActiveForOrgAsync(query, orgId, ct);
                activeAgents = await query.Query<AgentDefinition>()
                    .Where(a => a.OrgId == orgId && a.ArchivedAt == null && !a.MemoryLearningOff)
                    .OrderBy(a => a.Id)
                    .ToListAsync(ct);
                extConfig = await query.LoadAsync<ExternalMemoryConfig>(orgId, ct);
                if (extConfig is { ProviderKind: ExternalMemoryProviderKind.Hindsight } && !string.IsNullOrWhiteSpace(extConfig.BaseUrl))
                    bankKeys = await CollectActiveBankKeysAsync(query, orgId, extConfig, ct);
            }

            var dupNotes = MemoryReconciliationPlanner.FindDuplicateNotes(notes);
            var dupLearned = MemoryReconciliationPlanner.FindDuplicateLearned(activeLearned);
            var justSupersededIds = dupLearned.Select(d => d.OlderId).ToHashSet();
            var remainingActive = activeLearned.Where(m => !justSupersededIds.Contains(m.Id)).ToList();

            // 2. LLM-assisted superseding per active agent (!MemoryLearningOff) with no open write session.
            var byAgentAndHome = remainingActive
                .GroupBy(m => (m.Agent, m.Home))
                .Where(g => g.Count() >= 2)
                .ToList();

            var validatedSupersessions = new List<MemorySupersession>();
            foreach (var agentDef in activeAgents)
            {
                ct.ThrowIfCancellationRequested();
                agentsProcessed++;

                var clusters = byAgentAndHome
                    .Where(g => g.Key.Agent == agentDef.Id)
                    .OrderByDescending(g => g.Count())
                    .Take(MaxClustersPerAgent)
                    .ToList();

                if (clusters.Count == 0) continue;

                var picked = ProviderChain.Pick(agentDef, 0, skips).Entry;
                if (spendCaps is not null)
                {
                    var chain = agentDef.Chain.Select(c => (c.Provider, c.Model)).ToList();
                    var (allowedEntry, capVerdict) = await spendCaps.FindFirstAllowedChainEntryAsync(
                        orgId, null, chain, startIndex: picked, isSkipped: (p, m) => skips.Skipped(p, m) is not null, ct: ct);
                    if (allowedEntry is null && capVerdict.Blocked)
                    {
                        logger.LogInformation("Memory reconciliation skipped LLM pass for org {OrgId} agent {Agent}: org spend cap active ({Scope}).",
                            orgId, agentDef.Id, capVerdict.Scope);
                        continue;
                    }
                    if (allowedEntry is { } allowedIdx)
                        picked = allowedIdx;
                }
                var agent = agentDef.On(picked);
                IChatClient client;
                try
                {
                    client = SecretScrubbingChatClient.Wrap(await providers.CreateAsync(agent, ct), secrets, logger);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (ex is ProviderException)
                        skips.Fail(agent.Provider, agent.Model, FallbackReason.Unusable);
                    logger.LogWarning("Memory reconciliation skipped LLM pass for org {OrgId} agent {Agent}: {Error}",
                        orgId, agentDef.Id, ex.GetType().Name);
                    continue;
                }

                foreach (var cluster in clusters)
                {
                    var items = cluster
                        .OrderByDescending(m => m.At)
                        .ThenByDescending(m => m.Id)
                        .Take(MaxClusterSize)
                        .ToList();

                    var proposed = await ProposeSupersessionsAsync(client, agent, orgId, items, ct);
                    if (proposed.Count == 0) continue;

                    var validated = MemoryReconciliationPlanner.ValidateSupersessions(items, proposed);
                    if (validated.Count > 0)
                        validatedSupersessions.AddRange(validated);
                }
            }

            // 3. External Hindsight consolidation for active org banks with no open write session.
            foreach (var bankKey in bankKeys)
            {
                ct.ThrowIfCancellationRequested();
                if (await externalMemory.ConsolidateAsync(orgId, bankKey, ct))
                    externalBanksConsolidated++;
            }

            // 4. Open a short LightweightSession solely to commit database updates and the run summary.
            await using var session = store.LightweightSession();
            notesDeduplicated = await MemoryStore.DeleteDuplicatesAsync(session, dupNotes, ct);
            learnedDeduplicated = await LearnedStore.MarkReplacedAsync(session, dupLearned, ct);
            learnedSuperseded = await LearnedStore.MarkReplacedAsync(session, validatedSupersessions, ct);

            run.LastRunAt = clock.GetUtcNow();
            run.Status = MemoryReconciliationRun.StatusSucceeded;
            run.NotesDeduplicated = notesDeduplicated;
            run.LearnedDeduplicated = learnedDeduplicated;
            run.LearnedSuperseded = learnedSuperseded;
            run.ExternalBanksConsolidated = externalBanksConsolidated;
            run.AgentsProcessed = agentsProcessed;
            run.Error = null;
            session.Store(run);
            await session.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Memory reconciliation failed for org {OrgId} (scheduledAt={ScheduledAt})", orgId, scheduledAt);
            run.LastRunAt = clock.GetUtcNow();
            run.Status = MemoryReconciliationRun.StatusFailed;
            run.Error = ex.Message.Length > 500 ? ex.Message[..500] : ex.Message;

            await using var errSession = store.LightweightSession();
            errSession.Store(run);
            await errSession.SaveChangesAsync(CancellationToken.None);
        }
    }

    private async Task<IReadOnlyList<MemorySupersession>> ProposeSupersessionsAsync(
        IChatClient client,
        AgentDefinition agent,
        Guid orgId,
        IReadOnlyList<LearnedMemory> cluster,
        CancellationToken ct)
    {
        var sb = new StringBuilder();
        foreach (var item in cluster)
        {
            var date = item.At.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var text = PromptBuilder.Neutralised(PromptBuilder.OneLine(item.Text));
            sb.Append(item.Id).Append(" | [").Append(date).Append("] | ").AppendLine(text);
        }

        List<ChatMessage> prompt =
        [
            new(ChatRole.System,
                """
                You reconcile an agent's learned memories from a single conversation scope.
                Given dated memory entries formatted as `id | [yyyy-MM-dd] | text`, identify pairs where a newer memory
                clearly supersedes, updates, or contradicts an older memory on the same fact.
                Only propose supersessions when the newer entry is dated on or after the older entry and makes the older entry obsolete.
                Respond ONLY with JSON of the form:
                { "supersede": [{ "olderId": "<uuid>", "newerId": "<uuid>" }] }
                Return { "supersede": [] } if nothing should be superseded.
                """),
            new(ChatRole.User, sb.ToString()),
        ];

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(settings.Timeout);

        try
        {
            var options = new ChatOptions { ResponseFormat = ChatResponseFormat.Json };
            var response = await client.GetResponseAsync(prompt, options, timeout.Token);
            await TryRecordUsageAsync(orgId, agent, response.Usage, clock.GetUtcNow());
            return ParseSupersessions(response.Text);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (ProviderFallback.ReasonFor(ex, timeout.IsCancellationRequested && !ct.IsCancellationRequested) is { } why)
                skips.Fail(agent.Provider, agent.Model, why);
            logger.LogWarning("Memory reconciliation LLM call failed for org {OrgId} agent {Agent}: {Error}",
                orgId, agent.Id, ex.GetType().Name);
            return [];
        }
    }

    private async Task TryRecordUsageAsync(Guid orgId, AgentDefinition agent, UsageDetails? usage, DateTimeOffset at)
    {
        try
        {
            await using var session = store.LightweightSession();
            session.Store(new BackgroundProviderCallRecord
            {
                Id = Guid.NewGuid(),
                OrgId = orgId,
                ThreadId = Guid.Empty,
                PersonId = null,
                Agent = agent.Id,
                Purpose = "memory reconciliation",
                Provider = agent.Provider,
                Model = agent.Model,
                InputTokens = usage?.InputTokenCount,
                OutputTokens = usage?.OutputTokenCount,
                CachedInputTokens = usage?.CachedInputTokenCount,
                At = at,
            });
            await session.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogDebug("Could not record memory reconciliation usage for org {OrgId}: {Error}", orgId, ex.GetType().Name);
        }
    }

    internal static IReadOnlyList<MemorySupersession> ParseSupersessions(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return [];
        var trimmed = rawText.Trim();
        if (trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNewline = trimmed.IndexOf('\n');
            if (firstNewline >= 0)
                trimmed = trimmed[(firstNewline + 1)..];
            if (trimmed.EndsWith("```", StringComparison.Ordinal))
                trimmed = trimmed[..^3];
            trimmed = trimmed.Trim();
        }

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            if (!doc.RootElement.TryGetProperty("supersede", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return [];

            var result = new List<MemorySupersession>();
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (!item.TryGetProperty("olderId", out var olderProp) || !Guid.TryParse(olderProp.GetString(), out var olderId))
                    continue;
                if (!item.TryGetProperty("newerId", out var newerProp) || !Guid.TryParse(newerProp.GetString(), out var newerId))
                    continue;
                result.Add(new MemorySupersession(olderId, newerId));
            }
            return result;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static async Task<IReadOnlyList<string>> CollectActiveBankKeysAsync(
        IQuerySession session,
        Guid orgId,
        ExternalMemoryConfig config,
        CancellationToken ct)
    {
        var people = await session.Query<Person>()
            .Where(p => p.OrgId == orgId && p.DisabledAt == null)
            .ToListAsync(ct);
        var rooms = await session.Query<Room>()
            .Where(r => r.OrgId == orgId && r.Kind == RoomKind.Shared && r.DeletingAt == null && r.ArchivedAt == null)
            .ToListAsync(ct);
        var agents = config.IsolatePrivateByAgent
            ? await session.Query<AgentDefinition>()
                .Where(a => a.OrgId == orgId && a.ArchivedAt == null)
                .ToListAsync(ct)
            : [];

        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var person in people)
        {
            if (config.IsolatePrivateByAgent)
            {
                foreach (var agent in agents)
                    keys.Add(ExternalMemoryScopeKey.ForPrivateAgent(orgId, person.Id, agent.Id, config.BankPrefix));
            }
            else
            {
                keys.Add(ExternalMemoryScopeKey.ForPrivate(orgId, person.Id, config.BankPrefix));
            }
        }

        foreach (var room in rooms)
            keys.Add(ExternalMemoryScopeKey.ForRoom(orgId, room.Id, config.BankPrefix));

        foreach (var mapping in config.BankMappings)
        {
            if (!mapping.ReadOnly && !string.IsNullOrWhiteSpace(mapping.BankId))
                keys.Add(mapping.BankId.Trim());
        }

        return [.. keys.Order(StringComparer.Ordinal)];
    }
}
