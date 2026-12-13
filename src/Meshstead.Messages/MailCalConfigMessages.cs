using Wolverine.Attributes;

namespace Meshstead.Messages;

/// <summary>Published after a <c>MailCalConfigRequest</c> is persisted in Marten so the target person's private 1:1 thread renders the inline card.</summary>
[MessageIdentity("meshstead.mailcal.config-request-created.v1")]
public sealed record MailCalConfigRequestCreated(Guid RequestId, Guid ThreadId);

/// <summary>Published after a <c>MailCalConfigRequest</c> transitions to Submitted or Cancelled so open thread clients update the card in place.</summary>
[MessageIdentity("meshstead.mailcal.config-request-updated.v1")]
public sealed record MailCalConfigRequestUpdated(Guid RequestId, Guid ThreadId);
