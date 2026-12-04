using System.Globalization;
using System.Net;

namespace Meshstead.Tools;

/// <summary>
/// Parses <c>host:port</c> (or <c>[ipv6]:port</c>, or bare <c>host</c> with a default port) strings and classifies/pins them
/// through DNS resolution + <see cref="Reach.Classify"/> for admin network allow-listing and chat-proposed endpoints.
/// </summary>
public static class NetworkEndpointHelper
{
    /// <summary>Outcome of resolving and building a candidate <see cref="InternalDestination"/> entry.</summary>
    public sealed record BuildResult(InternalDestination? Destination, bool IsPublic, string? Error);

    /// <summary>
    /// Parses a raw endpoint entry into a normalized host (<see cref="GuardedConnector.NormaliseHost"/>) and TCP port (1–65535).
    /// Accepts <c>host:port</c>, <c>[ipv6]:port</c>, or a bare host/IP when <paramref name="defaultPort"/> is set.
    /// </summary>
    public static bool TryParseEndpoint(string? raw, int? defaultPort, out string host, out int port, out string? error)
    {
        host = "";
        port = 0;
        error = null;

        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Enter a host and port (for example, 10.0.0.12:22 or db.example.com:5432).";
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed.Contains("://", StringComparison.Ordinal)
            || trimmed.Contains('/', StringComparison.Ordinal)
            || trimmed.Contains('\\', StringComparison.Ordinal)
            || trimmed.Contains('@', StringComparison.Ordinal)
            || trimmed.Contains('?', StringComparison.Ordinal)
            || trimmed.Contains('#', StringComparison.Ordinal)
            || trimmed.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            error = $"\"{trimmed}\" must be host:port without a URL scheme, path, credentials, or spaces.";
            return false;
        }

        string rawHost;
        int? parsedPort = null;

        if (trimmed.StartsWith('['))
        {
            var close = trimmed.IndexOf(']');
            if (close <= 1)
            {
                error = $"\"{trimmed}\" has an invalid bracketed IPv6 address.";
                return false;
            }
            rawHost = trimmed[1..close];
            var rest = trimmed[(close + 1)..];
            if (rest.Length == 0)
            {
                parsedPort = defaultPort;
            }
            else if (rest.StartsWith(':') && int.TryParse(rest[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var p))
            {
                parsedPort = p;
            }
            else
            {
                error = $"\"{trimmed}\" must end with :port (1–65535).";
                return false;
            }
        }
        else
        {
            var firstColon = trimmed.IndexOf(':');
            var lastColon = trimmed.LastIndexOf(':');
            if (firstColon < 0)
            {
                rawHost = trimmed;
                parsedPort = defaultPort;
            }
            else if (firstColon == lastColon)
            {
                rawHost = trimmed[..firstColon];
                if (!int.TryParse(trimmed[(firstColon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var p))
                {
                    error = $"\"{trimmed}\" has an invalid port number.";
                    return false;
                }
                parsedPort = p;
            }
            else
            {
                // Unbracketed IPv6 literal without explicit port.
                if (!IPAddress.TryParse(trimmed, out _))
                {
                    error = $"Use [ipv6]:port notation for IPv6 addresses with a port (got \"{trimmed}\").";
                    return false;
                }
                rawHost = trimmed;
                parsedPort = defaultPort;
            }
        }

        if (parsedPort is null)
        {
            error = $"\"{trimmed}\" is missing a :port (for example, {trimmed}:22).";
            return false;
        }
        if (parsedPort is < 1 or > 65535)
        {
            error = $"Port {parsedPort} in \"{trimmed}\" must be between 1 and 65535.";
            return false;
        }

        var normalized = GuardedConnector.NormaliseHost(rawHost);
        if (normalized is null)
        {
            error = $"\"{trimmed}\" does not contain a valid host name or IP address.";
            return false;
        }

        host = normalized;
        port = parsedPort.Value;
        return true;
    }

    /// <summary>
    /// Resolves <paramref name="host"/> (without DNS lookup for literal IPs) and classifies it against <paramref name="floor"/>
    /// to build either a pinned LAN <see cref="InternalDestination"/> or an unpinned public <see cref="InternalDestination"/>.
    /// </summary>
    public static async Task<BuildResult> ResolveAndBuildAsync(
        Guid orgId,
        string host,
        int port,
        Guid allowedBy,
        DateTimeOffset now,
        Guid? fromThread,
        IHostResolver resolver,
        GuardFloor floor,
        CancellationToken ct)
    {
        var normal = GuardedConnector.NormaliseHost(host);
        if (normal is null)
            return new BuildResult(null, false, $"\"{host}\" is not a valid host name or IP address.");
        if (port is < 1 or > 65535)
            return new BuildResult(null, false, $"Port {port} must be between 1 and 65535.");

        IPAddress[] addresses;
        if (IPAddress.TryParse(normal, out var literal))
        {
            addresses = [literal];
        }
        else
        {
            try
            {
                addresses = await resolver.ResolveAsync(normal, ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                addresses = [];
            }
        }

        return Reach.Classify(https: true, addresses, floor) switch
        {
            ReachVerdict.Internal internalReach => new BuildResult(
                InternalDestination.Of(orgId, normal, port, internalReach, allowedBy, now, fromThread),
                IsPublic: false,
                Error: null),
            ReachVerdict.Public => new BuildResult(
                InternalDestination.OfPublic(orgId, normal, port, allowedBy, now, fromThread),
                IsPublic: true,
                Error: null),
            ReachVerdict.Refused refused => new BuildResult(
                null,
                IsPublic: false,
                Error: Reach.Says(refused.Why, normal, port)),
            _ => new BuildResult(null, false, $"Could not classify {normal}:{port}."),
        };
    }
}
