using System.Runtime.Versioning;
using Meshstead.Sandbox.Protocol;
using Meshstead.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Meshstead.Sandbox.Tests.Machines;

/// <summary>
/// The host holds the memory of a running machine it finds with none reserved (one whose make threw while it ran on: the container
/// backend's known gap, and any backend that could not confirm the stop): the next command that uses it holds it, so admission counts
/// it again. On the recording backend, whose contract check (<see cref="RecordingBackend.Audit"/>) sees a machine running unreserved.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class UnreservedMachineTests
{
    [Theory]
    [InlineData("person")]
    [InlineData("scratch")]
    public async Task a_running_machine_found_unreserved_is_held(string kind)
    {
        var key = kind == "person"
            ? WorkspaceKey.ForPerson(Guid.Parse("0a000000-0000-0000-0000-00000000f001"), "helper")
            : WorkspaceKey.ForScratch(Guid.Parse("0a000000-0000-0000-0000-00000000f002"));
        var settings = new SandboxSettings
        {
            Token = new string('t', SandboxSettings.MinTokenLength),
            Endpoint = "unix:///nowhere/podman.sock",
            EgressDirectory = SandboxEgressArgs.NewFolder(),
            EgressToken = SandboxEgressArgs.Token,
            EgressCore = "127.0.0.1:9",
        };
        await using var egress = new EgressSockets(Options.Create(settings), new ContainerEgressPlacement(settings), TimeProvider.System, NullLogger<EgressSockets>.Instance);
        await egress.StartAsync(CancellationToken.None);
        var backend = new RecordingBackend();
        var machines = new WorkspaceMachines(backend, settings, egress, new NoRunnerDelays(), new ManualTimeProvider(), NullLogger.Instance);
        backend.Reserved = machines.Admission.Keys;
        backend.Listening = egress.IsListening;

        // A make that throws with its machine running: the host released its memory, as the contract has it.
        backend.CreateFails = new InvalidOperationException("the backend broke after it started the machine");
        backend.CreateLeavesRunning = true;
        await Should.ThrowAsync<InvalidOperationException>(() => machines.EnsureAsync(key, Ct));
        backend.Audit().ShouldBe([$"{key} runs with no memory reserved"], "control: the machine runs unreserved");

        backend.CreateFails = null;
        backend.Clear();
        (await machines.EnsureAsync(key, Ct)).ShouldBe("m1", "the running machine was not the one used");

        backend.Calls.ShouldNotContain(c => c.StartsWith("create", StringComparison.Ordinal));
        machines.Admission.Keys().ShouldBe([key], "the running machine's memory was not held");
        machines.Admission.ReservedBytes.ShouldBe(backend.ReserveBytes);
        backend.Audit().ShouldBeEmpty();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
}
