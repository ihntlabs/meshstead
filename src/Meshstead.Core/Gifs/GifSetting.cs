namespace Meshstead.Gifs;

/// <summary>
/// Organization-wide KLIPY GIF capability setting. Stored one per organization with <see cref="Id"/> set to the org's id.
/// </summary>
public sealed class GifSetting
{
    public Guid Id { get; set; }

    public bool Enabled { get; set; }

    public string? ProtectedKey { get; set; }

    public string? KeyLast4 { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public Guid UpdatedBy { get; set; }

    public bool HasKey => !string.IsNullOrEmpty(ProtectedKey);
}
