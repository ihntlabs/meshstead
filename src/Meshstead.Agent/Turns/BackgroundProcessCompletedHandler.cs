using System.Globalization;
using System.Text;
using JasperFx;
using JasperFx.Events;
using Marten;
using Meshstead.Agents;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.Extensions.Logging;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Turns;

/// <summary>
/// Surfaces a watched background process completion into the originating thread and queues a turn
/// for the originating agent to inspect and report the result.
/// </summary>
public static class BackgroundProcessCompletedHandler
{
    public static void Configure(HandlerChain chain) =>
        chain.OnException<ConcurrencyException>().OrInner<ConcurrencyException>().RetryTimes(3);

    public static async Task<(Room?, AgentDefinition?, IEventStream<ConversationThread>?)> LoadAsync(
        BackgroundProcessCompleted msg,
        IDocumentSession session,
        CancellationToken ct)
    {
        var room = await session.LoadAsync<Room>(msg.RoomId, ct);
        if (room is null || room.OrgId != msg.OrgId || room.Archived || room.Gone)
            return (null, null, null);
        if (!room.People.Contains(msg.SpeakerId) || !room.Agents.Contains(msg.AgentId))
            return (null, null, null);

        var agent = await session.LoadAsync<AgentDefinition>(msg.AgentId, ct);
        if (agent is null || agent.OrgId != msg.OrgId)
            return (null, null, null);

        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(msg.ThreadId, ct);
        if (stream.Aggregate is not { Closed: false } thread || thread.RoomId != room.Id)
            return (null, null, null);

        return (room, agent, stream);
    }

    public static HandlerContinuation Validate(Room? room, AgentDefinition? agent, IEventStream<ConversationThread>? stream) =>
        room is null || agent is null || stream is null ? HandlerContinuation.Stop : HandlerContinuation.Continue;

    public static OutgoingMessages Handle(
        BackgroundProcessCompleted msg,
        Room room,
        IEventStream<ConversationThread> stream,
        TimeProvider clock,
        ILogger<BackgroundProcessCompleted> logger)
    {
        var thread = stream.Aggregate!;
        var now = clock.GetUtcNow();
        var messageId = Guid.NewGuid();
        var text = FormatNotification(msg);
        var post = new ProcessPost(msg.ProcessId, msg.Name, msg.CommandSummary, msg.ExitCode, msg.Status, msg.SpeakerId);

        stream.AppendOne(new MessagePosted(
            messageId,
            msg.ThreadId,
            room.Id,
            room.OrgId,
            AuthorKind.Process,
            msg.ProcessId,
            text,
            Scope.Room(new RoomId(room.Id)).ToString(),
            now,
            TurnId: null,
            OffRecord: thread.OffRecord,
            Process: post));

        var turnId = TurnIds.ForTrigger(messageId, msg.AgentId).Value;
        stream.AppendOne(new TurnQueued(turnId, msg.AgentId, messageId, TurnMode.Required));

        logger.LogInformation("Background process {ProcessId} ({Status}, exit {ExitCode}) surfaced to thread {ThreadId}",
            msg.ProcessId, msg.Status, msg.ExitCode, msg.ThreadId);

        return
        [
            new BroadcastMessage(messageId, msg.ThreadId),
            new RunTurn(msg.ThreadId, messageId, msg.AgentId, TurnMode.Required, NamedPlainly: false, WaitForAgentIdle: true),
            new ThreadActivityChangedNotice(msg.ThreadId, room.Id),
        ];
    }

    public static string FormatNotification(BackgroundProcessCompleted msg)
    {
        var sb = new StringBuilder();
        sb.Append("Background process ");
        sb.Append(msg.ProcessId);
        if (!string.IsNullOrWhiteSpace(msg.Name)) sb.Append(" (").Append(msg.Name.Trim()).Append(')');
        sb.Append(" finished with status ").Append(msg.Status);
        if (msg.ExitCode is { } code) sb.Append(" (exit ").Append(code.ToString(CultureInfo.InvariantCulture)).Append(')');
        sb.Append('.');
        if (!string.IsNullOrWhiteSpace(msg.CommandSummary))
            sb.Append("\nCommand: ").Append(msg.CommandSummary);
        if (!string.IsNullOrWhiteSpace(msg.OutputTail))
            sb.Append("\n\n").Append(msg.OutputTail);
        return sb.ToString();
    }
}
