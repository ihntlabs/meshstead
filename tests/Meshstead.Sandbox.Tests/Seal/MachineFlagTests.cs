// Docker.DotNet's models mark every field nullable; these tests assert on what the engine returned.
#nullable disable warnings
using System.Reflection;
using System.Runtime.Versioning;
using Docker.DotNet;
using Docker.DotNet.Handler.Abstractions;
using Docker.DotNet.Models;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.Tests.Seal;

/// <summary>
/// The agent's container flag on a workspace machine (the agent-machine plan, Task 3), on real rootless Podman: the flag a request
/// carries (<see cref="PodmanSandboxRunner.SetMachineFlag"/>, which the API calls from <see cref="MachineHeader"/>) is the machine's
/// label <c>meshstead.machine</c>; a different flag replaces the machine, and none leaves it as it is. Until the checkbox (Task 4) no
/// flag changes anything but the label.
/// </summary>
[Collection("podman")]
[UnsupportedOSPlatform("windows")]
public sealed class MachineFlagTests(PodmanFixture podman) : IAsyncLifetime
{
    private readonly string _prefix = podman.NewPrefix();
    private readonly ManualTimeProvider _clock = new();
    private PodmanSandboxRunner _runner;

    private TimeSpan PastIdle => TimeSpan.FromSeconds(podman.Settings(_prefix).IdleSeconds + 1);

    public async ValueTask InitializeAsync() => _runner = await RunnerAsync();

    public async ValueTask DisposeAsync() => await podman.RemoveAllAsync(_prefix);

    // ---- 2. a flag change is a difference --------------------------------------------------------------------

    [Fact]
    public async Task a_flag_change_is_a_difference()
    {
        var key = PodmanFixture.NewPrivateKey();
        _runner.SetMachineFlag(key, false);
        (await Run(key, "echo kept > /workspace/kept.txt")).ExitCode.ShouldBe(0);
        var first = await OnlyContainer(key);
        LabelOf(first).ShouldBe("n=0");

        // Running: the same flag keeps it; the other one replaces it, with its label, and the files stay.
        (await Run(key, "true")).ExitCode.ShouldBe(0);
        (await OnlyContainer(key)).ID.ShouldBe(first.ID, "control: the same flag replaced the machine");
        _runner.SetMachineFlag(key, true);
        var run = await Run(key, "cat /workspace/kept.txt");
        run.Stdout.ShouldBe("kept\n", run.Stderr);
        var second = await OnlyContainer(key);
        second.ID.ShouldNotBe(first.ID, "n=1 against a label of n=0 kept the machine");
        LabelOf(second).ShouldBe("n=1");
        _runner.Seal.Difference(await Inspect(second.ID), key, true, true).ShouldBeNull();

        // Asleep: it is replaced when it wakes, and an idle pass of a host that now asks for the other flag removes it.
        _clock.Advance(PastIdle);
        (await _runner.Containers.ReapIdleAsync(CancellationToken.None)).ShouldBe(1);
        (await Inspect(second.ID)).State.Running.ShouldBeFalse("control: it sleeps");
        _runner.SetMachineFlag(key, false);
        (await Run(key, "true")).ExitCode.ShouldBe(0);
        var third = await OnlyContainer(key);
        third.ID.ShouldNotBe(second.ID, "a sleeping n=1 machine was woken for n=0");
        LabelOf(third).ShouldBe("n=0");

        _runner.SetMachineFlag(key, true);
        _clock.Advance(PastIdle);
        (await _runner.Containers.ReapIdleAsync(CancellationToken.None)).ShouldBe(1);
        (await Inspect(third.ID)).State.Running.ShouldBeFalse("control: it sleeps");
        _clock.Advance(PastIdle);
        (await _runner.Containers.ReapIdleAsync(CancellationToken.None)).ShouldBe(1, "the idle pass left a sleeping machine whose flag is not the one asked for");
        (await ContainersOf(key)).ShouldBeEmpty();
    }

    // ---- 3. no header leaves the machine as it is ------------------------------------------------------------

