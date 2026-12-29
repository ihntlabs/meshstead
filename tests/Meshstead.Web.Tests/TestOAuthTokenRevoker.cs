using System.Collections.Concurrent;
using Meshstead.Connections;
using Meshstead.Web.OAuth;

namespace Meshstead.Web.Tests;

public sealed record RecordedOAuthRevocation(
    PendingOAuthRevocation Revocation,
    PendingOAuthRevocationPayload Payload);

/// <summary>
/// In-memory <see cref="IOAuthTokenRevoker"/> registered on <see cref="MeshsteadFixture"/> so no test
/// ever sends real upstream OAuth revocation traffic over the network, while revocation tests can inspect
/// recorded payloads and script transient/permanent failures.
/// </summary>
public sealed class TestOAuthTokenRevoker : IOAuthTokenRevoker
{
    private readonly ConcurrentQueue<RecordedOAuthRevocation> _calls = new();

    public Func<PendingOAuthRevocation, PendingOAuthRevocationPayload, OAuthRevocationOutcome>? Responder { get; set; }

    public IReadOnlyList<RecordedOAuthRevocation> Calls => [.. _calls];

    public Task<OAuthRevocationOutcome> RevokeAsync(
        PendingOAuthRevocation revocation,
        PendingOAuthRevocationPayload payload,
        CancellationToken ct)
    {
        _calls.Enqueue(new RecordedOAuthRevocation(revocation, payload));
        var responder = Responder;
        var outcome = responder is not null
            ? responder(revocation, payload)
            : OAuthRevocationOutcome.Revoked;
        return Task.FromResult(outcome);
    }

    public void Reset()
    {
        while (_calls.TryDequeue(out _)) { }
        Responder = null;
    }
}
