using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Porchlight.Web.Auth;

namespace Porchlight.Web.Chat;

/// <summary>Live chat. A connection joins threads; what it then receives is filtered per event by <see cref="HubTurnNotifier"/>.</summary>
[Authorize]
public sealed class ChatHub(ConnectionRegistry registry, IQuerySession session) : Hub
{
    public static string Group(Guid thread) => $"thread:{thread}";

    public override Task OnConnectedAsync()
    {
        if (Context.User?.GetPersonId() is not { } person)
        {
            Context.Abort();
            return Task.CompletedTask;
        }
        registry.Add(Context.ConnectionId, person);
        return base.OnConnectedAsync();
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        registry.Remove(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }

    /// <summary>Joins a thread's live updates. Only a current member of the thread's room may join.</summary>
    public async Task JoinThread(Guid threadId)
    {
        var caller = Context.User is null ? null : await TryLoadCallerAsync();
        if (caller is null || await session.MemberThreadAsync(threadId, caller, Context.ConnectionAborted) is null)
            throw new HubException("not found");

        await Groups.AddToGroupAsync(Context.ConnectionId, Group(threadId), Context.ConnectionAborted);
        registry.Join(Context.ConnectionId, threadId);
    }

    public async Task LeaveThread(Guid threadId)
    {
        registry.Leave(Context.ConnectionId, threadId);
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, Group(threadId));
    }

    private async Task<Porchlight.Circles.Person?> TryLoadCallerAsync() =>
        Context.User!.GetPersonId() is { } id ? await session.LoadAsync<Porchlight.Circles.Person>(id.Value, Context.ConnectionAborted) : null;
}
