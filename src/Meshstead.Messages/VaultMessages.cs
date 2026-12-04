using Wolverine.Attributes;

namespace Meshstead.Messages;

/// <summary>Published after a <c>VaultRequest</c> is persisted in Marten so open thread clients render the inline card.</summary>
[MessageIdentity("meshstead.vault.request-created.v1")]
public sealed record VaultRequestCreated(Guid RequestId, Guid ThreadId);

/// <summary>Published after a <c>VaultRequest</c> transitions to Submitted or Cancelled so open thread clients update the card in place.</summary>
[MessageIdentity("meshstead.vault.request-updated.v1")]
public sealed record VaultRequestUpdated(Guid RequestId, Guid ThreadId);
