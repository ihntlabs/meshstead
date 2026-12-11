using JasperFx;
using Marten;
using Meshstead.Orgs;
using Meshstead.Sandbox.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Meshstead.Messages;
using Wolverine;

namespace Meshstead.Tools;

/// <summary>A workspace in the sandbox: its key there, and the scope of what is in it (who may see and approve).</summary>
public sealed record Workspace(string Key, Scope Scope);

/// <summary>
/// Which workspace a turn's commands run in, and the steps every sandbox tool takes around its call. A persistent
/// workspace per person per agent when the turn speaks to one person; the room's when it speaks to a group (main §4).
/// The workspace comes from the turn alone: no argument a model sends can name one.
/// <para>
/// A changing tool calls <see cref="NoteChangeAsync"/>, then the sandbox, then (however the call to it ends)
/// <see cref="NoteCallEndedAsync"/>.
/// </para>
/// </summary>
public static class Workspaces
{
    /// <summary>What a changing call answers when its speaker is not in the org as it is now.</summary>
    public const string NotInOrgRefusal = "Only people in this organization can use the workspace.";

    /// <summary>
    /// The speaker's own workspace for this agent when the turn's home scope is a person (<see cref="ListStore.HomeScope"/>),
    /// otherwise the shared room's single workspace.
    /// </summary>
    public static Workspace For(TurnContext ctx)
    {
        if (TryOverride(ctx) is { } overridden)
            return overridden;
        return ListStore.HomeScope(ctx).Kind == ScopeKind.Person
            ? new Workspace(WorkspaceKey.ForPerson(ctx.Speaker.Value, ctx.Agent.Value), Scope.Person(ctx.Speaker))
            : new Workspace(WorkspaceKey.ForRoom(ctx.Room.Value), Scope.Room(ctx.Room));
    }

    private static Workspace? TryOverride(TurnContext ctx)
    {
        var key = ctx.WorkspaceKeyOverride;
        if (string.IsNullOrWhiteSpace(key) || !WorkspaceKey.IsValid(key))
            return null;

        if (WorkspaceKey.RoomOf(key) is { } roomId && roomId == ctx.Room.Value)
            return new Workspace(key, Scope.Room(new RoomId(roomId)));

        if (WorkspaceKey.PersonOf(key) is { } personId
            && personId == ctx.Speaker.Value
            && ctx.Audience.Count == 1
            && ctx.Audience.Contains(ctx.Speaker))
        {
            return new Workspace(key, Scope.Person(ctx.Speaker));
        }

        return null;
    }

    /// <summary>
    /// Resolves <paramref name="normalizedRelativePath"/> inside <see cref="TurnContext.WorkspaceSubdir"/> when set,
    /// strictly normalizing both via <see cref="SandboxPath.TryNormalize"/> to reject <c>..</c>, absolute paths, or escapes.
    /// <para>
    /// <strong>Security note:</strong> <see cref="TurnContext.WorkspaceSubdir"/> is workspace organization (e.g. a subagent's
    /// Git worktree), not a security isolation wall — shell commands run in the same sandbox workspace and can <c>cd ..</c>.
    /// </para>
    /// </summary>
    public static string ResolvePath(TurnContext ctx, string normalizedRelativePath)
    {
        if (!SandboxPath.TryNormalize(normalizedRelativePath, out var cleanPath, out var pathError))
            throw new ArgumentException(pathError, nameof(normalizedRelativePath));

        if (string.IsNullOrWhiteSpace(ctx.WorkspaceSubdir))
            return cleanPath;

        if (!SandboxPath.TryNormalize(ctx.WorkspaceSubdir, out var cleanSubdir, out var subdirError))
            throw new ArgumentException(subdirError, nameof(ctx));

        if (cleanSubdir == ".")
            return cleanPath;

        if (cleanPath == ".")
            return cleanSubdir;

        var combined = $"{cleanSubdir}/{cleanPath}";
        if (combined.Length > SandboxPath.MaxLength)
            throw new ArgumentException(SandboxPath.TooLong, nameof(normalizedRelativePath));

        return combined;
    }

    /// <summary>The workspace of a private room: its one person's with its one agent, or null when the room has neither.</summary>
    public static Workspace? TryOfPrivateRoom(IReadOnlyList<Guid> people, IReadOnlyList<string> agents) =>
        people.Count == 1 && agents.Count == 1
            ? new Workspace(WorkspaceKey.ForPerson(people[0], agents[0]), Scope.Person(new PersonId(people[0])))
            : null;

    /// <summary>Every workspace a room's chats run in: in a shared room, its single room workspace; in a private room, its single person-agent workspace if present.</summary>
    public static IReadOnlyList<Workspace> AllOfRoom(Guid roomId, bool shared, IReadOnlyList<Guid> people, IReadOnlyList<string> agents)
    {
        if (shared)
            return [new Workspace(WorkspaceKey.ForRoom(roomId), Scope.Room(new RoomId(roomId)))];
        return TryOfPrivateRoom(people, agents) is { } w ? [w] : [];
    }

