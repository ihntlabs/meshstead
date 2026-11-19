// Docker.DotNet's models mark every field nullable; these tests assert on what the engine returned.
#nullable disable warnings
using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using Docker.DotNet;
using Docker.DotNet.Handler.Abstractions;
using Docker.DotNet.Models;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.Tests.Seal;

/// <summary>
/// <see cref="ISandboxRunner.RunStreamedAsync"/> on real rootless Podman, where the zip's own tests can't reach: a
/// receiver that fails while the command is still writing, and an engine stream that breaks before the command's output
/// ends. Neither may be reported as a run that ended well.
/// </summary>
[Collection("podman")]
public sealed class StreamedRunTests(PodmanFixture podman) : IAsyncLifetime
{
    /// <summary>An argv element that makes <see cref="BreakingDocker"/> break that exec's stream.</summary>
    private const string BreakMarker = "# BREAK-STREAM";
    /// <summary>The stdout bytes a broken stream passes on before it throws: the wrapper's line, and some of the output.</summary>
    private const int BreakAfter = 100;
    /// <summary>Far past every bound the runner should take: a hang fails the test instead of stalling the suite.</summary>
    private static readonly TimeSpan Hung = TimeSpan.FromSeconds(60);

    private readonly string _prefix = podman.NewPrefix();
    private readonly string _key = PodmanFixture.NewKey();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;
    public async ValueTask DisposeAsync() => await podman.RemoveAllAsync(_prefix);

    [Fact]
    public async Task a_receiver_that_fails_ends_the_command_at_once()
    {
        // Not kept, so a reap removes the room's container (a kept machine would only sleep): the check below is that it was idle.
        var runner = await podman.StartRunnerAsync(_prefix, configure: s => { s.IdleSeconds = 0; s.KeepStopped = false; });
        // yes writes for ever: only ending it stops it, and the run's own limit is far off.
        var spec = new RunSpec(_key, ["/usr/bin/yes"], null, TimeSpan.FromSeconds(120), 0, null);
        var pieces = 0;

        var clock = Stopwatch.StartNew();
        await Should.ThrowAsync<OperationCanceledException>(() => runner.RunStreamedAsync(spec, (_, _) =>
        {
            pieces++;
            throw new IOException("the caller went away");
        }, CancellationToken.None).WaitAsync(Hung));
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(20));
        pieces.ShouldBe(1);   // nothing handed on after the failure

        (await PodmanFixture.Bash(runner, _key, "pgrep -x yes")).ExitCode.ShouldBe(1, "yes is still running");
        // Back out of flight: the reaper takes the container as idle.
        await runner.Containers.ReapIdleAsync(CancellationToken.None);
        (await ContainersOf(_key)).ShouldBeEmpty("the failed run still counts as in flight");

