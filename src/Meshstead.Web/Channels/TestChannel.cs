using Marten;
using Meshstead.Channels;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Channels;

public sealed record TestChannelResult(bool Sent, string? Error = null);

public static class TestChannelEndpoint
{
    public static async Task<(ProblemDetails, ChannelAccount?)> LoadAsync(
        string channelId,
        [NotBody] Person caller,
        IQuerySession session,
        ChannelDirectory channels,
        CancellationToken ct)
    {
        if (!channels.Has(channelId) && !ChannelBridgeRules.IsBridgeChannelId(channelId))
            return (Refusals.NotFound(), null);

        var account = await session.Query<ChannelAccount>()
            .Where(a => a.OrgId == caller.OrgId && a.PersonId == caller.Id && a.ChannelId == channelId)
            .FirstOrDefaultAsync(ct);
        if (account is null)
            return (Refusals.NotFound(), null);

        return (WolverineContinue.NoProblems, account);
    }

    [WolverinePost("/api/me/channels/{channelId}/test")]
    public static async Task<IResult> Post(
        string channelId,
        [NotBody] Person caller,
        [NotBody] ChannelAccount account,
        IDocumentSession session,
        ChannelDirectory channels,
        ChannelSecretStore secretStore,
        TimeProvider clock,
        CancellationToken ct)
    {
        var channel = channels.Find(channelId);
        var active = await secretStore.TryResolveBotForDeliveryAsync(
            caller.OrgId,
            channelId,
            account,
            account.ActiveAgentId,
            isPrivateRoom: true,
            ct);
        if (channel is null || active is not { } cfg)
            return TypedResults.Problem(Refusals.Conflict("This channel is not enabled for your organization."));

        var now = clock.GetUtcNow();
        var result = await channel.SendAsync(
            cfg.Secret,
            new ChannelOutboundMessage(Guid.NewGuid(), account.ExternalSpaceId, "Meshstead", "Test notification from Meshstead."),
            ct);

        if (result.Outcome == ChannelSendOutcome.Sent)
        {
            account.LastDeliveredAt = now;
            session.Store(account);
            return TypedResults.Ok(new TestChannelResult(true));
        }

        if (result.Outcome == ChannelSendOutcome.Unreachable)
        {
            account.DeliveryEnabled = false;
            session.Store(account);
        }

        return TypedResults.Ok(new TestChannelResult(false, result.Reason ?? "Could not send test message."));
    }
}
