using Meshstead.TestSupport;

namespace Meshstead.Sandbox.MicroVm.Tests;

/// <summary>
/// The microVM backend and the guest restore no container engine: read from what NuGet restored for each (its assets file), so a
/// package that depends on the engine counts as much as a direct reference. Here because this project restores them (the
/// project-file rows are in Meshstead.Sandbox.Tests' BackendLayoutTests, which restores neither).
/// </summary>
public sealed class EngineLayoutTests
{
    [Fact]
    public void the_microvm_backend_and_the_guest_restore_no_container_engine()
    {
        // Control: the reader sees the engine where it is (the host has it through the container backend), and reads MicroVm's file.
        RestoredPackages.Engine(RestoredPackages.Of("Meshstead.Sandbox")).ShouldContain("Docker.DotNet.Enhanced", "control: the assets files are read");
        RestoredPackages.Of("Meshstead.Sandbox.MicroVm").ShouldContain("Meshstead.Sandbox.Abstractions", "control: the microVM backend's own assets file is read");

        foreach (var project in new[] { "Meshstead.Sandbox.MicroVm", "Meshstead.Sandbox.Abstractions", "Meshstead.SandboxProtocol",
                     "Meshstead.GuestProtocol", "Meshstead.GuestAgent" })
            RestoredPackages.Engine(RestoredPackages.Of(project)).ShouldBeEmpty($"{project} restores the container engine");
    }
}
