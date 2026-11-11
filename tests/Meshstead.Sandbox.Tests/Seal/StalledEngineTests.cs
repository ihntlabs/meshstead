using System.Diagnostics;
using System.Reflection;
using Docker.DotNet;
using Docker.DotNet.Handler.Abstractions;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.Tests.Seal;

/// <summary>
/// An engine that stops answering mid-run must not hold a request past its deadline (the budget, plus the 10 s
/// backstop once a command may have started) or past the core's cancellation. Real Podman makes the container; the
/// named engine calls then never answer, as a stalled socket would, until their token is cancelled.
/// </summary>
[Collection("podman")]
public sealed class StalledEngineTests(PodmanFixture podman) : IAsyncLifetime
{
    private readonly string _prefix = podman.NewPrefix();
    private readonly string _key = PodmanFixture.NewKey();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;
    public async ValueTask DisposeAsync() => await podman.RemoveAllAsync(_prefix);

    /// <summary>Far past every bound the runner may take: a hang fails the test instead of stalling the suite.</summary>
    private static readonly TimeSpan Hung = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task a_stalled_exec_create_ends_at_the_budget()
    {
        var runner = await Runner(nameof(IExecOperations.CreateContainerExecAsync));
        var clock = Stopwatch.StartNew();
        var result = await PodmanFixture.Bash(runner, _key, "echo never", seconds: 3).WaitAsync(Hung);
        result.TimedOut.ShouldBeTrue();
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(6));   // nothing started: the budget, not the backstop
    }

    [Fact]
    public async Task a_stalled_exec_start_ends_by_the_backstop()
    {
        var runner = await Runner(nameof(IExecOperations.StartContainerExecAsync));
        var clock = Stopwatch.StartNew();
        var result = await PodmanFixture.Bash(runner, _key, "echo never", seconds: 3).WaitAsync(Hung);
        result.TimedOut.ShouldBeTrue();
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(3 + 10 + 3));
    }

    [Fact]
    public async Task a_request_abandoned_while_the_engine_stalls_still_returns()
    {
        var runner = await Runner(nameof(IExecOperations.StartContainerExecAsync));
        using var abandon = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var clock = Stopwatch.StartNew();
        await Should.ThrowAsync<OperationCanceledException>(() =>
            PodmanFixture.Bash(runner, _key, "echo never", seconds: 300, ct: abandon.Token).WaitAsync(Hung));
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(1 + 10 + 3));
    }

    [Fact]
    public async Task a_stalled_remove_does_not_hold_the_backstop()
    {
        var runner = await Runner(nameof(IExecOperations.StartContainerExecAsync), nameof(IContainerOperations.RemoveContainerAsync));
        var clock = Stopwatch.StartNew();
        var result = await PodmanFixture.Bash(runner, _key, "echo never", seconds: 2).WaitAsync(Hung);
        result.TimedOut.ShouldBeTrue();
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(2 + 10 + 10 + 3));   // budget, backstop, the removal's own bound
    }

    [Fact]
    public async Task the_same_runner_without_a_stall_runs()
    {
        // Control: the stalling wrapper, with nothing stalled, is a working engine.
        var runner = await Runner();
        (await PodmanFixture.Bash(runner, _key, "echo ran", seconds: 10)).Stdout.ShouldBe("ran\n");
    }

    /// <summary>A runner whose engine never answers the named calls; it is armed only after the container exists.</summary>
    private async Task<PodmanSandboxRunner> Runner(params string[] stalled)
    {
        var docker = new StallingDocker(podman.Docker);
        var runner = await podman.StartRunnerAsync(_prefix, docker: docker);
        await runner.Containers.EnsureAsync(_key, CancellationToken.None);
        docker.Stall(stalled);
        return runner;
    }

    private sealed class StallingDocker : IDockerClient
    {
        private readonly IDockerClient inner;
        private readonly HashSet<string> _stalled = [];
        private readonly IExecOperations _exec;
        private readonly IContainerOperations _containers;

        public StallingDocker(IDockerClient inner)
        {
            this.inner = inner;
            _exec = Stalling<IExecOperations>.Wrap(inner.Exec, Stalled);
            _containers = Stalling<IContainerOperations>.Wrap(inner.Containers, Stalled);
        }

        private HashSet<string> Stalled() { lock (_stalled) return [.. _stalled]; }

        public void Stall(IEnumerable<string> methods) { lock (_stalled) _stalled.UnionWith(methods); }

        public ResolvedClientOptions Options => inner.Options;
        public IContainerOperations Containers => _containers;
        public IExecOperations Exec => _exec;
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

    /// <summary>Forwards every call, except that a stalled method returns a task that ends only when its token is cancelled.</summary>
    public class Stalling<T> : DispatchProxy where T : class
    {
        private T _inner = null!;
        private Func<HashSet<string>> _stalled = null!;

        public static T Wrap(T inner, Func<HashSet<string>> stalled)
        {
            var proxy = Create<T, Stalling<T>>();
            var self = (Stalling<T>)(object)proxy;
            self._inner = inner;
            self._stalled = stalled;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (!_stalled().Contains(method!.Name)) return method.Invoke(_inner, args);
            var ct = args!.OfType<CancellationToken>().LastOrDefault();
            var type = method.ReturnType;
            if (type == typeof(Task)) return Never(ct);
            return typeof(Stalling<T>).GetMethod(nameof(NeverOf), BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod(type.GetGenericArguments()[0]).Invoke(null, [ct]);
        }

        private static async Task Never(CancellationToken ct) => await Task.Delay(Timeout.Infinite, ct);

        private static async Task<TResult> NeverOf<TResult>(CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        }
    }
}
