using Meshstead.Sandbox.Container;
using Meshstead.Sandbox.Protocol;
using Meshstead.TestSupport;

namespace Meshstead.Sandbox.Tests;

/// <summary>
/// <c>Sandbox:Backend</c> is one value for the installation: <c>microvm</c> runs microVMs when every check passes and otherwise
/// REFUSES to start with the failing check's sentence; <c>container</c> runs workspaces inside the sandbox container;
/// <c>none</c> turns workspace tools off; and <c>auto</c> runs microVMs when every check passes, runs the in-sandbox container
/// backend when the sandbox is not given <c>/dev/kvm</c>, and otherwise refuses to start as <c>microvm</c> does.
/// </summary>
public sealed class BackendSelectionTests
{
    private const string Sentence = "The sandbox can't use /dev/kvm. Run deploy/setup.sh, which gives the sandbox service /dev/kvm and the kvm group.";
    private const string NotSetUp = "microVMs are not set up on this computer. Run deploy/setup.sh, which sets them up where this computer supports KVM.";

    private static string[] Args(params string[] more) =>
        [$"--Sandbox:Token={new string('t', SandboxSettings.MinTokenLength)}", .. SandboxEgressArgs.For(), .. more];

    /// <summary>A device path that is there (a file of the test's own): the sandbox is given KVM, as far as the choice can tell.</summary>
    private static string GivenDevice()
    {
        var path = Path.Combine(Path.GetTempPath(), "mskvm-" + Guid.NewGuid().ToString("N")[..10]);
        File.WriteAllText(path, "");
        return path;
    }

    private const string NoDevice = "/nowhere/kvm";

    private static Func<SandboxSettings, CancellationToken, Task<string?>> Doctor(string? problem, Action? asked = null) => (_, _) =>
    {
        asked?.Invoke();
        return Task.FromResult(problem);
    };

    [Theory]
    [InlineData("auto", true)]
    [InlineData("auto", false)]
    [InlineData("microvm", true)]
    [InlineData("MicroVM", false)]
    public void every_check_passing_runs_microvms(string backend, bool kvmGiven)
    {
        var choice = BackendSelection.Decide(backend, null, kvmGiven, doctorThrew: false);

        (choice.Kind, choice.Reason, choice.Isolation).ShouldBe((BackendKind.MicroVm, BackendSelection.MicroVmChosen, SandboxIsolation.MicroVm));
    }

    /// <summary>
    /// <c>auto</c> on a host that does not give the sandbox <c>/dev/kvm</c>: falls back to the in-sandbox container runner,
    /// and the reason says so in one sentence. A doctor that threw keeps the error's own sentence as the reason.
    /// </summary>
    [Fact]
    public void auto_without_kvm_runs_container_backend_and_says_why()
    {
        var choice = BackendSelection.Decide("auto", Sentence, kvmGiven: false, doctorThrew: false);

        (choice.Kind, choice.Reason, choice.Isolation).ShouldBe((BackendKind.Container, BackendSelection.ContainerChosen, SandboxIsolation.Containers));
        BackendSelection.Decide("auto", "the doctor's error", kvmGiven: false, doctorThrew: true)
            .ShouldBe(new BackendChoice(BackendKind.Container, "the doctor's error"));
    }

    /// <summary><c>container</c> and <c>none</c> select their backends directly without asking the microVM doctor.</summary>
    [Fact]
    public async Task explicit_container_and_none_never_ask_the_doctor()
    {
        var asked = 0;
        var container = await BackendSelection.ChooseAsync(new SandboxSettings { Backend = "container" }, Doctor(Sentence, () => asked++), default);
        var containersAlias = await BackendSelection.ChooseAsync(new SandboxSettings { Backend = "containers" }, Doctor(Sentence, () => asked++), default);
        var none = await BackendSelection.ChooseAsync(new SandboxSettings { Backend = "none" }, Doctor(Sentence, () => asked++), default);

        asked.ShouldBe(0);
        container.ShouldBe(new BackendChoice(BackendKind.Container, BackendSelection.ContainerExplicit));
        container.Isolation.ShouldBe(SandboxIsolation.Containers);
        containersAlias.ShouldBe(new BackendChoice(BackendKind.Container, BackendSelection.ContainerExplicit));
        none.ShouldBe(new BackendChoice(BackendKind.None, BackendSelection.DisabledExplicit));
        none.Isolation.ShouldBeNull();
    }

