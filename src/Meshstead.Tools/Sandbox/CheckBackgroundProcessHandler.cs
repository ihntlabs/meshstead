using System.Text;
using JasperFx;
using Marten;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;
using Microsoft.Extensions.Logging;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Marten;
using Wolverine.Persistence;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Tools;

/// <summary>
/// Polls a watched background process (<see cref="BackgroundProcessWatch"/>) on the <c>tools</c> queue
/// and publishes <see cref="BackgroundProcessCompleted"/> once the process exits or is lost.
/// Follows the Wolverine A-frame pattern: external I/O in <see cref="LoadAsync"/>, pure decision in <see cref="Handle"/>.
/// </summary>
public static class CheckBackgroundProcessHandler
{
    public const int MaxTailChars = 4_000;
    public static readonly TimeSpan MaxWatchDuration = TimeSpan.FromHours(24);
    private const int PollTailLines = 50;

    public static void Configure(HandlerChain chain) =>
        chain.OnException<ConcurrencyException>().OrInner<ConcurrencyException>().RetryTimes(3);

    public sealed record PollSnapshot(bool StillRunning, ProcessLogsResult? Logs, string CleanTail, bool TimedOut);

    public static async Task<(BackgroundProcessWatch?, PollSnapshot?)> LoadAsync(
        CheckBackgroundProcess cmd,
        IDocumentSession session,
        ISandboxClient sandbox,
        IEnumerable<IKnownSecrets> secretSources,
        TimeProvider clock,
        ILogger<CheckBackgroundProcess> logger,
        CancellationToken ct,
        BackgroundProcessEgressTracker? tracker = null)
    {
        var watch = await session.LoadAsync<BackgroundProcessWatch>(cmd.WatchId, ct);
        if (watch is null || watch.Status != BackgroundProcessWatchStatus.Watching)
            return (null, null);

        var thread = await session.LoadAsync<ConversationThread>(watch.ThreadId, ct);
        if (thread is null || thread.Closed)
            return (null, null);

        var now = clock.GetUtcNow();
        if (now - watch.StartedAt > MaxWatchDuration)
        {
            if (tracker is not null) await tracker.ReleaseAsync(watch.WorkspaceKey, watch.ProcessId);
            return (watch, new PollSnapshot(false, null, "Watch timed out after 24 hours.", TimedOut: true));
        }

        ProcessLogsResult? logs = null;
        try
        {
            using (Meshstead.WorkspaceBindings.WorkspaceExecutionContext.PushBackgroundProcessPoll())
            {
                logs = await sandbox.GetProcessAsync(watch.WorkspaceKey, watch.ProcessId, PollTailLines, ct);
            }
        }
        catch (SandboxUnavailableException e)
        {
            logger.LogWarning("Polling background process {ProcessId} in {Workspace} failed: {Message}",
                watch.ProcessId, watch.WorkspaceKey, e.Message);
            return (watch, new PollSnapshot(StillRunning: true, null, "", TimedOut: false));
        }

        if (logs is null)
        {
            if (tracker is not null) await tracker.ReleaseAsync(watch.WorkspaceKey, watch.ProcessId);
            return (watch, new PollSnapshot(StillRunning: false, null, "", TimedOut: false));
        }

        if (logs.Process.Status == BackgroundProcessStatuses.Running)
            return (watch, new PollSnapshot(StillRunning: true, logs, "", TimedOut: false));

        if (tracker is not null) await tracker.ReleaseAsync(watch.WorkspaceKey, watch.ProcessId);
        var rawTail = BuildTail(logs);
        var cleanTail = await ScrubTailAsync(rawTail, secretSources, logger);
        return (watch, new PollSnapshot(StillRunning: false, logs, cleanTail, TimedOut: false));
    }

    public static HandlerContinuation Validate(BackgroundProcessWatch? watch) =>
        watch is null ? HandlerContinuation.Stop : HandlerContinuation.Continue;

    public static (IStorageAction<BackgroundProcessWatch>, OutgoingMessages) Handle(
        CheckBackgroundProcess cmd,
        BackgroundProcessWatch watch,
        PollSnapshot poll,
        TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        if (poll.StillRunning)
        {
            watch.PollCount++;
            var delay = NextDelay(watch.PollCount);
            return (Storage.Update(watch), [new CheckBackgroundProcess(watch.Id).DelayedFor(delay)]);
        }

        var status = poll.TimedOut
            ? BackgroundProcessStatuses.Lost
            : poll.Logs?.Process.Status ?? BackgroundProcessStatuses.Lost;
        var exitCode = poll.Logs?.Process.ExitCode;

        watch.Status = BackgroundProcessWatchStatus.Completed;
        watch.CompletedAt = now;
        watch.ExitCode = exitCode;

        var completed = new BackgroundProcessCompleted(
            watch.Id,
            watch.ProcessId,
            watch.Name,
            watch.CommandSummary,
            exitCode,
            status,
            poll.CleanTail,
            watch.OrgId,
            watch.RoomId,
            watch.ThreadId,
            watch.AgentId,
            watch.SpeakerId);
        return (Storage.Update(watch), [completed]);
    }

    internal static TimeSpan NextDelay(int pollCount) => pollCount switch
    {
        <= 5 => TimeSpan.FromSeconds(3),
        <= 15 => TimeSpan.FromSeconds(5),
        _ => TimeSpan.FromSeconds(15),
    };

    private static string BuildTail(ProcessLogsResult logs)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrEmpty(logs.Stdout)) sb.Append(logs.Stdout);
        if (!string.IsNullOrEmpty(logs.Stderr))
        {
            if (sb.Length > 0) sb.Append('\n');
            sb.Append("[stderr]\n").Append(logs.Stderr);
        }
        var text = sb.ToString();
        return text.Length <= MaxTailChars ? text : text[^MaxTailChars..];
    }

    private static async Task<string> ScrubTailAsync(string text, IEnumerable<IKnownSecrets> sources, ILogger logger)
    {
        if (string.IsNullOrEmpty(text)) return text;
        try
        {
            var listed = new List<string>();
            foreach (var source in sources)
                listed.AddRange(source.ForContent(await source.ListAsync(CancellationToken.None)));
            var held = HeldSecrets.Of(listed);
            return AnswerText.Clean(text, held, out _, out _);
        }
        catch (Exception e)
        {
            logger.LogWarning("Could not scrub background process output tail ({Error})", e.GetType().Name);
            return SecretForms.Unchecked;
        }
    }
}
