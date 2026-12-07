namespace Meshstead.ApiKeys;

public static class ApiKeyScopes
{
    public const string Chat = "chat";
    public const string Admin = "admin";
}

/// <summary>
/// A personal bearer API key (<c>msk_...</c>) belonging to a single <see cref="Orgs.Person"/> in an org.
/// Only the SHA-256 hash and a short display prefix are stored; the raw key is returned once at creation.
/// </summary>
public sealed class PersonalApiKey
{
    public const int MaxNameLength = 100;
    public const int MaxActiveKeysPerPerson = 50;

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid PersonId { get; set; }
    public string Name { get; set; } = "";
    public string KeyPrefix { get; set; } = "";
    public string KeyHash { get; set; } = "";
    public string? DefaultAgentId { get; set; }
    public List<string> Scopes { get; set; } = [ApiKeyScopes.Chat];
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }

    public bool HasScope(string scope) =>
        Scopes is { Count: > 0 } && Scopes.Contains(scope, StringComparer.OrdinalIgnoreCase);
}
