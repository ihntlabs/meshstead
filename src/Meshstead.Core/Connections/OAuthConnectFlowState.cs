namespace Meshstead.Connections;

/// <summary>
/// Ephemeral (10-minute TTL) state for per-person/admin OAuth connect flows,
/// consumed atomically once on callback.
/// </summary>
public sealed class OAuthConnectFlowState
{
    public string Id { get; set; } = "";
    public Guid OrgId { get; set; }
    public Guid PersonId { get; set; }
    public string ProviderId { get; set; } = "";
    public string? CodeVerifier { get; set; }
    public string CorrelationToken { get; set; } = "";
    public string ReturnUrl { get; set; } = "/settings/integrations";
    public DateTimeOffset ExpiresAt { get; set; }
    public Dictionary<string, string> Metadata { get; set; } = new(StringComparer.Ordinal);
}
