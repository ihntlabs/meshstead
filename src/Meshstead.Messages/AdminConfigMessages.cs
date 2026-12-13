using Wolverine.Attributes;

namespace Meshstead.Messages;

/// <summary>Published after an <c>AdminConfigRequest</c> is persisted in Marten so the target admin's private thread renders the inline card.</summary>
[MessageIdentity("meshstead.admin.config-request-created.v1")]
public sealed record AdminConfigRequestCreated(Guid RequestId, Guid ThreadId);

/// <summary>Published after an <c>AdminConfigRequest</c> transitions to Submitted or Cancelled so open thread clients update the card in place.</summary>
[MessageIdentity("meshstead.admin.config-request-updated.v1")]
public sealed record AdminConfigRequestUpdated(Guid RequestId, Guid ThreadId);