    /// <summary><c>auto</c> where the sandbox has <c>/dev/kvm</c> and a check fails: the start throws the doctor's sentence, so Docker retries.</summary>
    [Fact]
    public async Task auto_with_kvm_and_a_failing_check_stops_the_start()
    {
        Should.Throw<InvalidOperationException>(() => BackendSelection.Decide("auto", NotSetUp, kvmGiven: true, doctorThrew: false)).Message.ShouldBe(NotSetUp);

        var device = GivenDevice();
        try
        {
            (await Should.ThrowAsync<InvalidOperationException>(() =>
                BackendSelection.ChooseAsync(new SandboxSettings { Backend = "auto", KvmDevice = device }, Doctor(NotSetUp), default))).Message.ShouldBe(NotSetUp);
            (await BackendSelection.ChooseAsync(new SandboxSettings { Backend = "auto", KvmDevice = NoDevice }, Doctor(Sentence), default))
                .ShouldBe(new BackendChoice(BackendKind.Container, BackendSelection.ContainerChosen));
        }
        finally
        {
            File.Delete(device);
        }
    }

    /// <summary>
    /// A doctor that throws something its own catches do not name (a file it may not read) is a failed check, not a crash of the start: under
    /// <c>auto</c> without KVM the installation runs the container backend with a sentence naming the error; under <c>microvm</c> it does not start,
    /// with the same sentence. A cancelled start is not a failed check.
    /// </summary>
    [Fact]
    public async Task a_doctor_that_throws_is_a_failed_check_with_its_own_sentence()
    {
        var boom = new UnauthorizedAccessException("Access to the path 'versions.env' is denied.");
        Func<SandboxSettings, CancellationToken, Task<string?>> throwing = (_, _) => throw boom;
        var sentence = BackendSelection.DoctorFailed(boom);
        sentence.ShouldBe("The microVM checks stopped on an unexpected error (UnauthorizedAccessException: Access to the path 'versions.env' is denied.). Run deploy/setup.sh again, and read the sandbox's log.");

        var auto = await BackendSelection.ChooseAsync(new SandboxSettings { Backend = "auto", KvmDevice = NoDevice }, throwing, default);
        auto.ShouldBe(new BackendChoice(BackendKind.Container, sentence));
        (await Should.ThrowAsync<InvalidOperationException>(() => BackendSelection.ChooseAsync(new SandboxSettings { Backend = "microvm" }, throwing, default)))
            .Message.ShouldBe(sentence);
        await Should.ThrowAsync<OperationCanceledException>(() =>
            BackendSelection.ChooseAsync(new SandboxSettings { Backend = "auto" }, (_, _) => throw new OperationCanceledException(), default));
    }

    /// <summary>The microvm setting never falls back: a failing check throws its own sentence, so the service does not start.</summary>
    [Fact]
    public void microvm_with_a_failing_check_refuses_with_its_sentence_and_never_falls_back()
    {
        Should.Throw<InvalidOperationException>(() => BackendSelection.Decide("microvm", Sentence, false, doctorThrew: false)).Message.ShouldBe(Sentence);
        Should.Throw<InvalidOperationException>(() => BackendSelection.Decide("MICROVM", "another sentence", true, doctorThrew: false)).Message.ShouldBe("another sentence");
    }

    [Fact]
    public async Task unknown_backend_names_never_ask_the_doctor()
    {
        var asked = 0;
        var kata = await BackendSelection.ChooseAsync(new SandboxSettings { Backend = "kata" }, Doctor(Sentence, () => asked++), default);

        asked.ShouldBe(0);
        // The settings' own validation stops the start with this sentence.
        kata.ShouldBe(new BackendChoice(BackendKind.None, BackendSelection.UnknownBackend));
    }

