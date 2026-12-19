namespace Meshstead.WorkspaceBindings;

/// <summary>
/// Seam allowing <c>Meshstead.Agent</c> (which does not reference <c>Meshstead.Tools</c>)
/// to read a personal <see cref="WorkspaceBinding"/> through <c>WorkspaceBindingStore</c> without bypassing <c>ReadPathTests</c>.
/// </summary>
public interface IWorkspaceBindingReader
{
    Task<WorkspaceBinding?> GetAsync(Guid orgId, string workspaceKey, CancellationToken ct);
}

public sealed class NoWorkspaceBindingReader : IWorkspaceBindingReader
{
    public static readonly NoWorkspaceBindingReader Instance = new();

    public Task<WorkspaceBinding?> GetAsync(Guid orgId, string workspaceKey, CancellationToken ct) =>
        Task.FromResult<WorkspaceBinding?>(null);
}
