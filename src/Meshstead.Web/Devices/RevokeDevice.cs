using Marten;
using Meshstead.Agents;
using Meshstead.Devices;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.WorkspaceBindings;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Devices;

public sealed record RevokeDeviceCleanup(
    IReadOnlyList<WorkspaceBinding> Bindings,
    IReadOnlyList<AgentDefinition> AcpAgents,
    IReadOnlyList<ExternalAgentSession> ExternalSessions);

public static class RevokeDeviceEndpoint
{
    public static async Task<(ProblemDetails, UserDevice?, RevokeDeviceCleanup?)> LoadAsync(
        Guid deviceId,
        [NotBody] Person caller,
        IQuerySession session,
        UserDeviceStore devices,
        WorkspaceBindingStore bindings,
        ExternalAgentSessionStore externalSessions,
        CancellationToken ct)
    {
        var device = await devices.FindOwnedAsync(caller.OrgId, caller.Id, deviceId, ct);
        if (device is null)
            return (Refusals.NotFound(), null, null);

        var deviceBindings = await bindings.ListByDeviceAsync(caller.OrgId, deviceId, ct);
        var acpAgents = await session.Query<AgentDefinition>()
            .Where(a => a.OrgId == caller.OrgId
                && a.OwnerPersonId == caller.Id
                && a.Runtime == AgentRuntimeKind.ExternalAcp
                && a.ArchivedAt == null)
            .ToListAsync(ct);
        var matchingAgents = acpAgents.Where(a => a.External?.DeviceId == deviceId).ToList();
        var sessions = await externalSessions.ListByDeviceAsync(caller.OrgId, deviceId, ct);

        return (WolverineContinue.NoProblems, device, new RevokeDeviceCleanup(deviceBindings, matchingAgents, sessions));
    }

    [WolverineDelete("/api/me/devices/{deviceId:guid}"), EmptyResponse]
    public static (IEnumerable<IMartenOp>, OutgoingMessages) Delete(
        [NotBody] UserDevice device,
        [NotBody] RevokeDeviceCleanup cleanup,
        HttpContext httpContext,
        NodeConnectionRegistry registry,
        HubNodeApprovalNotifier notifier,
        TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        device.RevokedAt = now;
        var deviceId = device.Id;
        var personId = device.PersonId;
        httpContext.Response.OnCompleted(() =>
        {
            registry.AbortDevice(deviceId);
            return notifier.NotifyDevicesChangedAsync(personId, CancellationToken.None);
        });

        List<IMartenOp> ops = [MartenOps.Update(device)];
        foreach (var agent in cleanup.AcpAgents)
        {
            agent.ArchivedAt = now;
            ops.Add(MartenOps.Store(agent));
        }
        if (cleanup.ExternalSessions.Count > 0)
            ops.AddRange(ExternalAgentSessionStore.DeleteOps(cleanup.ExternalSessions));

        OutgoingMessages outgoing = [new UserDeviceRevoked(device.OrgId, device.PersonId, device.Id)];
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
