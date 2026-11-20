using Docker.DotNet;
using Meshstead.Sandbox.Protocol;
using Meshstead.TestSupport;

namespace Meshstead.Sandbox.Tests;

/// <summary>
/// <c>Sandbox:Backend</c> is one value for the installation: <c>containers</c> runs containers and never asks the doctor; <c>microvm</c> runs
/// microVMs when every check passes and otherwise REFUSES to start with the failing check's sentence, never falling back to containers;
/// <c>auto</c> runs microVMs when every check passes and otherwise containers, with the doctor's sentence as the reason <c>/status</c> gives.
/// </summary>
public sealed class BackendSelectionTests
{
    private const string Sentence = "The sandbox can't use /dev/kvm. Run deploy/vm/setup.sh, which gives the sandbox service /dev/kvm and the kvm group.";

    private static string[] Args(params string[] more) =>
        [$"--Sandbox:Token={new string('t', SandboxSettings.MinTokenLength)}", .. SandboxEgressArgs.For(), "--Sandbox:Endpoint=unix:///nowhere/podman.sock", .. more];

    private static Func<SandboxSettings, CancellationToken, Task<string?>> Doctor(string? problem, Action? asked = null) => (_, _) =>
    {
        asked?.Invoke();
        return Task.FromResult(problem);
    };

    [Theory]
    [InlineData("auto", null, true, BackendSelection.MicroVmChosen)]
    [InlineData("auto", Sentence, false, Sentence)]
    [InlineData("microvm", null, true, BackendSelection.MicroVmChosen)]
    [InlineData("MicroVM", null, true, BackendSelection.MicroVmChosen)]
    [InlineData("containers", null, false, BackendSelection.ContainersChosen)]
    [InlineData("containers", Sentence, false, BackendSelection.ContainersChosen)]
    public void the_rule_chooses_the_backend_and_says_why(string backend, string? problem, bool microVm, string reason)
    {
        var choice = BackendSelection.Decide(backend, problem);

        choice.IsMicroVm.ShouldBe(microVm);
        choice.Reason.ShouldBe(reason);
        choice.Isolation.ShouldBe(microVm ? SandboxIsolation.MicroVm : SandboxIsolation.Containers);
    }

    /// <summary>The sentence the page shows for an installation set to containers: one clean sentence, with the setting named once.</summary>
    [Fact]
    public void the_containers_sentence_reads_as_one_clean_sentence()
    {
        BackendSelection.ContainersChosen.ShouldBe("Workspaces run as containers because the sandbox is set to containers (Sandbox:Backend).");
    }

    /// <summary>
    /// A doctor that throws something its own catches do not name (a file it may not read) is a failed check, not a crash of the start: under
    /// <c>auto</c> the installation falls back to containers with a sentence naming the error; under <c>microvm</c> it does not start, with the
    /// same sentence. A cancelled start is not a failed check.
    /// </summary>
    [Fact]
    public async Task a_doctor_that_throws_fails_closed_to_the_fallback_under_auto_and_refuses_under_microvm()
    {
        var boom = new UnauthorizedAccessException("Access to the path 'versions.env' is denied.");
        Func<SandboxSettings, CancellationToken, Task<string?>> throwing = (_, _) => throw boom;
        var sentence = BackendSelection.DoctorFailed(boom);
        sentence.ShouldBe("The microVM checks stopped on an unexpected error (UnauthorizedAccessException: Access to the path 'versions.env' is denied.). Run deploy/vm/setup.sh again, and read the sandbox's log.");

        var auto = await BackendSelection.ChooseAsync(new SandboxSettings { Backend = "auto" }, throwing, default);
        (auto.IsMicroVm, auto.Reason).ShouldBe((false, sentence));
        (await Should.ThrowAsync<InvalidOperationException>(() => BackendSelection.ChooseAsync(new SandboxSettings { Backend = "microvm" }, throwing, default)))
            .Message.ShouldBe(sentence);
        await Should.ThrowAsync<OperationCanceledException>(() =>
            BackendSelection.ChooseAsync(new SandboxSettings { Backend = "auto" }, (_, _) => throw new OperationCanceledException(), default));

        using var fallback = SandboxHost.CreateBuilder(Args("--Sandbox:Backend=auto"), throwing).Build();
        fallback.Services.GetRequiredService<ISandboxRunner>().ShouldBeOfType<Meshstead.Sandbox.Containers.ContainerSandboxRunner>();
        fallback.Services.GetRequiredService<BackendChoice>().ShouldBe(new BackendChoice(false, sentence));
        Should.Throw<InvalidOperationException>(() => SandboxHost.CreateBuilder(Args("--Sandbox:Backend=microvm"), throwing)).Message.ShouldBe(sentence);
    }

