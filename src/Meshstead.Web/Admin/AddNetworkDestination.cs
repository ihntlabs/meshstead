using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Orgs;
using Meshstead.Tools;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public sealed record NetworkHostInput(
    string Endpoint,
    string? Alias = null,
    string? SshUser = null,
    string? Notes = null,
    string? SshKey = null);

public sealed record AddNetworkDestinationsRequest(
    IReadOnlyList<string>? Endpoints = null,
    string? Host = null,
    int? Port = null,
    int? DefaultPort = null,
    string? Alias = null,
    string? SshUser = null,
    string? Notes = null,
    bool AllowSelfHost = false,
    IReadOnlyList<NetworkHostInput>? Hosts = null,
    string? SshKey = null);

public static class AddNetworkDestinationEndpoint
{
    public const int MaxPerRequest = 50;

    public sealed record Plan(
        IReadOnlyList<InternalDestination> ToInsert,
        IReadOnlyList<DestinationAudit> Audits);

    public static async Task<(ProblemDetails, Plan?)> LoadAsync(
        AddNetworkDestinationsRequest body,
        [NotBody] Person caller,
        InternalDestinations destinations,
        IHostResolver resolver,
        GuardFloor floor,
        TimeProvider clock,
        CancellationToken ct)
    {
        if (body.DefaultPort is < 1 or > 65535)
            return (Refusals.BadRequest("Default port must be between 1 and 65535."), null);
        if (body.Port is < 1 or > 65535)
            return (Refusals.BadRequest("Port must be between 1 and 65535."), null);

        var rawSpecs = new List<(string Endpoint, string? Alias, string? SshUser, string? Notes, string? SshKey)>();
        if (body.Hosts is { Count: > 0 } hosts)
        {
            if (hosts.Count > MaxPerRequest)
                return (Refusals.BadRequest($"Allow at most {MaxPerRequest} addresses at a time."), null);
            foreach (var h in hosts)
            {
                if (string.IsNullOrWhiteSpace(h.Endpoint)) continue;
                rawSpecs.Add((h.Endpoint, h.Alias ?? body.Alias, h.SshUser ?? body.SshUser, h.Notes ?? body.Notes, h.SshKey ?? body.SshKey));
            }
        }
        else if (body.Endpoints is { Count: > 0 } endpoints)
        {
            if (endpoints.Count > MaxPerRequest)
                return (Refusals.BadRequest($"Allow at most {MaxPerRequest} addresses at a time."), null);
            foreach (var ep in endpoints)
            {
                if (!string.IsNullOrWhiteSpace(ep))
                    rawSpecs.Add((ep, body.Alias, body.SshUser, body.Notes, body.SshKey));
            }
        }
        else if (!string.IsNullOrWhiteSpace(body.Host))
        {
            var h = body.Host.Trim();
            rawSpecs.Add((body.Port is { } p ? $"{h}:{p}" : h, body.Alias, body.SshUser, body.Notes, body.SshKey));
        }
        else
        {
            return (Refusals.BadRequest("Enter at least one host:port address (for example, 10.0.0.12:22)."), null);
        }

        if (!string.IsNullOrWhiteSpace(body.Alias) && rawSpecs.Count > 1 && body.Hosts is not { Count: > 0 })
            return (Refusals.BadRequest("Alias can only be set when adding a single address."), null);

        var parsed = new List<(string Host, int Port, string? Alias, string? SshUser, string? Notes, string? SshKey)>();
        var seen = new HashSet<(string Host, int Port)>();
        foreach (var spec in rawSpecs)
        {
            if (!NetworkEndpointHelper.TryParseEndpoint(spec.Endpoint, body.DefaultPort, out var host, out var port, out var parseError))
                return (Refusals.BadRequest(parseError!), null);
            if (seen.Add((host, port)))
                parsed.Add((host, port, spec.Alias, spec.SshUser, spec.Notes, spec.SshKey));
        }

        if (parsed.Count == 0)
            return (Refusals.BadRequest("Enter at least one host:port address (for example, 10.0.0.12:22)."), null);

        var org = new OrgId(caller.OrgId);
        var existing = (await destinations.ListAsync(org, ct))
            .Select(d => (d.Host, d.Port))
            .ToHashSet();

        var now = clock.GetUtcNow();
        var toInsert = new List<InternalDestination>();
        var audits = new List<DestinationAudit>();
        foreach (var (host, port, alias, sshUser, notes, sshKey) in parsed)
        {
            if (existing.Contains((host, port))) continue;
            var built = await NetworkEndpointHelper.ResolveAndBuildAsync(
                caller.OrgId, host, port, caller.Id, now, fromThread: null, resolver, floor, ct,
                allowSelfHost: body.AllowSelfHost, alias: alias, sshUser: sshUser, notes: notes, sshKey: sshKey);
            if (built.Error is not null || built.Destination is null)
                return (Refusals.BadRequest(built.Error ?? $"Could not allow {host}:{port}."), null);
            toInsert.Add(built.Destination);
            audits.Add(DestinationAudit.Of(caller.OrgId, DestinationAuditKind.Allowed, caller.Id,
                built.Destination.Host, built.Destination.Port, now));
        }

        return (WolverineContinue.NoProblems, new Plan(toInsert, audits));
    }

    /// <summary>
    /// Allows one or more LAN (IP-pinned) or external public non-HTTPS endpoints for the caller's org, skipping entries
    /// already listed and writing an <see cref="DestinationAuditKind.Allowed"/> row for each added address. Admin only.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/network")]
    public static async Task<IReadOnlyList<NetworkEntryView>> Post(
        AddNetworkDestinationsRequest body,
        [NotBody] Plan plan,
        [NotBody] Person caller,
        IDocumentStore store,
        InternalDestinations destinations,
        IQuerySession querySession,
        CancellationToken ct)
    {
        if (plan.ToInsert.Count > 0)
        {
            await using var session = store.LightweightSession();
            foreach (var dest in plan.ToInsert) session.Insert(dest);
            foreach (var audit in plan.Audits) session.Insert(audit);
            try
            {
                await session.SaveChangesAsync(ct);
            }
            catch (Exception e) when (StoreRaces.IsUniqueViolationOn(e, InternalDestinations.UniqueIndex))
            {
                // Another concurrent admin request inserted the same endpoint; fall through to return current list.
            }
        }

        var entries = await destinations.ListAsync(new OrgId(caller.OrgId), ct);
        var names = await AuthorNames.LoadAsync(querySession, caller.OrgId, ct);
        return [.. entries.Select(e => NetworkEntryView.From(e, names))];
    }
}
