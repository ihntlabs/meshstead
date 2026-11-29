using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.MicroVm.Tests;

/// <summary>
/// What <c>/status</c> says of the backend (the plan's T8 row 5, the sandbox's half): the isolation the service was built with and why, and the
/// machines that hold memory now. Without a choice (a runner built by hand) it says nothing of the first two, as a protocol-3 sandbox did.
/// </summary>
public sealed class BackendStatusTests
{
    private const long MiB = 1024 * 1024;

    [Fact]
    public async Task the_status_names_isolation_and_machines()
    {
        await using var rig = await VmRig.FakeAsync(new FakeLauncher(), TimeProvider.System, choice: new BackendChoice(BackendKind.MicroVm, BackendSelection.MicroVmChosen));

        var idle = await rig.Runner.StatusAsync(CancellationToken.None);
        idle.Protocol.ShouldBe(SandboxProtocol.Current);
        (idle.Isolation, idle.IsolationReason, idle.Machines).ShouldBe((SandboxIsolation.MicroVm, BackendSelection.MicroVmChosen, new RunningMachines(0, 0)));

        rig.Machines.Admission.Hold("p-00000000000000000000000000000001-a", 2048 * MiB);
        rig.Machines.Admission.Hold("p-00000000000000000000000000000002-a", 1024 * MiB);
        (await rig.Runner.StatusAsync(CancellationToken.None)).Machines.ShouldBe(new RunningMachines(2, 3072));
    }

    [Fact]
    public async Task a_runner_built_without_a_choice_says_nothing_of_its_isolation()
    {
        await using var rig = await VmRig.FakeAsync(new FakeLauncher(), TimeProvider.System);

        var status = await rig.Runner.StatusAsync(CancellationToken.None);

        (status.Isolation, status.IsolationReason).ShouldBe((null, null));
    }
}
