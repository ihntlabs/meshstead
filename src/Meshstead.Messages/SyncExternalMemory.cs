using Wolverine.Attributes;

namespace Meshstead.Memories;

/// <summary>
/// Durable background message dispatched on <c>MemoryLearningSettings.Queue</c> to retain a saved or learned
/// memory into the organization's configured external memory provider.
/// </summary>
[MessageIdentity("meshstead.memory.sync-external.v1")]
public sealed record SyncExternalMemory(
    Guid OrgId,
    string ScopeKey,
    string Text,
    string? AgentId,
    Guid? ThreadId,
    DateTimeOffset At,
    Guid? PersonId = null,
    Guid? RoomId = null,
    bool? IsPrivateChat = null,
    bool SharedAgentMemory = false,
    bool ExcludePrivateWritesFromShared = false,
    IReadOnlyCollection<Guid>? AudienceGroupIds = null,
    string? DocumentId = null);
