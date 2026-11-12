using JasperFx;
using Marten;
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
/// <para>
/// What a workspace has been given follows what comes out of it (<see cref="WorkspaceTaint"/>): a changing call adds its
/// turn's tags before the sandbox runs, so a call that fails midway has over-tainted, never under; every result carries
/// the tags as they are after the sandbox call, so it carries the tags of anything it could have read even when another
/// turn's write lands in the middle. The guest half is the tools' own (<see cref="GuestBlockedAsync"/>), not the
/// visibility rule's. This class is the only code that reads or writes the taint.
/// </para>
/// </summary>
public static class Workspaces
{
    public const string GuestRefusal = "Guests can't use the workspace.";

    public const string GuestText = "These files were written when no guest was in the room, so they can't be used while a guest is here.";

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

    /// <summary>How many times a taint write is tried against other writers before the call fails (and its change is not made).</summary>
    public const int TaintAttempts = 10;

    private static readonly IReadOnlySet<PersonId> NoShares = new HashSet<PersonId>();

    /// <summary>
    /// Marks the workspace as holding what this call's turn has read (<see cref="ToolCallScope.SourceTags"/>), and as
    /// written without a guest when its audience holds none. Called by a changing tool before the sandbox. Only ever adds.
    /// A conflict with another call doing the same is retried from a fresh read; when it can't be written, this throws,
    /// and the change is not made.
    /// </summary>
    public static async Task TaintAsync(Workspace workspace, IServiceProvider services, CancellationToken ct)
    {
        var call = services.GetRequiredService<ToolCallScope>();
        var tags = call.SourceTags.Distinct(StringComparer.Ordinal).ToList();
        var withoutGuest = !call.AudienceHasGuest;
        var store = services.GetRequiredService<IDocumentStore>();

        for (var attempt = 1; ; attempt++)
        {
            await using var session = store.LightweightSession();
            var taint = await session.LoadAsync<WorkspaceTaint>(workspace.Key, ct);
            var added = tags.Where(t => taint?.Tags.Contains(t, StringComparer.Ordinal) != true).ToList();
            var marksNoGuest = withoutGuest && taint?.WrittenWithoutGuest != true;
            if (added.Count == 0 && !marksNoGuest) return;

            if (taint is null)
            {
                session.Insert(new WorkspaceTaint { Id = workspace.Key, Tags = [.. added.Order(StringComparer.Ordinal)], WrittenWithoutGuest = withoutGuest });
            }
            else
            {
                taint.Tags = [.. taint.Tags.Concat(added).Order(StringComparer.Ordinal)];
                taint.WrittenWithoutGuest |= withoutGuest;
                session.Update(taint);
            }

            try
            {
                await session.SaveChangesAsync(ct);
                return;
            }
            catch (Exception e) when (attempt < TaintAttempts && IsConflict(e))
            {
                // Another call wrote the taint between our read and our write: read it again and add to that.
            }
        }
    }

    private static bool IsConflict(Exception e) => e switch
    {
        ConcurrencyException or DocumentAlreadyExistsException => true,
        AggregateException a => a.InnerExceptions.All(IsConflict),
        _ => false,
    };

    /// <summary>Records what became of this turn's undo point, after a change (Task 13). Nothing yet.</summary>
    public static Task NoteCheckpointAsync(TurnContext ctx, Workspace workspace, CheckpointState state, IServiceProvider services,
        CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// Who may see what came out of the workspace: its scope, and the tags of everything written into it as they are now.
    /// Read after the sandbox call, on every path.
    /// </summary>
    public static async Task<Visibility> VisibilityAsync(Workspace workspace, IServiceProvider services, CancellationToken ct)
    {
        var taint = await LoadAsync(workspace, services, ct);
        return taint is null || taint.Tags.Count == 0
            ? Visibility.Of(workspace.Scope)
            : new Visibility(workspace.Scope, taint.Tags.ToHashSet(StringComparer.Ordinal), NoShares, false);
    }

    /// <summary>
    /// True when this call's audience holds a guest and the workspace holds files written by a turn that had none. A
    /// reading tool then answers <see cref="GuestText"/> without asking the sandbox; every tool checks again after the
    /// sandbox call, and then gives <see cref="GuestText"/> instead of what came back (a changing call has still run).
    /// </summary>
    public static async Task<bool> GuestBlockedAsync(Workspace workspace, IServiceProvider services, CancellationToken ct) =>
        services.GetRequiredService<ToolCallScope>().AudienceHasGuest
        && (await LoadAsync(workspace, services, ct))?.WrittenWithoutGuest == true;

    private static async Task<WorkspaceTaint?> LoadAsync(Workspace workspace, IServiceProvider services, CancellationToken ct)
    {
        await using var query = services.GetRequiredService<IDocumentStore>().QuerySession();
        return await query.LoadAsync<WorkspaceTaint>(workspace.Key, ct);
    }
}
