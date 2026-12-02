using System.Net;

namespace Meshstead.Delivery;

/// <summary>
/// SSRF allow-list for Web Push subscription endpoints. Enforced both on device registration and right before every
/// outgoing HTTP push request so the server only ever talks to real browser push services.
/// </summary>
public static class PushEndpointPolicy
{
    public const int MaxEndpointLength = 2048;

    private static readonly string[] AllowedSuffixes =
    [
        ".push.services.mozilla.com",
        ".push.apple.com",
        ".notify.windows.com",
    ];

    public static bool TryValidate(string? endpoint, out Uri? uri, out string? error)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            error = "Push endpoint is required.";
            return false;
        }
        var trimmed = endpoint.Trim();
        if (trimmed.Length > MaxEndpointLength)
        {
            error = "Push endpoint is too long.";
            return false;
        }
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed)
            || !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(parsed.UserInfo)
            || !parsed.IsDefaultPort)
        {
            error = "Push endpoint must be an HTTPS URL on the default port without credentials.";
            return false;
        }

        var host = parsed.DnsSafeHost.TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(host) || IPAddress.TryParse(host, out _))
        {
            error = "Push endpoint host is not an allowed push service.";
            return false;
        }

        if (!IsAllowedHost(host))
        {
            error = "Push endpoint host is not an allowed push service.";
            return false;
        }

        uri = parsed;
        error = null;
        return true;
    }

    public static bool IsAllowedHost(string normalizedHost)
    {
        if (normalizedHost == "fcm.googleapis.com") return true;
        foreach (var suffix in AllowedSuffixes)
        {
            // Must have a non-empty subdomain label before the leading dot (bare suffix is invalid).
            if (normalizedHost.Length > suffix.Length && normalizedHost.EndsWith(suffix, StringComparison.Ordinal))
                return true;
        }
        return false;
    }
}
