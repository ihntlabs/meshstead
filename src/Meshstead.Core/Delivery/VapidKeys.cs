namespace Meshstead.Delivery;

/// <summary>
/// Install-wide P-256 VAPID keypair generated once on first use and stored under <see cref="DeliveryIds.VapidKeyId"/>.
/// The private key scalar is sealed using <see cref="Meshstead.Secrets.ISecretProtector"/>.
/// </summary>
public sealed class VapidKeys
{
    public Guid Id { get; set; }
    /// <summary>65-byte uncompressed P-256 public key point, unpadded base64url.</summary>
    public string PublicKey { get; set; } = "";
    /// <summary>Protected base64url 32-byte P-256 private scalar, encrypted by ASP.NET Core Data Protection.</summary>
    public string ProtectedPrivateKey { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}
