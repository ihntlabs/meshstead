using System.Net;
using System.Net.Sockets;
using Marten;
using Meshstead.Connections;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Plugins;
using Meshstead.Tools;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Persistence;

namespace Meshstead.Web.Connections;

public static class PutServiceConnectionEndpoint
{
    /// <summary>400's title when the body carries no secret.</summary>
    public const string SecretRequired = "A token is required.";

    /// <summary>400's title when an address-based connection kind is missing its address.</summary>
    public const string AddressRequired = "An address is required.";

    /// <summary>400's title when the supplied address cannot be parsed as an origin.</summary>
    public const string AddressInvalid = "Enter an http or https address with a host, such as http://192.168.1.20:8123.";

    /// <summary>403's title when a non-admin tries to connect to an unapproved local-network address.</summary>
    public const string AdminRequiredForLocalNetwork =
        "Only an admin can allow a new address on the local network. Ask an admin to connect it first, then try again.";

    /// <summary>409's title when two admins allow the same local-network address concurrently.</summary>
    public const string DestinationRace = "Another admin allowed this address at the same moment. Try connecting again.";

    /// <summary>
    /// Validates the key, kind, secret, optional address/network classification, and live check against the target service before
    /// anything is stored. When an admin connects to a previously unlisted local-network address and the live check succeeds,
    /// plans atomic insertion of the <see cref="InternalDestination"/> and <see cref="DestinationAudit"/> alongside the connection.
    /// </summary>
    public static async Task<(ProblemDetails, ServiceConnectionPlan?)> LoadAsync(
        string kind,
        ServiceConnectionInput input,
        [NotBody] Person caller,
        IEnumerable<IConnectionKind> kinds,
        IPluginCatalog plugins,
        IQuerySession session,
        ConnectionStore connections,
        SecretKey key,
        InternalDestinations destinations,
        IHostResolver resolver,
        GuardFloor floor,
        IConnectionTransport transport,
        TimeProvider clock,
        CancellationToken ct)
    {
        if (!key.Present)
            return (new ProblemDetails { Status = StatusCodes.Status503ServiceUnavailable, Title = GitConnectionProblems.NoKey }, null);

        var serviceKind = kinds.FirstOrDefault(k => k is not IGitConnectionKind && string.Equals(k.Id, kind, StringComparison.Ordinal));
        if (serviceKind is null) return (Refusals.NotFound(), null);
        var orgDoc = await session.LoadAsync<Organization>(caller.OrgId, ct);
        if (orgDoc is not null && !orgDoc.IsPluginEnabled(plugins.PluginOfConnectionKind(serviceKind.Id)))
            return (Refusals.NotFound(), null);
        if (input is null || string.IsNullOrWhiteSpace(input.Secret)) return (Refusals.BadRequest(SecretRequired), null);

        var org = new OrgId(caller.OrgId);
        var origins = new List<Origin>();
        var listed = new List<ApprovedDestination>();
        Origin? addressOrigin = null;
        InternalDestination? newDestination = null;
        DestinationAudit? audit = null;

        if (serviceKind.Hosts.Count > 0)
        {
            foreach (var host in serviceKind.Hosts)
            {
                if (!Origin.TryParse($"https://{host}", out var origin))
                    throw new InvalidOperationException($"A host of {serviceKind.Id} is not a host.");
                if (await destinations.FindAsync(org, origin.Host, origin.Port, ct) is { Addresses.Count: > 0 } entry)
                    listed.Add(ApprovedDestination.Of(entry));
                origins.Add(origin);
            }
        }
        else
        {
            if (string.IsNullOrWhiteSpace(input.Address)) return (Refusals.BadRequest(AddressRequired), null);
            if (!Origin.TryParse(input.Address, out var origin)) return (Refusals.BadRequest(AddressInvalid), null);

            addressOrigin = origin;
            origins.Add(origin);

            if (await destinations.FindAsync(org, origin.Host, origin.Port, ct) is { Addresses.Count: > 0 } existingEntry)
            {
                listed.Add(ApprovedDestination.Of(existingEntry));
            }
            else
            {
                var addresses = await ResolveAddressesAsync(resolver, origin.Host, ct);
                switch (Reach.Classify(origin.IsHttps, addresses, floor))
                {
                    case ReachVerdict.Public:
                        break;
                    case ReachVerdict.Refused refused:
                        return (Refusals.BadRequest(Reach.Says(refused.Why, origin.Host, origin.Port)), null);
                    case ReachVerdict.Internal internalReach:
                        if (caller.Role != OrgRole.Admin)
                        {
                            return (new ProblemDetails
                            {
                                Status = StatusCodes.Status403Forbidden,
                                Title = AdminRequiredForLocalNetwork,
                            }, null);
                        }
                        var now = clock.GetUtcNow();
                        newDestination = InternalDestination.Of(caller.OrgId, origin.Host, origin.Port, internalReach, caller.Id, now);
                        audit = DestinationAudit.Of(caller.OrgId, DestinationAuditKind.Allowed, caller.Id, newDestination.Host, newDestination.Port, now);
                        listed.Add(ApprovedDestination.Of(newDestination));
                        break;
                }
            }
        }

        using var http = ConnectionAccess.SignedClient(serviceKind, input.Secret, origins, listed, transport);
        var check = await serviceKind.CheckAsync(http, ct);
        if (check.Problem is { } problem) return (Refusals.BadRequest(problem), null);

        var earlier = await connections.FindAsync(org, new PersonId(caller.Id), serviceKind.Id, ct);
        return (WolverineContinue.NoProblems, new ServiceConnectionPlan(serviceKind, addressOrigin, check, earlier, newDestination, audit));
    }

    /// <summary>
    /// Stores or replaces the caller's service connection and, when applicable, allows the new local-network destination and
    /// writes its audit row in the endpoint's single transaction.
    /// </summary>
    [WolverinePut("/api/me/connections/{kind}")]
    public static (ServiceConnectionView, IMartenOp, IStorageAction<InternalDestination>, IStorageAction<DestinationAudit>, OutgoingMessages) Put(
        ServiceConnectionInput input,
        [NotBody] ServiceConnectionPlan plan,
        [NotBody] Person caller,
        ConnectionStore connections)
    {
        IReadOnlyList<Origin> origins = plan.AddressOrigin is { } o ? [o] : [];
        var change = connections.Replacement(
            new OrgId(caller.OrgId),
            new PersonId(caller.Id),
            plan.Kind,
            plan.Check.Account!,
            origins,
            input.Secret,
            plan.Check.CommitName,
            plan.Check.CommitEmail,
            plan.Earlier);

        OutgoingMessages revoke = change.ReplacedId is { } replaced ? [new GitConnectionRevoked(replaced)] : [];

        return (
            ServiceConnectionView.Of(plan.Kind, change.Connection),
            change.Op,
            plan.NewDestination is not null ? Storage.Insert(plan.NewDestination) : Storage.Nothing<InternalDestination>(),
            plan.DestinationAudit is not null ? Storage.Insert(plan.DestinationAudit) : Storage.Nothing<DestinationAudit>(),
            revoke);
    }

    private static async Task<IPAddress[]> ResolveAddressesAsync(IHostResolver resolver, string host, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var literal)) return [literal];
        try
        {
            return await resolver.ResolveAsync(host, ct);
        }
        catch (SocketException)
        {
            return [];
        }
    }
}