    /// <summary>The microvm setting never falls back: a failing check throws its own sentence, so the service does not start.</summary>
    [Fact]
    public void microvm_with_a_failing_check_refuses_with_its_sentence_and_never_falls_back()
    {
        Should.Throw<InvalidOperationException>(() => BackendSelection.Decide("microvm", Sentence)).Message.ShouldBe(Sentence);
        Should.Throw<InvalidOperationException>(() => BackendSelection.Decide("MICROVM", "another sentence")).Message.ShouldBe("another sentence");
    }

    [Fact]
    public async Task containers_never_asks_the_doctor_and_a_name_that_is_no_backend_does_not_either()
    {
        var asked = 0;
        var containers = await BackendSelection.ChooseAsync(new SandboxSettings { Backend = "containers" }, Doctor(Sentence, () => asked++), default);
        var kata = await BackendSelection.ChooseAsync(new SandboxSettings { Backend = "kata" }, Doctor(Sentence, () => asked++), default);

        asked.ShouldBe(0);
        // Chosen by the setting, not as an unknown name: its reason is its own.
        (containers.IsMicroVm, containers.Reason).ShouldBe((false, BackendSelection.ContainersChosen));
        // The settings' own validation stops the start with this sentence.
        (kata.IsMicroVm, kata.Reason).ShouldBe((false, BackendSelection.UnknownBackend));
    }

    [Fact]
    public async Task auto_and_microvm_ask_the_doctor_once()
    {
        foreach (var backend in new[] { "auto", "microvm" })
        {
            var asked = 0;
            var choice = await BackendSelection.ChooseAsync(new SandboxSettings { Backend = backend }, Doctor(null, () => asked++), default);
            asked.ShouldBe(1, backend);
            choice.IsMicroVm.ShouldBeTrue(backend);
        }
    }

    // ---- the service as built --------------------------------------------------------------------------------------

    /// <summary>
    /// Under <c>auto</c> a failing check builds the container runner (with its engine) and the choice carries the doctor's sentence; with every
    /// check passing it builds the microVM runner and no engine client.
    /// </summary>
    [Fact]
    public void auto_builds_the_runner_the_doctor_allows_and_keeps_its_sentence()
    {
        using var fallback = SandboxHost.CreateBuilder(Args("--Sandbox:Backend=auto"), Doctor(Sentence)).Build();
        fallback.Services.GetRequiredService<ISandboxRunner>().ShouldBeOfType<Meshstead.Sandbox.Containers.ContainerSandboxRunner>();
        fallback.Services.GetRequiredService<BackendChoice>().ShouldBe(new BackendChoice(false, Sentence));

        using var microvm = SandboxHost.CreateBuilder(Args("--Sandbox:Backend=auto", "--Sandbox:KvmGid=991"), Doctor(null)).Build();
        microvm.Services.GetRequiredService<ISandboxRunner>().ShouldBeOfType<Meshstead.Sandbox.MicroVm.MicroVmSandboxRunner>();
        microvm.Services.GetRequiredService<BackendChoice>().ShouldBe(new BackendChoice(true, BackendSelection.MicroVmChosen));
        microvm.Services.GetService<IDockerClient>().ShouldBeNull("auto chose microVMs and was given an engine client");
    }

    /// <summary>Under <c>microvm</c> the start itself throws the doctor's sentence (the process ends with it); no runner of either kind is built.</summary>
    [Fact]
    public void microvm_with_a_failing_check_does_not_start()
    {
        Should.Throw<InvalidOperationException>(() => SandboxHost.CreateBuilder(Args("--Sandbox:Backend=microvm"), Doctor(Sentence))).Message.ShouldBe(Sentence);
    }

    /// <summary>The real doctor, on a computer with no VM folder: <c>auto</c> runs containers saying microVMs are not set up; <c>microvm</c> refuses saying the same.</summary>
    [Fact]
    public void the_real_doctor_on_a_computer_with_no_microvm_folder()
    {
        using var auto = SandboxHost.CreateBuilder(Args("--Sandbox:Backend=auto")).Build();
        auto.Services.GetRequiredService<BackendChoice>().Reason.ShouldContain("deploy/vm/setup.sh");
        auto.Services.GetRequiredService<ISandboxRunner>().ShouldBeOfType<Meshstead.Sandbox.Containers.ContainerSandboxRunner>();

        Should.Throw<InvalidOperationException>(() => SandboxHost.CreateBuilder(Args("--Sandbox:Backend=microvm")))
            .Message.ShouldContain("deploy/vm/setup.sh");
        // A VM folder outside the egress folder is a setting the doctor's first check names (it stops the start, never a fallback).
        Should.Throw<InvalidOperationException>(() => SandboxHost.CreateBuilder(Args("--Sandbox:Backend=microvm", "--Sandbox:VmDirectory=/elsewhere/vm")))
            .Message.ShouldContain("Sandbox:VmDirectory must be a full path inside Sandbox:EgressDirectory");
    }
}
