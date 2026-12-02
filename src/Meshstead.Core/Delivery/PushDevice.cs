namespace Meshstead.Delivery;

/// <summary>
/// One browser's Web Push subscription belonging to a single person.
/// Keyed by <see cref="DeliveryIds.DeviceId"/> of <see cref="Endpoint"/> so re-subscribing or signing in as
/// another person on the same browser replaces the prior row instead of leaking pushes.
/// </summary>
public sealed class PushDevice
{
    public const int MaxLabelLength = 80;

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid PersonId { get; set; }
    public string Endpoint { get; set; } = "";
    public string P256dh { get; set; } = "";
    public string Auth { get; set; } = "";
    public string Label { get; set; } = "";
    /// <summary>The ASP.NET Identity security stamp when this device was registered or last synced.</summary>
    public string SecurityStamp { get; set; } = "";
    public DateTimeOffset AddedAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public DateTimeOffset? LastPushedAt { get; set; }

    /// <summary>Normalizes a user/browser supplied label to a safe plain string of at most 80 characters.</summary>
    public static string SanitizeLabel(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "Browser";
        var cleaned = new string(raw.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (cleaned.Length == 0) return "Browser";
        return cleaned.Length <= MaxLabelLength ? cleaned : cleaned[..MaxLabelLength];
    }
}
