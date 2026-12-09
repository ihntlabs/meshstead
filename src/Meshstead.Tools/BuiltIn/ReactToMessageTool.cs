using System.Text.Json;
using Marten;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;

namespace Meshstead.Tools;

/// <summary>
/// <c>react_to_message</c>: adds or removes a single Unicode emoji reaction on a visible message in the current chat.
/// </summary>
public sealed class ReactToMessageTool : ITool
{
    public const string Name = "react_to_message";

    private const int MaxRecentIndex = 20;

    private const string Schema =
        """{"type":"object","properties":{"emoji":{"type":"string","description":"A single Unicode emoji (e.g. \"👍\", \"🎉\", \"❤️\")."},"message_id":{"type":"string","description":"Optional UUID of the message to react to. Omit to react to the latest/trigger message."},"recent_index":{"type":"integer","minimum":0,"maximum":20,"description":"Optional 0-based index from the end of recent visible messages (0 = latest, 1 = one before latest). Ignored when message_id is given."},"action":{"type":"string","enum":["add","remove"],"description":"Whether to add or remove the reaction (default \"add\")."}},"required":["emoji"]}""";

    public ToolDefinition Definition { get; } = new(
        Name,
        "Add or remove a single Unicode emoji reaction on a message in this chat. Great for lightweight acknowledgments, enthusiasm, or humor—you can react alongside a reply or react quietly on a listening turn.",
        Schema,
        ToolEffect.Read,
        TimeSpan.FromSeconds(10),
        Group: ToolGroups.Basics);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var roomVis = Visibility.Of(Scope.Room(ctx.Room));
        if (!TryParseArgs(call.ArgumentsJson, out var emoji, out var messageId, out var recentIndex, out var action, out var error))
            return ToolResult.Fail(error, roomVis);

        await using var session = services.GetRequiredService<IDocumentStore>().LightweightSession();
        var org = await services.GetRequiredService<IOrgSnapshotSource>().GetAsync(ctx.Org, ct);

        var target = await ResolveTargetAsync(session, services, ctx, org, messageId, recentIndex, ct);
        if (!IsVisibleTarget(target, ctx, org))
            return ToolResult.Fail("Message not found in this conversation.", roomVis);

        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(ctx.Thread.Value, ct);
        if (stream.Aggregate is not { Closed: false })
            return ToolResult.Fail("This conversation is closed.", roomVis);

        var room = await session.LoadAsync<Room>(stream.Aggregate.RoomId, ct);
        if (room is null || room.Gone || room.OrgId != ctx.Org.Value)
            return ToolResult.Fail("Message not found in this conversation.", roomVis);
        if (room.Archived)
            return ToolResult.Fail("This room is archived.", roomVis);

        // Re-load under the exclusive stream lock to guard against concurrent deletion or visibility changes.
        target = await session.LoadAsync<MessageRecord>(target!.Id, ct);
        if (!IsVisibleTarget(target, ctx, org))
            return ToolResult.Fail("Message not found in this conversation.", roomVis);

        var existing = target!.Reactions ?? [];
        var hasReaction = existing.Any(r => MatchesAgent(r, emoji, ctx.Agent.Value));

        if (action == "add")
        {
            if (hasReaction)
                return ToolResult.Ok($"Already reacted with {emoji} on that message.", roomVis);

            var distinctCount = existing.Select(r => r.Emoji).Distinct(StringComparer.Ordinal).Count();
            var alreadyHasEmoji = existing.Any(r => string.Equals(r.Emoji, emoji, StringComparison.Ordinal));
            if (!alreadyHasEmoji && distinctCount >= EmojiReactions.MaxDistinctPerMessage)
                return ToolResult.Fail($"This message already has the maximum of {EmojiReactions.MaxDistinctPerMessage} distinct reactions.", roomVis);

            var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
            stream.AppendOne(new MessageReactionAdded(target.Id, ctx.Thread.Value, room.Id, room.OrgId, emoji, AuthorKind.Agent, ctx.Agent.Value, now));
        }
        else
        {
            if (!hasReaction)
                return ToolResult.Ok($"No {emoji} reaction from you on that message to remove.", roomVis);

            var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
            stream.AppendOne(new MessageReactionRemoved(target.Id, ctx.Thread.Value, room.Id, room.OrgId, emoji, AuthorKind.Agent, ctx.Agent.Value, now));
        }

