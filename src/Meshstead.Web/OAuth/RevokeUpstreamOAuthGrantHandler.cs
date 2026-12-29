using Meshstead.Connections;
using Meshstead.Messages;
using Wolverine.ErrorHandling;
using Wolverine.Marten;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Web.OAuth;

public sealed record RevokeUpstreamOAuthGrantLoaded(
    PendingOAuthRevocation? Pending,
    PendingOAuthRevocationPayload? Payload);

public static class RevokeUpstreamOAuthGrantHandler
{
    public static readonly TimeSpan[] Retries =
    [
        TimeSpan.FromSeconds(15),
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(30),
        TimeSpan.FromHours(2),
    ];

    public static void Configure(HandlerChain chain) =>
        chain.OnException<OAuthRevocationTransientException>().ScheduleRetry(Retries);

    public static async Task<RevokeUpstreamOAuthGrantLoaded> LoadAsync(
        RevokeUpstreamOAuthGrant m,
        OAuthRevocationStore store,
        CancellationToken ct)
    {
        var pending = await store.FindAsync(m.RevocationId, ct);
        if (pending is null)
            return new RevokeUpstreamOAuthGrantLoaded(null, null);

        var payload = await store.OpenPayloadAsync(pending, ct);
        return new RevokeUpstreamOAuthGrantLoaded(pending, payload);
    }

    public static async Task<IEnumerable<IMartenOp>> Handle(
        RevokeUpstreamOAuthGrant m,
        RevokeUpstreamOAuthGrantLoaded loaded,
        IOAuthTokenRevoker revoker,
        ILogger<RevokeUpstreamOAuthGrant> log,
        CancellationToken ct)
    {
        if (loaded.Pending is not { } pending)
            return [];

        if (loaded.Payload is not { } payload)
        {
            log.LogWarning(
                "Could not open sealed payload for OAuth revocation {RevocationId} ({ProviderKind}); dropping pending record.",
                pending.Id,
                pending.ProviderKind);
            return [OAuthRevocationStore.DeleteOp(pending)];
        }

        var outcome = await revoker.RevokeAsync(pending, payload, ct);
        if (outcome == OAuthRevocationOutcome.PermanentFailure)
        {
            log.LogWarning(
                "Upstream OAuth revocation {RevocationId} ({ProviderKind}, {Protocol}) failed permanently; dropping pending record.",
                pending.Id,
                pending.ProviderKind,
                pending.Protocol);
        }

        return [OAuthRevocationStore.DeleteOp(pending)];
    }
}
