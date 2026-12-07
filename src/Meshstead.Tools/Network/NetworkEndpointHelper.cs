using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Meshstead.Secrets;

namespace Meshstead.Tools;

/// <summary>
/// Parses <c>host:port</c> (or <c>[ipv6]:port</c>, or bare <c>host</c> with a default port) strings and classifies/pins them
/// through DNS resolution + <see cref="Reach.Classify"/> for admin network allow-listing and chat-proposed endpoints.
/// </summary>
public static partial class NetworkEndpointHelper
{
    public const int MaxAliasLength = 64;
    public const int MaxSshUserLength = 64;
    public const int MaxNotesLength = 200;

    [GeneratedRegex(@"^[a-z0-9][a-z0-9._-]{0,63}\z")]
    private static partial Regex ValidAliasRegex();

    [GeneratedRegex(@"^[a-zA-Z0-9._-]{1,64}\z")]
    private static partial Regex ValidSshUserRegex();

    /// <summary>Outcome of resolving and building a candidate <see cref="InternalDestination"/> entry.</summary>
    public sealed record BuildResult(InternalDestination? Destination, bool IsPublic, string? Error);

    public static bool TryNormalizeAlias(string? raw, out string? normalized, out string? error)
    {
        normalized = null;
        error = null;
        if (string.IsNullOrWhiteSpace(raw)) return true;
        var candidate = raw.Trim().ToLowerInvariant();
        if (!ValidAliasRegex().IsMatch(candidate))
        {
            error = $"Alias \"{raw.Trim()}\" must be 1–{MaxAliasLength} characters using lowercase letters, digits, '.', '_' or '-'.";
            return false;
        }
        normalized = candidate;
        return true;
    }

    public static bool TryNormalizeSshUser(string? raw, out string? normalized, out string? error)
    {
        normalized = null;
        error = null;
        if (string.IsNullOrWhiteSpace(raw)) return true;
        var candidate = raw.Trim();
        if (!ValidSshUserRegex().IsMatch(candidate))
        {
            error = $"SSH user \"{candidate}\" must be 1–{MaxSshUserLength} characters using letters, digits, '.', '_' or '-'.";
            return false;
        }
        normalized = candidate;
        return true;
    }

    public static bool TryNormalizeSshKey(string? raw, out string? normalized, out string? error)
    {
        normalized = null;
        error = null;
        if (string.IsNullOrWhiteSpace(raw)) return true;
        return UserSecretRules.TryNormalizeName(raw, out normalized, out error);
    }

