using JasperFx;
using Marten;
using Meshstead.Artifacts;
using Meshstead.Jobs;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Tools.Webhooks;
using Meshstead.Turns;
using Meshstead.Webhooks;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Marten;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Web.Webhooks;

/// <summary>
/// Delivers a verified inbound webhook payload to a single bound <see cref="Job"/> on the <c>jobs</c> queue:
/// stores the scrubbed gated <see cref="Artifact"/> and calls <see cref="JobRuns.ArrivalChecked"/> with <c>ForceWake = true</c>,
/// or records <see cref="JobOutcomes.SkippedBusy"/> if the job already has an active run.
/// </summary>
public static class DeliverWebhookToJobHandler
{
    private const int MaxSeenKeys = 200;

    public static void Configure(HandlerChain chain) =>
        chain.OnException<ConcurrencyException>().OrInner<ConcurrencyException>()
            .Or<DocumentAlreadyExistsException>().OrInner<DocumentAlreadyExistsException>()
            .RetryTimes(3);

    public sealed record DeliveryScene(
        Job Job,
        JobScene JobScene,
        WebhookPayloadDoc? Payload,
        InboundWebhookStats Stats,
        HeldSecrets Held);

    public static async Task<DeliveryScene?> LoadAsync(
        DeliverWebhookToJob msg,
        IDocumentSession session,
        InboundWebhookStore webhookStore,
        IEnumerable<IKnownSecrets> secretSources,
        CancellationToken ct)
    {
        var job = await JobStore.LoadAsync(session, msg.JobId, ct);
        if (job is null || job.OrgId != msg.OrgId || job.State != JobState.On) return null;
        if (job.Arrival is not { Source: JobArrivalSource.Webhook } arr || arr.WebhookId != msg.WebhookId) return null;

        var jobScene = await JobScene.LoadAsync(session, job, ct);
        var payload = await webhookStore.LoadPayloadAsync(session, msg.OrgId, msg.PayloadId, ct);
        var stats = await webhookStore.LoadOrNewStatsAsync(session, msg.OrgId, msg.WebhookId, ct);

        var heldList = new List<string>();
        foreach (var src in secretSources)
        {
            var listed = await src.ListAsync(ct);
            heldList.AddRange(src.ForContent(listed));
        }

        return new DeliveryScene(job, jobScene, payload, stats, HeldSecrets.Of(heldList));
    }

    public static HandlerContinuation Validate(DeliveryScene? scene) =>
        scene is null ? HandlerContinuation.Stop : HandlerContinuation.Continue;

    public static (IEnumerable<IMartenOp>, OutgoingMessages) Handle(
        DeliverWebhookToJob msg,
        DeliveryScene scene,
        TimeProvider clock)
    {
        var job = scene.Job;
        var now = clock.GetUtcNow();
        if (scene.JobScene.Org is null || scene.JobScene.Org.JobsPaused)
            return ([], []);

        if (job.Arrival!.SeenKeys?.Contains(msg.ReceiptId) == true)
            return ([], []);

        if (job.Run is not null)
        {
            var runId = JobIds.ArrivalRunId(job, msg.ReceiptId);
            job.RecentRuns ??= [];
            job.RecentRuns.Insert(0, new JobRunRecord(
                runId,
                msg.ReceivedAt,
                now,
                now,
                JobOutcomes.SkippedBusy,
                RoomId: null,
                ThreadId: null,
                TurnId: null,
                MessageId: null,
                TokensUsed: 0,
                Error: "Skipped: job was already running when a webhook arrived."));
            if (job.RecentRuns.Count > JobLimits.MaxRecentRuns)
                job.RecentRuns.RemoveRange(JobLimits.MaxRecentRuns, job.RecentRuns.Count - JobLimits.MaxRecentRuns);

            scene.Stats.SkippedBusyCount++;
            return ([MartenOps.Update(job), MartenOps.Store(scene.Stats)], []);
        }

        if (scene.Payload is null)
            return ([], []);

        var arrivalRunId = JobIds.ArrivalRunId(job, msg.ReceiptId);
        var trigger = JobIds.TriggerId(arrivalRunId);
        var turn = TurnIds.ForTrigger(trigger, job.Agent).Value;

        var cleaned = AnswerText.Clean(scene.Payload.FormattedBody, scene.Held, out _, out _);
        if (cleaned.Length > JobLimits.MaxCheckOutputChars)
            cleaned = cleaned[..JobLimits.MaxCheckOutputChars];

        var seenKeys = new List<string>(job.Arrival.SeenKeys ?? []);
        seenKeys.Add(msg.ReceiptId);
        if (seenKeys.Count > MaxSeenKeys)
            seenKeys.RemoveRange(0, seenKeys.Count - MaxSeenKeys);

        job.Run = new JobRun(arrivalRunId, msg.ReceivedAt, now, TurnId: null, SeenDigest: null, ClaimedFirstAt: now);

        var (ops, notices) = JobRuns.ArrivalChecked(
            job,
            new ArrivalCheckDone(
                job.Id,
                arrivalRunId,
                cleaned,
                CheckedAt: now,
                UpdatedCursor: null,
                UpdatedSeenKeys: seenKeys,
                ForceWake: true),
            scene.JobScene,
            now);

        if (job.Instruction is null)
            return (ops, notices);

        var artifact = new Artifact
        {
            Id = JobCheckTool.ArtifactId(turn),
            OrgId = job.OrgId,
            Kind = Artifact.CheckOutput,
            Name = JobTools.Check,
            Scope = JobChecks.OutputScope(job).ToString(),
            Text = cleaned,
            Length = cleaned.Length,
            Cut = false,
            CreatedInTurn = turn,
            CreatedAt = now,
        };

        return ([MartenOps.Store(artifact), .. ops], notices);
    }
}
