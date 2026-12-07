namespace Meshstead.Messages;

/// <summary>Triggers background embedding of a knowledge document's chunks if its content hash still matches.</summary>
public sealed record EmbedKnowledgeDocument(Guid OrgId, Guid CollectionId, Guid DocumentId, string ContentHash);
