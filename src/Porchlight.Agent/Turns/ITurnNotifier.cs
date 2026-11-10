using Porchlight.Rooms;

namespace Porchlight.Turns;

/// <summary>Live updates for a turn. Implementations must apply the visibility rule themselves.</summary>
public interface ITurnNotifier
{
    Task TurnStarted(TurnContext ctx);
    Task Delta(TurnContext ctx, string text);
    Task MessagePosted(MessageRecord record);
    Task TurnCompleted(TurnContext ctx);
    /// <summary><paramref name="detail"/> is the provider's own error; only admins may receive it.</summary>
    Task TurnFailed(TurnContext ctx, string userMessage, string detail);
}

public sealed class NullTurnNotifier : ITurnNotifier
{
    public Task TurnStarted(TurnContext ctx) => Task.CompletedTask;
    public Task Delta(TurnContext ctx, string text) => Task.CompletedTask;
    public Task MessagePosted(MessageRecord record) => Task.CompletedTask;
    public Task TurnCompleted(TurnContext ctx) => Task.CompletedTask;
    public Task TurnFailed(TurnContext ctx, string userMessage, string detail) => Task.CompletedTask;
}
