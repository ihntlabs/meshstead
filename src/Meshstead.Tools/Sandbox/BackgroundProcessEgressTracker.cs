using System.Collections.Concurrent;
using Meshstead.Sandbox.Protocol;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshstead.Tools;

/// <summary>
/// Holds open <see cref="EgressWindow"/> instances for running background <c>process</c> commands so they retain
/// workspace network access until they exit, are killed, or exceed <see cref="CheckBackgroundProcessHandler.MaxWatchDuration"/>.
/// </summary>
public sealed class BackgroundProcessEgressTracker(
    ISandboxClient sandbox,
    NetworkUseStore? networkUses = null,
    TimeProvider? time = null,
    ILogger<BackgroundProcessEgressTracker>? logger = null) : IHostedService, IAsyncDisposable
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(30);
    private const int MaxConsecutiveUnavailable = 3;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ILogger<BackgroundProcessEgressTracker> _log = logger ?? NullLogger<BackgroundProcessEgressTracker>.Instance;
    private readonly ConcurrentDictionary<(string WorkspaceKey, string ProcessId), TrackedWindow> _windows = new();
    private CancellationTokenSource? _cts;
    private Task? _sweepTask;

    private sealed class TrackedWindow(EgressWindow window, TurnContext ctx, Workspace workspace, DateTimeOffset startedAt)
    {
        public EgressWindow Window { get; } = window;
        public TurnContext Ctx { get; } = ctx;
        public Workspace Workspace { get; } = workspace;
        public DateTimeOffset StartedAt { get; } = startedAt;
        public int UnavailableCount;
    }

    /// <summary>Registers an open egress window for a running background process.</summary>
    public void Track(string workspaceKey, string processId, EgressWindow window, TurnContext ctx, Workspace workspace)
    {
        ArgumentNullException.ThrowIfNull(window);
        var entry = new TrackedWindow(window, ctx, workspace, _time.GetUtcNow());
        if (_windows.TryRemove((workspaceKey, processId), out var previous))
            previous.Window.Dispose();
        _windows[(workspaceKey, processId)] = entry;
    }

    /// <summary>Closes and disposes the tracked window for <paramref name="processId"/>, recording any network use.</summary>
    public async Task ReleaseAsync(string workspaceKey, string processId)
    {
        if (!_windows.TryRemove((workspaceKey, processId), out var entry))
            return;

        entry.Window.Dispose();
        if (!entry.Window.Record.IsEmpty && networkUses is not null)
        {
            try
            {
                await networkUses.AddAsync(entry.Ctx, entry.Window.Record, Visibility.Of(entry.Workspace.Scope), CancellationToken.None);
            }
            catch (Exception e)
            {
                _log.LogWarning("Failed to record network use for background process {ProcessId} ({Error})",
                    processId, e.GetType().Name);
            }
        }
    }

    /// <summary>Returns true while an egress window is actively tracked for <paramref name="processId"/>.</summary>
    public bool IsTracked(string workspaceKey, string processId) =>
        _windows.ContainsKey((workspaceKey, processId));

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _sweepTask = SweepLoopAsync(_cts.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts is not null)
        {
            await cts.CancelAsync();
            if (_sweepTask is not null)
            {
                try { await _sweepTask.WaitAsync(cancellationToken); }
                catch (OperationCanceledException) { }
            }
            cts.Dispose();
        }
        DisposeAll();
    }

    public ValueTask DisposeAsync()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            cts.Dispose();
        }
        DisposeAll();
        return ValueTask.CompletedTask;
    }

    private async Task SweepLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(SweepInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
                await SweepOnceAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    internal async Task SweepOnceAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        foreach (var (key, entry) in _windows.ToArray())
        {
            if (now - entry.StartedAt > CheckBackgroundProcessHandler.MaxWatchDuration)
            {
                await ReleaseAsync(key.WorkspaceKey, key.ProcessId);
                continue;
            }
            try
            {
                ProcessLogsResult? logs;
                using (Meshstead.WorkspaceBindings.WorkspaceExecutionContext.PushBackgroundProcessPoll())
                {
                    logs = await sandbox.GetProcessAsync(key.WorkspaceKey, key.ProcessId, tailLines: 1, ct);
                }
                if (logs is null || logs.Process.Status != BackgroundProcessStatuses.Running)
                {
                    await ReleaseAsync(key.WorkspaceKey, key.ProcessId);
                    continue;
                }
                Interlocked.Exchange(ref entry.UnavailableCount, 0);
            }
            catch (SandboxUnavailableException)
            {
                if (Interlocked.Increment(ref entry.UnavailableCount) >= MaxConsecutiveUnavailable)
                    await ReleaseAsync(key.WorkspaceKey, key.ProcessId);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                _log.LogWarning("Sweep check for background process {ProcessId} failed ({Error})", key.ProcessId, e.GetType().Name);
            }
        }
    }

    private void DisposeAll()
    {
        foreach (var key in _windows.Keys.ToArray())
        {
            if (_windows.TryRemove(key, out var entry))
                entry.Window.Dispose();
        }
    }
}
