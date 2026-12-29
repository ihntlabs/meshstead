using System.Text;
using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Microsoft.Extensions.Logging;

namespace Meshstead.Turns;

/// <summary>
/// Executes an external HTTP A2A v1.0 peer agent turn (<see cref="AgentRuntimeKind.ExternalA2a"/>):
/// re-verifies Wall-1 access (<see cref="GroupAccess.CanAccessAgent"/>), sends only scrubbed prompt text
/// (plus a bounded scrubbed history summary on the first turn before a <c>contextId</c> exists),
/// keeps the turn lease alive with <see cref="TurnLeaseRecord"/> heartbeats, registers cancellation in
/// <see cref="A2aTurnCancellationRegistry"/> for remote <c>tasks/cancel</c>, scrubs every streamed delta,
/// status message, artifact chunk, and error through <c>WithoutAnsi -&gt; InvisibleUnicode -&gt; AnswerText.Clean -&gt; InvisibleUnicode</c>,
/// and persists <c>A2aContextId</c>/<c>A2aLastTaskId</c> in <see cref="ExternalAgentSession"/> (<c>DeviceId = Guid.Empty</c>).
/// </summary>
public static class RunA2aAgentTurnHandler
{
    public const int MaxFallbackHistoryChars = 8_000;
    public const int FallbackHistoryMessages = 20;

    internal sealed record A2aTurnOps(
        Func<Guid, Guid, CancellationToken, Task<LoadedTurn?>> LoadAsync,
        Func<Guid, Guid, Func<TurnRecord?, bool>, Func<IList<object>, ConversationThread?, TurnRecord?, ValueTask>, CancellationToken, Task<bool>> WriteAsync,
        Func<TurnContext, OrgSnapshot, Guid, CancellationToken, Task<string>> ReadRecentHistoryAsync,
        Func<CancellationToken, Task<IReadOnlyList<string>?>> LoadSecretsAsync,
        IA2aAgentClient Client,
        IA2aAgentSecretReader SecretReader,
        ITurnNotifier Notifier,
        IExternalAgentSessionAccess ExternalSessions,
        A2aTurnCancellationRegistry CancellationRegistry,
        TurnSettings Settings,
        TimeProvider Clock,
        ILogger Logger,
        TimeSpan? HeartbeatInterval = null,
        Func<Guid, Guid, DateTimeOffset, CancellationToken, Task<bool>>? HeartbeatLeaseAsync = null);

    public static async Task Handle(
        RunA2aAgentTurn cmd,
        IDocumentStore store,
        IOrgSnapshotSource snapshots,
        ITurnNotifier notifier,
        TurnWriter writer,
        TurnSettings settings,
        IA2aAgentClient a2aClient,
        TimeProvider clock,
        ILogger<RunA2aAgentTurn> logger,
        CancellationToken ct,
        IExternalAgentSessionAccess? externalSessions = null,
        IA2aAgentSecretReader? secretReader = null,
        A2aTurnCancellationRegistry? cancellationRegistry = null,
        IEnumerable<IKnownSecrets>? secretSources = null,
        TurnDrainCoordinator? drain = null)
    {
        IDisposable? drainLease = null;
        if (drain is not null && !drain.TryEnterStep(out drainLease))
        {
            logger.LogInformation("Deferring A2A turn {TurnId} for thread {ThreadId} because shutdown drain is active.", cmd.TurnId, cmd.ThreadId);
            return;
        }

        using (drainLease)
        {
            var ops = new A2aTurnOps(
                LoadAsync: (threadId, turnId, token) => TurnLoader.LoadAsync(store, snapshots, threadId, turnId, token),
                WriteAsync: (threadId, turnId, guard, body, token) =>
                    writer.WriteAsync(threadId, turnId, guard, async w =>
                    {
                        var events = new List<object>();
                        await body(events, w.Stream.Aggregate, w.Record);
                        foreach (var ev in events)
                            w.Stream.AppendOne(ev);
                    }, token),
                ReadRecentHistoryAsync: async (ctx, org, excludeMessageId, token) =>
                {
                    await using var q = store.QuerySession();
                    var history = await new MartenConversationReader(q).ReadAsync(ctx.Thread, ctx.Audience, org, FallbackHistoryMessages, token);
                    return FormatHistory(history, excludeMessageId);
                },
                LoadSecretsAsync: token => LoadKnownSecretsAsync(secretSources, logger, token),
                Client: a2aClient,
                SecretReader: secretReader ?? NoA2aAgentSecretReader.Instance,
                Notifier: notifier,
                ExternalSessions: externalSessions ?? NoExternalAgentSessionAccess.Instance,
                CancellationRegistry: cancellationRegistry ?? new A2aTurnCancellationRegistry(),
                Settings: settings,
                Clock: clock,
                Logger: logger,
                HeartbeatLeaseAsync: (threadId, turnId, at, token) => TurnLease.HeartbeatAsync(store, threadId, turnId, at, token));

            await ExecuteCoreAsync(cmd, ops, ct);
        }
    }