    /// <summary>
    /// Declines a changing call when the speaker is not in the org as it is now, so no card asks anyone to approve what can't
    /// run. Null otherwise.
    /// </summary>
    public static async Task<ApprovalNeed?> GuardAsync(TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var org = await services.GetRequiredService<IOrgSnapshotSource>().GetAsync(ctx.Org, ct);
        return org.People.ContainsKey(ctx.Speaker) ? null : ApprovalNeed.Fails(NotInOrgRefusal);
    }

    /// <summary>What a changing call answers when its turn's checkpoint record can't be written: the change is not made.</summary>
    public const string CheckpointRecordFailedText = "The undo record couldn't be written, so nothing was changed.";

    /// <summary>What a changing call of a turn that has already ended answers: the change is not made.</summary>
    public const string TurnEndedText = "This reply has already ended, so nothing was changed.";

    /// <summary>
    /// Records, before the sandbox is called, that this call of the turn is changing the workspace
    /// (<see cref="CheckpointStore.NoteChangeAsync"/>): a change nobody can see in the undo list must not happen. When the
    /// record can't be written this throws a <see cref="WorkspaceRecordException"/> saying
    /// <see cref="CheckpointRecordFailedText"/>, or <see cref="TurnEndedText"/> when the turn's end was already seen, and
    /// the change is not made. True when this is the turn's first change, which <see cref="NoteCallEndedAsync"/> is then
    /// told. Every call that got past this must reach <see cref="NoteCallEndedAsync"/>, however it ends.
    /// </summary>
    public static async Task<bool> NoteChangeAsync(TurnContext ctx, Workspace workspace, IServiceProvider services, CancellationToken ct)
    {
        try
        {
            return await services.GetRequiredService<CheckpointStore>().NoteChangeAsync(ctx, workspace, CallId(services), ct);
        }
        catch (TurnEndedException e)
        {
            throw new WorkspaceRecordException(TurnEndedText, e);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new WorkspaceRecordException(CheckpointRecordFailedText, e);
        }
    }

    /// <summary>
    /// Records that this call is done with the sandbox, and what became of the turn's undo point (<paramref name="state"/>
    /// null when no answer came back) (<see cref="CheckpointStore.NoteCallEndedAsync"/>).
    /// When it was the last call under way of a turn that has ended, asks for the turn's files to be measured
    /// (<see cref="SettleCheckpoint"/>). The change has been made whatever happens here: a failure is logged with the turn's
    /// id and the call carries on. The record then stays as it was, which is never measured as unchanged.
    /// </summary>
    public static async Task NoteCallEndedAsync(TurnContext ctx, Workspace workspace, CheckpointState? state, bool firstChange,
        IServiceProvider services)
    {
        try
        {
            // Not the call's token: the change has been made, and what became of its undo point must be kept.
            var outboxEnrolled = false;
            var checkpoints = services.GetRequiredService<CheckpointStore>();
            var settle = new SettleCheckpoint(ctx.Thread.Value, ctx.Turn.Value);
            var shouldSettle = await checkpoints.NoteCallEndedAsync(
                ctx.Turn.Value,
                CallId(services),
                state,
                firstChange,
                CancellationToken.None,
                services.GetService<IServiceScopeFactory>() is { } scopeFactory
                    ? async session =>
                    {
                        await using var outboxScope = scopeFactory.CreateAsyncScope();
                        if (outboxScope.ServiceProvider.GetService<Wolverine.Marten.IMartenOutbox>() is { } outbox)
                        {
                            outbox.Enroll(session);
                            await outbox.PublishAsync(settle);
                            outboxEnrolled = true;
                        }
                    }
                    : null);
            if (shouldSettle && !outboxEnrolled)
                await services.GetRequiredService<IMessageBus>().PublishAsync(settle);
        }
        catch (Exception e)
        {
            services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(Workspaces))
                .LogError(e, "The end of a call of turn {TurnId} could not be recorded", ctx.Turn.Value);
        }
    }

    private static string CallId(IServiceProvider services) => services.GetRequiredService<ToolCallScope>().CallId;

    /// <summary>
    /// Whether <paramref name="viewer"/> may read what is in the workspace (to download it), against <paramref name="org"/> as it
    /// is now: <see cref="VisibilityPolicy.CanSee"/> (which shows someone not in the org nothing) on its scope.
    /// </summary>
    public static bool ViewerMayRead(Workspace workspace, PersonId viewer, OrgSnapshot org) =>
        VisibilityPolicy.CanSee(viewer, Visibility.Of(workspace.Scope), org);
}

/// <summary>
/// A workspace record operation failed. Its message is one of <see cref="Workspaces"/>' fixed sentences,
/// which the tool's failed answer carries; what the store said is the inner exception, for the log only.
/// </summary>
public sealed class WorkspaceRecordException(string message, Exception inner) : Exception(message, inner);
