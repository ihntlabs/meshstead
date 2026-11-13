using System.Security.Claims;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Web.Auth;

namespace Meshstead.Web.Chat;

/// <summary>A later turn an undo would take with it: whose it was, which agent made it, and when.</summary>
public sealed record AlsoUndone(Guid TurnId, string Person, string Agent, DateTimeOffset CreatedAt);

/// <summary>
/// A turn's changes to a workspace as the caller sees them. <see cref="AlsoUndoes"/> names the later turns an undo would
/// take with it, before anyone presses anything: those from threads the caller can see now. <see cref="OtherChanges"/>
/// counts the rest, which are not described. <see cref="WhyNot"/> is set when there is an undo point and the only thing
/// stopping the caller is someone else's later changes. <see cref="ChangedFiles"/> is true only when the turn's files were
/// measured and found changed; false when that is not known (it ran commands, and may have changed files). A turn measured
/// as changing nothing is not listed at all.
/// </summary>
public sealed record CheckpointView(Guid TurnId, string Agent, DateTimeOffset CreatedAt, bool Undone, bool CanUndo, bool CanRedo,
    AlsoUndone[] AlsoUndoes, int OtherChanges, string? WhyNot, bool ChangedFiles)
{
    public static CheckpointView For(CheckpointInfo info, IReadOnlyDictionary<Guid, string> names)
    {
        var c = info.Checkpoint;
        var undone = c.UndoneAt is not null;
        return new CheckpointView(c.TurnId, c.Agent, c.CreatedAt, undone,
            CanUndo: !undone && info.Undo.Allowed && c.UndoPoint == UndoPoint.Ready,
            info.CanRedo,
            undone ? [] : [.. info.Shown.Select(l => new AlsoUndone(l.TurnId, CheckpointAnswers.NameOf(l.Speaker, names), l.Agent, l.CreatedAt))],
            undone ? 0 : info.Hidden,
            !undone && c.UndoPoint == UndoPoint.Ready && info.Undo.InTheWay.Count > 0 ? CheckpointAnswers.InTheWay(info.Undo.InTheWay, names) : null,
            ChangedFiles: c.Changes == FileChanges.Changed);
    }
}

/// <summary>What the undo and redo endpoints share: who is asking, which turns are still going, and the answer's words.</summary>
internal static class CheckpointAnswers
{
    public const string BusyUnseen = "Something is still changing these files.";
    public const string Gone = "That undo point is no longer kept.";

    /// <summary>Why a member can't undo past later changes asked for by others: the people, by name, joined with "and".</summary>
    public static string InTheWay(IEnumerable<Guid> people, IReadOnlyDictionary<Guid, string> names) =>
        $"This would also undo changes {string.Join(" and ", people.Select(p => NameOf(p, names)))} asked for later. "
        + "An admin in this room can undo it, or they can undo theirs first.";

    public static string NameOf(Guid person, IReadOnlyDictionary<Guid, string> names) => names.GetValueOrDefault(person, "Someone");

    public static async Task<IReadOnlyDictionary<Guid, string>> NamesAsync(IQuerySession session, Guid org, CancellationToken ct) =>
        (await session.Query<Person>().Where(p => p.OrgId == org).ToListAsync(ct)).ToDictionary(p => p.Id, p => p.DisplayName);

    /// <summary>
    /// Undo or redo, for a caller in the thread's room (404 otherwise). Which turns are still going (started, or waiting for
    /// an approval) is read here, from their turn records, which the store may not read; the store asks once it holds the
    /// workspace.
    /// </summary>
    public static async Task<IResult> AnswerAsync(Guid threadId, Guid turnId, ClaimsPrincipal user, IQuerySession session,
        CheckpointStore checkpoints, bool redo, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        if (await session.MemberThreadAsync(threadId, caller, ct) is not var (thread, room)) return Results.NotFound();
        // Undo and redo change the workspace: a write, and an archived room takes none (restore it first).
        if (room.Archived) return RoomAccess.ArchivedRefusal();

        RunningTurns running = async (turns, token) => turns.Count == 0
            ? new HashSet<Guid>()
            : (await session.LoadManyAsync<TurnRecord>(token, turns))
                .Where(t => t.Status is TurnStatus.Started or TurnStatus.AwaitingApproval)
                .Select(t => t.Id)
                .ToHashSet();

        var me = new PersonId(caller.Id);
        var answer = redo
            ? await checkpoints.RedoAsync(threadId, turnId, me, running, ct)
            : await checkpoints.UndoAsync(threadId, turnId, me, running, ct);

        return answer.Outcome switch
        {
            UndoOutcome.Done => Results.NoContent(),
            UndoOutcome.NotAllowed when answer.InTheWay is { Count: > 0 } people =>
                Problem(StatusCodes.Status403Forbidden, InTheWay(people, await NamesAsync(session, thread.OrgId, ct))),
            UndoOutcome.NotAllowed => answer.Message is { } why
                ? Problem(StatusCodes.Status403Forbidden, why)
                : Results.StatusCode(StatusCodes.Status403Forbidden),
            UndoOutcome.Busy => Problem(StatusCodes.Status409Conflict, await BusyTitleAsync(answer.Blocker, session, thread.OrgId, ct)),
            UndoOutcome.Gone => Problem(StatusCodes.Status410Gone, answer.Message ?? Gone),
            UndoOutcome.Unavailable => Problem(StatusCodes.Status503ServiceUnavailable, answer.Message ?? SandboxClient.CantBeReached),
            _ => Results.NotFound(),
        };
    }

    private static IResult Problem(int status, string title) => Results.Problem(title: title, statusCode: status);

    /// <summary>Whose turn, in which thread, is still running: the store names one only when the caller may be told of it.</summary>
    private static async Task<string> BusyTitleAsync(WorkspaceCheckpoint? blocker, IQuerySession session, Guid org, CancellationToken ct)
    {
        if (blocker is null) return BusyUnseen;
        var title = (await session.LoadAsync<ConversationThread>(blocker.ThreadId, ct))?.Title;
        if (string.IsNullOrWhiteSpace(title)) return BusyUnseen;
        return $"{NameOf(blocker.Speaker, await NamesAsync(session, org, ct))}'s turn in \"{title}\" is still running.";
    }
}
