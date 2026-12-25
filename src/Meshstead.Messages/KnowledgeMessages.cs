using Wolverine.Attributes;

namespace Meshstead.Messages;

/// <summary>Triggers background embedding of a knowledge document's chunks if its content hash still matches.</summary>
[MessageIdentity("meshstead.knowledge.embed-document.v1")]
public sealed record EmbedKnowledgeDocument(Guid OrgId, Guid CollectionId, Guid DocumentId, string ContentHash);

/// <summary>Recurring tick that dispatches <see cref="SyncKnowledgeCollection"/> for due Directory/Git collections.</summary>
[MessageIdentity("meshstead.knowledge.sync-tick.v1")]
public sealed record KnowledgeSyncTick(DateTimeOffset Occurrence);

/// <summary>Synchronizes a single Directory or Git knowledge collection, partitioned by <see cref="CollectionId"/>.</summary>
[MessageIdentity("meshstead.knowledge.sync-collection.v1")]
public sealed record SyncKnowledgeCollection(Guid CollectionId);

/// <summary>Deletes the local Git clone directory for a deleted knowledge collection.</summary>
[MessageIdentity("meshstead.knowledge.delete-clone.v1")]
public sealed record DeleteKnowledgeClone(Guid CollectionId);
