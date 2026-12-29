using Meshstead.Memories;

namespace Meshstead.Agent.Memories;

/// <summary>
/// Handles durable <see cref="SyncExternalMemory"/> messages on <see cref="MemoryLearningSettings.Queue"/>,
/// retaining saved or learned memories into the org's configured external memory provider.
/// </summary>
public static class SyncExternalMemoryHandler
{
    public static Task HandleAsync(
        SyncExternalMemory message,
        IExternalMemoryProvider externalMemory,
        CancellationToken ct) =>
        externalMemory.RetainAsync(
            new ExternalMemoryRetainRequest(
                message.OrgId,
                message.ScopeKey,
                message.Text,
                message.AgentId,
                message.ThreadId,
                message.At,
                message.PersonId,
                message.RoomId,
                message.IsPrivateChat,
                message.SharedAgentMemory,
                message.ExcludePrivateWritesFromShared,
                message.AudienceGroupIds?.ToHashSet(),
                message.DocumentId),
            ct);
}