    [Fact]
    public async Task a_request_without_a_header_keeps_the_machine_as_it_is()
    {
        var key = PodmanFixture.NewPrivateKey();
        _runner.SetMachineFlag(key, true);
        (await Run(key, "true")).ExitCode.ShouldBe(0);
        var first = await OnlyContainer(key);
        LabelOf(first).ShouldBe("n=1");

        // A request that says nothing: the machine is held to its own label.
        _runner.SetMachineFlag(key, null);
        (await Run(key, "true")).ExitCode.ShouldBe(0);
        var after = await OnlyContainer(key);
        after.ID.ShouldBe(first.ID, "a request without the header replaced the machine");
        LabelOf(after).ShouldBe("n=1");

        // Asleep: the idle pass keeps it, and the next command wakes the same machine.
        _clock.Advance(PastIdle);
        (await _runner.Containers.ReapIdleAsync(CancellationToken.None)).ShouldBe(1);
        (await Inspect(first.ID)).State.Running.ShouldBeFalse("control: it sleeps");
        _clock.Advance(PastIdle);
        (await _runner.Containers.ReapIdleAsync(CancellationToken.None)).ShouldBe(0, "the idle pass removed a sleeping machine for a request that said nothing");
        (await Run(key, "true")).ExitCode.ShouldBe(0);
        var woken = await OnlyContainer(key);
        woken.ID.ShouldBe(first.ID);
        LabelOf(woken).ShouldBe("n=1");

        // A restart of the service (a new host on the same prefix, which has heard nothing yet) keeps it too.
        _clock.Advance(PastIdle);
        (await _runner.Containers.ReapIdleAsync(CancellationToken.None)).ShouldBe(1);
        var restarted = await RunnerAsync(folder: Path.GetDirectoryName(_runner.Egress.HostFolder(key)));
        await restarted.Containers.ReapOrphansAsync(CancellationToken.None);
        var kept = await OnlyContainer(key);
        kept.ID.ShouldBe(first.ID, "a restart removed a sleeping machine whose flag it had not been told");
        (await PodmanFixture.Bash(restarted, key, "true", 60)).ExitCode.ShouldBe(0);
        (await OnlyContainer(key)).ID.ShouldBe(first.ID);

        // A machine made for a key that has never said anything gets n=0.
        var fresh = PodmanFixture.NewPrivateKey();
        (await Run(fresh, "true")).ExitCode.ShouldBe(0);
        LabelOf(await OnlyContainer(fresh)).ShouldBe("n=0");

        // A request that said n=1 and ran nothing (a usage, a fingerprint), then one that said nothing: the second clears what the first
        // stored, so the next command is held to the machine's own label (n=0), not to the n=1 nobody asked a command to act on. (A stored
        // n=0 is an untick, which a request without the header never clears: MachineProfileTests.unticking_recreates_with_the_normal_seal.)
        var ticked = PodmanFixture.NewPrivateKey();
        _runner.SetMachineFlag(ticked, false);
        (await Run(ticked, "true")).ExitCode.ShouldBe(0);
        var plain = await OnlyContainer(ticked);
        _runner.SetMachineFlag(ticked, true);
        _runner.SetMachineFlag(ticked, null);
        (await Run(ticked, "true")).ExitCode.ShouldBe(0);
        var still = await OnlyContainer(ticked);
        still.ID.ShouldBe(plain.ID, "a request without the header left a stored n=1 standing");
        LabelOf(still).ShouldBe("n=0");
    }

    // ---- the label is new: a machine from before it reads as n=0 ---------------------------------------------

    [Fact]
    public async Task a_machine_made_before_the_label_is_kept_as_n_0()
    {
        var key = PodmanFixture.NewPrivateKey();
        var path = (await podman.Docker.Images.InspectImageAsync(PodmanFixture.Image)).Config.Env.Single(e => e.StartsWith("PATH=", StringComparison.Ordinal));
        await _runner.Egress.EnsureAsync(key, CancellationToken.None);
        var parameters = _runner.Seal.For(key, path, false, true);
        parameters.Labels.Remove(SealFlags.MachineLabel);
        var oldId = (await _runner.Seal.Profile.CreateContainerAsync(podman.Docker, parameters, CancellationToken.None)).ID;
        await podman.Docker.Containers.StartContainerAsync(oldId, new ContainerStartParameters());
        (await Run(key, "sudo touch /usr/local/kept")).ExitCode.ShouldBe(0);
        (await Inspect(oldId)).Config.Labels.ShouldNotContainKey(SealFlags.MachineLabel);

        // No header, then n=0: the same machine, with what was installed in it.
        foreach (bool? flag in new bool?[] { null, false })
        {
            _runner.SetMachineFlag(key, flag);
            var run = await Run(key, "test -e /usr/local/kept && echo kept");
            run.Stdout.ShouldBe("kept\n", run.Stderr);
            (await OnlyContainer(key)).ID.ShouldBe(oldId, $"a machine with no flag label was replaced for {flag?.ToString() ?? "no header"}");
        }

        // n=1 is not what it has: a new machine, with the label.
        _runner.SetMachineFlag(key, true);
        (await Run(key, "true")).ExitCode.ShouldBe(0);
        var replacement = await OnlyContainer(key);
        replacement.ID.ShouldNotBe(oldId, "n=1 against a machine with no label kept the machine");
        LabelOf(replacement).ShouldBe("n=1");

        // A label that is there and is not n=0 or n=1 is not read as n=0: that machine is replaced.
        var other = PodmanFixture.NewPrivateKey();
        await _runner.Egress.EnsureAsync(other, CancellationToken.None);
        var odd = _runner.Seal.For(other, path, false, true);
        odd.Labels[SealFlags.MachineLabel] = "n=2";
        var oddId = (await _runner.Seal.Profile.CreateContainerAsync(podman.Docker, odd, CancellationToken.None)).ID;
        await podman.Docker.Containers.StartContainerAsync(oddId, new ContainerStartParameters());
        _runner.SetMachineFlag(other, null);
        (await Run(other, "true")).ExitCode.ShouldBe(0);
        var fixedUp = await OnlyContainer(other);
        fixedUp.ID.ShouldNotBe(oddId, "an unreadable flag label was read as n=0");
        LabelOf(fixedUp).ShouldBe("n=0");
    }

