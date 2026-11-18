using Meshstead.Tools;
using Wolverine.Attributes;

namespace Meshstead.Messages;

/// <summary>
/// A <see cref="TurnContext"/> in a shape that survives a durable queue. <see cref="InitiatedBy"/> is who set the turn going, so the
/// tools side sees a job's turn as the job's; a message from before it existed reads as null, which was its speaker's message.
/// </summary>
public sealed record TurnContextWire(Guid Org, Guid Room, Guid Thread, Guid Speaker, List<Guid> Audience, string Agent, Guid Turn,
    List<Initiator>? InitiatedBy = null)
{
    public static TurnContextWire From(TurnContext c) => new(c.Org.Value, c.Room.Value, c.Thread.Value, c.Speaker.Value,
        c.Audience.Select(p => p.Value).Order().ToList(), c.Agent.Value, c.Turn.Value, [.. c.InitiatedBy]);

    public TurnContext ToContext() => new(new OrgId(Org), new RoomId(Room), new ThreadId(Thread), new PersonId(Speaker),
        Audience.Select(a => new PersonId(a)).ToHashSet(), new AgentId(Agent), null,
        Initiators.StoredOr(InitiatedBy, new PersonId(Speaker)), new TurnId(Turn));
}

/// <summary>
/// Agent → Tools: run this call. <see cref="StartBy"/>: a call that changes anything is not started after this moment
/// (its turn may be gone). <see cref="Approved"/> is true only after an approval, and then <see cref="ApprovedTarget"/>
/// is the scope (as text) that approval was given for; the call is refused if it would now act on anything else.
/// <see cref="BudgetSeconds"/> is the call's stored budget, copied from its open call by every send: the tool runs for at
/// most that or its own timeout, whichever is shorter. A long tool's message from before budgets existed has none, and
/// gets the default long budget, never the tool's full timeout.
/// <see cref="SourceTags"/> is every tag on what the turn had read up to the step that asked for the call, and
/// <see cref="AudienceHasGuest"/> whether the turn's audience holds a guest: a workspace the call changes takes on both
/// (Task 12). A message from before they existed reads as no tags and no guest. The result carries those tags too, and
/// when <see cref="ReadPrivate"/> (the turn has read something narrower than its room) it is only for the turn's
/// audience. A message from before it existed reads it as false.
/// <see cref="SeenUrls"/> is the normalized addresses (<see cref="UrlText.Normalize"/>) in this call's arguments that the turn
/// had seen: in a person's message, or in a result of a tool that <see cref="ToolDefinition.ProvidesAddresses"/> (Task 17).
/// It fails closed: <c>web_fetch</c> runs without asking only for an address in it, and null (a message from before it
/// existed) holds none.
/// <see cref="ApprovedKey"/> is the key an approved call was widened under (Task 18): null for a call approved once, the need's
/// <c>TurnKey</c> for "for this turn", and its <c>StandingKey</c> for "always". When set, the call is refused unless the need
/// the tool finds again names that key. A message from before it existed reads it as null: approved once.
/// <see cref="ApprovedMode"/> is the grant's mode (<c>ApprovalModes</c>) whenever <see cref="ApprovedKey"/> is set: it says which
/// of the need's keys the call must still match (the turn key for "turn" and "turn-allowance", the standing key for "always"
/// and "standing-rule"). A key with no mode, or a mode it doesn't know, is refused.
/// <see cref="ReadOutside"/>: the turn's own steps hold a result of a tool that <see cref="ToolDefinition.BringsOutsideContent"/>, or
/// the prompt's history holds a job's message that is not the speaker's own instruction (an output post, a notice, or another
/// person's trigger), so a skill write asks its speaker first (skills plan, Rulings 25 and 32) and a job is not made or changed (scheduling
/// §3). An approved call's send has no step records: it says what the card carries (<see cref="ToolApprovalNeeded.ReadOutside"/>), and true
/// for a card from before that, the reading that fails closed. A message from before it existed reads it as false: not read.
/// <see cref="MaxResultChars"/>: the most characters of this call's result the prompt may take, a share of the model's window
/// (<c>ResultCap</c>); the tools module takes the smaller of it and its own cap, never the larger. Null (a message from before it
/// existed, or a call stored before the cap was) is the tools module's own cap alone. The cap is stored with the call
/// (<c>RequestedCall.MaxResultChars</c>, <c>OpenCall.MaxResultChars</c>) and copied by the grant, so an approved call carries it too.
/// <see cref="CardStandingKey"/> is the standing key the approved call's card showed (<see cref="ToolApprovalNeeded.StandingKey"/>), set on
/// every grant whatever its mode (connections release-1, Ruling 12): when set, the call is refused unless the need the tool finds again
/// names that same standing key, so "Approve once" binds what the card named (the account a connection acts on, say) as "always" does. A
/// card with no standing key, and a message from before it existed, read it as null: no such check.
/// </summary>
[MessageIdentity("meshstead.tool.execute.v1")]
public sealed record ExecuteTool(Guid ThreadId, Guid TurnId, int Step, ToolCall Call, TurnContextWire Context, DateTimeOffset StartBy,
    bool Approved = false, string? ApprovedTarget = null, int? BudgetSeconds = null, List<string>? SourceTags = null, bool AudienceHasGuest = false,
    bool ReadPrivate = false, List<string>? SeenUrls = null, string? ApprovedKey = null, string? ApprovedMode = null, bool ReadOutside = false,
    int? MaxResultChars = null, string? CardStandingKey = null);

