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
/// The order of the steps is fixed. A changing tool calls <see cref="TaintAsync"/>, then <see cref="NoteChangeAsync"/>,
/// then the sandbox, then (however the call to it ends) <see cref="NoteCallEndedAsync"/>, then <see cref="VisibilityAsync"/> for its result. A reading
/// tool calls the sandbox, then <see cref="VisibilityAsync"/>. The visibility is always read after the sandbox call. An
/// undo or restore never touches the taint: what a workspace has been given stays given.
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

    /// <summary>What a changing call answers when the workspace's record can't be updated before it: the change is not made.</summary>
    public const string TaintFailedText = "The workspace's record couldn't be updated, so nothing was changed.";

    /// <summary>What a changing call answers when the workspace's record can't be read before it: nothing is run.</summary>
    public const string NothingRunText = "The workspace's record couldn't be read, so nothing was run.";

    /// <summary>What a call answers when the workspace's record can't be read: what came back is not shown.</summary>
    public const string ReadFailedText = "The workspace's record couldn't be read, so the result isn't shown.";

    public const string GuestText = "These files were written when no guest was in the room, so they can't be used while a guest is here.";

    /// <summary>
    /// The speaker's own workspace for this agent when the turn's home scope is a person (<see cref="ListStore.HomeScope"/>),
    /// otherwise the room's.
    /// </summary>
    public static Workspace For(TurnContext ctx) => ListStore.HomeScope(ctx).Kind == ScopeKind.Person
        ? new Workspace(WorkspaceKey.ForPerson(ctx.Speaker.Value, ctx.Agent.Value), Scope.Person(ctx.Speaker))
        : new Workspace(WorkspaceKey.ForRoom(ctx.Room.Value), Scope.Room(ctx.Room));

    /// <summary>
    /// The workspace a room's chats run in when it is cleared with the room or a chat of it: a shared room's own; for a private
    /// room, its one person's with its one agent. It takes the room's fields, not the room: this module never sees
    /// <c>Meshstead.Rooms</c>. A private room without exactly one person and one agent throws (<see cref="TryOfRoom"/> does not).
    /// </summary>
    public static Workspace OfRoom(Guid roomId, bool shared, IReadOnlyList<Guid> people, IReadOnlyList<string> agents) =>
        TryOfRoom(roomId, shared, people, agents)
        ?? throw new InvalidOperationException($"Private room {roomId} does not have exactly one person and one agent.");

    /// <summary>As <see cref="OfRoom"/>, but null for a private room without exactly one person and one agent.</summary>
    public static Workspace? TryOfRoom(Guid roomId, bool shared, IReadOnlyList<Guid> people, IReadOnlyList<string> agents)
    {
        if (shared) return new Workspace(WorkspaceKey.ForRoom(roomId), Scope.Room(new RoomId(roomId)));
        if (people.Count != 1 || agents.Count != 1) return null;
        return new Workspace(WorkspaceKey.ForPerson(people[0], agents[0]), Scope.Person(new PersonId(people[0])));
    }

    /// <summary>
    /// Declines a changing call when the speaker is a guest in the org as it is now, or is not in it at all; and when
    /// a guest is listening and the workspace's files were written without one (<see cref="GuestText"/>), so no card asks
    /// anyone to approve what can't run. A record that can't be read declines it with <see cref="NothingRunText"/>.
    /// Null otherwise.
    /// </summary>
    public static async Task<ApprovalNeed?> GuardAsync(TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var org = await services.GetRequiredService<IOrgSnapshotSource>().GetAsync(ctx.Org, ct);
        if (!org.People.TryGetValue(ctx.Speaker, out var role) || role == OrgRole.Guest) return ApprovalNeed.Fails(GuestRefusal);
        try
        {
            return await GuestBlockedBeforeChangeAsync(For(ctx), services, ct) ? ApprovalNeed.Fails(GuestText) : null;
        }
        catch (WorkspaceRecordException e)
        {
            return ApprovalNeed.Fails(e.Message);
        }
    }

    /// <summary>How many times a taint write is tried against other writers before the call fails (and its change is not made).</summary>
    public const int TaintAttempts = 10;

    private static readonly IReadOnlySet<PersonId> NoShares = new HashSet<PersonId>();

    /// <summary>
    /// Marks the workspace as holding what this call's turn has read (<see cref="ToolCallScope.SourceTags"/>), and as
    /// written without a guest when its audience holds none. Called by a changing tool before the sandbox. Only ever adds.
    /// A conflict with another call doing the same is retried from a fresh read; when it can't be written, this throws a
    /// <see cref="WorkspaceRecordException"/> saying <see cref="TaintFailedText"/>, and the change is not made.
    /// </summary>
    public static async Task TaintAsync(Workspace workspace, IServiceProvider services, CancellationToken ct)
    {
        try
        {
            await AddTaintAsync(workspace, services, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The store's own words name the record and its key: the model is given a fixed sentence instead.
            throw new WorkspaceRecordException(TaintFailedText, e);
        }
    }

    private static async Task AddTaintAsync(Workspace workspace, IServiceProvider services, CancellationToken ct)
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
    /// Records that this call is done with the sandbox, and what became of the turn's undo point and the files' fingerprint
    /// as it was made (<paramref name="state"/> null when no answer came back) (<see cref="CheckpointStore.NoteCallEndedAsync"/>).
    /// When it was the last call under way of a turn that has ended, asks for the turn's files to be measured
    /// (<see cref="SettleCheckpoint"/>). The change has been made whatever happens here: a failure is logged with the turn's
    /// id and the call carries on. The record then stays as it was, which is never measured as unchanged.
    /// </summary>
    public static async Task NoteCallEndedAsync(TurnContext ctx, Workspace workspace, CheckpointState? state, bool firstChange,
        string? fingerprint, IServiceProvider services)
    {
        try
        {
            // Not the call's token: the change has been made, and what became of its undo point must be kept.
            if (await services.GetRequiredService<CheckpointStore>().NoteCallEndedAsync(ctx.Turn.Value, CallId(services), state, firstChange,
                    fingerprint, CancellationToken.None))
                await services.GetRequiredService<IMessageBus>().PublishAsync(new SettleCheckpoint(ctx.Thread.Value, ctx.Turn.Value));
        }
        catch (Exception e)
        {
            services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(Workspaces))
                .LogError(e, "The end of a call of turn {TurnId} could not be recorded", ctx.Turn.Value);
        }
    }

    private static string CallId(IServiceProvider services) => services.GetRequiredService<ToolCallScope>().CallId;

    /// <summary>
    /// Who may see what came out of the workspace: its scope, and the tags of everything written into it as they are now.
    /// Read after the sandbox call, on every path. A record that can't be read throws a <see cref="WorkspaceRecordException"/>
    /// saying <see cref="ReadFailedText"/>: nothing is shown without its visibility.
    /// </summary>
    public static async Task<Visibility> VisibilityAsync(Workspace workspace, IServiceProvider services, CancellationToken ct)
    {
        var taint = await LoadAsync(workspace, services, ct);
        return taint is null || taint.Tags.Count == 0
            ? Visibility.Of(workspace.Scope)
            : new Visibility(workspace.Scope, taint.Tags.ToHashSet(StringComparer.Ordinal), NoShares, false);
    }

    /// <summary>
    /// Whether <paramref name="viewer"/> may read what is in the workspace (to download it), against <paramref name="org"/> as it
    /// is now: never a guest, who can't use a workspace; never when its record can't be read; otherwise
    /// <see cref="VisibilityPolicy.CanSee"/> on its scope and the tags of everything written into it, as
    /// <see cref="VisibilityAsync"/> reads them. A workspace nothing was ever written to has no record and only its scope.
    /// A record that can't be read is logged (<paramref name="logger"/>, required so that none goes unseen: the workspace's key and the kind of failure, nothing else).
    /// </summary>
    public static async Task<bool> ViewerMayReadAsync(Workspace workspace, PersonId viewer, OrgSnapshot org, IQuerySession query, CancellationToken ct,
        ILogger logger)
    {
        if (!org.People.TryGetValue(viewer, out var role) || role == OrgRole.Guest) return false;
        WorkspaceTaint? taint;
        try
        {
            taint = await query.LoadAsync<WorkspaceTaint>(workspace.Key, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // What can't be told is not shown. The key names the workspace by ids only; the store's own words are not logged.
            logger.LogWarning("The record of workspace {Workspace} could not be read ({Failure}), so it is treated as not readable", workspace.Key, e.GetType().Name);
            return false;
        }
        var tags = taint is null ? new HashSet<string>() : taint.Tags.ToHashSet(StringComparer.Ordinal);
        return VisibilityPolicy.CanSee(viewer, new Visibility(workspace.Scope, tags, NoShares, false), org);
    }

    /// <summary>
    /// True when this call's audience holds a guest and the workspace holds files written by a turn that had none. Every
    /// sandbox tool checks it first and then answers <see cref="GuestText"/> without asking the sandbox, changing or not.
    /// It checks again after the sandbox call, for a write that landed meanwhile, and then gives <see cref="GuestText"/>
    /// instead of what came back (a changing call has then still run).
    /// </summary>
    public static async Task<bool> GuestBlockedAsync(Workspace workspace, IServiceProvider services, CancellationToken ct) =>
        await GuestBlockedAsync(workspace, services, ReadFailedText, ct);

    /// <summary>
    /// True when the workspace holds files written by a turn that had no guest (the fact <see cref="GuestBlockedAsync(Workspace, IServiceProvider, CancellationToken)"/>
    /// checks against a guest audience), whoever this call's audience is. <c>share_file</c> marks its part with it, so a guest who
    /// joins later is not shown the file either. A record that can't be read throws a <see cref="WorkspaceRecordException"/>
    /// saying <see cref="ReadFailedText"/>.
    /// </summary>
    public static async Task<bool> WrittenWithoutGuestAsync(Workspace workspace, IServiceProvider services, CancellationToken ct) =>
        (await LoadAsync(workspace, services, ct))?.WrittenWithoutGuest == true;

    /// <summary>
    /// <see cref="GuestBlockedAsync(Workspace, IServiceProvider, CancellationToken)"/>, checked by a changing tool before
    /// anything runs (and before an approval is asked for): a record that can't be read says <see cref="NothingRunText"/>.
    /// </summary>
    public static Task<bool> GuestBlockedBeforeChangeAsync(Workspace workspace, IServiceProvider services, CancellationToken ct) =>
        GuestBlockedAsync(workspace, services, NothingRunText, ct);

    private static async Task<bool> GuestBlockedAsync(Workspace workspace, IServiceProvider services, string failure, CancellationToken ct) =>
        services.GetRequiredService<ToolCallScope>().AudienceHasGuest
        && (await LoadAsync(workspace, services, ct, failure))?.WrittenWithoutGuest == true;

    private static async Task<WorkspaceTaint?> LoadAsync(Workspace workspace, IServiceProvider services, CancellationToken ct,
        string failure = ReadFailedText)
    {
        try
        {
            await using var query = services.GetRequiredService<IDocumentStore>().QuerySession();
            return await query.LoadAsync<WorkspaceTaint>(workspace.Key, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new WorkspaceRecordException(failure, e);
        }
    }
}

/// <summary>
/// The workspace's record (<see cref="WorkspaceTaint"/>) could not be read or written. Its message is one of
/// <see cref="Workspaces"/>' fixed sentences, which the tool's failed answer carries; what the store said is the inner
/// exception, for the log only.
/// </summary>
public sealed class WorkspaceRecordException(string message, Exception inner) : Exception(message, inner);
