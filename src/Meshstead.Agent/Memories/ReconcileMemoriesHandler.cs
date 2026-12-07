using Meshstead.Memories;
using Meshstead.Messages;

namespace Meshstead.Agent.Memories;

/// <summary>
/// Handles scheduled and manual <see cref="ReconcileMemories"/> messages on <see cref="MemoryLearningSettings.Queue"/>.
/// </summary>
public static class ReconcileMemoriesHandler
{
    public static Task HandleAsync(
        ReconcileMemories message,
        MemoryReconciler reconciler,
        CancellationToken ct) =>
        reconciler.ReconcileAsync(message.ScheduledAt, message.OrgId, message.Manual, ct);
}
