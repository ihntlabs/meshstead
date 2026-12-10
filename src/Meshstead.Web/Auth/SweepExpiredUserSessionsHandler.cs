using Meshstead.Auth;
using Meshstead.Messages;
using Wolverine.Marten;

namespace Meshstead.Web.Auth;

/// <summary>
/// Daily expiry sweep for <see cref="UserSession"/> documents whose sliding <see cref="UserSession.ExpiresAt"/> has passed.
/// Idempotent: deleting what is not there is no change.
/// </summary>
public static class SweepExpiredUserSessionsHandler
{
    public static IMartenOp Handle(SweepExpiredUserSessions m) =>
        MartenOps.DeleteWhere<UserSession>(s => s.ExpiresAt <= m.Occurrence);
}