        var reactionNotice = new BroadcastMessageReactionsChanged(target.Id, ctx.Thread.Value);
        var outboxEnrolled = false;
        if (services.GetService<IServiceScopeFactory>() is { } scopeFactory)
        {
            await using var outboxScope = scopeFactory.CreateAsyncScope();
            if (outboxScope.ServiceProvider.GetService<Wolverine.Marten.IMartenOutbox>() is { } outbox)
            {
                outbox.Enroll(session);
                await outbox.PublishAsync(reactionNotice);
                await session.SaveChangesAsync(ct);
                outboxEnrolled = true;
            }
        }

        if (!outboxEnrolled)
        {
            await session.SaveChangesAsync(ct);
            if (services.GetService<IMessageBus>() is { } bus)
                await bus.PublishAsync(reactionNotice);
        }

        return ToolResult.Ok(action == "add" ? $"Reacted with {emoji}." : $"Removed {emoji} reaction.", roomVis);
    }

    private static async Task<MessageRecord?> ResolveTargetAsync(
        IDocumentSession session,
        IServiceProvider services,
        TurnContext ctx,
        OrgSnapshot org,
        Guid? messageId,
        int? recentIndex,
        CancellationToken ct)
    {
        if (messageId is { } explicitId)
            return await session.LoadAsync<MessageRecord>(explicitId, ct);

        if (recentIndex is > 0)
        {
            var reader = services.GetRequiredService<IConversationReader>();
            var recent = await reader.ReadAsync(ctx.Thread, ctx.Audience, org, last: recentIndex.Value + 5, ct);
            return recent.Count > recentIndex.Value ? recent[^(1 + recentIndex.Value)] : null;
        }

        var turn = await session.LoadAsync<TurnRecord>(ctx.Turn.Value, ct);
        if (turn is not null && turn.TriggerMessageId != Guid.Empty)
            return await session.LoadAsync<MessageRecord>(turn.TriggerMessageId, ct);

        var fallbackReader = services.GetRequiredService<IConversationReader>();
        var latest = await fallbackReader.ReadAsync(ctx.Thread, ctx.Audience, org, last: 1, ct);
        return latest.Count > 0 ? latest[^1] : null;
    }

    private static bool IsVisibleTarget(MessageRecord? target, TurnContext ctx, OrgSnapshot org) =>
        target is not null
        && target.ThreadId == ctx.Thread.Value
        && ctx.Audience.All(p => VisibilityPolicy.CanSee(p, target.ToVisibility(), org));

    private static bool MatchesAgent(MessageReaction r, string emoji, string agentId) =>
        string.Equals(r.Emoji, emoji, StringComparison.Ordinal)
        && r.ReactorKind == AuthorKind.Agent
        && string.Equals(r.ReactorId, agentId, StringComparison.OrdinalIgnoreCase);

    private static bool TryParseArgs(
        string json,
        out string emoji,
        out Guid? messageId,
        out int? recentIndex,
        out string action,
        out string error)
    {
        emoji = "";
        messageId = null;
        recentIndex = null;
        action = "add";
        error = "";

        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(json);
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            error = "The arguments were not valid JSON.";
            return false;
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            error = "The arguments were not a JSON object.";
            return false;
        }

        if (!root.TryGetProperty("emoji", out var e) || e.ValueKind != JsonValueKind.String
            || !EmojiReactions.TryNormalize(e.GetString(), out emoji))
        {
            error = "Invalid emoji reaction: provide a single Unicode emoji.";
            return false;
        }

        if (root.TryGetProperty("action", out var a) && a.ValueKind != JsonValueKind.Null)
        {
            if (a.ValueKind != JsonValueKind.String || a.GetString() is not ("add" or "remove"))
            {
                error = "Invalid action: expected \"add\" or \"remove\".";
                return false;
            }
            action = a.GetString()!;
        }

        if (root.TryGetProperty("message_id", out var m) && m.ValueKind != JsonValueKind.Null)
        {
            if (m.ValueKind != JsonValueKind.String || !Guid.TryParse(m.GetString(), out var parsed))
            {
                error = "Invalid message_id: expected a UUID.";
                return false;
            }
            messageId = parsed;
        }

        if (root.TryGetProperty("recent_index", out var r) && r.ValueKind != JsonValueKind.Null)
        {
            if (r.ValueKind != JsonValueKind.Number || !r.TryGetInt32(out var idx) || idx < 0 || idx > MaxRecentIndex)
            {
                error = $"Invalid recent_index: expected an integer between 0 and {MaxRecentIndex}.";
                return false;
            }
            recentIndex = idx;
        }

        return true;
    }
}
