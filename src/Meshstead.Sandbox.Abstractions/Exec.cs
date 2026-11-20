namespace Meshstead.Sandbox.Abstractions;

/// <summary>Who a command runs as inside a machine: the workspace's agent (uid 10001) or the machine's root.</summary>
public enum ExecUser { Agent, Root }

/// <summary>Which stream a read came from, or <see cref="End"/> once both output streams are closed.</summary>
public enum ExecStream { Stdout, Stderr, End }

/// <summary>One read of a command's output: the stream it came from and how many bytes were copied (0 with <see cref="ExecStream.End"/>).</summary>
public readonly record struct ExecRead(ExecStream Stream, int Count);

/// <summary>
/// A command that a backend has accepted but not yet started: phase one of an exec, made under the request's budget. A failure to
/// prepare means the command never ran. Disposing it without starting it starts nothing.
/// </summary>
public interface IPendingExec : IAsyncDisposable
{
    /// <summary>Phase two: starts the command under the request's deadline. A failure here may come after the command began.</summary>
    Task<IExecSession> StartAsync(CancellationToken deadline);
}

/// <summary>
/// A running command: its output as it comes, its stdin, and its exit code. The exit code can still be asked once the output has
/// ended and the session is disposed (the host reads a process-group killer's that way).
/// </summary>
public interface IExecSession : IAsyncDisposable
{
    /// <summary>Copies the next piece of output into <paramref name="into"/>; <see cref="ExecStream.End"/> once there is no more.</summary>
    ValueTask<ExecRead> ReadAsync(Memory<byte> into, CancellationToken ct);

    ValueTask WriteStdinAsync(ReadOnlyMemory<byte> data, CancellationToken ct);

    ValueTask CloseStdinAsync(CancellationToken ct);

    /// <summary>The command's exit code once it has ended; null when the machine lost it (the connection or the machine went away).</summary>
    Task<int?> ExitCodeAsync(CancellationToken ct);
}
