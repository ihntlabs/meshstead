using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meshstead.MailCalendar;

/// <summary>
/// Credentials sealed inside <see cref="Meshstead.Connections.SecretBlob"/> for a <see cref="MailCalAccount"/>. Never persisted in
/// plaintext and never returned in API views or tool results.
/// </summary>
public sealed record MailCalSecretPayload(
    string? Username = null,
    string? Password = null,
    string? BearerToken = null,
    string? RefreshToken = null,
    string? ClientId = null,
    string? ClientSecret = null,
    DateTimeOffset? TokenExpiresAt = null)
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string Serialize() => JsonSerializer.Serialize(this, JsonOpts);

    public static MailCalSecretPayload? TryDeserialize(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<MailCalSecretPayload>(json, JsonOpts);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Returns all secret strings held in this payload for <see cref="Meshstead.Secrets.IKnownSecrets"/> scrubbing.</summary>
    public IEnumerable<string> SecretValues()
    {
        if (!string.IsNullOrEmpty(Password)) yield return Password;
        if (!string.IsNullOrEmpty(BearerToken)) yield return BearerToken;
        if (!string.IsNullOrEmpty(RefreshToken)) yield return RefreshToken;
        if (!string.IsNullOrEmpty(ClientSecret)) yield return ClientSecret;
    }

    public bool HasAnyCredential() =>
        !string.IsNullOrEmpty(Password)
        || !string.IsNullOrEmpty(BearerToken)
        || !string.IsNullOrEmpty(RefreshToken);
}
