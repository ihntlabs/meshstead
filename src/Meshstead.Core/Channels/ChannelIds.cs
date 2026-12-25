using System.Security.Cryptography;
using System.Text;

namespace Meshstead.Channels;

/// <summary>
/// Deterministic RFC 9562 v8 Guids for channel configuration, linked accounts, and message links.
/// </summary>
public static class ChannelIds
{
    public static Guid ConfigId(Guid orgId, string channelId) =>
        Derive($"channel-config:{orgId:N}:{channelId}");

    public static Guid AgentConfigId(Guid orgId, string channelId, string agentId) =>
        Derive($"channel-config:{orgId:N}:{channelId}:agent:{agentId}");

    public static Guid AccountId(string channelId, string externalUserId) =>
        Derive($"channel-account:{channelId}:{externalUserId}");

    public static Guid MessageLinkId(string channelId, string externalSpaceId, string externalMessageId) =>
        Derive($"channel-msg:{channelId}:{externalSpaceId}:{externalMessageId}");

    public static Guid TopicLinkId(string channelId, string botKey, string externalSpaceId, Guid roomId) =>
        Derive($"channel-topic:{channelId}:{botKey}:{externalSpaceId}:{roomId:N}");

    public static Guid BridgeConfigId(Guid orgId, string slug) =>
        Derive($"channel-bridge:{orgId:N}:{slug}");

    private static Guid Derive(string name)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"meshstead:{name}"));
        var bytes = hash.AsSpan(0, 16).ToArray();
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x80); // version 8 (custom), RFC 9562
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // variant
        return new Guid(bytes);
    }
}
