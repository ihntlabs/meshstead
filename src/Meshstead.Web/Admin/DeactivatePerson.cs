using Marten;
using Meshstead.Agents;
using Meshstead.ApiKeys;
using Meshstead.Auth;
using Meshstead.BrowserProfiles;
using Meshstead.Channels;
using Meshstead.Connections;
using Meshstead.Delivery;
using Meshstead.Devices;
using Meshstead.Identity;
using Meshstead.MailCalendar;
using Meshstead.Mcp;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Tools.BrowserProfiles;
using Meshstead.Tools.Mcp;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Meshstead.Web.Devices;
using Meshstead.WorkspaceBindings;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Admin;

public sealed record DeactivatePersonContext(
    IReadOnlyList<Person> ActivePeople,
    IReadOnlyList<PersonalApiKey> ActiveKeys,
    IReadOnlyList<Room> SharedRooms,
    IReadOnlyList<UserDevice> ActiveDevices,
    IReadOnlyList<BrowserProfile> BrowserProfiles,
    IReadOnlyList<AgentDefinition> PersonalAcpAgents,
    IReadOnlyList<ExternalAgentSession> ExternalAgentSessions,
    IReadOnlyList<SshWorkspaceTarget> PersonalSshTargets,
    IReadOnlyList<WorkspaceBinding> PersonalSshBindings,
    IReadOnlyList<Connection> PersonalConnections,
    IReadOnlyList<McpOAuthToken> McpOAuthTokens,
    IReadOnlyList<MailCalAccount> PersonalMailCalAccounts,
    IReadOnlyList<UserSecret> PersonalSecrets,
    IReadOnlyList<PreparedOAuthRevocation> PendingRevocations);

public static class DeactivatePersonEndpoint
{
    public const string SelfDeactivateTitle = "You cannot deactivate yourself.";
    public const string LastAdminTitle = "Cannot deactivate the last active admin.";
    public const string AlreadyErasedTitle = "This account has already been erased.";

    public static async Task<(ProblemDetails, TargetPerson?, DeactivatePersonContext?)> LoadAsync(
        Guid personId,
        [NotBody] Person caller,
        IQuerySession session,
        BrowserProfileStore browserProfiles,
        ExternalAgentSessionStore externalSessions,
        SshWorkspaceTargetStore sshTargets,
        WorkspaceBindingStore workspaceBindings,
        ConnectionStore connectionStore,
        McpServerStore mcpServers,
        McpOAuthTokenStore mcpTokens,
        MailCalAccountStore mailCalAccounts,
        UserSecretStore userSecrets,
        OAuthRevocationStore revocations,
        IOAuthAppCatalog oauthCatalog,
        IOAuthClientResolver oauthClients,
        IEnumerable<IConnectionKind> connectionKinds,
        TimeProvider clock,
        CancellationToken ct)
    {
        var target = await session.LoadAsync<Person>(personId, ct);
        if (target is null || target.OrgId != caller.OrgId)
            return (Refusals.NotFound(), null, null);

        var batch = session.CreateBatchQuery();
        var activePeopleRead = batch.Query<Person>()
            .Where(p => p.OrgId == caller.OrgId && p.DisabledAt == null && p.ErasedAt == null)
            .ToList();
        var activeKeysRead = batch.Query<PersonalApiKey>()
            .Where(k => k.OrgId == caller.OrgId && k.PersonId == target.Id && k.RevokedAt == null)
            .ToList();
        var sharedRoomsRead = batch.Query<Room>()
            .Where(r => r.OrgId == caller.OrgId && r.Kind == RoomKind.Shared && r.DeletingAt == null && r.People.Contains(target.Id))
            .ToList();
        var activeDevicesRead = UserDeviceStore.ListActiveForDeactivation(batch, caller.OrgId, target.Id);
        var personalAcpAgentsRead = batch.Query<AgentDefinition>()
            .Where(a => a.OrgId == caller.OrgId
                && a.OwnerPersonId == target.Id
                && a.Runtime == AgentRuntimeKind.ExternalAcp
                && a.ArchivedAt == null)
            .ToList();
        await batch.Execute(ct);
        var ownedProfiles = await browserProfiles.ListForOwnerAsync(session, caller.OrgId, target.Id, ct);
        var ownedExternalSessions = await externalSessions.ListByOwnerAsync(caller.OrgId, target.Id, ct);
        var ownedSshTargets = await sshTargets.ListPersonalAsync(caller.OrgId, target.Id, ct);
        List<WorkspaceBinding> ownedSshBindings = [];
        foreach (var sshTarget in ownedSshTargets)
            ownedSshBindings.AddRange(await workspaceBindings.ListBySshTargetAsync(caller.OrgId, sshTarget.Id, ct));
        var orgId = new OrgId(caller.OrgId);
        var targetPersonId = new PersonId(target.Id);
        var ownedConnections = await connectionStore.ListAsync(orgId, targetPersonId, ct);
        var ownedMcpTokens = await mcpTokens.ListForPersonAsync(orgId, targetPersonId, ct);
        var ownedMailCal = await mailCalAccounts.ListAsync(orgId, targetPersonId, ct);
        var ownedSecrets = await userSecrets.ListAsync(orgId, targetPersonId, ct);

        var now = clock.GetUtcNow();
        var pendingRevocations = new List<PreparedOAuthRevocation>();
        foreach (var conn in ownedConnections)
        {
            if (await revocations.PrepareForConnectionAsync(conn, connectionStore, connectionKinds, oauthClients, now, ct) is { } rev)
                pendingRevocations.Add(rev);
        }
        if (ownedMcpTokens.Count > 0)
        {
            var serversById = (await mcpServers.ListAsync(orgId, ct)).ToDictionary(s => s.Id);
            pendingRevocations.AddRange(await revocations.PrepareForMcpTokensAsync(
                ownedMcpTokens, serversById, mcpTokens, mcpServers, now, ct));
        }
        pendingRevocations.AddRange(await revocations.PrepareForMailCalAccountsAsync(
            ownedMailCal, mailCalAccounts, oauthCatalog, now, ct));

        return (
            WolverineContinue.NoProblems,
            new TargetPerson(target),
            new DeactivatePersonContext(
                [.. await activePeopleRead],
                [.. await activeKeysRead],
                [.. await sharedRoomsRead],
                [.. await activeDevicesRead],
                ownedProfiles,
                [.. await personalAcpAgentsRead],
                ownedExternalSessions,
                ownedSshTargets,
                ownedSshBindings,
                ownedConnections,
                ownedMcpTokens,
                ownedMailCal,
                ownedSecrets,
                pendingRevocations));
    }

