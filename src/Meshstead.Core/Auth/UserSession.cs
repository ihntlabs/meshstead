namespace Meshstead.Auth;

/// <summary>
/// A live browser sign-in session backed by the application cookie's <c>meshstead:sid</c> claim.
/// Revocation deletes the document; a missing or expired document causes cookie validation to reject the principal.
/// </summary>
public sealed class UserSession
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid PersonId { get; set; }
    public string SignInMethod { get; set; } = "pwd";
    public string DeviceLabel { get; set; } = "Web browser";
    public bool IsPersistent { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}
