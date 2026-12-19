using Marten.Schema;

namespace Meshstead.BrowserProfiles;

/// <summary>
/// Stored scope kind numbers never change (persisted in Marten JSONB).
/// Only two durable scopes exist: a person's private 1:1 chat with one agent, or a single private scheduled job.
/// Shared rooms, direct chats, and shared-room jobs are hard-denied.
/// </summary>
public enum BrowserProfileScopeKind
{
    Personal = 0,
    Job = 1,
}

/// <summary>Hard bounds on durable browser profiles and recorded workflow captures.</summary>
public static class BrowserProfileLimits
{
    public const int MaxStorageStateBytes = 512 * 1024;
    public const int MaxDomains = 50;
    public const int MaxRecordedSteps = 60;
    public const int MaxRecordedValueChars = 200;
}

/// <summary>
/// Metadata-only Marten document for a durable scoped Chromium browser profile.
/// Holds zero cookies, tokens, or localStorage values; encrypted Playwright <c>storageState</c> JSON lives in a
/// paired <c>SecretBlob</c> referenced by <see cref="SecretBlobId"/> and bound via <c>SecretBinding</c> AAD.
/// </summary>
public sealed class BrowserProfile
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid Owner { get; set; }
    public BrowserProfileScopeKind ScopeKind { get; set; } = BrowserProfileScopeKind.Personal;
    public string ScopeKey { get; set; } = "";
    public string? AgentId { get; set; }
    public Guid? JobId { get; set; }
    public Guid SecretBlobId { get; set; }
    public List<string> Domains { get; set; } = [];
    public int CookieCount { get; set; }
    public int OriginCount { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset LastUsedAt { get; set; }

    [Version]
    public Guid Version { get; set; }
}

/// <summary>
/// Validated durable browser profile scope used to key both Marten storage and the isolated per-scope
/// <c>playwright-mcp</c> daemon slug inside a sandbox workspace.
/// </summary>
public sealed record BrowserProfileScope(
    Guid OrgId,
    Guid Owner,
    BrowserProfileScopeKind ScopeKind,
    string AgentId,
    Guid? JobId)
{
    public static BrowserProfileScope Personal(Guid orgId, Guid owner, string agentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        return new(orgId, owner, BrowserProfileScopeKind.Personal, agentId.Trim(), null);
    }

    public static BrowserProfileScope Job(Guid orgId, Guid owner, string agentId, Guid jobId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        if (jobId == Guid.Empty)
            throw new ArgumentException("JobId must not be empty for a job browser profile scope.", nameof(jobId));
        return new(orgId, owner, BrowserProfileScopeKind.Job, agentId.Trim(), jobId);
    }

    public string ScopeKey => ScopeKind switch
    {
        BrowserProfileScopeKind.Personal => $"p:{Owner:N}:{AgentId}",
        BrowserProfileScopeKind.Job => JobId is { } jid && jid != Guid.Empty
            ? $"j:{jid:N}"
            : throw new InvalidOperationException("JobId is required for a job browser profile scope."),
        _ => throw new ArgumentOutOfRangeException(nameof(ScopeKind), ScopeKind, "Unknown browser profile scope kind."),
    };

    /// <summary>
    /// Deterministic MCP server slug ensuring ephemeral, personal 1:1, and individual private job browser sessions
    /// each get an isolated Chromium <c>BrowserContext</c> even when sharing a <c>p-{speaker}-{agent}</c> workspace.
    /// </summary>
    public string ServerSlug => ScopeKind switch
    {
        BrowserProfileScopeKind.Personal => $"builtin_browser_p_{Owner:N}_{AgentId}",
        BrowserProfileScopeKind.Job => JobId is { } jid && jid != Guid.Empty
            ? $"builtin_browser_j_{jid:N}"
            : throw new InvalidOperationException("JobId is required for a job browser profile scope."),
        _ => throw new ArgumentOutOfRangeException(nameof(ScopeKind), ScopeKind, "Unknown browser profile scope kind."),
    };
}
