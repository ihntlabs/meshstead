namespace Meshstead.Providers.ChatGpt;

/// <summary>
/// A linked ChatGPT account's tokens, one per <c>chatgpt-account</c> provider (<see cref="Id"/> is the provider's name).
/// Everything about the account is inside <see cref="Protected"/>, encrypted; only the ids and <see cref="NeedsSignIn"/>
/// are plain. At most one per org (a unique index on <see cref="OrgId"/>).
/// </summary>
public sealed class ChatGptAccountTokens
{
    public string Id { get; set; } = "";
    public Guid OrgId { get; set; }
    /// <summary>The tokens, account id, expiry, email and plan as JSON, encrypted by <c>ISecretProtector</c>.</summary>
    public string Protected { get; set; } = "";
    /// <summary>New on every save (sign-in or refresh), so it never repeats; a 401 names the revision that failed.</summary>
    public Guid Revision { get; set; }
    /// <summary>New on every sign-in only: reasoning is replayed only to the sign-in that produced it.</summary>
    public Guid SignIn { get; set; }
    /// <summary>OpenAI refused the refresh: an admin has to sign in again.</summary>
    public bool NeedsSignIn { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>What the Providers page shows about a linked account.</summary>
public sealed record ChatGptAccountView(string? Email, string? Plan, bool NeedsSignIn);
