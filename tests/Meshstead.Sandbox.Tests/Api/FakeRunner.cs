using System.Collections.Concurrent;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.Tests.Api;

/// <summary>Test-only runner: records every <see cref="RunSpec"/>, restore and status call, and answers runs from a queue (exit 0 and no output when the queue is empty) and raw runs from <see cref="OnRunRaw"/>.</summary>
public sealed class FakeRunner : ISandboxRunner
{
    private readonly ConcurrentQueue<Func<RunSpec, CancellationToken, Task<RunResult>>> _answers = new();
    private int _statusCalls;
    private int _listWorkspacesCalls;

    public ConcurrentQueue<RunSpec> Runs { get; } = new();
    public ConcurrentQueue<(string Workspace, string Checkpoint)> Restores { get; } = new();
    /// <summary>Whether each restore, in order, was asked to replace an existing "before undo" copy.</summary>
    public ConcurrentQueue<bool> ReplaceCopy { get; } = new();
    public int StatusCalls => _statusCalls;
    public int ListWorkspacesCalls => _listWorkspacesCalls;
    public IReadOnlyList<string> Workspaces { get; set; } = [];

    /// <summary>What <see cref="RestoreAsync"/> answers.</summary>
    public bool CheckpointExists { get; set; } = true;
    /// <summary>When set, every call throws it.</summary>
    public Exception? Throws { get; set; }

    /// <summary>Every <see cref="SetMachineFlag"/> call, in order: the workspace and what the request said (null: nothing). Not part of <see cref="SawAnything"/>: a request with no header records a null.</summary>
    public ConcurrentQueue<(string Workspace, bool? Containers)> MachineFlags { get; } = new();

    public void SetMachineFlag(string workspace, bool? containers) => MachineFlags.Enqueue((workspace, containers));

    public bool SawAnything => !Runs.IsEmpty || !Restores.IsEmpty || StatusCalls > 0 || ListWorkspacesCalls > 0
        || !Usages.IsEmpty || !Stops.IsEmpty || !Deletes.IsEmpty || !CheckpointDeletes.IsEmpty;
    public RunSpec OnlyRun => Runs.ShouldHaveSingleItem();

    public void Answer(RunResult result) => _answers.Enqueue((_, _) => Task.FromResult(result));
    public void Answer(int exitCode, string stdout = "", bool cut = false, bool timedOut = false) =>
        Answer(new RunResult(exitCode, stdout, "", timedOut ? RunEnd.TimedOut : RunEnd.Exited, cut));
    public void Answer(Func<RunSpec, CancellationToken, Task<RunResult>> answer) => _answers.Enqueue(answer);

    public Task<RunResult> RunAsync(RunSpec spec, CancellationToken ct)
    {
        Runs.Enqueue(spec);
        if (Throws is not null) throw Throws;
        return _answers.TryDequeue(out var answer)
            ? answer(spec, ct)
            : Task.FromResult(new RunResult(0, "", "", RunEnd.Exited, false));
    }

    /// <summary>What <see cref="RunRawAsync"/> answers; without it, exit 0 and no output. Raw runs are recorded in <see cref="Runs"/> too.</summary>
    public Func<RunSpec, RawRunResult>? OnRunRaw { get; set; }

    public Task<RawRunResult> RunRawAsync(RunSpec spec, CancellationToken ct)
    {
        Runs.Enqueue(spec);
        if (Throws is not null) throw Throws;
        return Task.FromResult(OnRunRaw?.Invoke(spec) ?? new RawRunResult(0, ReadOnlyMemory<byte>.Empty, "", RunEnd.Exited, false));
    }

    /// <summary>
    /// What <see cref="RunStreamedAsync"/> does with the receiver it is given; without it, exit 0 and nothing written.
    /// Streamed runs are recorded in <see cref="Runs"/> too.
    /// </summary>
    public Func<RunSpec, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>, CancellationToken, Task<StreamedRunEnd>>? OnRunStreamed { get; set; }

    public Task<StreamedRunEnd> RunStreamedAsync(RunSpec spec, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onStdout, CancellationToken ct)
    {
        Runs.Enqueue(spec);
        if (Throws is not null) throw Throws;
        return OnRunStreamed?.Invoke(spec, onStdout, ct) ?? Task.FromResult(new StreamedRunEnd(0, RunEnd.Exited, 0));
    }

    public Task<bool> RestoreAsync(string workspace, string checkpoint, bool replaceCopy, CancellationToken ct)
    {
        Restores.Enqueue((workspace, checkpoint));
        ReplaceCopy.Enqueue(replaceCopy);
        if (Throws is not null) throw Throws;
        return Task.FromResult(CheckpointExists);
    }

    /// <summary>What <see cref="StatusAsync"/> answers.</summary>
    public SandboxStatus Status { get; set; } = new("test", true, [], SandboxProtocol.Current);

    public Task<SandboxStatus> StatusAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _statusCalls);
        if (Throws is not null) throw Throws;
        return Task.FromResult(Status);
    }

    /// <summary>What <see cref="UsageAsync"/> answers.</summary>
    public WorkspaceUsage Usage { get; set; } = new(0, 0, false);
    public ConcurrentQueue<string> Usages { get; } = new();
    public ConcurrentQueue<string> Stops { get; } = new();
    public ConcurrentQueue<string> Deletes { get; } = new();
    public ConcurrentQueue<(string Workspace, IReadOnlyList<string> Ids)> CheckpointDeletes { get; } = new();

    public Task<WorkspaceUsage> UsageAsync(string workspace, CancellationToken ct)
    {
        Usages.Enqueue(workspace);
        if (Throws is not null) throw Throws;
        return Task.FromResult(Usage);
    }

    public Task StopAsync(string workspace, CancellationToken ct)
    {
        Stops.Enqueue(workspace);
        if (Throws is not null) throw Throws;
        return Task.CompletedTask;
    }

    /// <summary>When set, what <see cref="DeleteWorkspaceAsync"/> does after recording the call (it may fail or wait), instead of <see cref="Throws"/>.</summary>
    public Func<string, CancellationToken, Task>? OnDelete { get; set; }

    public Task DeleteWorkspaceAsync(string workspace, CancellationToken ct)
    {
        Deletes.Enqueue(workspace);
        if (OnDelete is not null) return OnDelete(workspace, ct);
        if (Throws is not null) throw Throws;
        return Task.CompletedTask;
    }

    public Task DeleteCheckpointsAsync(string workspace, IReadOnlyList<string> ids, CancellationToken ct)
    {
        CheckpointDeletes.Enqueue((workspace, ids));
        if (Throws is not null) throw Throws;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<string>> ListWorkspacesAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _listWorkspacesCalls);
        if (Throws is not null) throw Throws;
        return Task.FromResult(Workspaces);
    }

    public ListeningPorts Ports { get; set; } = new([], false);
    public Func<string, int, CancellationToken, Task<Stream>>? OnOpenTcp { get; set; }

    public Task<ListeningPorts> ListPortsAsync(string workspace, CancellationToken ct)
    {
        if (Throws is not null) throw Throws;
        return Task.FromResult(Ports);
    }

    public Task<Stream> OpenTcpAsync(string workspace, int port, CancellationToken ct)
    {
        if (Throws is not null) throw Throws;
        if (OnOpenTcp is not null) return OnOpenTcp(workspace, port, ct);
        return Task.FromException<Stream>(new Meshstead.Sandbox.Abstractions.SandboxTcpConnectException("Nothing is listening on that port."));
    }
}
