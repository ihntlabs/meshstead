using System.Security.Cryptography;
using Meshstead.Delivery;

namespace Meshstead.Channels;

/// <summary>
/// Random opaque token backing inline Approve/Deny buttons on a channel message.
/// Fits within Telegram's 64-byte <c>callback_data</c> limit and stores IDs only (never tool arguments or secrets).
/// </summary>
public sealed class ChannelApprovalAction
{
    public string Id { get; set; } = "";
    public Guid OrgId { get; set; }
    public Guid PersonId { get; set; }
    public Guid RoomId { get; set; }
    public Guid ThreadId { get; set; }
    public Guid TurnId { get; set; }
    public string CallId { get; set; } = "";
    public DateTimeOffset ExpiresAt { get; set; }

    public static string NewToken() =>
        DeliveryIds.Base64UrlEncode(RandomNumberGenerator.GetBytes(16));

    public static string GrantData(string token) => $"ap:g:{token}";
    public static string DenyData(string token) => $"ap:d:{token}";

    public static bool TryParseCallback(string? data, out bool grant, out string token)
    {
        grant = false;
        token = "";
        if (string.IsNullOrEmpty(data)) return false;

        if (data.StartsWith("ap:g:", StringComparison.Ordinal))
        {
            grant = true;
            token = data[5..];
            return token.Length > 0;
        }
        if (data.StartsWith("ap:d:", StringComparison.Ordinal))
        {
            grant = false;
            token = data[5..];
            return token.Length > 0;
        }
        return false;
    }
}
