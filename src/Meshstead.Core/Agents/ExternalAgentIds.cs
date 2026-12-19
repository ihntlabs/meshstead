using System.Security.Cryptography;
using System.Text;

namespace Meshstead.Agents;

/// <summary>
/// Deterministic <see cref="AgentId"/> generator for bridged ACP device agents.
/// Produces <c>acp-{sha256Hex6(deviceId)}-{trimmedSlug[..&lt;=21]}</c> for personal laptops and
/// <c>wh-{sha256Hex6(deviceId)}-{trimmedSlug[..&lt;=22]}</c> for org-shared <c>WorkspaceHost</c> nodes,
/// guaranteed to satisfy <see cref="AgentId"/> (<c>^[a-z][a-z0-9-]{1,31}$</c>).
/// </summary>
public static class ExternalAgentIds
{
    public const string Prefix = "acp-";
    public const string WorkspaceHostPrefix = "wh-";
    public const int DeviceHashHexLength = 6;
    public const int MaxSlugLength = 21;
    public const int MaxWorkspaceHostSlugLength = 22;

    public static string ForPersonalNode(Guid deviceId, string slug) =>
        Build(Prefix, MaxSlugLength, deviceId, slug);

    public static string ForWorkspaceHost(Guid deviceId, string slug) =>
        Build(WorkspaceHostPrefix, MaxWorkspaceHostSlugLength, deviceId, slug);

    private static string Build(string prefix, int maxSlugLength, Guid deviceId, string slug)
    {
        if (string.IsNullOrWhiteSpace(slug))
            throw new ArgumentException("ACP agent slug cannot be blank.", nameof(slug));

        var hashBytes = SHA256.HashData(deviceId.ToByteArray());
        var hex6 = Convert.ToHexStringLower(hashBytes)[..DeviceHashHexLength];

        var cleaned = new StringBuilder(maxSlugLength);
        foreach (var ch in slug.Trim().ToLowerInvariant())
        {
            if (cleaned.Length >= maxSlugLength) break;
            if (ch is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
                cleaned.Append(ch);
            else if (ch == '-' && cleaned.Length > 0 && cleaned[^1] != '-')
                cleaned.Append('-');
        }

        var trimmed = cleaned.ToString().TrimEnd('-');
        if (trimmed.Length == 0)
            trimmed = "a";

        var candidate = $"{prefix}{hex6}-{trimmed}";
        if (!AgentId.IsValid(candidate))
            throw new ArgumentException($"Generated external agent id '{candidate}' is not a valid AgentId.", nameof(slug));

        return candidate;
    }
}
