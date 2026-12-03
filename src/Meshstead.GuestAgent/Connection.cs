using System.Diagnostics;
using Meshstead.GuestProtocol;

namespace Meshstead.GuestAgent;

/// <summary>
/// One connection from the host (its peer CID already checked: <see cref="AcceptFilter"/>), one request:
/// <list type="bullet">
/// <item><see cref="FrameType.Hello"/> with the boot's secret (<see cref="BootBinding"/>): the first binds the agent and is
/// answered with <see cref="GuestHello"/>; a later one is answered <see cref="GuestError.AlreadyBound"/> (a compromise to the
/// host); one with another secret is closed with nothing said. Then the connection ends.</item>
/// <item><see cref="FrameType.Auth"/> with the secret, once bound, then one <see cref="FrameType.Exec"/> within
/// <see cref="ExecFrameLimit"/> (the host's prepare-then-start contract: an <c>IPendingExec</c> must be started within 30 s): the
/// command runs, its output streams back as it comes, stdin frames feed it, and <see cref="FrameType.Exit"/> ends the
/// connection.</item>
/// <item>Anything else first, a wrong or missing secret, or no first frame within <see cref="FirstFrameLimit"/>: closed with nothing
/// sent and nothing more read.</item>
/// </list>
/// A frame outside the protocol from the host ends the connection. The command is never killed here: when the host goes away,
/// its output is still read (and dropped) until it ends; the host's group killer ends a command it gives up on.
/// </summary>
public sealed class Connection(Stream stream, BootBinding binding, Func<ExecRequest, Process> start, GuestHello hello,
    TimeSpan? firstFrameLimit = null, Func<ushort, CancellationToken, Task<Stream?>>? dialTcp = null, SemaphoreSlim? tcpCap = null)
{
    public static readonly TimeSpan FirstFrameLimit = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan ExecFrameLimit = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _write = new(1, 1);
    private volatile bool _hostGone;

    public async Task RunAsync()
    {
        await using (stream)
        {
            try
            {
                var first = await ReadWithinAsync(firstFrameLimit ?? FirstFrameLimit);
                if (first is not { } frame) return;
                if (frame.Type == FrameType.Hello)
                {
                    switch (binding.Hello(frame.Payload))
                    {
                        case HelloAnswer.Bound: await SendAsync(FrameType.Hello, hello.Encode()); break;
                        case HelloAnswer.AlreadyBound: await SendAsync(FrameType.Error, FrameCodec.Int((int)GuestError.AlreadyBound)); break;
                    }
                    return;
                }
                if (frame.Type != FrameType.Auth || !binding.Verify(frame.Payload)) return;

                if (await ReadWithinAsync(ExecFrameLimit) is not { } next) return;
                if (next.Type == FrameType.TcpConnect)
                {
                    await TcpTunnel.RunAsync(stream, FrameCodec.ReadPort(next.Payload), tcpCap, dialTcp, SendAsync);
                    return;
                }
                if (next.Type != FrameType.Exec) return;
                if (ExecRequest.Decode(next.Payload) is not { } request)
                {
                    await SendAsync(FrameType.Error, FrameCodec.Int((int)GuestError.BadRequest));
                    return;
                }
                await RunCommandAsync(request);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
            {
                // The connection is over; nothing is said about why.
            }
        }
    }

    private async Task RunCommandAsync(ExecRequest request)
    {
        Process process;
        try
        {
            process = start(request);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            await SendAsync(FrameType.Error, FrameCodec.Int((int)GuestError.StartFailed));
            return;
        }
        using (process)
        {
            var stdout = PumpAsync(process.StandardOutput.BaseStream, FrameType.Stdout);
            var stderr = PumpAsync(process.StandardError.BaseStream, FrameType.Stderr);
            _ = FeedAsync(process.StandardInput.BaseStream);
            await Task.WhenAll(stdout, stderr);
            await process.WaitForExitAsync();
            await SendAsync(FrameType.Exit, FrameCodec.Int(process.ExitCode));
        }
    }

    /// <summary>The command's output to the host as it comes, at most one frame's limit at a time; dropped once the host is gone.</summary>
    private async Task PumpAsync(Stream output, FrameType type)
    {
        var buffer = new byte[GuestLimits.OutputBytes];
        int n;
        while ((n = await output.ReadAsync(buffer)) > 0)
        {
            if (_hostGone) continue;
            try { await SendAsync(type, buffer.AsMemory(0, n)); }
            catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { _hostGone = true; }
        }
    }

    /// <summary>The host's stdin frames to the command; its end (or the host's) closes the command's stdin.</summary>
    private async Task FeedAsync(Stream input)
    {
        try
        {
            while (await FrameCodec.ReadAsync(stream, Sender.Host, CancellationToken.None) is { } frame)
            {
                if (frame.Type == FrameType.Stdin) await input.WriteAsync(frame.Payload);
                else if (frame.Type == FrameType.StdinEnd) break;
                else { _hostGone = true; break; }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // A broken host connection or a command that closed its stdin: stdin ends either way.
        }
        finally
        {
            try { input.Close(); } catch (IOException) { }
        }
    }

    private async Task<Frame?> ReadWithinAsync(TimeSpan limit)
    {
        using var deadline = new CancellationTokenSource(limit);
        return await FrameCodec.ReadAsync(stream, Sender.Host, deadline.Token);
    }

    private async Task SendAsync(FrameType type, ReadOnlyMemory<byte> payload)
    {
        await _write.WaitAsync();
        try { await FrameCodec.WriteAsync(stream, Sender.Guest, type, payload, CancellationToken.None); }
        finally { _write.Release(); }
    }
}
