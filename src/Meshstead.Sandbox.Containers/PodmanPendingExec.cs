using System.Buffers;
using System.Runtime.InteropServices;
using Docker.DotNet;
using Docker.DotNet.Models;
using Meshstead.Sandbox.Abstractions;

namespace Meshstead.Sandbox.Containers;

/// <summary>
/// Phase one of an exec on the engine, done: the exec is made (<see cref="PodmanBackend.PrepareExecAsync"/>) and nothing runs. A made
/// exec that is never started runs nothing, so disposing it asks the engine nothing.
/// </summary>
internal sealed class PodmanPendingExec(IDockerClient docker, string execId, TimeProvider time) : IPendingExec
{
    /// <summary>Phase two: the engine starts the exec and answers with its attached stream, within <paramref name="deadline"/>.</summary>
    public async Task<IExecSession> StartAsync(CancellationToken deadline) =>
        new PodmanExecSession(docker, execId, await docker.Exec.StartContainerExecAsync(execId, new ContainerExecStartParameters(), deadline), time);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// A started exec: the engine's multiplexed stream (no tty, so stdout and stderr come framed apart) and the exec's id, by which its exit
/// code is asked (<see cref="ExitCodeAsync"/>), also once the stream is disposed.
/// </summary>
internal sealed class PodmanExecSession(IDockerClient docker, string execId, MultiplexedStream stream, TimeProvider time) : IExecSession
{
    /// <summary>How long the engine has to report a finished exec's exit code.</summary>
    private static readonly TimeSpan ExitCodeWait = TimeSpan.FromSeconds(5);

    public async ValueTask<ExecRead> ReadAsync(Memory<byte> into, CancellationToken ct)
    {
        var (array, offset, count, rented) = Writable(into);
        try
        {
            var read = await stream.ReadOutputAsync(array, offset, count, ct);
            if (read.EOF) return new ExecRead(ExecStream.End, 0);
            if (rented) array.AsMemory(0, read.Count).CopyTo(into);
            return new ExecRead(read.Target == MultiplexedStream.TargetStream.StandardError ? ExecStream.Stderr : ExecStream.Stdout, read.Count);
        }
        finally
        {
            if (rented) ArrayPool<byte>.Shared.Return(array);
        }
    }

    public async ValueTask WriteStdinAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        if (MemoryMarshal.TryGetArray(data, out var segment))
        {
            await stream.WriteAsync(segment.Array!, segment.Offset, segment.Count, ct);
            return;
        }
        var copy = data.ToArray();
        await stream.WriteAsync(copy, 0, copy.Length, ct);
    }

    /// <summary>Closes the exec's stdin, so the command sees its end.</summary>
    public ValueTask CloseStdinAsync(CancellationToken ct)
    {
        stream.CloseWrite();
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// The exec's exit code once the engine has recorded it, asked within <see cref="ExitCodeWait"/>; null when the exec is gone (its
    /// container was removed), the engine stopped answering, or it still called it running after every poll.
    /// </summary>
    public async Task<int?> ExitCodeAsync(CancellationToken ct)
    {
        using var wait = new CancellationTokenSource(ExitCodeWait, time);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct, wait.Token);
        for (var attempt = 0; attempt < 40; attempt++)
        {
            ContainerExecInspectResponse inspect;
            try
            {
                // A request the idle engine drops as it exits is asked once more: a transport error says nothing about the exec,
                // and one dropped on both tries is the engine stopped answering, the unknown exit code the row below returns.
                inspect = await EngineRetry.Once(() => docker.Exec.InspectContainerExecAsync(execId, bound.Token));
            }
            catch (HttpRequestException)
            {
                return null;
            }
            catch (DockerApiException)
            {
                return null;
            }
            catch (OperationCanceledException)
            {
                return null;   // the engine has stopped answering: the exit code is unknown
            }
            if (!inspect.Running) return inspect.ExitCode is { } code ? (int)code : null;
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), time, bound.Token);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }
        return null;
    }

    /// <summary>Closes the stream (a read waiting on it ends). Idempotent.</summary>
    public ValueTask DisposeAsync()
    {
        stream.Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>The array the engine's stream reads into: the memory's own when it has one, else a rented one copied out after.</summary>
    private static (byte[] Array, int Offset, int Count, bool Rented) Writable(Memory<byte> into)
    {
        if (MemoryMarshal.TryGetArray((ReadOnlyMemory<byte>)into, out var segment)) return (segment.Array!, segment.Offset, segment.Count, false);
        return (ArrayPool<byte>.Shared.Rent(into.Length), 0, into.Length, true);
    }
}