    // ---- the flag is read once per decision ------------------------------------------------------------------

    /// <summary>
    /// A request that says nothing lands while a machine is being replaced for another flag: the new machine is made with the flag the
    /// replacement was decided for, not with a second read of what is stored by then.
    /// </summary>
    [Fact]
    public async Task the_flag_is_read_once_per_decision()
    {
        var hook = new HookDocker(podman.Docker);
        var runner = await RunnerAsync(docker: hook);
        var key = PodmanFixture.NewPrivateKey();
        runner.SetMachineFlag(key, false);
        (await PodmanFixture.Bash(runner, key, "true", 60)).ExitCode.ShouldBe(0);
        var first = await OnlyContainer(key);
        LabelOf(first).ShouldBe("n=0");

        runner.SetMachineFlag(key, true);
        hook.OnRemove = () => runner.SetMachineFlag(key, null);
        (await PodmanFixture.Bash(runner, key, "true", 60)).ExitCode.ShouldBe(0);
        hook.OnRemove = null;
        var second = await OnlyContainer(key);
        second.ID.ShouldNotBe(first.ID, "control: the machine was replaced");
        LabelOf(second).ShouldBe("n=1", "the replacement was made with a second read of the stored flag");
    }

    // ---- helpers ---------------------------------------------------------------------------------------------

    private Task<PodmanSandboxRunner> RunnerAsync(string folder = null, IDockerClient docker = null) =>
        podman.StartRunnerAsync(_prefix, docker: docker, time: _clock, configure: s =>
        {
            if (folder is not null) s.EgressDirectory = folder;
        });

    private Task<RunResult> Run(string key, string command) => PodmanFixture.Bash(_runner, key, command, 60);

    private static string LabelOf(ContainerListResponse c) => c.Labels[SealFlags.MachineLabel];

    private async Task<IList<ContainerListResponse>> ContainersOf(string key)
    {
        var name = SandboxNames.Container(_prefix, key);
        var all = await podman.Docker.Containers.ListContainersAsync(new ContainersListParameters { All = true });
        return all.Where(c => c.Names.Any(n => n.TrimStart('/') == name)).ToList();
    }

    private async Task<ContainerListResponse> OnlyContainer(string key) => (await ContainersOf(key)).ShouldHaveSingleItem();

    private Task<ContainerInspectResponse> Inspect(string id) => podman.Docker.Containers.InspectContainerAsync(id);

    /// <summary>The real engine, with a call made just before each container removal.</summary>
    private sealed class HookDocker : IDockerClient
    {
        private readonly IDockerClient _inner;
        private readonly IContainerOperations _containers;

        public HookDocker(IDockerClient inner)
        {
            _inner = inner;
            _containers = StalledEngineTests.Stalling<IContainerOperations>.Wrap(inner.Containers, () => [], Intercept);
        }

        /// <summary>Called as the engine is asked to remove a container, before it is.</summary>
        public Action OnRemove { get; set; }

        private object Intercept(MethodInfo method, object[] args)
        {
            if (method.Name == nameof(IContainerOperations.RemoveContainerAsync)) OnRemove?.Invoke();
            return null;
        }

        public ResolvedClientOptions Options => _inner.Options;
        public IContainerOperations Containers => _containers;
        public IExecOperations Exec => _inner.Exec;
        public IImageOperations Images => _inner.Images;
        public INetworkOperations Networks => _inner.Networks;
        public IVolumeOperations Volumes => _inner.Volumes;
        public ISecretsOperations Secrets => _inner.Secrets;
        public ISwarmOperations Swarm => _inner.Swarm;
        public ITasksOperations Tasks => _inner.Tasks;
        public ISystemOperations System => _inner.System;
        public IPluginOperations Plugin => _inner.Plugin;
        public IConfigOperations Configs => _inner.Configs;
        public IDistributionOperations Distribution => _inner.Distribution;
        public void Dispose() { }
    }
}
