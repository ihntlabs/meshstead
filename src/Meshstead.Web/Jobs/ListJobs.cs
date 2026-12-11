using Marten;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools.Webhooks;
using Wolverine.Http;

namespace Meshstead.Web.Jobs;

public sealed record TargetRoomNames(IReadOnlyDictionary<Guid, string> ById);
public sealed record WebhookNames(IReadOnlyDictionary<Guid, string> ById);

public static class ListJobsEndpoint
{
    /// <summary>
    /// The caller's own jobs and their org (A-frame, skill wolverine-handlers-a-frame-architecture, "Compound handler for HTTP
    /// endpoints"). The jobs come through <see cref="JobStore.MineAsync"/>, the only reader. The caller is the caller middleware's
    /// (<c>[NotBody] Person caller</c>). Also finds any job whose active run is currently parked on a pending approval card.
    /// </summary>
    public static async Task<(IReadOnlyList<Job>, Organization, IReadOnlyDictionary<Guid, WaitingJobApproval>, TargetRoomNames, WebhookNames)> LoadAsync(
        [NotBody] Person caller,
        IQuerySession session,
        InboundWebhookStore webhookStore,
        CancellationToken ct)
    {
        var jobs = await JobStore.MineAsync(session, caller.Id, caller.OrgId, ct);
        var org = await JobGate.OrgAsync(caller, session, ct);
        var waiting = await LoadWaitingAsync(jobs, caller, session, ct);
        var targetRoomIds = jobs.Select(j => j.TargetRoomId).OfType<Guid>().Distinct().ToArray();
        var targetRoomNames = targetRoomIds.Length > 0
            ? (await session.LoadManyAsync<Room>(ct, targetRoomIds)).Where(r => !r.Gone).ToDictionary(r => r.Id, r => r.Name)
            : new Dictionary<Guid, string>();
        var webhookNames = jobs.Any(j => j.Arrival?.WebhookId is not null)
            ? (await webhookStore.ListInOrgAsync(session, caller.OrgId, ct)).ToDictionary(w => w.Id, w => w.Name)
            : new Dictionary<Guid, string>();
        return (jobs, org, waiting, new TargetRoomNames(targetRoomNames), new WebhookNames(webhookNames));
    }

    private static async Task<IReadOnlyDictionary<Guid, WaitingJobApproval>> LoadWaitingAsync(
        IReadOnlyList<Job> jobs,
        Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var running = jobs.Where(j => j.Run?.TurnId is not null).ToList();
        if (running.Count == 0) return new Dictionary<Guid, WaitingJobApproval>();

        var person = new PersonId(caller.Id);
        var roomIds = running
            .Select(j => j.TargetRoomId ?? (AgentId.TryParse(j.Agent, out var a) ? Room.PrivateRoomId(person, a) : Guid.Empty))
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToArray();
        if (roomIds.Length == 0) return new Dictionary<Guid, WaitingJobApproval>();

        var rooms = (await session.LoadManyAsync<Room>(ct, roomIds)).ToDictionary(r => r.Id);
        var threadIds = rooms.Values
            .Select(r => r.BriefsThreadId)
            .OfType<Guid>()
            .Distinct()
            .ToArray();
        if (threadIds.Length == 0) return new Dictionary<Guid, WaitingJobApproval>();

        var threads = (await session.LoadManyAsync<ConversationThread>(ct, threadIds))
            .Where(t => !t.Closed)
            .ToDictionary(t => t.Id);

        var waiting = new Dictionary<Guid, WaitingJobApproval>();
        foreach (var job in running)
        {
            if (job.Run?.TurnId is not { } turnId) continue;
            if (!AgentId.TryParse(job.Agent, out var agentId)) continue;
            var roomId = job.EffectiveRoomId(agentId);
            if (!rooms.TryGetValue(roomId, out var room) || room.BriefsThreadId is not { } tid) continue;
            if (!threads.TryGetValue(tid, out var thread)) continue;

            var card = thread.PendingApprovals.Values
                .Where(a => a.TurnId == turnId)
                .OrderBy(a => a.RequestedAt)
                .FirstOrDefault();
            if (card is not null)
                waiting[job.Id] = new WaitingJobApproval(card.RequestedAt, room.Id, thread.Id);
        }
        return waiting;
    }

    /// <summary>
    /// The caller's jobs by name, each as the page shows it (<see cref="JobRowView"/>: never the script), with the org's switch and the
    /// day's token budget. A pure function of what was loaded, and the clock.
    /// </summary>
    [WolverineGet("/api/jobs")]
    public static JobRows Get(
        [NotBody] IReadOnlyList<Job> jobs,
        [NotBody] Organization org,
        [NotBody] IReadOnlyDictionary<Guid, WaitingJobApproval> waiting,
        [NotBody] TargetRoomNames targetRoomNames,
        [NotBody] WebhookNames webhookNames,
        JobSettings settings,
        TimeProvider clock) =>
        JobRowView.Of(jobs, org.JobsPaused, settings.DailyTokens, clock.GetUtcNow(), waiting, targetRoomNames.ById, webhookNames.ById);
}
