using Meshstead.Delivery;

namespace Meshstead.Web.Delivery;

/// <summary>Public device summary shown on Settings → Notifications. Never exposes endpoint URLs, encryption keys, or stamps.</summary>
public sealed record PushDeviceView(
    Guid Id,
    string Label,
    DateTimeOffset AddedAt,
    DateTimeOffset LastSeenAt,
    DateTimeOffset? LastPushedAt)
{
    public static PushDeviceView Of(PushDevice device) =>
        new(device.Id, device.Label, device.AddedAt, device.LastSeenAt, device.LastPushedAt);
}

public sealed record PushStatusView(string VapidPublicKey, IReadOnlyList<PushDeviceView> Devices);
