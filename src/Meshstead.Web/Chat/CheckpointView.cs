using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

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
/// <para>
/// <see cref="Changes"/> and <see cref="ChangeCount"/> are the measured diff's first five entries (added, then modified,
/// then deleted, each by path) and its true count - filled only when the caller may read the workspace <em>as it is now</em>
/// (<see cref="Workspaces.ViewerMayRead"/>), never from the checkpoint's recorded scope alone: records the caller may not
/// read hide the names and the count, and never the undo affordance. Empty and zero for a fingerprint-era or unmeasured
/// record, which says only that commands ran.
/// </para>
/// </summary>
public sealed record CheckpointView(Guid TurnId, string Agent, DateTimeOffset CreatedAt, bool Undone, bool CanUndo, bool CanRedo,
    AlsoUndone[] AlsoUndoes, int OtherChanges, string? WhyNot, bool ChangedFiles, IReadOnlyList<TurnChange> Changes, int ChangeCount, string Group = "")
{
    public static CheckpointView For(CheckpointInfo info, IReadOnlyDictionary<Guid, string> names, bool includeDetails)
    {
        var c = info.Checkpoint;
        var undone = c.UndoneAt is not null;
        var filtered = c.TurnChanges is { } rawDiff ? ManifestDiff.FilterDotPaths(rawDiff) : null;
        var (changes, count) = includeDetails && filtered is not null ? (FirstFive(filtered), filtered.Total) : ([], 0);
        return new CheckpointView(c.TurnId, c.Agent, c.CreatedAt, undone,
            CanUndo: !undone && info.Undo.Allowed && c.UndoPoint == UndoPoint.Ready,
            info.CanRedo,
            undone ? [] : [.. info.Shown.Select(l => new AlsoUndone(l.TurnId, CheckpointAnswers.NameOf(l.Speaker, names), l.Agent, l.CreatedAt))],
            undone ? 0 : info.Hidden,
            !undone && c.UndoPoint == UndoPoint.Ready && info.Undo.InTheWay.Count > 0 ? CheckpointAnswers.InTheWay(info.Undo.InTheWay, names) : null,
            ChangedFiles: c.Changes == FileChanges.Changed,
            changes, count, WorkspaceGroup.Of(c.Workspace));
    }

    /// <summary>The first five of the diff: added, then modified, then deleted, each kind by path (<see cref="ManifestDiff.Between"/>'s order).</summary>
    private static IReadOnlyList<TurnChange> FirstFive(TurnChanges diff) =>
        diff.Added.Concat(diff.Modified).Concat(diff.Deleted).Take(5).ToList();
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
    /// The refusal both endpoints answer after their gate, before anything is read for the undo: undo and redo change the
    /// workspace, a write, and an archived room takes none (409, restore it first).
    /// </summary>
    public static ProblemDetails Writable(Room room) =>
        room.Archived ? Refusals.Conflict(RoomAccess.ArchivedTitle) : WolverineContinue.NoProblems;

    /// <summary>
    /// Undo or redo, for a caller the endpoint's <c>LoadAsync</c> let in (in the thread's room) in a room <see cref="Writable"/> let
    /// through. Which turns are still going (started, or waiting for an approval) is read here, from their turn records, which the
    /// store may not read; the store asks once it holds the workspace. The 403 and 404 with no words of their own carry the fixed RFC
    /// problem body, the same bytes as the gate's.
    /// </summary>
    // Idiom deviation: the verdict is decided inside the write (CheckpointStore, holding the workspace), so it cannot be a
    // Validate/Load ProblemDetails, and from the endpoint method a ProblemDetails would answer 200 (skill wolverine-http-return-types,
    // "Traps"). Default 2 of plan 2026-11-16-idiom-cleanup-2: keep IResult, with the shared refusal bytes for the bare 403/404
    // (Refusals through TypedResults.Problem). The titled answers keep their bytes. The rest of this helper is audit A H5 (Tier 3).
    public static async Task<IResult> AnswerAsync(Guid threadId, Guid turnId, Person caller, ConversationThread thread, IQuerySession session,
        CheckpointStore checkpoints, bool redo, CancellationToken ct)
    {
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
                : TypedResults.Problem(Refusals.Forbidden()),
            UndoOutcome.Busy => Problem(StatusCodes.Status409Conflict, await BusyTitleAsync(answer.Blocker, session, thread.OrgId, ct)),
            UndoOutcome.Gone => Problem(StatusCodes.Status410Gone, answer.Message ?? Gone),
            UndoOutcome.Unavailable => Problem(StatusCodes.Status503ServiceUnavailable, answer.Message ?? SandboxClient.CantBeReached),
            _ => TypedResults.Problem(Refusals.NotFound()),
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