    [Fact]
    public async Task auto_and_microvm_ask_the_doctor_once()
    {
        foreach (var backend in new[] { "auto", "microvm" })
        {
            var asked = 0;
            var choice = await BackendSelection.ChooseAsync(new SandboxSettings { Backend = backend }, Doctor(null, () => asked++), default);
            asked.ShouldBe(1, backend);
            choice.Kind.ShouldBe(BackendKind.MicroVm, backend);
        }
    }

    // ---- the service as built --------------------------------------------------------------------------------------

    /// <summary>
    /// Under <c>auto</c> with every check passing the service builds the microVM runner; without KVM it builds the
    /// in-sandbox container runner, and the choice carries the sentence.
    /// </summary>
    [Fact]
    public void auto_builds_the_runner_the_doctor_allows_and_keeps_its_sentence()
    {
        using var container = SandboxHost.CreateBuilder(Args("--Sandbox:Backend=auto", $"--Sandbox:KvmDevice={NoDevice}"), Doctor(Sentence)).Build();
        container.Services.GetRequiredService<ISandboxRunner>().ShouldBeOfType<ContainerSandboxRunner>();
        container.Services.GetRequiredService<BackendChoice>().ShouldBe(new BackendChoice(BackendKind.Container, BackendSelection.ContainerChosen));

        using var microvm = SandboxHost.CreateBuilder(Args("--Sandbox:Backend=auto", "--Sandbox:KvmGid=991"), Doctor(null)).Build();
        microvm.Services.GetRequiredService<ISandboxRunner>().ShouldBeOfType<Meshstead.Sandbox.MicroVm.MicroVmSandboxRunner>();
        microvm.Services.GetRequiredService<BackendChoice>().ShouldBe(new BackendChoice(BackendKind.MicroVm, BackendSelection.MicroVmChosen));
    }

    /// <summary>Under <c>microvm</c> the start itself throws the doctor's sentence (the process ends with it); no runner of either kind is built.</summary>
    [Fact]
    public void microvm_with_a_failing_check_does_not_start()
    {
        Should.Throw<InvalidOperationException>(() => SandboxHost.CreateBuilder(Args("--Sandbox:Backend=microvm"), Doctor(Sentence))).Message.ShouldBe(Sentence);
    }

    /// <summary>
    /// The real doctor, on a computer with no VM folder: <c>auto</c> without the device runs the in-sandbox container backend;
    /// <c>auto</c> with it, and <c>microvm</c>, refuse saying microVMs are not set up.
    /// </summary>
    [Fact]
    public void the_real_doctor_on_a_computer_with_no_microvm_folder()
    {
        using var auto = SandboxHost.CreateBuilder(Args("--Sandbox:Backend=auto", $"--Sandbox:KvmDevice={NoDevice}")).Build();
        auto.Services.GetRequiredService<BackendChoice>().ShouldBe(new BackendChoice(BackendKind.Container, BackendSelection.ContainerChosen));

        var device = GivenDevice();
        try
        {
            Should.Throw<InvalidOperationException>(() => SandboxHost.CreateBuilder(Args("--Sandbox:Backend=auto", $"--Sandbox:KvmDevice={device}")))
                .Message.ShouldBe(NotSetUp);
            Should.Throw<InvalidOperationException>(() => SandboxHost.CreateBuilder(Args("--Sandbox:Backend=microvm", $"--Sandbox:KvmDevice={device}")))
                .Message.ShouldBe(NotSetUp);
            // A VM folder outside the egress folder is a setting the doctor's first check after the device names (it stops the start).
            Should.Throw<InvalidOperationException>(() => SandboxHost.CreateBuilder(Args("--Sandbox:Backend=microvm", $"--Sandbox:KvmDevice={device}", "--Sandbox:VmDirectory=/elsewhere/vm")))
                .Message.ShouldContain("Sandbox:VmDirectory must be a full path inside Sandbox:EgressDirectory");
        }
        finally
        {
            File.Delete(device);
        }
    }
}
