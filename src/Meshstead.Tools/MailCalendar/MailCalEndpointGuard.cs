using System.Collections.Frozen;
using System.Net;
using System.Net.Sockets;
using Meshstead.Connections;
using Meshstead.Orgs;
using Meshstead.Tools;

namespace Meshstead.MailCalendar;

/// <summary>Result of validating a custom personal mail/calendar host or URL against SSRF and <see cref="GuardFloor"/>.</summary>
public sealed record MailCalEndpointCheck(
    bool Allowed,
    string? Canonical,
    string? Host,
    int Port,
    bool IsInternal,
    bool RequiresAdminForInternal,
    ReachVerdict.Internal? InternalReach,
    ApprovedDestination? ExistingApproved,
    string? Error);

/// <summary>
/// Enforces SSRF / <see cref="GuardFloor"/> checks for personal mail/calendar custom endpoints (IMAP/SMTP and CalDAV).
/// Unlike <see cref="AdminUrlGuard"/> (which exempts local Ollama/LM Studio loopback for admins), personal mail/cal
/// endpoints NEVER exempt loopback, container host gateways, or cloud metadata hosts.
/// </summary>
public static class MailCalEndpointGuard
{
    private static readonly FrozenSet<string> BlockedMetadataHosts =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "metadata.google.internal",
            "metadata.goog",
            "metadata.azure.com",
            "instance-data",
            "metadata",
        }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> BlockedLocalHostnames =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "localhost",
            "host.docker.internal",
            "host.containers.internal",
        }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static async Task<MailCalEndpointCheck> ValidateCustomHostPortAsync(
        string? rawEndpoint,
        int defaultPort,
        OrgId org,
        bool callerIsAdmin,
        InternalDestinations destinations,
        IHostResolver resolver,
        GuardFloor floor,
        CancellationToken ct)
    {
        if (!MailCalRules.TryParseHostPort(rawEndpoint, defaultPort, out var host, out var port, out var canonical, out var parseErr))
            return Fail(parseErr ?? "Enter a valid mail server hostname and optional port.");

        if (IsBlockedHost(host, port, out var blockErr))
            return Fail(blockErr);

        return await ClassifyHostAsync(canonical, host, port, isHttps: true, org, callerIsAdmin, destinations, resolver, floor, ct);
    }

    public static async Task<MailCalEndpointCheck> ValidateCustomCalDavUrlAsync(
        string? rawUrl,
        OrgId org,
        bool callerIsAdmin,
        InternalDestinations destinations,
        IHostResolver resolver,
        GuardFloor floor,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
            return Fail("Enter an http:// or https:// CalDAV server origin.");

        var trimmed = rawUrl.Trim();
        if (trimmed.Contains('@', StringComparison.Ordinal) || trimmed.Contains('#', StringComparison.Ordinal))
            return Fail("URL must not contain credentials or a fragment.");
        if (trimmed.Contains('?', StringComparison.Ordinal))
            return Fail("URL must not contain a query string.");

        if (!Origin.TryParse(trimmed, out var origin))
            return Fail("Enter a valid http:// or https:// CalDAV server origin (e.g. https://caldav.example.com).");

        if (IsBlockedHost(origin.Host, origin.Port, out var blockErr))
            return Fail(blockErr);

        return await ClassifyHostAsync(origin.ToString(), origin.Host, origin.Port, origin.IsHttps, org, callerIsAdmin, destinations, resolver, floor, ct);
    }

    private static async Task<MailCalEndpointCheck> ClassifyHostAsync(
        string canonical,
        string host,
        int port,
        bool isHttps,
        OrgId org,
        bool callerIsAdmin,
        InternalDestinations destinations,
        IHostResolver resolver,
        GuardFloor floor,
        CancellationToken ct)
    {
        if (await destinations.FindAsync(org, host, port, ct) is { Addresses.Count: > 0 } existing)
        {
            return new MailCalEndpointCheck(
                Allowed: true,
                Canonical: canonical,
                Host: host,
                Port: port,
                IsInternal: true,
                RequiresAdminForInternal: false,
                InternalReach: null,
                ExistingApproved: ApprovedDestination.Of(existing),
                Error: null);
        }

        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literal))
        {
            addresses = [literal];
        }
        else
        {
            try { addresses = await resolver.ResolveAsync(host, ct); }
            catch (SocketException) { addresses = []; }
        }

        switch (Reach.Classify(isHttps, addresses, floor))
        {
            case ReachVerdict.Public:
                return new MailCalEndpointCheck(
                    Allowed: true,
                    Canonical: canonical,
                    Host: host,
                    Port: port,
                    IsInternal: false,
                    RequiresAdminForInternal: false,
                    InternalReach: null,
                    ExistingApproved: null,
                    Error: null);

            case ReachVerdict.Refused refused:
                return Fail(Reach.Says(refused.Why, host, port));

            case ReachVerdict.Internal internalReach:
                if (!callerIsAdmin)
                {
                    return new MailCalEndpointCheck(
                        Allowed: false,
                        Canonical: canonical,
                        Host: host,
                        Port: port,
                        IsInternal: true,
                        RequiresAdminForInternal: true,
                        InternalReach: internalReach,
                        ExistingApproved: null,
                        Error: "Only an org admin can allow a new local-network mail or calendar host.");
                }
                return new MailCalEndpointCheck(
                    Allowed: true,
                    Canonical: canonical,
                    Host: host,
                    Port: port,
                    IsInternal: true,
                    RequiresAdminForInternal: false,
                    InternalReach: internalReach,
                    ExistingApproved: null,
                    Error: null);

            default:
                return Fail($"Meshstead can't reach {host}:{port}.");
        }
    }

    private static bool IsBlockedHost(string host, int port, out string error)
    {
        var clean = host.Trim().TrimEnd('.');
        if (clean.StartsWith('[') && clean.EndsWith(']'))
            clean = clean[1..^1];

        if (BlockedMetadataHosts.Contains(clean) || clean.EndsWith(".metadata.google.internal", StringComparison.OrdinalIgnoreCase))
        {
            error = $"Meshstead can't reach {clean}:{port}: cloud metadata addresses are not allowed.";
            return true;
        }

        if (BlockedLocalHostnames.Contains(clean))
        {
            error = Reach.Says(ReachRefusal.Floor, clean, port);
            return true;
        }

        if (IPAddress.TryParse(clean, out var ip))
        {
            var normalized = ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
            if (IPAddress.IsLoopback(normalized))
            {
                error = Reach.Says(ReachRefusal.Floor, clean, port);
                return true;
            }
        }

        error = "";
        return false;
    }

    private static MailCalEndpointCheck Fail(string error) => new(
        Allowed: false,
        Canonical: null,
        Host: null,
        Port: 0,
        IsInternal: false,
        RequiresAdminForInternal: false,
        InternalReach: null,
        ExistingApproved: null,
        Error: error);
}
