using Meshstead.Tools;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.ErrorHandling;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Web.Lifecycle;

/// <summary>
/// Delete these checkpoints' files in the workspace. Published, one per workspace, by <see cref="DeleteThreadHandler"/> (the
/// chat's erase, in the commit that drops its checkpoint records, and again by the sweep after it). Safe to run again.
/// </summary>
[MessageIdentity("meshstead.workspace.remove-checkpoints.v1")]
public sealed record RemoveCheckpointFiles(string Workspace, List<string> Ids);

/// <summary>
/// Delete the workspace: its container, its files and its checkpoints. Published when a room or a chat that owned it is
/// gone. Safe to run again, and sent again when it must be: a second delete of a workspace that is not there succeeds, and
/// removes the empty one a usage call racing the first may have made.
/// </summary>
[MessageIdentity("meshstead.workspace.remove.v1")]
public sealed record RemoveWorkspace(string Workspace);

/// <summary>
/// Stop the workspace's container (its files stay): the sandbox removes it. Tried once. When the sandbox does not answer, a container
/// that is not kept is removed by the idle reaper anyway; a kept machine (a person's, a room's) is put to sleep and keeps its layer
/// until its next command (made again under the flag then) or until its workspace is deleted. A machine asleep runs nothing.
/// </summary>
[MessageIdentity("meshstead.workspace.stop.v1")]
public sealed record StopWorkspace(string Workspace);

/// <summary>What the two removals share: retried for a day while the sandbox can't be reached, then given up on loudly.</summary>
public static class WorkspaceRemoval
{
    /// <summary>The waits before each retry: 24 hours and 11 minutes in all. Then the message goes to the error queue.</summary>
    public static readonly TimeSpan[] Retries =
        [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10), TimeSpan.FromHours(1), TimeSpan.FromHours(6), TimeSpan.FromHours(17)];

    public static void Configure(HandlerChain chain) =>
        chain.OnException<SandboxUnavailableException>().ScheduleRetry(Retries);

    /// <summary>
    /// Runs <paramref name="remove"/>. A failure is rethrown for the retry policy; the last attempt's, which the policy sends to
    /// the error queue, is logged here first with the workspace's key, since nothing else says which workspace is left behind.
    /// </summary>
    public static async Task Run(string operation, string workspace, Envelope envelope, ILogger log, Func<Task> remove)
    {
        try
        {
            await remove();
        }
        catch (SandboxUnavailableException e) when (envelope.Attempts > Retries.Length)
        {
            log.LogError("{Operation} for workspace {Workspace} failed {Attempts} times over a day and was moved to the error queue; its files may remain: {Reason}",
                operation, workspace, envelope.Attempts, e.Message);
            throw;
        }
    }
}

public static class RemoveCheckpointFilesHandler
{
    public static void Configure(HandlerChain chain) => WorkspaceRemoval.Configure(chain);

    public static Task Handle(RemoveCheckpointFiles m, ISandboxClient sandbox, Envelope envelope, ILogger<RemoveCheckpointFiles> log, CancellationToken ct) =>
        WorkspaceRemoval.Run("Removing checkpoint files", m.Workspace, envelope, log, () => sandbox.DeleteCheckpointsAsync(m.Workspace, m.Ids, ct));
}

public static class RemoveWorkspaceHandler
{
    public static void Configure(HandlerChain chain) => WorkspaceRemoval.Configure(chain);

    public static Task Handle(RemoveWorkspace m, ISandboxClient sandbox, Envelope envelope, ILogger<RemoveWorkspace> log, CancellationToken ct) =>
        WorkspaceRemoval.Run("Removing the workspace", m.Workspace, envelope, log, () => sandbox.DeleteWorkspaceAsync(m.Workspace, ct));
}

public static class StopWorkspaceHandler
{
    public static async Task Handle(StopWorkspace m, ISandboxClient sandbox, ILogger<StopWorkspace> log, CancellationToken ct)
    {
        try
        {
            await sandbox.StopAsync(m.Workspace, ct);
        }
        catch (SandboxUnavailableException e)
        {
            // Not retried: the sandbox's idle reaper stops the container on its own.
            log.LogWarning("Stopping workspace {Workspace} failed and will not be retried: {Reason}", m.Workspace, e.Message);
        }
    }
}
