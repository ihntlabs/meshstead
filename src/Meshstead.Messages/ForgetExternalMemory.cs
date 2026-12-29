using Wolverine.Attributes;

namespace Meshstead.Memories;

/// <summary>
/// Durable background message dispatched on <c>MemoryLearningSettings.Queue</c> to remove forgotten
/// or erased memories (or a dedicated room bank) from the organization's configured external memory provider.
/// </summary>
[MessageIdentity("meshstead.memory.forget-external.v1")]
public sealed record ForgetExternalMemory(
    Guid OrgId,
    string ScopeKey,
    IReadOnlyList<string> DocumentIds,
    string? AgentId = null,
    Guid? PersonId = null,
    Guid? RoomId = null,
    bool? IsPrivateChat = null,
    bool SharedAgentMemory = false,
    bool ExcludePrivateWritesFromShared = false,
    IReadOnlyCollection<Guid>? AudienceGroupIds = null,
    bool DeleteEntireBank = false);
