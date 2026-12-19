using Marten;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class GrantApprovalEndpoint
{
    public const string ModeTitle = "The mode is once, turn or always.";

    /// <summary>
    /// The request's own check, before the gate, as it always came: a 400 for a <paramref name="mode"/> that is not <c>once</c>
    /// (or absent), <c>turn</c> or <c>always</c>. It reads nothing and says nothing about the chat.
    /// </summary>
    // Declared before LoadAsync on purpose: Wolverine runs a class's before-methods in declaration order, and this check came before
    // the member gate when both lived in the method, so a bad mode is a 400 for anyone signed in, in the room or not. It takes only the
    // query value (never the loaded room), so it does not need the gate to have run (template note 18 is about a Validate that does).
    public static ProblemDetails Validate(string? mode) =>
        ModeOf(mode) is null ? Refusals.BadRequest(ModeTitle) : WolverineContinue.NoProblems;

    /// <summary>
    /// The member gate (<see cref="RoomAccess.MemberOfThreadAsync(IQuerySession, Guid, Person, CancellationToken)"/>): a continue for
    /// someone in the chat's room, otherwise a 404 problem with the fixed RFC body. The caller is the caller middleware's
    /// (<c>[NotBody] Person caller</c>).
    /// </summary>
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(Guid threadId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    /// <summary>How far an approval reaches, by its name in the query: <c>once</c> when absent; null for a name that is none of the three.</summary>
    internal static ApprovalMode? ModeOf(string? mode) => mode switch
    {
        null or "once" => ApprovalMode.Once,
        "turn" => ApprovalMode.Turn,
        "always" => ApprovalMode.Always,
        _ => null,
    };

    /// <summary>
    /// Approves a waiting tool call: it is sent to run, as its owner, for exactly what was approved. <paramref name="mode"/>
    /// is how far the approval reaches: <c>once</c> (when absent), <c>turn</c> (this call and the turn's later calls with the
    /// same tool, target and turn key) or <c>always</c> (this call, and a standing rule for the asker's later calls with the same
    /// tool, target and standing key). 204, 400 for any other mode (<see cref="Validate"/>), a 404 problem for someone not in the
    /// room (<see cref="LoadAsync"/>), or see <see cref="ApprovalDecisions"/> for 400, 403, 404 and 409.
    /// </summary>
    // Idiom deviation: IResult, because the verdict is decided inside the write (ApprovalDecisions, default 2 of plan
    // 2026-11-16-idiom-cleanup-2); see the deviation there.
    [WolverinePost("/api/threads/{threadId}/approvals/{turnId}/{callId}/grant")]
    public static Task<IResult> Post(Guid threadId, Guid turnId, string callId, string? mode, [NotBody] Person caller,
        IDocumentStore store, TurnWriter writer, ITurnNotifier notifier, TurnSettings settings, TimeProvider clock,
        ILoggerFactory loggers, IAcpPermissionCoordinator acpCoordinator, CancellationToken ct) =>
        ApprovalDecisions.DecideAsync(true, threadId, turnId, callId, caller, store, writer, notifier, settings, clock,
            loggers.CreateLogger("Meshstead.Approvals"), ct, ModeOf(mode)!.Value, acpCoordinator); // Validate refused any other mode
}
