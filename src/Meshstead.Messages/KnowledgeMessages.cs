using Wolverine.Attributes;

namespace Meshstead.Messages;

/// <summary>Triggers background embedding of a knowledge document's chunks if its content hash still matches.</summary>
[MessageIdentity("meshstead.knowledge.embed-document.v1")]
public sealed record EmbedKnowledgeDocument(Guid OrgId, Guid CollectionId, Guid DocumentId, string ContentHash);
