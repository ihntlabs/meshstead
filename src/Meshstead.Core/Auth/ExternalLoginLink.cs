namespace Meshstead.Auth;

/// <summary>
/// Links an external OIDC identity (<c>(OrgId, Issuer, Subject)</c>) to a <see cref="Meshstead.Orgs.Person"/>.
/// Unique index on <c>(OrgId, Issuer, Subject)</c>.
/// </summary>
public sealed class ExternalLoginLink
{
    public const string UniqueIndex = "idx_external_login_link_unique";

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid PersonId { get; set; }
    public string Issuer { get; set; } = "";
    public string Subject { get; set; } = "";
    public string? Email { get; set; }
    public string? DisplayName { get; set; }
    public DateTimeOffset LinkedAt { get; set; }
}
