namespace Meshstead.Tools.Git;

/// <summary>
/// The operation a brokered request carries: what the credential-use audit aggregates by. Stored as its number, so a new one goes at the
/// end.
/// </summary>
public enum GitOperation
{
    /// <summary>clone/fetch/pull over <c>git-upload-pack</c>.</summary>
    Fetch,

    /// <summary>push over <c>git-receive-pack</c>.</summary>
    Push,

    /// <summary>A <c>GET</c> or <c>HEAD</c> of the provider's API.</summary>
    ApiRead,

    /// <summary>Any other method of the provider's API.</summary>
    ApiWrite,

    /// <summary>The API's GraphQL endpoint: one word, read or write, because the core reads no body.</summary>
    GraphQl,
}
