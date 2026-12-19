using Marten;
using Meshstead.Agents;
using Meshstead.Devices;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Meshstead.WorkspaceBindings;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Devices;

public sealed record RevokeWorkspaceHostCleanup(
    IReadOnlyList<WorkspaceBinding> Bindings,
    IReadOnlyList<AgentDefinition> AcpAgents,
    IReadOnlyList<ExternalAgentSession> ExternalSessions,
    IReadOnlyList<Guid> AdminIds);

public static class RevokeWorkspaceHostEndpoint
{
    public static async Task<(ProblemDetails, UserDevice?, RevokeWorkspaceHostCleanup?)> LoadAsync(
        Guid deviceId,
        [NotBody] Person caller,
        IQuerySession session,
        UserDeviceStore devices,
        WorkspaceBindingStore bindings,
        ExternalAgentSessionStore externalSessions,
        CancellationToken ct)
    {
        var host = await devices.FindActiveWorkspaceHostAsync(caller.OrgId, deviceId, ct);
        if (host is null)
            return (Refusals.NotFound(), null, null);

        var batch = session.CreateBatchQuery();
        var acpAgentsRead = batch.Query<AgentDefinition>()
            .Where(a => a.OrgId == caller.OrgId
                && a.OwnerPersonId == null
                && a.Runtime == AgentRuntimeKind.ExternalAcp
                && a.ArchivedAt == null)
            .ToList();
        var adminsRead = batch.Query<Person>()
            .Where(p => p.OrgId == caller.OrgId && p.DisabledAt == null && p.Role == OrgRole.Admin)
            .Select(p => p.Id)
            .ToList();
        await batch.Execute(ct);

        var deviceBindings = await bindings.ListByDeviceAsync(caller.OrgId, deviceId, ct);
        var matchingAgents = (await acpAgentsRead).Where(a => a.External?.DeviceId == deviceId).ToList();
        var sessions = await externalSessions.ListByDeviceAsync(caller.OrgId, deviceId, ct);

        return (
            WolverineContinue.NoProblems,
            host,
            new RevokeWorkspaceHostCleanup(deviceBindings, matchingAgents, sessions, await adminsRead));
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverineDelete("/api/admin/workspace-hosts/{deviceId:guid}"), EmptyResponse]
    public static (IEnumerable<IMartenOp>, OutgoingMessages) Delete(
        [NotBody] UserDevice host,
        [NotBody] RevokeWorkspaceHostCleanup cleanup,
        [NotBody] Person caller,
        HttpContext httpContext,
        NodeConnectionRegistry registry,
        HubNodeApprovalNotifier notifier,
        TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        host.RevokedAt = now;
        var hostId = host.Id;
        var notifyIds = cleanup.AdminIds.ToArray();

        httpContext.Response.OnCompleted(async () =>
        {
            registry.AbortDevice(hostId);
            await notifier.NotifyPeopleDevicesChangedAsync(notifyIds, CancellationToken.None);
        });

        var audit = OrgAudit.Of(caller.OrgId, OrgAuditKind.LanBridgesToggled, caller.Id, now);
        List<IMartenOp> ops = [MartenOps.Update(host), MartenOps.Insert(audit)];

        foreach (var agent in cleanup.AcpAgents)
        {
            agent.ArchivedAt = now;
            ops.Add(MartenOps.Store(agent));
        }
        if (cleanup.ExternalSessions.Count > 0)
            ops.AddRange(ExternalAgentSessionStore.DeleteOps(cleanup.ExternalSessions));

        OutgoingMessages outgoing = [new UserDeviceRevoked(host.OrgId, host.PersonId, host.Id)];
        foreach (var b in cleanup.Bindings)
        {
            ops.Add(MartenOps.Delete<WorkspaceBinding>(b.Id));
            outgoing.Add(new CleanupNodeWorkspace(
                b.OrgId,
                b.OwnerPersonId,
                b.DeviceId,
                b.WorkspaceKey,
                (int)b.TargetKind,
                b.RootAlias));
        }

        return (ops, outgoing);
    }
}