/// <summary>
/// One part a tool result carries into the chat, as the tools module checked it: <see cref="PartId"/> is its id (a file's
/// artifact id), <see cref="Kind"/> and <see cref="KindVersion"/> say what <see cref="DataJson"/> holds
/// (<c>TurnPartKinds</c>), and <see cref="Summary"/> is what the model reads for it. It has no visibility of its own: it
/// takes its <see cref="ToolExecuted"/>'s, narrowed by <see cref="WrittenWithoutGuest"/> (the tool's <c>FileOutput</c>'s:
/// a guest is not shown it). A message from before it existed reads it as false.
/// </summary>
public sealed record PartOutput(string PartId, string Kind, int KindVersion, string Summary, string DataJson, bool WrittenWithoutGuest = false);

/// <summary>
/// Tools → Agent: the call finished (or was refused). <see cref="Parts"/> is what the result shows in the chat besides its
/// text, each for exactly this result's final visibility (its <see cref="Scope"/>, <see cref="Tags"/>,
/// <see cref="SharedWith"/> and <see cref="GuestVisible"/>). A message from before it existed reads it as null: no parts.
/// <see cref="Outside"/>: the result came from outside the org, because it succeeded and its tool declares outside content
/// (<c>ToolDefinition.BringsOutsideContent</c>) or the result says so (<c>ToolResult.FromOutside</c>); the chat that records it is
/// marked (<c>ConversationThread.ReadOutsideAt</c>). False for an answer given before the tool ran, and for a failure that does not
/// say it came from outside: those read nothing. Stamped before a write's run stores its answer, so a redelivery
/// answered from that run carries it too. A message, or a stored run, from before it existed reads it as false.
/// </summary>
[MessageIdentity("meshstead.tool.executed.v1")]
public sealed record ToolExecuted(Guid ThreadId, Guid TurnId, int Step, string CallId, ToolOutcome Outcome, string Content,
    string Scope, List<string> Tags, List<Guid> SharedWith, bool GuestVisible, bool Truncated, List<PartOutput>? Parts = null,
    bool Outside = false) : IThreadMessage;

/// <summary>
/// Tools → Agent: the call did not run; it must be approved first. <see cref="Target"/> is a scope, as text.
/// <see cref="SeenUrls"/> echoes the call's (<see cref="ExecuteTool.SeenUrls"/>), so that the approved call is sent with the
/// same list and asks the same question; a message from before it existed reads it as null.
/// <see cref="TurnKey"/>, <see cref="StandingKey"/> and <see cref="StandingLabel"/> are the need's (<c>ApprovalNeed</c>): what
/// "allow for this turn" and "always allow" would cover. A message from before they existed reads them as null, so its card
/// offers only "approve once" and "don't allow". <see cref="TurnLabel"/> is the need's words for what the turn would cover;
/// null on a message from before it existed.
/// <see cref="ReadOutside"/> echoes the call's (<see cref="ExecuteTool.ReadOutside"/>), so the card keeps it and its grant is sent with it;
/// null on a message from before it existed, which the grant reads as read.
/// </summary>
[MessageIdentity("meshstead.tool.approval-needed.v1")]
public sealed record ToolApprovalNeeded(Guid ThreadId, Guid TurnId, int Step, string CallId, string Reason, string Target,
    List<string>? SeenUrls = null, string? TurnKey = null, string? StandingKey = null, string? StandingLabel = null,
    string? TurnLabel = null, bool? ReadOutside = null) : IThreadMessage;

/// <summary>
/// Agent → Tools: the turn has ended (completed, failed or passed), so whatever it did to its workspace is done; measure whether
/// that changed the files (<c>CheckpointStore.SettleAsync</c>). Sent with the event that ends the turn, in the same
/// outbox, for every turn, whether or not it touched a workspace. Not a thread message: measuring is a sandbox call, and
/// must not hold up the thread's next turn.
/// </summary>
[MessageIdentity("meshstead.turn.settle-checkpoint.v1")]
public sealed record SettleCheckpoint(Guid ThreadId, Guid TurnId);
