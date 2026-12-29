using Wolverine.Attributes;

namespace Meshstead.Messages;

/// <summary>Durably revokes an upstream OAuth grant whose tokens are sealed in <c>PendingOAuthRevocation</c>.</summary>
[MessageIdentity("meshstead.oauth.revoke-upstream.v1")]
public sealed record RevokeUpstreamOAuthGrant(Guid RevocationId);
