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

public sealed record AddNetworkDestinationsRequest(
    IReadOnlyList<string>? Endpoints = null,
    string? Host = null,
    int? Port = null,
    int? DefaultPort = null);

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

        var rawItems = new List<string>();
        if (body.Endpoints is { Count: > 0 } endpoints)
        {
            if (endpoints.Count > MaxPerRequest)
                return (Refusals.BadRequest($"Allow at most {MaxPerRequest} addresses at a time."), null);
            rawItems.AddRange(endpoints);
        }
        else if (!string.IsNullOrWhiteSpace(body.Host))
        {
            var h = body.Host.Trim();
            rawItems.Add(body.Port is { } p ? $"{h}:{p}" : h);
        }
        else
        {
            return (Refusals.BadRequest("Enter at least one host:port address (for example, 10.0.0.12:22)."), null);
        }

        var parsed = new List<(string Host, int Port)>();
        var seen = new HashSet<(string Host, int Port)>();
        foreach (var raw in rawItems)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            if (!NetworkEndpointHelper.TryParseEndpoint(raw, body.DefaultPort, out var host, out var port, out var parseError))
                return (Refusals.BadRequest(parseError!), null);
            if (seen.Add((host, port)))
                parsed.Add((host, port));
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
        foreach (var (host, port) in parsed)
        {
            if (existing.Contains((host, port))) continue;
            var built = await NetworkEndpointHelper.ResolveAndBuildAsync(
                caller.OrgId, host, port, caller.Id, now, fromThread: null, resolver, floor, ct);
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
        return [.. entries.Select(e => new NetworkEntryView(e.Id, e.Host, e.Port, e.Addresses, names.Person(e.AllowedBy), e.AllowedAt))];
    }
}
