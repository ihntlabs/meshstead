using Meshstead.Sandbox.Container;
using Meshstead.TestSupport;
using Microsoft.Extensions.Options;

namespace Meshstead.Sandbox.Tests;

/// <summary>
/// What <c>Sandbox:Backend</c> makes the service build (read from its container, never started): <c>microvm</c> builds the
/// microVM runner and placement; <c>auto</c> without KVM or <c>container</c> builds <see cref="ContainerSandboxRunner"/>;
/// <c>none</c> builds <see cref="NoBackendRunner"/>; and any other value stops the start with a sentence.
/// </summary>
public sealed class BackendRegistrationTests
{
    private static string[] Args(params string[] more) =>
        [$"--Sandbox:Token={new string('t', SandboxSettings.MinTokenLength)}", .. SandboxEgressArgs.For(), .. more];

    [Fact]
    public void microvm_builds_the_microvm_runner()
    {
        using var app = SandboxHost.CreateBuilder(Args("--Sandbox:Backend=microvm", "--Sandbox:KvmGid=991"), (_, _) => Task.FromResult<string?>(null)).Build();

        app.Services.GetRequiredService<ISandboxRunner>().ShouldBeOfType<Meshstead.Sandbox.MicroVm.MicroVmSandboxRunner>();
        app.Services.GetRequiredService<SandboxRunner>().ShouldBeSameAs(app.Services.GetRequiredService<ISandboxRunner>(), "the idle reaper's runner is another one");
        app.Services.GetRequiredService<IEgressPlacement>().ShouldBeOfType<Meshstead.Sandbox.MicroVm.VmEgressPlacement>();
        Should.NotThrow(() => app.Services.GetRequiredService<IOptions<SandboxSettings>>().Value);
    }

    /// <summary>
    /// <c>auto</c> (the default) on a host without <c>/dev/kvm</c>, or explicit <c>container</c>: builds the in-sandbox
    /// container runner and placement, with no idle reaper or backup scheduler.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("--Sandbox:Backend=auto")]
    [InlineData("--Sandbox:Backend=container")]
    [InlineData("--Sandbox:Backend=containers")]
    public void no_kvm_or_container_builds_the_container_runner(string backend)
    {
        using var app = SandboxHost.CreateBuilder(Args([.. (backend.Length > 0 ? new[] { backend } : []), "--Sandbox:KvmDevice=/nowhere/kvm"])).Build();

        app.Services.GetRequiredService<ISandboxRunner>().ShouldBeOfType<ContainerSandboxRunner>();
        app.Services.GetRequiredService<IEgressPlacement>().ShouldBeOfType<ContainerEgressPlacement>();
        app.Services.GetService<SandboxRunner>().ShouldBeNull();
        app.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>().Select(h => h.GetType().Name)
            .ShouldNotContain(n => n == nameof(IdleReaper) || n == "BackupScheduler");
        Should.NotThrow(() => app.Services.GetRequiredService<IOptions<SandboxSettings>>().Value);
    }

    [Fact]
    public void none_builds_no_backend()
    {
        using var app = SandboxHost.CreateBuilder(Args("--Sandbox:Backend=none")).Build();

        app.Services.GetRequiredService<ISandboxRunner>().ShouldBeOfType<NoBackendRunner>();
        app.Services.GetRequiredService<IEgressPlacement>().ShouldBeOfType<NoEgressPlacement>();
        app.Services.GetService<SandboxRunner>().ShouldBeNull();
        app.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>().Select(h => h.GetType().Name)
            .ShouldNotContain(n => n == nameof(IdleReaper) || n == "BackupScheduler");
        Should.NotThrow(() => app.Services.GetRequiredService<IOptions<SandboxSettings>>().Value);
    }

    /// <summary>
    /// The microVM service's egress-folder warning (on <c>/status</c>) names the folder as the host sees it, as the operator must fix it
    /// there: <c>Sandbox:EgressDirectoryOnHost</c> (Compose sets it), not the path inside the service's container.
    /// </summary>
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void the_microvm_egress_folder_warning_names_the_host_folder()
    {
        var folder = SandboxEgressArgs.NewFolder();
        File.SetUnixFileMode(folder, (UnixFileMode)Convert.ToInt32("755", 8));
        string[] args =
        [
            $"--Sandbox:Token={new string('t', SandboxSettings.MinTokenLength)}", "--Sandbox:Backend=microvm", "--Sandbox:KvmGid=991",
            $"--Sandbox:EgressDirectory={folder}", "--Sandbox:EgressDirectoryOnHost=/srv/egress", $"--Sandbox:EgressToken={SandboxEgressArgs.Token}", "--Sandbox:EgressCore=core:8091",
        ];
        using var app = SandboxHost.CreateBuilder(args, (_, _) => Task.FromResult<string?>(null)).Build();

        var warnings = app.Services.GetRequiredService<EgressSockets>().Warnings();

        warnings.ShouldHaveSingleItem().ShouldStartWith("The workspace network folder /srv/egress should belong to the sandbox user and be mode 0700; ");
    }

    [Theory]
    [InlineData("--Sandbox:Backend=kata", "Sandbox:Backend must be auto, microvm, container, or none.")]
    public void a_setting_the_backend_cannot_use_stops_the_start(string settings, string sentence)
    {
        using var app = SandboxHost.CreateBuilder(Args(settings.Split('|'))).Build();
        Should.Throw<OptionsValidationException>(() => app.Services.GetRequiredService<IOptions<SandboxSettings>>().Value).Message.ShouldContain(sentence);
    }
}
