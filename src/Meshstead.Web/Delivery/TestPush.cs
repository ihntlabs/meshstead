using Marten;
using Meshstead.Delivery;
using Meshstead.Identity;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Delivery;

public sealed record TestPushResponse(int Sent, int Removed, int Failed);

public static class TestPushEndpoint
{
    public static async Task<(ProblemDetails, IReadOnlyList<PushDevice>?, MeshsteadUser?)> LoadAsync(
        Guid? deviceId,
        [NotBody] Person caller,
        IQuerySession session,
        UserManager<MeshsteadUser> users,
        CancellationToken ct)
    {
        var (problem, login) = await SignIns.LoadLoginAsync(caller, users);
        if (problem.Status is not null) return (problem, null, null);

        if (deviceId is { } id)
        {
            var single = await session.LoadAsync<PushDevice>(id, ct);
            if (single is null || single.OrgId != caller.OrgId || single.PersonId != caller.Id)
                return (Refusals.NotFound(), null, null);
            return (WolverineContinue.NoProblems, [single], login);
        }

        var devices = await session.Query<PushDevice>()
            .Where(d => d.OrgId == caller.OrgId && d.PersonId == caller.Id)
            .ToListAsync(ct);
        return (WolverineContinue.NoProblems, devices, login);
    }

    [WolverinePost("/api/me/push/test")]
    public static async Task<TestPushResponse> Post(
        [NotBody] IReadOnlyList<PushDevice> devices,
        [NotBody] MeshsteadUser login,
        IDocumentSession session,
        IWebPushTransport transport,
        TimeProvider clock,
        CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var sent = 0;
        var removed = 0;
        var failed = 0;

        foreach (var device in devices)
        {
            if (string.IsNullOrEmpty(login.SecurityStamp)
                || !string.Equals(device.SecurityStamp, login.SecurityStamp, StringComparison.Ordinal)
                || now - device.LastSeenAt > SendWebPushHandler.DeviceMaxIdle)
            {
                session.Delete(device);
                removed++;
                continue;
            }

            var result = await transport.SendAsync(
                device,
                new WebPushPayload("Meshstead", "Notifications work on this device.", "/settings/notifications", "meshstead-test", "meshstead-test"),
                ct);

            switch (result.Outcome)
            {
                case WebPushSendOutcome.Sent:
                    device.LastPushedAt = now;
                    session.Store(device);
                    sent++;
                    break;
                case WebPushSendOutcome.Gone:
                    session.Delete(device);
                    removed++;
                    break;
                default:
                    failed++;
                    break;
            }
        }

        return new TestPushResponse(sent, removed, failed);
    }
}
