using System.Text.RegularExpressions;
using Meshstead.Artifacts;
using Microsoft.AspNetCore.Http;

namespace Meshstead.Web.Preview;

/// <summary>
/// Configuration and host matching for the isolated live-preview origin (<c>Meshstead:Preview:PublicUrl</c>).
/// Supports both wildcard origins (<c>https://*.preview.example.org</c>, isolating each preview session on its own
/// subdomain) and single-host origins (<c>https://preview.example.org</c>), always distinct from <see cref="PublicUrl"/>
/// so <c>meshstead.auth</c> cookies never reach untrusted workspace code.
/// When <see cref="PublicUrl"/> is <c>http://localhost[:port]</c> and <c>Meshstead:Preview:PublicUrl</c> is unset
/// or blank, automatically defaults to <c>http://*.preview.localhost[:port]</c>. Explicit <c>off</c>/<c>disabled</c>/
/// <c>none</c> (or <c>Meshstead:Preview:Enabled=false</c>) disables previews.
/// </summary>
public sealed partial record PreviewUrl(bool Configured, string Scheme, string HostSuffix, int? ExplicitPort, bool IsWildcard)
{
    public const string Section = "Meshstead:Preview";
    public static readonly PreviewUrl Disabled = new(false, "https", "", null, false);

    public bool IsHttps => string.Equals(Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

    public string? DisplayOrigin => Configured
        ? $"{Scheme}://{(IsWildcard ? "*." : "")}{HostSuffix}{(ExplicitPort is { } port ? $":{port}" : "")}"
        : null;

    [GeneratedRegex("^[a-z0-9]{12,32}$")]
    private static partial Regex SlugPattern();

    public static PreviewUrl Read(IConfiguration config, PublicUrl mainPublicUrl)
    {
        if (string.Equals(config[$"{Section}:Enabled"], "false", StringComparison.OrdinalIgnoreCase))
            return Disabled;

        var raw = config[$"{Section}:PublicUrl"];
        if (string.IsNullOrWhiteSpace(raw))
        {
            if (mainPublicUrl.Value.Scheme == Uri.UriSchemeHttp
                && mainPublicUrl.Value.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            {
                return new PreviewUrl(
                    Configured: true,
                    Scheme: Uri.UriSchemeHttp,
                    HostSuffix: "preview.localhost",
                    ExplicitPort: mainPublicUrl.Value.IsDefaultPort ? null : mainPublicUrl.Value.Port,
                    IsWildcard: true);
            }

            return Disabled;
        }

        var trimmed = raw.Trim();
        if (trimmed.Equals("off", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("disabled", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            return Disabled;
        }
        var wildcard = false;
        string scheme;
        string toParse;
        if (trimmed.StartsWith("https://*.", StringComparison.OrdinalIgnoreCase))
        {
            wildcard = true;
            scheme = Uri.UriSchemeHttps;
            toParse = "https://placeholder." + trimmed["https://*.".Length..];
        }
        else if (trimmed.StartsWith("http://*.", StringComparison.OrdinalIgnoreCase))
        {
            wildcard = true;
            scheme = Uri.UriSchemeHttp;
            toParse = "http://placeholder." + trimmed["http://*.".Length..];
        }
        else
        {
            toParse = trimmed;
            scheme = "";
        }

        if (!Uri.TryCreate(toParse, UriKind.Absolute, out var parsed)
            || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
            || !string.IsNullOrEmpty(parsed.UserInfo)
            || !string.IsNullOrEmpty(parsed.Query)
            || !string.IsNullOrEmpty(parsed.Fragment)
            || parsed.AbsolutePath != "/")
        {
            throw new InvalidOperationException(
                "Meshstead:Preview:PublicUrl must be an origin like https://*.preview.example.org or https://preview.example.org (no path or query).");
        }

        scheme = string.IsNullOrEmpty(scheme) ? parsed.Scheme : scheme;
        var hostSuffix = wildcard ? parsed.Host["placeholder.".Length..].ToLowerInvariant() : parsed.Host.ToLowerInvariant();
        if (string.IsNullOrEmpty(hostSuffix) || Uri.CheckHostName(hostSuffix) == UriHostNameType.Unknown)
            throw new InvalidOperationException("Meshstead:Preview:PublicUrl does not have a valid host.");

        var localDevHost = IsLocalHost(hostSuffix);
        if (scheme == Uri.UriSchemeHttp && !localDevHost)
        {
            throw new InvalidOperationException(
                "Meshstead:Preview:PublicUrl must use https (only localhost / 127.0.0.1 may use http).");
        }

        int? explicitPort = parsed.IsDefaultPort ? null : parsed.Port;

        var mainHost = mainPublicUrl.Value.Host.ToLowerInvariant();
        if (wildcard)
        {
            if (mainHost == hostSuffix || mainHost.EndsWith("." + hostSuffix, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "Meshstead:Preview:PublicUrl wildcard suffix must not encompass Meshstead:PublicUrl.");
            }
        }
        else if (mainHost == hostSuffix)
        {
            throw new InvalidOperationException(
                "Meshstead:Preview:PublicUrl must use a different host than Meshstead:PublicUrl so auth cookies are isolated (browser cookies are not scoped by port).");
        }

        return new PreviewUrl(true, scheme, hostSuffix, explicitPort, wildcard);
    }

    private static bool IsLocalHost(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
        || host is "127.0.0.1" or "[::1]" or "::1";

    public bool MatchesRequestHost(HostString requestHost, out string? slug)
    {
        slug = null;
        if (!Configured || !requestHost.HasValue) return false;

        var defaultPort = IsHttps ? 443 : 80;
        if (ExplicitPort is { } port)
        {
            if (requestHost.Port != port) return false;
        }
        else if (requestHost.Port is { } reqPort && reqPort != defaultPort)
        {
            return false;
        }

        var host = requestHost.Host.ToLowerInvariant();
        if (!IsWildcard) return host == HostSuffix;

        var dotSuffix = "." + HostSuffix;
        if (!host.EndsWith(dotSuffix, StringComparison.Ordinal)) return false;
        var label = host[..^dotSuffix.Length];
        if (!SlugPattern().IsMatch(label)) return false;
        slug = label;
        return true;
    }

    public string BuildEnterUri(string slug, string ticket, string path)
    {
        if (!Configured) throw new InvalidOperationException("Preview origin is not configured.");
        var normalized = PreviewPartData.TryNormalizePath(path, out var p) ? p : "/";
        var host = IsWildcard ? $"{slug}.{HostSuffix}" : HostSuffix;
        var portSuffix = ExplicitPort is { } port ? $":{port}" : "";
        return $"{Scheme}://{host}{portSuffix}/_meshstead/enter?ticket={Uri.EscapeDataString(ticket)}&next={Uri.EscapeDataString(normalized)}";
    }
}

/// <summary>Validates <see cref="PreviewUrl"/> at startup so misconfigured preview origins fail immediately.</summary>
public sealed class PreviewUrlCheck(PreviewUrl previewUrl) : IHostedService
{
    public PreviewUrl PreviewUrl { get; } = previewUrl;
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
