using Marten;
using Meshstead.Connections;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Meshstead.Plugins;
using Microsoft.Extensions.Logging;

namespace Meshstead.Tools.Git;

/// <summary>
/// How a command run resolves its speaker's Git transports (<see cref="IGitBrokerAccess"/>): scoped, over the one connection
/// store, so it reads the real records through the real secrets box. Resolver authority is exactly the speaker's own message
/// (<see cref="Initiators.BySpeaker"/>), or exactly one Job initiator in the speaker's private room with the speaker as its whole
/// audience (what <c>TurnContextBuilder</c> binds a job trigger's <c>ActsFor</c> to); every other shape - several initiators, an
/// agent's turn, a job-shaped turn in a shared room or before a wider audience - resolves nothing. The speaker's id comes from
/// the context only: never a person, connection id or account from model arguments.
/// <para>
/// A provider the speaker has not connected names no option, so a run with no connection keeps today's anonymous Git. A
/// connection whose secret no longer opens yields an unavailable option for that provider alone - its id, no lease - so the
/// broker fails closed for it without touching any other network access. A store that cannot be read yields an unavailable option
/// for every registered provider: an outage must never read as "no connection". Leases a failed resolution already made are
/// disposed before the answer leaves.
/// </para>
/// </summary>
public sealed class GitBrokerAccess(
    GitProviderCatalog catalog,
    ConnectionStore connections,
    ILogger<GitBrokerAccess> log,
    IDocumentStore? store = null,
    IPluginCatalog? plugins = null,
    ConnectionTokenRefresher? refresher = null) : IGitBrokerAccess
{
    public async Task<IReadOnlyList<GitTransportOption>> ResolveAsync(TurnContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (!MayLease(ctx)) return [];

        Organization? org = null;
        if (store is not null && plugins is not null)
        {
            try
            {
                await using var q = store.QuerySession();
                org = await q.LoadAsync<Organization>(ctx.Org.Value, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogWarning("Git broker: could not check org plugin state ({Error}).", e.GetType().Name);
            }
        }

        var guardrail = await ResolveGuardrailAsync(ctx, ct);
        var options = new List<GitTransportOption>(catalog.All.Count);
        try
        {
            foreach (var provider in catalog.All)
            {
                if (org is not null && plugins is not null && !org.IsPluginEnabled(plugins.PluginOfConnectionKind(provider.Id)))
                    continue;
                var connection = await connections.FindAsync(ctx.Org, ctx.Speaker, provider.Id, ct);
                // No descriptor at all: the speaker has not connected this provider, so anonymous Git stays available.
                if (connection is null) continue;
                var secret = await connections.SecretOfAsync(connection, ct);
                // Only the API hosts the connection recorded: one made before a host was the kind's signs nothing there.
                var signed = provider.ApiHosts.Where(h => connection.Origins.Contains($"https://{h}:443", StringComparer.Ordinal)).ToList();
                // A record whose secret no longer opens fails closed for this provider only: the id, no lease and no identity.
                GitConnectionLease? lease = null;
                if (secret is { } s)
                {
                    var ephemeral = refresher is not null && (connection.RefreshTokenBlobId is not null || connection.AccessTokenExpiresAt is not null || connection.ReconnectRequired)
                        ? refresher.CreateSource(connection, s)
                        : null;
                    lease = new GitConnectionLease(provider, connection.Id, connection.Account, s, ephemeral);
                }
                options.Add(Option(provider, connection.Id, lease, signed,
                    lease is not null ? connection.CommitName : null,
                    lease is not null ? connection.CommitEmail : null,
                    guardrail));
            }
            return options;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The type only: what the store said is never logged. Every provider answers unavailable, never "no connection".
            foreach (var option in options) option.Lease?.Dispose();
            log.LogWarning("Git broker: the connections could not be read ({Error}), so every Git provider is unavailable", e.GetType().Name);
            return [.. catalog.All.Select(provider => Option(provider, null, null, provider.ApiHosts, guardrail: guardrail))];
        }
    }

    private async Task<GitBrokerGuardrail> ResolveGuardrailAsync(TurnContext ctx, CancellationToken ct)
    {
        if (!Initiators.IsUnattended(ctx.InitiatedBy))
            return GitBrokerGuardrail.Unrestricted;

        // Fail closed on any unattended run unless the owning job explicitly opted in (and never for webhook-triggered jobs).
        if (store is not null && Initiators.JobOf(ctx.InitiatedBy) is { } jobId)
        {
            try
            {
                await using var q = store.QuerySession();
                var job = await JobStore.OwnedAsync(q, jobId, ctx.Speaker.Value, ctx.Org.Value, ct);
                if (job is { AllowCodeShip: true } && job.Arrival?.Source != JobArrivalSource.Webhook)
                    return GitBrokerGuardrail.Unrestricted;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogWarning("Git broker: could not check job guardrail ({Error}); failing closed to UnattendedGuard.", e.GetType().Name);
            }
        }

        return GitBrokerGuardrail.UnattendedGuard;
    }

    // The option and the descriptor its run carries, which name the same signed hosts. A commit identity is both members or neither.
    private static GitTransportOption Option(IGitConnectionKind provider, Guid? connection, GitConnectionLease? lease, IReadOnlyList<string> signed,
        string? commitName = null, string? commitEmail = null, GitBrokerGuardrail guardrail = GitBrokerGuardrail.Unrestricted)
    {
        var identified = commitName is not null && commitEmail is not null;
        return new GitTransportOption(
            new(provider.Id, provider.GitHost, signed.Count > 0 ? signed : null, identified ? commitName : null, identified ? commitEmail : null),
            provider, connection, lease, signed, guardrail);
    }

    // Exactly the speaker's own message, or one job initiator in the speaker's private room with the speaker as its whole
    // audience. A job's turn is built only in that shape (TurnContextBuilder binds its ActsFor to the speaker), so anything
    // else - several initiators, an agent root, a shared-room job shape, another person's job - gets no lease, and no job
    // lookup or model-supplied identity is consulted. The private-room test is JobTools.InPrivateChat: the tools module sees
    // no room type, and the jobs module is the one place that comparison lives.
    private static bool MayLease(TurnContext ctx)
    {
        if (Initiators.BySpeaker(ctx.InitiatedBy, ctx.Speaker)) return true;
        return ctx.InitiatedBy is [{ Kind: InitiatorKind.Job }]
            && JobTools.InPrivateChat(ctx);
    }
}
