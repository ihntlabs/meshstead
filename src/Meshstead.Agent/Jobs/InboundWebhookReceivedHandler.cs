using Marten;
using Meshstead.Orgs;
using Wolverine;

namespace Meshstead.Jobs;

/// <summary>
/// Fans out an <see cref="InboundWebhookReceived"/> event to every active <see cref="Job"/> in the same organization
/// bound to that webhook whose <see cref="JobArrivalTrigger.EventFilter"/> matches.
/// </summary>
public static class InboundWebhookReceivedHandler
{
    public sealed record MatchedJobs(IReadOnlyList<Guid> JobIds);

    public static async Task<MatchedJobs?> LoadAsync(
        InboundWebhookReceived msg,
        IDocumentSession session,
        CancellationToken ct)
    {
        var org = await session.LoadAsync<Organization>(msg.OrgId, ct);
        if (org is null || org.JobsPaused) return null;

        var jobs = await JobStore.InOrgAsync(session, msg.OrgId, ct);
        var matched = new List<Guid>();
        foreach (var j in jobs)
        {
            if (j.OrgId != msg.OrgId || j.State != JobState.On) continue;
            if (j.Arrival is not { Source: JobArrivalSource.Webhook } arr) continue;
            if (arr.WebhookId != msg.WebhookId) continue;
            if (!EventMatches(arr.EventFilter, msg.EventType)) continue;
            matched.Add(j.Id);
        }

        return new MatchedJobs(matched);
    }

    public static OutgoingMessages Handle(InboundWebhookReceived msg, MatchedJobs? scene)
    {
        var outgoing = new OutgoingMessages();
        if (scene is null) return outgoing;

        foreach (var jobId in scene.JobIds)
        {
            outgoing.Add(new DeliverWebhookToJob(
                jobId, msg.OrgId, msg.WebhookId, msg.PayloadId, msg.ReceiptId, msg.EventType, msg.ReceivedAt));
        }
        return outgoing;
    }

    public static bool EventMatches(string? filter, string eventType)
    {
        if (string.IsNullOrWhiteSpace(filter)) return true;
        var ev = (eventType ?? "").Trim();
        if (ev.Length == 0) return false;
        foreach (var part in filter.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part == "*") return true;
            if (part.EndsWith('*'))
            {
                if (ev.StartsWith(part[..^1], StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            else if (string.Equals(ev, part, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}
