using Marten.Schema;

namespace Meshstead.Agents;

/// <summary>
/// Persisted ACP session mapping for a personal bridged external CLI agent inside a single thread on one device.
/// Read only through <c>ExternalAgentSessionStore</c> (enforced by <c>ReadPathTests</c>).
/// </summary>
public sealed class ExternalAgentSession
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid OwnerPersonId { get; set; }
    public Guid ThreadId { get; set; }
    public string AgentId { get; set; } = "";
    public Guid DeviceId { get; set; }
    public string AcpSessionId { get; set; } = "";
    public string? WorkspaceRootAlias { get; set; }
    public string? A2aContextId { get; set; }
    public string? A2aLastTaskId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    [Version]
    public Guid Version { get; set; }
}

/// <summary>
/// Seam allowing <c>Meshstead.Agent</c>'s <c>RunExternalAgentTurnHandler</c> to load and upsert
/// <see cref="ExternalAgentSession"/> records without referencing <c>Meshstead.Tools</c> or bypassing <c>ExternalAgentSessionStore</c>.
/// </summary>
public interface IExternalAgentSessionAccess
{
    Task<ExternalAgentSession?> GetAsync(Guid orgId, Guid threadId, string agentId, Guid deviceId, CancellationToken ct);
    Task SaveAsync(ExternalAgentSession incoming, CancellationToken ct);
}

public sealed class NoExternalAgentSessionAccess : IExternalAgentSessionAccess
{
    public static readonly NoExternalAgentSessionAccess Instance = new();

    public Task<ExternalAgentSession?> GetAsync(Guid orgId, Guid threadId, string agentId, Guid deviceId, CancellationToken ct) =>
        Task.FromResult<ExternalAgentSession?>(null);

    public Task SaveAsync(ExternalAgentSession incoming, CancellationToken ct) =>
        Task.CompletedTask;
}
