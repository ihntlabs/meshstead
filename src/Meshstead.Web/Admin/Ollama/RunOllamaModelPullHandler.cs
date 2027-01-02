using Marten;
using Meshstead.Messages;
using Meshstead.Providers;
using Meshstead.Secrets;
using Meshstead.Tools;
using Microsoft.AspNetCore.Mvc;

namespace Meshstead.Web.Admin.Ollama;

/// <summary>
/// Background worker for <see cref="RunOllamaModelPull"/>. Coordinates every row update under
/// <c>pg_advisory_xact_lock(hashtext("ollama-pull:{pullId}"))</c> with a non-cancelled 15-second commit token
/// so progress ticks never collide with cancellation and swept rows are never resurrected.
/// </summary>
public static class RunOllamaModelPullHandler
{
    private static readonly TimeSpan ProgressThrottle = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DbCommitTimeout = TimeSpan.FromSeconds(15);
    private const int MaxConsecutiveProgressErrors = 5;

    private sealed record PullSnapshot(Guid Id, Guid OrgId, string ProviderName, string ModelName);

    public static async Task HandleAsync(
        RunOllamaModelPull msg,
        IDocumentStore store,
        ProviderDirectory directory,
        ISecretProtector protector,
        IOllamaAdminClient ollama,
        OllamaPullCancellationRegistry cancellations,
        IHostResolver resolver,
        GuardFloor floor,
        IHostApplicationLifetime lifetime,
        TimeProvider clock,
        ILogger<RunOllamaModelPull> logger,
        CancellationToken ct)
    {
        var hostStoppingToken = lifetime.ApplicationStopping;
        using var userCancelCts = new CancellationTokenSource();

        try
        {
            // 1. Startup / idempotency check under the per-pull lock.
            var snapshot = await BeginPullAsync(store, msg.PullId, cancellations, clock);
            if (snapshot is null)
                return;

            using var registration = cancellations.Register(
                snapshot.Id,
                snapshot.OrgId,
                snapshot.ProviderName,
                userCancelCts);

            // 2. Re-validate provider ownership and SSRF guard immediately before connecting.
            ProblemDetails? problem;
            OllamaProviderTarget? provider;
            Uri? ollamaBaseUri;
            await using (var query = store.QuerySession())
            {
                (problem, provider, ollamaBaseUri) = await OllamaProviderAccess.ResolveNetworkEligibleAsync(
                    snapshot.ProviderName,
                    snapshot.OrgId,
                    directory,
                    query,
                    protector,
                    resolver,
                    floor,
                    ct);
            }

            if (problem is not null)
            {
                var reason = OllamaTextSanitizer.ScrubAndSanitizeError(problem.Title, apiKey: null);
                if (string.IsNullOrWhiteSpace(reason))
                    reason = "This provider is no longer eligible for Ollama model pulls.";

                await MarkTerminalIfActiveAsync(
                    store,
                    snapshot.Id,
                    OllamaModelPullStatus.Failed,
                    "Failed",
                    reason,
                    completeBytes: false,
                    clock);
                return;
            }

            // 3. Stream POST /api/pull with separated cancellation tokens.
            using var maxDurationCts = new CancellationTokenSource(OllamaModelPull.MaxPullDuration, clock);
            using var linkedStreamCts = CancellationTokenSource.CreateLinkedTokenSource(
                ct,
                hostStoppingToken,
                userCancelCts.Token,
                maxDurationCts.Token);

            var lastWrite = clock.GetUtcNow();
            var lastPhase = "Connecting to Ollama";
            var consecutiveProgressErrors = 0;

            OllamaPullResult result;
            try
            {
                result = await ollama.PullModelAsync(
                    ollamaBaseUri!,
                    provider!.ApiKey,
                    snapshot.ModelName,
                    async (update, _) =>
                    {
                        if (userCancelCts.IsCancellationRequested || cancellations.IsCancelRequested(snapshot.Id))
                        {
                            userCancelCts.Cancel();
                            return;
                        }

                        var now = clock.GetUtcNow();
                        var elapsed = now - lastWrite;
                        var phaseChanged = !string.Equals(update.Phase, lastPhase, StringComparison.Ordinal);
                        if (!phaseChanged && elapsed < ProgressThrottle && elapsed < HeartbeatInterval)
                            return;

                        try
                        {
                            var keptActive = await TryUpdateProgressAsync(store, snapshot.Id, update, now);
                            consecutiveProgressErrors = 0;
                            if (!keptActive)
                            {
                                userCancelCts.Cancel();
                                return;
                            }

                            lastWrite = now;
                            lastPhase = update.Phase;
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            consecutiveProgressErrors++;
                            logger.LogWarning(
                                "Transient progress write error {Attempt}/{Max} for Ollama model pull {PullId}: {ExceptionType}.",
                                consecutiveProgressErrors,
                                MaxConsecutiveProgressErrors,
                                snapshot.Id,
                                ex.GetType().Name);
                            if (consecutiveProgressErrors >= MaxConsecutiveProgressErrors)
                                throw;
                        }
                    },
                    linkedStreamCts.Token);
            }
            catch (OperationCanceledException) when (userCancelCts.IsCancellationRequested || cancellations.IsCancelRequested(snapshot.Id))
            {
                await MarkTerminalIfActiveAsync(
                    store,
                    snapshot.Id,
                    OllamaModelPullStatus.Cancelled,
                    "Cancelled",
                    error: null,
                    completeBytes: false,
                    clock);
                return;
            }
            catch (OperationCanceledException) when (hostStoppingToken.IsCancellationRequested && !userCancelCts.IsCancellationRequested)
            {
                // Leave the row active so Wolverine redelivers the envelope after restart.
                logger.LogInformation("Deferring Ollama model pull {PullId} for graceful host shutdown.", snapshot.Id);
                throw new OperationCanceledException(hostStoppingToken);
            }
            catch (OllamaStreamIdleTimeoutException)
            {
                await MarkTerminalIfActiveAsync(
                    store,
                    snapshot.Id,
                    OllamaModelPullStatus.Failed,
                    "Failed",
                    "The pull timed out after 5 minutes without progress from Ollama.",
                    completeBytes: false,
                    clock);
                return;
            }
            catch (OperationCanceledException) when (maxDurationCts.IsCancellationRequested || (ct.IsCancellationRequested && !hostStoppingToken.IsCancellationRequested))
            {
                await MarkTerminalIfActiveAsync(
                    store,
                    snapshot.Id,
                    OllamaModelPullStatus.Failed,
                    "Failed",
                    "The model pull exceeded the 2-hour time limit.",
                    completeBytes: false,
                    clock);
                return;
            }

            // 4. Classify non-throwing stream termination.
            if (userCancelCts.IsCancellationRequested || cancellations.IsCancelRequested(snapshot.Id))
            {
                await MarkTerminalIfActiveAsync(
                    store,
                    snapshot.Id,
                    OllamaModelPullStatus.Cancelled,
                    "Cancelled",
                    error: null,
                    completeBytes: false,
                    clock);
                return;
            }

            if (hostStoppingToken.IsCancellationRequested && !userCancelCts.IsCancellationRequested)
            {
                logger.LogInformation("Deferring Ollama model pull {PullId} for graceful host shutdown.", snapshot.Id);
                throw new OperationCanceledException(hostStoppingToken);
            }

            if (maxDurationCts.IsCancellationRequested || (ct.IsCancellationRequested && !hostStoppingToken.IsCancellationRequested))
            {
                await MarkTerminalIfActiveAsync(
                    store,
                    snapshot.Id,
                    OllamaModelPullStatus.Failed,
                    "Failed",
                    "The model pull exceeded the 2-hour time limit.",
                    completeBytes: false,
                    clock);
                return;
            }

            if (result.Succeeded)
            {
                await MarkTerminalIfActiveAsync(
                    store,
                    snapshot.Id,
                    OllamaModelPullStatus.Succeeded,
                    "Completed",
                    error: null,
                    completeBytes: true,
                    clock);
            }
            else
            {
                var error = string.IsNullOrWhiteSpace(result.Error)
                    ? "Ollama could not complete the model pull."
                    : OllamaTextSanitizer.ScrubAndSanitizeError(result.Error, provider.ApiKey);
                if (string.IsNullOrWhiteSpace(error))
                    error = "Ollama could not complete the model pull.";
                await MarkTerminalIfActiveAsync(
                    store,
                    snapshot.Id,
                    OllamaModelPullStatus.Failed,
                    "Failed",
                    error,
                    completeBytes: false,
                    clock);
            }
        }
        catch (OperationCanceledException) when (hostStoppingToken.IsCancellationRequested && !userCancelCts.IsCancellationRequested)
        {
            // Never swallow graceful shutdown cancellations; let Wolverine leave the envelope unacknowledged.
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && !userCancelCts.IsCancellationRequested)
        {
            // Covers step-timeout cancellations occurring during pre-stream setup (BeginPullAsync / ResolveNetworkEligibleAsync).
            await MarkTerminalIfActiveAsync(
                store,
                msg.PullId,
                OllamaModelPullStatus.Failed,
                "Failed",
                "The model pull exceeded the 2-hour time limit.",
                completeBytes: false,
                clock);
        }
        catch (Exception ex)
        {
            // Log only the exception type name (never raw message/key).
            logger.LogWarning("Ollama model pull {PullId} stopped due to unexpected {ExceptionType}.", msg.PullId, ex.GetType().Name);
            try
            {
                await MarkTerminalIfActiveAsync(
                    store,
                    msg.PullId,
                    OllamaModelPullStatus.Failed,
                    "Failed",
                    "The model pull stopped due to an unexpected internal error.",
                    completeBytes: false,
                    clock);
            }
            catch (Exception finishEx)
            {
                logger.LogWarning("Ollama model pull {PullId} failure finisher hit {ExceptionType}.", msg.PullId, finishEx.GetType().Name);
            }
        }
    }

