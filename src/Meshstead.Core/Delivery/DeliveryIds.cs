using System.Security.Cryptography;
using System.Text;

namespace Meshstead.Delivery;

/// <summary>
/// Deterministic RFC 9562 v8 Guids and RFC 8030 <c>Topic</c> tokens for deliveries and push devices,
/// so redelivered messages or duplicate registrations converge on one document rather than ringing twice.
/// </summary>
public static class DeliveryIds
{
    /// <summary>Fixed id for the single install-wide VAPID keypair document.</summary>
    public static readonly Guid VapidKeyId = Derive("vapid-keys:install");

    /// <summary>One delivery record per recipient and source event, ensuring exactly-once delivery decisions.</summary>
    public static Guid For(Guid personId, string sourceKey) =>
        Derive($"delivery:{personId:N}:{sourceKey}");

    /// <summary>One device document per browser push subscription endpoint URL.</summary>
    public static Guid DeviceId(string endpoint) =>
        Derive($"push-device:{endpoint}");

    /// <summary>
    /// 22-character base64url encoding of <paramref name="deliveryId"/> for the Web Push <c>Topic</c> header
    /// (RFC 8030: max 32 URL-safe characters), allowing push services to replace un-delivered duplicates.
    /// </summary>
    public static string Topic(Guid deliveryId)
    {
        Span<byte> bytes = stackalloc byte[16];
        deliveryId.TryWriteBytes(bytes);
        return Base64UrlEncode(bytes);
    }

    public static string Base64UrlEncode(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static Guid Derive(string name)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"meshstead:{name}"));
        var bytes = hash.AsSpan(0, 16).ToArray();
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x80); // version 8 (custom), RFC 9562
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // variant
        return new Guid(bytes);
    }
}
