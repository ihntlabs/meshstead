using Marten;
using Meshstead.Channels;
using Meshstead.Orgs;
using Meshstead.Secrets;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Wolverine.Http;

namespace Meshstead.Web.Channels.Bridges;

public static class TestChannelBridgeEndpoint
{
    public static async Task<(ProblemDetails, ChannelBridgeConfig?)> LoadAsync(
        string slug,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var normalized = ChannelBridgeRules.NormalizeSlug(slug);
        if (!ChannelBridgeRules.IsValidSlug(normalized))
            return (Refusals.NotFound(), null);

        var existing = await session.Query<ChannelBridgeConfig>()
            .FirstOrDefaultAsync(b => b.OrgId == caller.OrgId && b.Slug == normalized, ct);
        return existing is null
            ? (Refusals.NotFound(), null)
            : (WolverineContinue.NoProblems, existing);
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/channels/bridges/{slug}/test")]
    public static async Task<ChannelBridgeTestResult> PostAsync(
        string slug,
        [NotBody] ChannelBridgeConfig existing,
        ISecretProtector protector,
        IBridgeHttpSender sender,
        TimeProvider clock,
        ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        if (string.IsNullOrEmpty(existing.ProtectedSigningSecret)
            || !protector.TryUnprotect(existing.ProtectedSigningSecret, out var secret)
            || string.IsNullOrEmpty(secret))
        {
            return new ChannelBridgeTestResult(false, null, 0, "Signing secret is not configured or could not be decrypted.");
        }

        var adapter = new HttpBridgeChannelAdapter(
            existing,
            sender,
            clock,
            loggerFactory.CreateLogger<HttpBridgeChannelAdapter>());

        var ping = await adapter.PingAsync(secret, ct);
        return new ChannelBridgeTestResult(ping.Ok, ping.StatusCode, ping.LatencyMs, ping.Error);
    }
}