        // Control: a receiver that takes everything gets it all, and the run ends well.
        var got = new MemoryStream();
        var end = await runner.RunStreamedAsync(new RunSpec(_key, ["printf", "hello"], null, TimeSpan.FromSeconds(30), 0, null),
            (piece, _) => { got.Write(piece.Span); return ValueTask.CompletedTask; }, CancellationToken.None);
        end.ShouldBe(new StreamedRunEnd(0, RunEnd.Exited, 5));
        Encoding.ASCII.GetString(got.ToArray()).ShouldBe("hello");
    }

    [Fact]
    public async Task a_stream_that_breaks_before_its_end_is_not_whole()
    {
        var runner = await podman.StartRunnerAsync(_prefix, docker: new BreakingDocker(podman.Docker));
        // 20 000 bytes fit the pipes on the way out, so the command exits 0 even though no one reads past the break.
        var write = "import sys; sys.stdout.write('x' * 20000); sys.stdout.flush() ";

        var got = 0L;
        var broken = await runner.RunStreamedAsync(
            new RunSpec(_key, ["/usr/bin/python3", "-c", write + BreakMarker], null, TimeSpan.FromSeconds(30), 0, null),
            (piece, _) => { got += piece.Length; return ValueTask.CompletedTask; }, CancellationToken.None).WaitAsync(Hung);

        got.ShouldBeLessThan(20_000);
        broken.Bytes.ShouldBe(got);
        broken.End.ShouldBe(RunEnd.Lost, $"exit {broken.ExitCode}");

        // Control: the same command on a stream that does not break is whole.
        var all = 0L;
        var whole = await runner.RunStreamedAsync(
            new RunSpec(_key, ["/usr/bin/python3", "-c", write], null, TimeSpan.FromSeconds(30), 0, null),
            (piece, _) => { all += piece.Length; return ValueTask.CompletedTask; }, CancellationToken.None).WaitAsync(Hung);
        whole.ShouldBe(new StreamedRunEnd(0, RunEnd.Exited, 20_000));
        all.ShouldBe(20_000);
    }

    private async Task<IList<string>> ContainersOf(string key)
    {
        var name = SandboxNames.Container(_prefix, key);
        var all = await podman.Docker.Containers.ListContainersAsync(new ContainersListParameters { All = true });
        return all.Where(c => c.Names.Any(n => n.TrimStart('/') == name)).Select(c => c.ID).ToList();
    }

    /// <summary>
    /// The real engine, except that an exec created with <see cref="BreakMarker"/> in its command gets an output stream
    /// that passes on <see cref="BreakAfter"/> bytes of stdout and then throws, as a broken engine connection would.
    /// </summary>
    private sealed class BreakingDocker(IDockerClient inner) : IDockerClient
    {
        private readonly HashSet<string> _breaking = [];
        private IExecOperations _exec;

        public IExecOperations Exec => _exec ??= Breaking.Wrap(inner.Exec, _breaking);
        public ResolvedClientOptions Options => inner.Options;
        public IContainerOperations Containers => inner.Containers;
        public IImageOperations Images => inner.Images;
        public INetworkOperations Networks => inner.Networks;
        public IVolumeOperations Volumes => inner.Volumes;
        public ISecretsOperations Secrets => inner.Secrets;
        public ISwarmOperations Swarm => inner.Swarm;
        public ITasksOperations Tasks => inner.Tasks;
        public ISystemOperations System => inner.System;
        public IPluginOperations Plugin => inner.Plugin;
        public IConfigOperations Configs => inner.Configs;
        public IDistributionOperations Distribution => inner.Distribution;
        public void Dispose() { }
    }

    public class Breaking : DispatchProxy
    {
        private IExecOperations _inner;
        private HashSet<string> _breaking;

        public static IExecOperations Wrap(IExecOperations inner, HashSet<string> breaking)
        {
            var proxy = Create<IExecOperations, Breaking>();
            var self = (Breaking)(object)proxy;
            self._inner = inner;
            self._breaking = breaking;
            return proxy;
        }

        protected override object Invoke(MethodInfo method, object[] args)
        {
            if (method.Name == nameof(IExecOperations.CreateContainerExecAsync) && args[1] is ContainerExecCreateParameters create
                && create.Cmd.Any(a => a.Contains(BreakMarker, StringComparison.Ordinal)))
                return Remember((Task<ContainerExecCreateResponse>)method.Invoke(_inner, args));
            if (method.Name == nameof(IExecOperations.StartContainerExecAsync) && args[0] is string id && Breaks(id))
                return BreakAsync((Task<MultiplexedStream>)method.Invoke(_inner, args));
            return method.Invoke(_inner, args);
        }

        private bool Breaks(string id) { lock (_breaking) return _breaking.Contains(id); }

        private async Task<ContainerExecCreateResponse> Remember(Task<ContainerExecCreateResponse> created)
        {
            var response = await created;
            lock (_breaking) _breaking.Add(response.ID);
            return response;
        }

        private static async Task<MultiplexedStream> BreakAsync(Task<MultiplexedStream> started) =>
            new(new BreakingStream(await started), multiplexed: true);
    }

    /// <summary>
    /// Re-frames the real exec's output as the engine's multiplexed stream (an 8-byte header per frame), until
    /// <see cref="BreakAfter"/> bytes of stdout have gone through; the next read throws.
    /// </summary>
    private sealed class BreakingStream(MultiplexedStream real) : Stream
    {
        private readonly byte[] _payload = new byte[81920];
        private byte[] _pending = [];
        private int _offset;
        private int _stdout;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_offset == _pending.Length)
            {
                if (_stdout >= BreakAfter) throw new IOException("the engine's stream broke");
                var read = await real.ReadOutputAsync(_payload, 0, _payload.Length, ct);
                if (read.EOF) return 0;
                var count = read.Count;
                var type = read.Target == MultiplexedStream.TargetStream.StandardError ? (byte)2 : (byte)1;
                if (type == 1)
                {
                    count = Math.Min(count, BreakAfter - _stdout);
                    _stdout += count;
                }
                _pending = new byte[8 + count];
                _pending[0] = type;
                BinaryPrimitives.WriteUInt32BigEndian(_pending.AsSpan(4), (uint)count);
                _payload.AsSpan(0, count).CopyTo(_pending.AsSpan(8));
                _offset = 0;
            }
            var n = Math.Min(buffer.Length, _pending.Length - _offset);
            _pending.AsMemory(_offset, n).CopyTo(buffer);
            _offset += n;
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => Task.CompletedTask;
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => ValueTask.CompletedTask;

        protected override void Dispose(bool disposing)
        {
            if (disposing) real.Dispose();
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { }
    }
}