    public static bool TryNormalizeNotes(string? raw, out string? normalized, out string? error)
    {
        normalized = null;
        error = null;
        if (string.IsNullOrWhiteSpace(raw)) return true;
        var candidate = raw.Trim();
        if (candidate.Length > MaxNotesLength)
        {
            error = $"Notes must be at most {MaxNotesLength} characters.";
            return false;
        }
        if (candidate.Any(char.IsControl))
        {
            error = "Notes cannot contain control characters.";
            return false;
        }
        normalized = candidate;
        return true;
    }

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
        CancellationToken ct,
        bool allowSelfHost = false,
        string? alias = null,
        string? sshUser = null,
        string? notes = null,
        string? sshKey = null)
    {
        var normal = GuardedConnector.NormaliseHost(host);
        if (normal is null)
            return new BuildResult(null, false, $"\"{host}\" is not a valid host name or IP address.");
        if (port is < 1 or > 65535)
            return new BuildResult(null, false, $"Port {port} must be between 1 and 65535.");
        if (!TryNormalizeAlias(alias, out var cleanAlias, out var aliasErr))
            return new BuildResult(null, false, aliasErr);
        if (!TryNormalizeSshUser(sshUser, out var cleanSshUser, out var userErr))
            return new BuildResult(null, false, userErr);
        if (!TryNormalizeSshKey(sshKey, out var cleanSshKey, out var keyErr))
            return new BuildResult(null, false, keyErr);
        if (!TryNormalizeNotes(notes, out var cleanNotes, out var notesErr))
            return new BuildResult(null, false, notesErr);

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

        if (!allowSelfHost && addresses.Length > 0
            && addresses.Any(floor.IsHostAddress)
            && !addresses.Any(a => floor.Refuses(a, allowSelfHost: true)))
        {
            return new BuildResult(
                null,
                IsPublic: false,
                Error: $"Meshstead can't reach {normal}:{port} because it is this server's own address. Enable \"Allow this server\" (allow_self_host) to opt in explicitly.");
        }

        var hasSelfHost = allowSelfHost && addresses.Any(floor.IsHostAddress);
        return Reach.Classify(https: true, addresses, floor, allowSelfHost) switch
        {
            ReachVerdict.Internal internalReach => new BuildResult(
                InternalDestination.Of(orgId, normal, port, internalReach, allowedBy, now, fromThread, cleanAlias, cleanSshUser, cleanNotes, hasSelfHost, cleanSshKey),
                IsPublic: false,
                Error: null),
            ReachVerdict.Public when hasSelfHost => new BuildResult(
                InternalDestination.OfPinned(orgId, normal, port, addresses, allowedBy, now, fromThread, cleanAlias, cleanSshUser, cleanNotes, allowSelfHost: true, sshKey: cleanSshKey),
                IsPublic: true,
                Error: null),
            ReachVerdict.Public => new BuildResult(
                InternalDestination.OfPublic(orgId, normal, port, allowedBy, now, fromThread, cleanAlias, cleanSshUser, cleanNotes, cleanSshKey),
                IsPublic: true,
                Error: null),
            ReachVerdict.Refused refused => new BuildResult(
                null,
                IsPublic: false,
                Error: Reach.Says(refused.Why, normal, port)),
            _ => new BuildResult(null, false, $"Could not classify {normal}:{port}."),
        };
    }

    /// <summary>Placeholder replaced at command startup with <c>${MESHSTEAD_PROXY_PORT:-3128}</c>.</summary>
    public const string ProxyPortPlaceholder = "__MESHSTEAD_PROXY_PORT__";

    /// <summary>Placeholder replaced at command startup with <c>$__ms_ssh_dir</c>.</summary>
    public const string SshDirPlaceholder = "__MESHSTEAD_SSH_DIR__";

    /// <summary>
    /// Builds an ephemeral OpenSSH config file for workspace commands when host aliases, per-host SSH users,
    /// per-host SSH keys, custom ports, or a default SSH key username are configured; returns null when no custom config is needed.
    /// </summary>
    public static string? BuildSshHostsConfig(
        IReadOnlyList<InternalDestination> destinations,
        string? defaultKeyUser,
        int? proxyPort = null,
        IReadOnlyDictionary<string, string>? activeKeyFiles = null)
    {
        string? ResolveKeyFile(string? keyName) =>
            !string.IsNullOrWhiteSpace(keyName) && activeKeyFiles is not null && activeKeyFiles.TryGetValue(keyName.Trim(), out var file)
                ? file
                : null;

        var hasCustomHosts = destinations.Any(d =>
            !string.IsNullOrWhiteSpace(d.Alias)
            || !string.IsNullOrWhiteSpace(d.SshUser)
            || ResolveKeyFile(d.SshKey) is not null
            || d.Port != 22);
        var cleanDefaultUser = TryNormalizeSshUser(defaultKeyUser, out var normalizedDefaultUser, out _)
            ? normalizedDefaultUser
            : null;
        if (!hasCustomHosts && cleanDefaultUser is null && proxyPort is null or 3128)
            return null;

        var sb = new StringBuilder();
        var emittedAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var d in destinations.Where(d => !string.IsNullOrWhiteSpace(d.Alias)))
        {
            var alias = d.Alias!.Trim();
            if (!emittedAliases.Add(alias)) continue;
            sb.Append("Host ").Append(alias).Append('\n');
            sb.Append("    HostName ").Append(d.Host).Append('\n');
            if (d.Port != 22)
                sb.Append("    Port ").Append(d.Port.ToString(CultureInfo.InvariantCulture)).Append('\n');
            if (!string.IsNullOrWhiteSpace(d.SshUser))
                sb.Append("    User ").Append(d.SshUser.Trim()).Append('\n');
            if (ResolveKeyFile(d.SshKey) is { } keyFile)
            {
                sb.Append("    IdentityFile ").Append(SshDirPlaceholder).Append('/').Append(keyFile).Append('\n');
                sb.Append("    IdentitiesOnly yes\n");
            }
        }

        // For direct `ssh <host>` invocations, prefer port 22 or an entry with SshUser/Alias/SshKey when a host has multiple ports.
        foreach (var group in destinations.GroupBy(d => d.Host, StringComparer.OrdinalIgnoreCase))
        {
            var preferred = group
                .OrderByDescending(d => d.Port == 22)
                .ThenByDescending(d => !string.IsNullOrWhiteSpace(d.SshUser))
                .ThenByDescending(d => !string.IsNullOrWhiteSpace(d.SshKey))
                .ThenByDescending(d => !string.IsNullOrWhiteSpace(d.Alias))
                .ThenBy(d => d.Port)
                .First();
            var keyFile = ResolveKeyFile(preferred.SshKey);
            if (string.IsNullOrWhiteSpace(preferred.SshUser) && preferred.Port == 22 && keyFile is null)
                continue;
            sb.Append("Host ").Append(preferred.Host).Append('\n');
            if (preferred.Port != 22)
                sb.Append("    Port ").Append(preferred.Port.ToString(CultureInfo.InvariantCulture)).Append('\n');
            if (!string.IsNullOrWhiteSpace(preferred.SshUser))
                sb.Append("    User ").Append(preferred.SshUser.Trim()).Append('\n');
            if (keyFile is not null)
            {
                sb.Append("    IdentityFile ").Append(SshDirPlaceholder).Append('/').Append(keyFile).Append('\n');
                sb.Append("    IdentitiesOnly yes\n");
            }
        }

        if (cleanDefaultUser is not null)
        {
            sb.Append("Host *\n");
            sb.Append("    User ").Append(cleanDefaultUser).Append('\n');
        }

        var portExpr = proxyPort is { } p ? p.ToString(CultureInfo.InvariantCulture) : ProxyPortPlaceholder;
        sb.Append("Host * !localhost !127.0.0.1 !::1\n");
        sb.Append("    ProxyCommand socat - PROXY:127.0.0.1:%h:%p,proxyport=").Append(portExpr).Append('\n');
        sb.Append("    StrictHostKeyChecking accept-new\n");
        sb.Append("    UserKnownHostsFile /tmp/meshstead-known_hosts\n");
        sb.Append("    ServerAliveInterval 30\n");
        sb.Append("    ServerAliveCountMax 6\n");
        sb.Append("    BatchMode yes\n");
        sb.Append("    ConnectTimeout 15\n");
        sb.Append("Include /etc/ssh/ssh_config\n");
        return sb.ToString();
    }
}
