using Wolverine.Attributes;

namespace Meshstead.Messages;

/// <summary>
/// Something was remembered from a chat (a fact the learner kept, or a note <c>memory_save</c> saved), after its commit: the chat's
/// open pages re-read its "remembered" lines. Ids only; each page reads the lines through the chat's member gate.
/// </summary>
[MessageIdentity("meshstead.memory.added.v1")]
public sealed record MemoryAdded(Guid RoomId, Guid ThreadId);
