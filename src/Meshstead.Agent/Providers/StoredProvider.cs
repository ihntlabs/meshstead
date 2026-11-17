using Meshstead.Secrets;

namespace Meshstead.Providers;

/// <summary>
/// A model provider an admin entered in the app. <see cref="Id"/> is the provider's name. The key is kept
/// only in encrypted form; a provider of the same name in the server's configuration wins over this one.
/// </summary>
public sealed class StoredProvider
{
    /// <summary>The provider's name, such as <c>deepseek</c>.</summary>
    public string Id { get; set; } = "";
    public Guid OrgId { get; set; }
    public string Kind { get; set; } = ProviderKinds.OpenAiCompatible;
    public string? BaseUrl { get; set; }
    /// <summary>The API key, encrypted by <see cref="ISecretProtector"/>. Never the key itself.</summary>
    public string? ProtectedKey { get; set; }
    /// <summary>The key's last four characters, kept only for keys of 12 characters or more.</summary>
    public string? KeyLast4 { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    /// <summary>The person who last saved this provider.</summary>
    public Guid UpdatedBy { get; set; }
}
