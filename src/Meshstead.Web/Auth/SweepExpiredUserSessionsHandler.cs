using Meshstead.Auth;
using Meshstead.Connections;
using Meshstead.Messages;
using Wolverine.Marten;

namespace Meshstead.Web.Auth;

/// <summary>
/// Daily expiry sweep for <see cref="UserSession"/>, <see cref="OidcFlowState"/>, and <see cref="OAuthConnectFlowState"/>
/// documents whose <c>ExpiresAt</c> has passed. Idempotent: deleting what is not there is no change.
/// </summary>
public static class SweepExpiredUserSessionsHandler
{
    public static IEnumerable<IMartenOp> Handle(SweepExpiredUserSessions m) =>
    [
        MartenOps.DeleteWhere<UserSession>(s => s.ExpiresAt <= m.Occurrence),
        MartenOps.DeleteWhere<OidcFlowState>(f => f.ExpiresAt <= m.Occurrence),
        MartenOps.DeleteWhere<OAuthConnectFlowState>(f => f.ExpiresAt <= m.Occurrence),
        MartenOps.DeleteWhere<UserTotp>(t => !t.Enabled && (t.PendingExpiresAt == null || t.PendingExpiresAt <= m.Occurrence)),
    ];
}
