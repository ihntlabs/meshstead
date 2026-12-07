namespace Meshstead.Memories;

/// <summary>
/// Per-organization summary of the most recent nightly or manual memory reconciliation run.
/// </summary>
public sealed class MemoryReconciliationRun
{
    public const string StatusRunning = "Running";
    public const string StatusSucceeded = "Succeeded";
    public const string StatusFailed = "Failed";

    public const string TriggerScheduled = "Scheduled";
    public const string TriggerManual = "Manual";

    public Guid Id { get; set; }
    public DateTimeOffset LastRunAt { get; set; }
    public string Status { get; set; } = "";
    public string Trigger { get; set; } = "";
    public int NotesDeduplicated { get; set; }
    public int LearnedDeduplicated { get; set; }
    public int LearnedSuperseded { get; set; }
    public int ExternalBanksConsolidated { get; set; }
    public int AgentsProcessed { get; set; }
    public string? Error { get; set; }
}

/// <summary>A proposed or validated supersession of <paramref name="OlderId"/> by <paramref name="NewerId"/>.</summary>
public sealed record MemorySupersession(Guid OlderId, Guid NewerId);

/// <summary>
/// Pure planning and validation helpers for memory reconciliation: exact duplicate detection for notes and learned
/// memories, and cycle/timestamp/existence validation for LLM-proposed supersessions.
/// </summary>
public static class MemoryReconciliationPlanner
{
    /// <summary>
    /// Returns older duplicate <see cref="Memory"/> notes to delete, keeping the newest row per
    /// <c>(OrgId, Scope, AgentScope, NormalizedText)</c>.
    /// </summary>
    public static IReadOnlyList<Memory> FindDuplicateNotes(IReadOnlyList<Memory> notes)
    {
        if (notes.Count < 2) return [];

        var duplicates = new List<Memory>();
        var groups = notes.GroupBy(n => (
            n.OrgId,
            n.Scope,
            n.AllAgents,
            AgentScope: n.AllAgents || n.Scope.StartsWith("room:", StringComparison.Ordinal) ? "" : n.Agent,
            Text: MemoryStore.Line(n.Text).ToLowerInvariant()));

        foreach (var group in groups)
        {
            var ordered = group
                .OrderByDescending(m => m.At)
                .ThenByDescending(m => m.Id)
                .ToList();

            for (var i = 1; i < ordered.Count; i++)
                duplicates.Add(ordered[i]);
        }

        return duplicates;
    }

    /// <summary>
    /// Returns <see cref="MemorySupersession"/> pairs marking older exact-duplicate active
    /// <see cref="LearnedMemory"/> rows as replaced by the newest row per <c>(OrgId, Home, Agent, NormalizedText)</c>.
    /// </summary>
    public static IReadOnlyList<MemorySupersession> FindDuplicateLearned(IReadOnlyList<LearnedMemory> memories)
    {
        if (memories.Count < 2) return [];

        var supersessions = new List<MemorySupersession>();
        var groups = memories
            .Where(m => m.ReplacedBy is null)
            .GroupBy(m => (
                m.OrgId,
                m.Home,
                m.Agent,
                Text: MemoryStore.Line(m.Text).ToLowerInvariant()));

        foreach (var group in groups)
        {
            var ordered = group
                .OrderByDescending(m => m.At)
                .ThenByDescending(m => m.Id)
                .ToList();

            var survivor = ordered[0];
            for (var i = 1; i < ordered.Count; i++)
                supersessions.Add(new MemorySupersession(ordered[i].Id, survivor.Id));
        }

        return supersessions;
    }

    /// <summary>
    /// Filters LLM-proposed supersessions against <paramref name="cluster"/>, verifying both IDs exist and are active
    /// (<c>ReplacedBy == null</c>), <c>OlderId != NewerId</c>, <c>newer.At &gt;= older.At</c>, and no duplicate
    /// targets, already-superseded targets, or cycles are introduced.
    /// </summary>
    public static IReadOnlyList<MemorySupersession> ValidateSupersessions(
        IReadOnlyList<LearnedMemory> cluster,
        IReadOnlyList<MemorySupersession> proposed)
    {
        if (cluster.Count < 2 || proposed.Count == 0) return [];

        var byId = new Dictionary<Guid, LearnedMemory>(cluster.Count);
        foreach (var item in cluster)
            byId[item.Id] = item;

        var accepted = new List<MemorySupersession>();
        var edges = new Dictionary<Guid, Guid>();
        var targets = new HashSet<Guid>();

        foreach (var candidate in proposed)
        {
            if (candidate.OlderId == Guid.Empty || candidate.NewerId == Guid.Empty) continue;
            if (candidate.OlderId == candidate.NewerId) continue;

            if (!byId.TryGetValue(candidate.OlderId, out var older)) continue;
            if (!byId.TryGetValue(candidate.NewerId, out var newer)) continue;

            if (older.ReplacedBy is not null || newer.ReplacedBy is not null) continue;
            if (newer.At < older.At) continue;

            // Never supersede a row twice, never point to a row already superseded in this batch,
            // and never supersede a row that another supersession in this batch points to.
            if (edges.ContainsKey(candidate.OlderId)) continue;
            if (edges.ContainsKey(candidate.NewerId)) continue;
            if (targets.Contains(candidate.OlderId)) continue;

            if (CreatesCycle(edges, candidate.OlderId, candidate.NewerId)) continue;

            edges[candidate.OlderId] = candidate.NewerId;
            targets.Add(candidate.NewerId);
            accepted.Add(candidate);
        }

        return accepted;
    }

    private static bool CreatesCycle(IReadOnlyDictionary<Guid, Guid> edges, Guid olderId, Guid newerId)
    {
        var current = newerId;
        var visited = new HashSet<Guid> { olderId };
        while (edges.TryGetValue(current, out var next))
        {
            if (!visited.Add(next)) return true;
            current = next;
        }
        return false;
    }
}
