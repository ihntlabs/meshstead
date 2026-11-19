// Docker.DotNet's models mark every field nullable; these tests assert on what the engine returned.
#nullable disable warnings
using System.Runtime.Versioning;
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
        _runner.Seal.Difference(await Inspect(second.ID), key, true).ShouldBeNull();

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

        // A request that said nothing: running, the same machine, the same label.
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
    }

    // ---- the label is new: a machine from before it is replaced once -----------------------------------------

    [Fact]
    public async Task a_machine_made_before_the_label_is_replaced_once()
    {
        var key = PodmanFixture.NewPrivateKey();
        var path = (await podman.Docker.Images.InspectImageAsync(PodmanFixture.Image)).Config.Env.Single(e => e.StartsWith("PATH=", StringComparison.Ordinal));
        await _runner.Egress.EnsureAsync(key, CancellationToken.None);
        var parameters = _runner.Seal.For(key, path, false);
        parameters.Labels.Remove(SealFlags.MachineLabel);
        var oldId = (await _runner.Seal.Profile.CreateContainerAsync(podman.Docker, parameters, CancellationToken.None)).ID;
        await podman.Docker.Containers.StartContainerAsync(oldId, new ContainerStartParameters());

        _runner.SetMachineFlag(key, null);
        (await Run(key, "true")).ExitCode.ShouldBe(0);
        var replacement = await OnlyContainer(key);
        replacement.ID.ShouldNotBe(oldId, "a machine with no flag label was kept");
        LabelOf(replacement).ShouldBe("n=0");

        (await Run(key, "true")).ExitCode.ShouldBe(0);
        (await OnlyContainer(key)).ID.ShouldBe(replacement.ID, "control: the replacement was replaced again");
    }

    // ---- helpers ---------------------------------------------------------------------------------------------

    private Task<PodmanSandboxRunner> RunnerAsync(string folder = null) =>
        podman.StartRunnerAsync(_prefix, time: _clock, configure: s =>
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
}