    internal static async Task ExecuteCoreAsync(RunA2aAgentTurn cmd, A2aTurnOps ops, CancellationToken ct)
    {
        LoadedTurn? loaded;
        try
        {
            loaded = await ops.LoadAsync(cmd.ThreadId, cmd.TurnId, ct);
        }
        catch (TurnCannotRunException e)
        {
            await FailQuietlyAsync(cmd, ops, null, "The agent", TurnNotices.FailureMessage("The agent"), e.Message, ct);
            return;
        }

        if (loaded is null || loaded.Record.Status != TurnStatus.Started)
            return;

        var ctx = loaded.Context;
        var agent = loaded.Agent;
        var a2a = agent.A2a;

        var refusal = ValidateWall1(ctx, agent, loaded.Org, loaded.Organization, loaded.Room);
        if (refusal is not null)
        {
            await FailTurnAsync(cmd, ops, ctx, refusal, refusal, ct);
            return;
        }

        // Load auth token (only through IA2aAgentSecretReader) and known secrets for Wall-3 scrubbing.
        var authToken = await ops.SecretReader.OpenAuthTokenAsync(agent, ct);
        var rawKnownSecrets = await ops.LoadSecretsAsync(ct);
        HeldSecrets? held;
        if (rawKnownSecrets is null)
        {
            held = null;
        }
        else if (!string.IsNullOrEmpty(authToken))
        {
            var combined = new List<string>(rawKnownSecrets.Count + 1);
            combined.AddRange(rawKnownSecrets);
            combined.Add(authToken);
            held = HeldSecrets.Of(combined);
        }
        else
        {
            held = HeldSecrets.Of(rawKnownSecrets);
        }

        string Scrub(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            var noAnsi = SecretForms.WithoutAnsi(text);
            var stripped = InvisibleUnicode.Sanitize(noAnsi);
            var cleaned = AnswerText.Clean(stripped, held, out _, out _);
            return InvisibleUnicode.Sanitize(cleaned);
        }

        if (a2a!.SecretBlobId is not null
            && !string.Equals(a2a.AuthScheme, A2aAuthSchemes.None, StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrEmpty(authToken))
        {
            var msg = $"Authentication credentials for @{agent.DisplayName} could not be decrypted.";
            await FailTurnAsync(cmd, ops, ctx, msg, "a2a_auth_unavailable", ct);
            return;
        }

        A2aAuthCredentials? auth = !string.IsNullOrEmpty(authToken)
            ? new A2aAuthCredentials(a2a.AuthScheme, a2a.AuthHeaderName, authToken)
            : null;

        // DeviceId = Guid.Empty is the sentinel for A2A peer sessions in ExternalAgentSession.
        var existingSession = await ops.ExternalSessions.GetAsync(ctx.Org.Value, ctx.Thread.Value, agent.Id, Guid.Empty, ct);
        var existingContextId = string.IsNullOrWhiteSpace(existingSession?.A2aContextId)
            ? null
            : existingSession.A2aContextId;

        var promptText = Scrub(loaded.Trigger.Text);
        string? fallbackSummary = null;
        if (existingContextId is null)
        {
            var rawHistory = await ops.ReadRecentHistoryAsync(ctx, loaded.Org, loaded.Trigger.Id, ct);
            var scrubbedHistory = Truncate(Scrub(rawHistory), MaxFallbackHistoryChars);
            if (!string.IsNullOrWhiteSpace(scrubbedHistory))
                fallbackSummary = scrubbedHistory;
        }

        var request = new A2aTurnRequest(
            OrgId: ctx.Org.Value,
            ThreadId: ctx.Thread.Value,
            TurnId: ctx.Turn.Value,
            AgentId: agent.Id,
            Config: a2a,
            ExistingContextId: existingContextId,
            PromptText: promptText,
            FallbackHistorySummary: fallbackSummary,
            Auth: auth);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var remoteCancelled = 0;
        using var cancelRegistration = ops.CancellationRegistry.Register(
            cmd.TurnId,
            linkedCts,
            async (taskId, cancelCt) =>
            {
                if (Interlocked.Exchange(ref remoteCancelled, 1) == 0)
                    await ops.Client.CancelTaskAsync(a2a, taskId, auth, cancelCt);
            });

        string? capturedContextId = existingContextId;
        string? capturedTaskId = null;

        async ValueTask OnUpdateAsync(A2aTurnUpdate update, CancellationToken updateCt)
        {
            if (!string.IsNullOrWhiteSpace(update.ContextId))
                capturedContextId = update.ContextId;

            if (!string.IsNullOrWhiteSpace(update.TaskId))
            {
                capturedTaskId = update.TaskId;
                ops.CancellationRegistry.SetTaskId(cmd.TurnId, update.TaskId);
            }

            switch (update.Kind)
            {
                case A2aTurnUpdateKind.TextDelta:
                case A2aTurnUpdateKind.ArtifactUpdate:
                    if (!string.IsNullOrEmpty(update.Text))
                    {
                        var scrubbed = Scrub(update.Text);
                        if (!string.IsNullOrEmpty(scrubbed))
                            await TurnNotices.NotifyAsync(ops.Logger, () => ops.Notifier.Delta(ctx, scrubbed));
                    }
                    break;

                case A2aTurnUpdateKind.StatusUpdate:
                    // Scrub status text defensively even when not forwarded as a reply delta.
                    if (!string.IsNullOrEmpty(update.Text))
                        _ = Scrub(update.Text);
                    break;
            }
        }

        var heartbeatInterval = ops.HeartbeatInterval ?? TimeSpan.FromSeconds(Math.Max(15, ops.Settings.Timeout.TotalSeconds / 2));
        using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(linkedCts.Token);
        var heartbeatTask = RunLeaseHeartbeatAsync(cmd, ops, heartbeatInterval, heartbeatCts.Token);

        A2aTurnResult result;
        try
        {
            result = await ops.Client.SendTurnAsync(request, OnUpdateAsync, linkedCts.Token);
        }
        catch (OperationCanceledException)
        {
            await StopHeartbeatAsync(heartbeatCts, heartbeatTask);
            if (!string.IsNullOrWhiteSpace(capturedTaskId) && Interlocked.Exchange(ref remoteCancelled, 1) == 0)
                await ops.Client.CancelTaskAsync(a2a, capturedTaskId, auth, CancellationToken.None);
            await StopTurnAsync(cmd, ops, ctx, CancellationToken.None);
            return;
        }
        catch (Exception ex)
        {
            await StopHeartbeatAsync(heartbeatCts, heartbeatTask);
            ops.Logger.LogWarning(ex, "A2A invocation failed for turn {TurnId} (agent {AgentId}).", cmd.TurnId, agent.Id);
            var detail = Scrub(ex.Message);
            await FailTurnAsync(cmd, ops, ctx, TurnNotices.FailureMessage(agent.DisplayName), detail, CancellationToken.None);
            return;
        }

        await StopHeartbeatAsync(heartbeatCts, heartbeatTask);

        if (linkedCts.IsCancellationRequested
            || string.Equals(result.ErrorCode, "cancelled", StringComparison.OrdinalIgnoreCase)
            || string.Equals(result.ErrorCode, "stopped", StringComparison.OrdinalIgnoreCase))
        {
            await StopTurnAsync(cmd, ops, ctx, CancellationToken.None);
            return;
        }

        if (!result.Ok)
        {
            var detail = Scrub(result.ErrorMessage ?? result.ErrorCode ?? "External A2A turn failed.");
            await FailTurnAsync(cmd, ops, ctx, TurnNotices.FailureMessage(agent.DisplayName), detail, CancellationToken.None);
            return;
        }

        var finalText = Scrub(result.FinalText ?? "");
        var finalContextId = !string.IsNullOrWhiteSpace(result.ContextId) ? result.ContextId : capturedContextId;
        var finalTaskId = !string.IsNullOrWhiteSpace(result.TaskId) ? result.TaskId : capturedTaskId;
        var finalStep = Math.Max(0, loaded.Record.Step) + 1;
        var now = ops.Clock.GetUtcNow();
        var messageId = Guid.NewGuid();
        var scopeStr = Scope.Room(ctx.Room).ToString();
        var triggerId = loaded.Trigger.Id;
        var postedOffRecord = false;
        var posted = false;

        var wrote = await ops.WriteAsync(
            cmd.ThreadId,
            cmd.TurnId,
            r => r is { Status: TurnStatus.Started },
            (events, thread, record) =>
            {
                if (thread is not null && record is not null && thread.StopReason(record) is { } stop)
                {
                    events.Add(new TurnPassed(cmd.TurnId, stop));
                    return ValueTask.CompletedTask;
                }

                postedOffRecord = thread?.OffRecord == true;
                events.Add(new TurnStepDecided(cmd.TurnId, finalStep, triggerId, ctx.Agent.Value, finalText, [], null, now,
                    OrgId: ctx.Org.Value, PersonId: ctx.Speaker.Value != Guid.Empty ? ctx.Speaker.Value : null));
                events.Add(new MessagePosted(
                    messageId,
                    ctx.Thread.Value,
                    ctx.Room.Value,
                    ctx.Org.Value,
                    AuthorKind.Agent,
                    ctx.Agent.Value,
                    finalText,
                    scopeStr,
                    now,
                    cmd.TurnId,
                    InReplyTo: triggerId,
                    OffRecord: postedOffRecord,
                    ActsFor: ctx.Speaker.Value));
                events.Add(new TurnCompleted(cmd.TurnId));
                posted = true;
                return ValueTask.CompletedTask;
            },
            CancellationToken.None);

        if (!wrote || !posted)
            return;

        if (!string.IsNullOrWhiteSpace(finalContextId) || !string.IsNullOrWhiteSpace(finalTaskId))
        {
            var sessionRow = new ExternalAgentSession
            {
                Id = existingSession?.Id ?? Guid.NewGuid(),
                OrgId = ctx.Org.Value,
                OwnerPersonId = ctx.Speaker.Value,
                ThreadId = ctx.Thread.Value,
                AgentId = agent.Id,
                DeviceId = Guid.Empty,
                AcpSessionId = "",
                A2aContextId = finalContextId,
                A2aLastTaskId = finalTaskId,
                CreatedAt = existingSession?.CreatedAt ?? now,
                UpdatedAt = now,
                Version = existingSession?.Version ?? Guid.Empty,
            };

            try
            {
                await ops.ExternalSessions.SaveAsync(sessionRow, CancellationToken.None);
            }
            catch (Exception ex)
            {
                ops.Logger.LogWarning(ex, "Could not persist A2A ExternalAgentSession for turn {TurnId}.", cmd.TurnId);
            }
        }

        var messageRecord = new MessageRecord
        {
            Id = messageId,
            ThreadId = ctx.Thread.Value,
            RoomId = ctx.Room.Value,
            OrgId = ctx.Org.Value,
            AuthorKind = AuthorKind.Agent,
            AuthorId = ctx.Agent.Value,
            Text = finalText,
            Scope = scopeStr,
            At = now,
            TurnId = cmd.TurnId,
            InReplyTo = triggerId,
            OffRecord = postedOffRecord,
            ActsFor = ctx.Speaker.Value,
        };

        await TurnNotices.NotifyAsync(ops.Logger, () => ops.Notifier.MessagePosted(messageRecord));
        await TurnNotices.NotifyAsync(ops.Logger, () => ops.Notifier.TurnCompleted(ctx));
    }

    internal static string? ValidateWall1(
        TurnContext ctx,
        AgentDefinition agent,
        OrgSnapshot orgSnapshot,
        Organization? org,
        Room? room)
    {
        if (agent.Runtime != AgentRuntimeKind.ExternalA2a || agent.A2a is null)
            return "This agent is not configured as an external A2A peer agent.";

        if (agent.ArchivedAt is not null)
            return $"@{agent.DisplayName} is archived and cannot answer turns.";

        if (agent.OwnerPersonId is not null)
            return "A2A peer agents must be org-scoped.";

        if (org is null)
            return "Organization not found.";

        if (room is { Archived: true } or { Gone: true } or { DeletingAt: not null })
            return "This room is archived or unavailable.";

        if (!GroupAccess.CanAccessAgent(agent, ctx.Speaker, orgSnapshot))
            return $"You do not have access to @{agent.DisplayName}.";

        return null;
    }

    private static async Task RunLeaseHeartbeatAsync(RunA2aAgentTurn cmd, A2aTurnOps ops, TimeSpan interval, CancellationToken ct)
    {
        if (interval <= TimeSpan.Zero || ops.HeartbeatLeaseAsync is null) return;
        try
        {
            using var timer = new PeriodicTimer(interval);
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (!await ops.HeartbeatLeaseAsync(cmd.ThreadId, cmd.TurnId, ops.Clock.GetUtcNow(), ct))
                    return;
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when the turn completes, fails, or is cancelled.
        }
        catch (Exception ex)
        {
            ops.Logger.LogWarning(ex, "A2A turn lease heartbeat stopped unexpectedly for turn {TurnId}.", cmd.TurnId);
        }
    }

    private static async Task StopHeartbeatAsync(CancellationTokenSource cts, Task heartbeatTask)
    {
        try
        {
            await cts.CancelAsync();
            await heartbeatTask;
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task StopTurnAsync(RunA2aAgentTurn cmd, A2aTurnOps ops, TurnContext ctx, CancellationToken ct)
    {
        await ops.WriteAsync(
            cmd.ThreadId,
            cmd.TurnId,
            r => r is { Status: TurnStatus.Started },
            (events, _, _) =>
            {
                events.Add(new TurnPassed(cmd.TurnId, StopReasons.Stopped));
                return ValueTask.CompletedTask;
            },
            ct);
    }

    private static Task FailTurnAsync(RunA2aAgentTurn cmd, A2aTurnOps ops, TurnContext ctx, string userMessage, string detail, CancellationToken ct) =>
        FailQuietlyAsync(cmd, ops, ctx, ctx.Agent.Value, userMessage, detail, ct);

    private static async Task FailQuietlyAsync(RunA2aAgentTurn cmd, A2aTurnOps ops, TurnContext? ctx, string agentLabel, string userMessage, string detail, CancellationToken ct)
    {
        var reason = Truncate(detail, 500);
        var wrote = await ops.WriteAsync(
            cmd.ThreadId,
            cmd.TurnId,
            r => r is { Status: TurnStatus.Started },
            (events, _, _) =>
            {
                events.Add(new TurnFailed(cmd.TurnId, reason));
                return ValueTask.CompletedTask;
            },
            ct);

        if (wrote && ctx is not null)
            await TurnNotices.NotifyAsync(ops.Logger, () => ops.Notifier.TurnFailed(ctx, userMessage, detail));
        else if (wrote)
            ops.Logger.LogWarning("External A2A turn {TurnId} ({Agent}) failed before context loaded: {Detail}", cmd.TurnId, agentLabel, detail);
    }

    private static string FormatHistory(IReadOnlyList<MessageRecord> history, Guid excludeMessageId)
    {
        var sb = new StringBuilder();
        foreach (var msg in history)
        {
            if (msg.Id == excludeMessageId || string.IsNullOrWhiteSpace(msg.Text)) continue;
            var role = msg.AuthorKind == AuthorKind.Agent ? "Assistant" : "User";
            sb.Append(role).Append(": ").Append(msg.Text.Trim()).Append('\n');
        }
        var text = sb.ToString().Trim();
        return text.Length <= MaxFallbackHistoryChars ? text : text[^MaxFallbackHistoryChars..];
    }

    private static string Truncate(string text, int maxChars) =>
        text.Length <= maxChars ? text : text[..maxChars];

    private static async Task<IReadOnlyList<string>?> LoadKnownSecretsAsync(IEnumerable<IKnownSecrets>? sources, ILogger logger, CancellationToken ct)
    {
        if (sources is null)
            return [];

        var list = sources.ToList();
        if (list.Count == 0)
            return [];

        try
        {
            var collected = new List<string>();
            foreach (var source in list)
            {
                var raw = await source.ListAsync(ct);
                collected.AddRange(source.ForContent(raw));
            }
            return collected;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not list known secrets for A2A output scrubbing; failing closed.");
            return null;
        }
    }
}
