using Meshstead.Circles;
using Meshstead.Sandbox.Protocol;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools;

/// <summary>A workspace in the sandbox: its key there, and the scope of what is in it (who may see and approve).</summary>
public sealed record Workspace(string Key, Scope Scope);

/// <summary>
/// Which workspace a turn's commands run in, and the steps every sandbox tool takes around its call. A persistent
/// workspace per person per agent when the turn speaks to one person; the room's when it speaks to a group (main §4).
/// The workspace comes from the turn alone: no argument a model sends can name one.
/// <para>
/// The order of the steps is fixed, so later tasks fill them in without changing any tool. A changing tool calls
/// <see cref="TaintAsync"/>, then the sandbox, then <see cref="NoteCheckpointAsync"/>, then <see cref="VisibilityAsync"/>
/// for its result. A reading tool calls the sandbox, then <see cref="VisibilityAsync"/>. The visibility is always read
/// after the sandbox call.
/// </para>
/// </summary>
public static class Workspaces
{
    public const string GuestRefusal = "Guests can't use the workspace.";

    /// <summary>
    /// The speaker's own workspace for this agent when the turn's home scope is a person (<see cref="ListStore.HomeScope"/>),
    /// otherwise the room's.
    /// </summary>
    public static Workspace For(TurnContext ctx) => ListStore.HomeScope(ctx).Kind == ScopeKind.Person
        ? new Workspace(WorkspaceKey.ForPerson(ctx.Speaker.Value, ctx.Agent.Value), Scope.Person(ctx.Speaker))
        : new Workspace(WorkspaceKey.ForRoom(ctx.Room.Value), Scope.Room(ctx.Room));

    /// <summary>
    /// Declines the call when the speaker is a guest in the circle as it is now, or is not in it at all. Null otherwise.
    /// </summary>
    public static async Task<ApprovalNeed?> GuardAsync(TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var circle = await services.GetRequiredService<ICircleSnapshotSource>().GetAsync(ctx.Circle, ct);
        return circle.People.TryGetValue(ctx.Speaker, out var role) && role != CircleRole.Guest
            ? null
            : ApprovalNeed.Fails(GuestRefusal);
    }

    /// <summary>Marks the workspace as holding what this turn has read, before a change to it (Task 12). Nothing yet.</summary>
    public static Task TaintAsync(Workspace workspace, IServiceProvider services, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Records what became of this turn's undo point, after a change (Task 13). Nothing yet.</summary>
    public static Task NoteCheckpointAsync(TurnContext ctx, Workspace workspace, CheckpointState state, IServiceProvider services,
        CancellationToken ct) => Task.CompletedTask;

    /// <summary>Who may see what came out of the workspace. Read after the sandbox call. For now, its scope alone (Task 12).</summary>
    public static Task<Visibility> VisibilityAsync(Workspace workspace, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult(Visibility.Of(workspace.Scope));
}
