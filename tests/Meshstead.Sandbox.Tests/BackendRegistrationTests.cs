using Docker.DotNet;
using Meshstead.TestSupport;
using Microsoft.Extensions.Options;

namespace Meshstead.Sandbox.Tests;

/// <summary>
/// What <c>Sandbox:Backend</c> makes the service build (read from its container, never started): <c>microvm</c> the microVM runner and
/// placement, with no engine client and no engine endpoint needed; anything else the container runner, as before; and a value that
/// is none of the three stops the start with a sentence.
/// </summary>
public sealed class BackendRegistrationTests
{
    private static string[] Args(params string[] more) =>
        [$"--Sandbox:Token={new string('t', SandboxSettings.MinTokenLength)}", .. SandboxEgressArgs.For(), .. more];

    [Fact]
    public void microvm_builds_the_microvm_runner_and_no_engine()
    {
        using var app = SandboxHost.CreateBuilder(Args("--Sandbox:Backend=microvm", "--Sandbox:KvmGid=991")).Build();

        app.Services.GetRequiredService<ISandboxRunner>().ShouldBeOfType<Meshstead.Sandbox.MicroVm.MicroVmSandboxRunner>();
        app.Services.GetRequiredService<SandboxRunner>().ShouldBeSameAs(app.Services.GetRequiredService<ISandboxRunner>(), "the idle reaper's runner is another one");
        app.Services.GetRequiredService<IEgressPlacement>().ShouldBeOfType<Meshstead.Sandbox.MicroVm.VmEgressPlacement>();
        app.Services.GetService<IDockerClient>().ShouldBeNull("the microVM backend was given an engine client");
        Should.NotThrow(() => app.Services.GetRequiredService<IOptions<SandboxSettings>>().Value, "the microVM backend needs no engine endpoint");
    }

    [Theory]
    [InlineData("")]
    [InlineData("--Sandbox:Backend=containers")]
    [InlineData("--Sandbox:Backend=auto")]
    public void anything_else_builds_the_container_runner(string backend)
    {
        using var app = SandboxHost.CreateBuilder(Args([.. (backend.Length > 0 ? new[] { backend } : []), "--Sandbox:Endpoint=unix:///nowhere/podman.sock"])).Build();

        app.Services.GetRequiredService<ISandboxRunner>().ShouldBeOfType<Meshstead.Sandbox.Containers.ContainerSandboxRunner>();
        app.Services.GetRequiredService<IEgressPlacement>().ShouldBeOfType<ContainerEgressPlacement>();
    }

    [Theory]
    [InlineData("--Sandbox:Backend=containers", "Sandbox:Endpoint is required")]
    [InlineData("--Sandbox:Backend=kata", "Sandbox:Backend must be auto, containers or microvm.")]
    [InlineData("--Sandbox:Backend=microvm|--Sandbox:VmDirectory=/elsewhere/vm", "Sandbox:VmDirectory must be a full path inside Sandbox:EgressDirectory")]
    public void a_setting_the_backend_cannot_use_stops_the_start(string settings, string sentence)
    {
        using var app = SandboxHost.CreateBuilder(Args(settings.Split('|'))).Build();
        Should.Throw<OptionsValidationException>(() => app.Services.GetRequiredService<IOptions<SandboxSettings>>().Value).Message.ShouldContain(sentence);
    }
}
