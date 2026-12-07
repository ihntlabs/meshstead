using Wolverine.Attributes;

namespace Meshstead.Messages;

/// <summary>
/// Nightly (the <see cref="ScheduleName"/> recurring schedule) or admin-triggered memory reconciliation:
/// deduplicates exact duplicate notes and learned memories, runs LLM-assisted superseding of outdated or
/// contradictory learned memories per active agent, and triggers Hindsight bank consolidation when configured.
/// </summary>
[MessageIdentity("meshstead.memories.reconcile.v1")]
public sealed record ReconcileMemories(DateTimeOffset ScheduledAt, Guid? OrgId = null, bool Manual = false)
{
    /// <summary>The recurring schedule's name: an identity, so it must not change once messages are queued under it.</summary>
    public const string ScheduleName = "memory-reconcile";
}
