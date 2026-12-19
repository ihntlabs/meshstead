using Marten;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Devices;

public sealed record ExternalNodeAgentsSettingRequest(bool? AllowExternalNodeAgents);

/// <summary>Admin response carrying only the boolean switch (no user-named strings, per <c>AdminAnswerTests</c>).</summary>
public sealed record ExternalNodeAgentsSettingView(bool AllowExternalNodeAgents);

public static class PutExternalNodeAgentsEndpoint
{
    public static async Task<Organization> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        await session.LoadAsync<Organization>(caller.OrgId, ct)
        ?? throw new InvalidOperationException("The caller's org does not exist.");

    public static ProblemDetails Validate(ExternalNodeAgentsSettingRequest? cmd)
    {
        if (cmd?.AllowExternalNodeAgents is null)
            return Refusals.BadRequest("Specify whether external bridged node agents are allowed.");
        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/external-node-agents")]
    public static (ExternalNodeAgentsSettingView, IStorageAction<Organization>, IStorageAction<OrgAudit>, OutgoingMessages) Put(
        ExternalNodeAgentsSettingRequest cmd,
        [NotBody] Organization org,
        [NotBody] Person caller,
        TimeProvider clock)
    {
        var next = cmd.AllowExternalNodeAgents!.Value;
        var changed = org.AllowExternalNodeAgents != next;
        if (!changed)
        {
            return (
                new ExternalNodeAgentsSettingView(org.AllowExternalNodeAgents),
                Storage.Nothing<Organization>(),
                Storage.Nothing<OrgAudit>(),
                []);
        }

        org.AllowExternalNodeAgents = next;
        var audit = OrgAudit.Of(org.Id, OrgAuditKind.PersonalDevicesToggled, caller.Id, clock.GetUtcNow());
        OutgoingMessages outgoing = [];
        if (!next)
            outgoing.Add(new OrgExternalNodeAgentsDisabled(org.Id));

        return (
            new ExternalNodeAgentsSettingView(org.AllowExternalNodeAgents),
            Storage.Update(org),
            Storage.Insert(audit),
            outgoing);
    }
}
