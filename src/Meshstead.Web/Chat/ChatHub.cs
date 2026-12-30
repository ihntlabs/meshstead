using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.SignalR;
using Meshstead.Identity;
using Meshstead.Web.Auth;

namespace Meshstead.Web.Chat;

/// <summary>Live chat. A connection joins threads; what it then receives is filtered per event by <see cref="HubTurnNotifier"/>.</summary>
[Authorize]
public sealed class ChatHub(ConnectionRegistry registry, IQuerySession session, SignInManager<MeshsteadUser> signIn) : Hub
{
    public static string Group(Guid thread) => $"thread:{thread}";
    public static string OrgGroup(Guid org) => $"org:{org}";
    public const string PresenceSnapshot = "presenceSnapshot";
    public const string PresenceChanged = "presenceChanged";
    public const string MessageAlert = "messageAlert";
    public const string MessageEdited = "messageEdited";
    public const string MessageDeleted = "messageDeleted";
    public const string MessageSuperseded = "messageSuperseded";
    public const string MessageReactionsChanged = "messageReactionsChanged";
    public const string TurnChecklistUpdated = "turnChecklistUpdated";

    /// <summary>
    /// Registers the connection, then checks an application cookie's security stamp against the stored one (Identity's own check), and
    /// closes the connection on a stale one. The cookie's own check runs once a minute, and the hub keeps the principal it connected with,
    /// so without this a chat opened inside that minute with a cookie from before a reset would outlive it. Registered first: a reset that
    /// commits during the check closes the person's registered connections, and a connection registered after it reads the new stamp.
    /// Only the application cookie carries a stamp; one DB read per connection.
    /// </summary>
    public override async Task OnConnectedAsync()
    {
        if (Context.User?.GetPersonId() is not { } person)
        {
            Context.Abort();
            return;
        }
        registry.Add(Context, person);
        if (Context.User.Identity?.AuthenticationType == IdentityConstants.ApplicationScheme
            && await signIn.ValidateSecurityStampAsync(Context.User) is null)
        {
            registry.Remove(Context.ConnectionId);
            Context.Abort();
            return;
        }
        if (await TryLoadCallerAsync() is { DisabledAt: null } caller)
        {
            var orgId = new OrgId(caller.OrgId);
            var transition = registry.SetOrg(Context.ConnectionId, orgId);
            await Groups.AddToGroupAsync(Context.ConnectionId, OrgGroup(caller.OrgId), Context.ConnectionAborted);
            if (transition is not null)
            {
                await Clients.OthersInGroup(OrgGroup(caller.OrgId))
                    .SendAsync(PresenceChanged, new { personId = caller.Id, status = transition.Current }, Context.ConnectionAborted);
            }
            await Clients.Caller.SendAsync(PresenceSnapshot, new { people = registry.PresenceInOrg(orgId) }, Context.ConnectionAborted);
        }
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        if (registry.Remove(Context.ConnectionId) is { } transition)
        {
            try
            {
                await Clients.Group(OrgGroup(transition.Org.Value))
                    .SendAsync(PresenceChanged, new { personId = transition.Person.Value, status = transition.Current }, CancellationToken.None);
            }
            catch
            {
                // Disconnection cleanup should not mask hub teardown errors.
            }
        }
        await base.OnDisconnectedAsync(exception);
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

    /// <summary>Records whether the page owning this connection is currently visible to the user.</summary>
    public async Task SetVisibility(bool visible)
    {
        if (registry.SetVisibility(Context.ConnectionId, visible) is { } transition)
        {
            await Clients.Group(OrgGroup(transition.Org.Value))
                .SendAsync(PresenceChanged, new { personId = transition.Person.Value, status = transition.Current }, Context.ConnectionAborted);
        }
    }

    private async Task<Meshstead.Orgs.Person?> TryLoadCallerAsync() =>
        Context.User!.GetPersonId() is { } id ? await session.LoadAsync<Meshstead.Orgs.Person>(id.Value, Context.ConnectionAborted) : null;
}
