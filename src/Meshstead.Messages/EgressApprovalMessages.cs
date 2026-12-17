using Wolverine.Attributes;

namespace Meshstead.Messages;

[MessageIdentity("meshstead.egress.approval-request-created.v1")]
public sealed record EgressApprovalRequestCreated(Guid RequestId, Guid ThreadId);

[MessageIdentity("meshstead.egress.approval-request-updated.v1")]
public sealed record EgressApprovalRequestUpdated(Guid RequestId, Guid ThreadId);
