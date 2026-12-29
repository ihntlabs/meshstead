using System.Text.RegularExpressions;

namespace Meshstead.Sandbox.Protocol;

public static partial class WorkspaceKey
{
    public static string ForPerson(Guid person, string agent) => $"p-{person:N}-{agent}";
    /// <summary>Shared room workspace key: one workspace per room shared by all agents in the room.</summary>
    public static string ForRoom(Guid room) => $"r-{room:N}";
    /// <summary>Legacy per-agent room workspace key, kept valid for cleanup and in-flight board cards.</summary>
    public static string ForRoom(Guid room, string agent) => $"r-{room:N}-{agent}";
    /// <summary>
    /// A scratch workspace: empty when it is made, no checkpoint ever, and deleted by the sandbox once the run in it ends.
    /// <paramref name="run"/> is whatever the caller keys the scratch run by.
    /// </summary>
    public static string ForScratch(Guid run) => $"s-{run:N}";
    /// <summary>A per-org MCP stdio sandbox workspace key: slug underscores normalize to dashes so it satisfies the shared key format.</summary>
    public static string ForMcp(Guid org, string slug) => $"m-{org:N}-{slug.Replace('_', '-')}";

    [GeneratedRegex(@"^([prm]-[0-9a-f]{32}-[a-z][a-z0-9-]{1,31}|[rs]-[0-9a-f]{32})\z")]
    private static partial Regex Valid();

    /// <summary>True only for exactly what the factory methods above produce: ^([prm]-[0-9a-f]{32}-[a-z][a-z0-9-]{1,31}|[rs]-[0-9a-f]{32})\z</summary>
    public static bool IsValid(string? key) => key is not null && Valid().IsMatch(key);

    /// <summary>The agent's id in a key made by <see cref="ForPerson"/> or legacy <see cref="ForRoom(Guid, string)"/> (the part after <c>[pr]-&lt;32 hex&gt;-</c>); null for any other key (including shared room keys).</summary>
    public static string? AgentOf(string? key) => IsValid(key) && key![0] is 'p' or 'r' && key.Length > AgentPrefixLength ? key[AgentPrefixLength..] : null;

    /// <summary>The room's id in a key made by <see cref="ForRoom(Guid)"/> or <see cref="ForRoom(Guid, string)"/>; null for any other key.</summary>
    public static Guid? RoomOf(string? key) => IsValid(key) && key![0] == 'r' ? Guid.ParseExact(key.AsSpan(2, 32), "N") : null;

    /// <summary>The person's id in a key made by <see cref="ForPerson"/>; null for any other key.</summary>
    public static Guid? PersonOf(string? key) => IsValid(key) && key![0] == 'p' ? Guid.ParseExact(key.AsSpan(2, 32), "N") : null;

    /// <summary><c>p-</c> or <c>r-</c>, the 32 hex digits and the dash that follows them.</summary>
    private const int AgentPrefixLength = 2 + 32 + 1;

    /// <summary>True for a valid shared room key made by <see cref="ForRoom(Guid)"/>.</summary>
    public static bool IsSharedRoom(string? key) => IsValid(key) && key![0] == 'r' && key.Length == 2 + 32;

    /// <summary>True for a valid key made by <see cref="ForScratch"/>.</summary>
    public static bool IsScratch(string? key) => IsValid(key) && key![0] == 's';

    /// <summary>True for a valid key made by <see cref="ForMcp"/>.</summary>
    public static bool IsMcp(string? key) => IsValid(key) && key![0] == 'm';

    /// <summary>Parses a valid MCP workspace key (<c>m-&lt;32 hex&gt;-&lt;slug&gt;</c>) into its org id and normalized (dash-separated) slug.</summary>
    public static bool TryParseMcp(string? key, out Guid orgId, out string normalizedSlug)
    {
        if (IsMcp(key) && key!.Length > AgentPrefixLength)
        {
            orgId = Guid.ParseExact(key.AsSpan(2, 32), "N");
            normalizedSlug = key[AgentPrefixLength..];
            return true;
        }
        orgId = Guid.Empty;
        normalizedSlug = "";
        return false;
    }
}
