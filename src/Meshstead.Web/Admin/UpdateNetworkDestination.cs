using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Orgs;
using Meshstead.Tools;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Wolverine;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

public sealed record UpdateNetworkDestinationRequest(
    string? Alias = null,
    string? SshUser = null,
    string? Notes = null,
    bool ReResolve = false,
    string? SshKey = null);

public static class UpdateNetworkDestinationEndpoint
{
    public sealed record Plan(
        string? Alias,
        string? SshUser,
        string? Notes,
        string? SshKey,
        List<string> Addresses);

    public static async Task<(ProblemDetails, Plan?)> LoadAsync(
        UpdateNetworkDestinationRequest body,
        [Entity("destinationId", Required = false)] InternalDestination? destination,
        [NotBody] Person caller,
        IHostResolver resolver,
        GuardFloor floor,
        TimeProvider clock,
        CancellationToken ct)
    {
        if (destination is null || destination.OrgId != caller.OrgId)
            return (Refusals.NotFound(), null);

        if (!NetworkEndpointHelper.TryNormalizeAlias(body.Alias, out var alias, out var aliasErr))
            return (Refusals.BadRequest(aliasErr!), null);
        if (!NetworkEndpointHelper.TryNormalizeSshUser(body.SshUser, out var sshUser, out var userErr))
            return (Refusals.BadRequest(userErr!), null);
        if (!NetworkEndpointHelper.TryNormalizeSshKey(body.SshKey, out var sshKey, out var keyErr))
            return (Refusals.BadRequest(keyErr!), null);
        if (!NetworkEndpointHelper.TryNormalizeNotes(body.Notes, out var notes, out var notesErr))
            return (Refusals.BadRequest(notesErr!), null);

        var addresses = destination.Addresses;
        if (body.ReResolve)
        {
            var built = await NetworkEndpointHelper.ResolveAndBuildAsync(
                caller.OrgId,
                destination.Host,
                destination.Port,
                caller.Id,
                clock.GetUtcNow(),
                destination.FromThread,
                resolver,
                floor,
                ct,
                allowSelfHost: destination.AllowSelfHost,
                alias: alias,
                sshUser: sshUser,
                notes: notes,
                sshKey: sshKey);
            if (built.Error is not null || built.Destination is null)
                return (Refusals.BadRequest(built.Error ?? $"Could not resolve {destination.Host}:{destination.Port}."), null);
            addresses = built.Destination.Addresses;
        }

        return (WolverineContinue.NoProblems, new Plan(alias, sshUser, notes, sshKey, addresses));
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/network/{destinationId}")]
    public static async Task<NetworkEntryView> Put(
        [Entity("destinationId", Required = false)] InternalDestination? destination,
        UpdateNetworkDestinationRequest body,
        [NotBody] Plan plan,
        [NotBody] Person caller,
        IDocumentStore store,
        IQuerySession querySession,
        CancellationToken ct)
    {
        var entry = destination!;
        entry.Alias = plan.Alias;
        entry.SshUser = plan.SshUser;
        entry.SshKey = plan.SshKey;
        entry.Notes = plan.Notes;
        entry.Addresses = plan.Addresses;

        await using var session = store.LightweightSession();
        session.Update(entry);
        await session.SaveChangesAsync(ct);

        var names = await AuthorNames.LoadAsync(querySession, caller.OrgId, ct);
        return NetworkEntryView.From(entry, names);
    }
}