    public static ProblemDetails Validate(
        [NotBody] TargetPerson target,
        [NotBody] Person caller,
        [NotBody] DeactivatePersonContext ctx)
    {
        if (target.Value.Id == caller.Id)
            return Refusals.Conflict(SelfDeactivateTitle);

        if (target.Value.ErasedAt is not null)
            return Refusals.Conflict(AlreadyErasedTitle);

        var activeAdmins = ctx.ActivePeople.Count(p => p.Role == OrgRole.Admin && Enum.IsDefined(p.Role));
        if (target.Value.Role == OrgRole.Admin && target.Value.DisabledAt is null && activeAdmins <= 1)
            return Refusals.Conflict(LastAdminTitle);

        return WolverineContinue.NoProblems;
    }

    // Idiom deviation: async Post because ASP.NET Identity UserManager<MeshsteadUser> runs against its own EF Core store outside Marten's transaction.
    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/people/{personId}/deactivate"), EmptyResponse]
    public static async Task<(IEnumerable<IMartenOp>, OutgoingMessages)> Post(
        [NotBody] TargetPerson target,
        [NotBody] Person caller,
        [NotBody] DeactivatePersonContext ctx,
        HttpContext httpContext,
        ConnectionRegistry connections,
        NodeConnectionRegistry nodeConnections,
        UserManager<MeshsteadUser> users,
        ILogger<Person> log,
        TimeProvider clock)
    {
        var person = target.Value;
        var now = clock.GetUtcNow();
        if (person.DisabledAt is null)
            person.DisabledAt = now;

        var login = await users.FindByIdAsync(person.Id.ToString());
        if (login is not null)
        {
            var stampResult = await users.UpdateSecurityStampAsync(login);
            if (!stampResult.Succeeded)
            {
                log.LogWarning(
                    "Failed to update Identity security stamp while deactivating person {PersonId}: {Codes}",
                    person.Id,
                    string.Join(", ", stampResult.Errors.Select(e => e.Code)));
            }
        }

        List<IMartenOp> ops =
        [
            MartenOps.Store(person),
            MartenOps.DeleteWhere<ChannelLinkCode>(c => c.OrgId == caller.OrgId && c.PersonId == person.Id && c.UsedAt == null),
            MartenOps.DeleteWhere<DevicePairingCode>(c => c.OrgId == caller.OrgId && c.PersonId == person.Id && c.UsedAt == null),
            MartenOps.DeleteWhere<UserSession>(s => s.PersonId == person.Id),
            MartenOps.DeleteWhere<UserTotp>(t => t.PersonId == person.Id && !t.Enabled),
            MartenOps.DeleteWhere<PushDevice>(d => d.OrgId == caller.OrgId && d.PersonId == person.Id),
        ];
        foreach (var conn in ctx.PersonalConnections)
            ops.Add(ConnectionStore.RemoveOp(conn));
        if (ctx.McpOAuthTokens.Count > 0)
            ops.AddRange(McpOAuthTokenStore.RemoveOps(ctx.McpOAuthTokens));
        if (ctx.PersonalMailCalAccounts.Count > 0)
            ops.AddRange(MailCalAccountStore.RemoveOps(ctx.PersonalMailCalAccounts));
        if (ctx.PersonalSecrets.Count > 0)
            ops.AddRange(UserSecretStore.RemoveOps(ctx.PersonalSecrets));
        if (ctx.BrowserProfiles.Count > 0)
            ops.AddRange(BrowserProfileStore.RemoveOps(ctx.BrowserProfiles));
        foreach (var acpAgent in ctx.PersonalAcpAgents)
        {
            acpAgent.ArchivedAt = now;
            ops.Add(MartenOps.Store(acpAgent));
        }
        if (ctx.ExternalAgentSessions.Count > 0)
            ops.AddRange(ExternalAgentSessionStore.DeleteOps(ctx.ExternalAgentSessions));
        foreach (var sshBinding in ctx.PersonalSshBindings)
            ops.Add(MartenOps.Delete<WorkspaceBinding>(sshBinding.Id));
        foreach (var sshTarget in ctx.PersonalSshTargets)
        {
            if (sshTarget.SecretBlobId != Guid.Empty)
                ops.Add(MartenOps.Delete<SecretBlob>(sshTarget.SecretBlobId));
            ops.Add(MartenOps.Delete<SshWorkspaceTarget>(sshTarget.Id));
        }
        foreach (var key in ctx.ActiveKeys)
        {
            key.RevokedAt = now;
            ops.Add(MartenOps.Store(key));
        }
        var cascade = new OutgoingMessages();
        foreach (var rev in ctx.PendingRevocations)
        {
            ops.Add(rev.ToOp());
            cascade.Add(rev.Message);
        }
        foreach (var device in ctx.ActiveDevices)
        {
            device.RevokedAt = now;
            ops.Add(MartenOps.Store(device));
            cascade.Add(new UserDeviceRevoked(caller.OrgId, person.Id, device.Id));
        }

        var remainingActive = ctx.ActivePeople.Where(p => p.Id != person.Id).ToList();
        var roles = remainingActive.ToDictionary(p => new PersonId(p.Id), p => p.Role);
        var fallbackAdmin = RoomOwnership.FallbackAdmin(remainingActive);

        foreach (var room in ctx.SharedRooms)
        {
            List<Guid> before = [.. room.People];
            RoomOwnership.Remove(room, person.Id);
            if (room.Owner == person.Id)
            {
                var successor = RoomOwnership.HandOn(room, person.Id, roles, fallbackAdmin);
                ops.Add(MartenOps.Insert(new RoomAudit
                {
                    Id = Guid.NewGuid(),
                    RoomId = room.Id,
                    OrgId = room.OrgId,
                    Kind = RoomEventKind.OwnerChanged,
                    Actor = caller.Id,
                    Subject = successor,
                    At = now,
                }));
            }
            ops.Add(MartenOps.Update(room));
            ops.Add(MartenOps.Insert(new RoomAudit
            {
                Id = Guid.NewGuid(),
                RoomId = room.Id,
                OrgId = room.OrgId,
                Kind = RoomEventKind.PeopleChanged,
                Actor = caller.Id,
                Subject = person.Id,
                At = now,
            }));
            cascade.Add(new RoomPeopleChanged(room.Id, [person.Id]));
            cascade.Add(LifecycleNotice.RoomChanged(room, before));
        }

        SignIns.CloseChatsOnceSent(httpContext, connections, person.Id);
        var deactivatedPersonId = person.Id;
        httpContext.Response.OnCompleted(() =>
        {
            nodeConnections.AbortPerson(deactivatedPersonId);
            return Task.CompletedTask;
        });

        return (ops, cascade);
    }
}
