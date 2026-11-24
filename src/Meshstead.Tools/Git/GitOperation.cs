namespace Meshstead.Tools.Git;

/// <summary>The smart-HTTP operation a brokered request carries: what the credential-use audit aggregates by.</summary>
public enum GitOperation
{
    /// <summary>clone/fetch/pull over <c>git-upload-pack</c>.</summary>
    Fetch,

    /// <summary>push over <c>git-receive-pack</c>.</summary>
    Push,
}