    private static async Task<PullSnapshot?> BeginPullAsync(
        IDocumentStore store,
        Guid pullId,
        OllamaPullCancellationRegistry cancellations,
        TimeProvider clock)
    {
        using var commitCts = new CancellationTokenSource(DbCommitTimeout);
        await using var session = store.LightweightSession();
        await OllamaProviderAccess.LockPullAsync(session, pullId, commitCts.Token);

        var pull = await session.LoadAsync<OllamaModelPull>(pullId, commitCts.Token);
        if (pull is null || !pull.IsActive)
            return null;

        var now = clock.GetUtcNow();
        if (cancellations.IsCancelRequested(pullId))
        {
            pull.Status = OllamaModelPullStatus.Cancelled;
            pull.Phase = "Cancelled";
            pull.Error = null;
            pull.ActiveKey = OllamaModelPull.TerminalActiveKey(pull.ProviderName, pull.ModelName, pull.Id);
            pull.CompletedAt = now;
            pull.UpdatedAt = now;
            session.Update(pull);
            await session.SaveChangesAsync(commitCts.Token);
            return null;
        }

        pull.Status = OllamaModelPullStatus.Running;
        pull.Phase = "Connecting to Ollama";
        pull.UpdatedAt = now;
        session.Update(pull);
        await session.SaveChangesAsync(commitCts.Token);

        return new PullSnapshot(pull.Id, pull.OrgId, pull.ProviderName, pull.ModelName);
    }

    private static async Task<bool> TryUpdateProgressAsync(
        IDocumentStore store,
        Guid pullId,
        OllamaPullProgressUpdate update,
        DateTimeOffset now)
    {
        using var commitCts = new CancellationTokenSource(DbCommitTimeout);
        await using var session = store.LightweightSession();
        await OllamaProviderAccess.LockPullAsync(session, pullId, commitCts.Token);

        var current = await session.LoadAsync<OllamaModelPull>(pullId, commitCts.Token);
        // Never call session.Store here: a swept or cancelled row must stay gone/terminal.
        if (current is null || !current.IsActive)
            return false;

        current.Status = OllamaModelPullStatus.Running;
        current.Phase = update.Phase;
        current.CurrentDigest = update.CurrentDigest;
        current.CompletedBytes = update.CompletedBytes;
        current.TotalBytes = update.TotalBytes;
        current.Percent = update.Percent;
        current.UpdatedAt = now;

        session.Update(current);
        await session.SaveChangesAsync(commitCts.Token);
        return true;
    }

    private static async Task MarkTerminalIfActiveAsync(
        IDocumentStore store,
        Guid pullId,
        OllamaModelPullStatus status,
        string phase,
        string? error,
        bool completeBytes,
        TimeProvider clock)
    {
        using var commitCts = new CancellationTokenSource(DbCommitTimeout);
        await using var session = store.LightweightSession();
        await OllamaProviderAccess.LockPullAsync(session, pullId, commitCts.Token);

        var current = await session.LoadAsync<OllamaModelPull>(pullId, commitCts.Token);
        if (current is null || !current.IsActive)
            return;

        var now = clock.GetUtcNow();
        current.Status = status;
        current.Phase = phase;
        current.Error = error;
        if (completeBytes)
        {
            current.Percent = 100;
            current.CompletedBytes = Math.Max(current.CompletedBytes, current.TotalBytes);
        }
        current.ActiveKey = OllamaModelPull.TerminalActiveKey(current.ProviderName, current.ModelName, current.Id);
        current.CompletedAt = now;
        current.UpdatedAt = now;

        session.Update(current);
        await session.SaveChangesAsync(commitCts.Token);
    }
}
