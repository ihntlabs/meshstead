using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.MicroVm;

namespace Meshstead.Sandbox.MicroVm.Tests;

/// <summary>
/// The doctor on a real KVM host (the plan's T8 row 6 without the service image, which the first deploy proves): the kit the fixture built
/// (the pinned VMM and kernel, the root image, a <c>root.json</c> with the guest protocol label), the product's KVM probe and launcher, and
/// a probe machine that really boots, answers its Hello with the root image's protocol and is killed and reaped.
/// </summary>
[Collection("kvm")]
public sealed class MicroVmDoctorKvmTests(KvmFixture kvm)
{
    [Fact]
    public async Task all_checks_pass_on_a_kvm_host()
    {
        kvm.RequireOrSkip();
        var settings = new SandboxSettings
        {
            Token = new string('t', SandboxSettings.MinTokenLength),
            Backend = SandboxSettings.BackendMicroVm,
            EgressDirectory = Path.GetDirectoryName(kvm.VmDirectory)!,
            VmDirectory = kvm.VmDirectory,
            Prefix = kvm.Prefix,
            KvmGid = VmRig.KvmGid(),
            TotalMemoryMb = 1024,
        };
        var launcher = new RecordingLauncher(new VmmLauncher());
        // A test host has no container cap, so the bounds are the test's own; the KVM probe and the launcher are the product's.
        var doctor = new MicroVmDoctor(new TestMicroVmHost(launcher, s => KvmProbe.Check(s.KvmGid)),
            engineFolder: Path.Combine(Path.GetDirectoryName(kvm.VmDirectory)!, "no-engine"));

        var problem = await doctor.CheckAsync(settings, TestContext.Current.CancellationToken);

        problem.ShouldBeNull();
        var (spec, vmm) = launcher.Spawns.ShouldHaveSingleItem();
        spec.Profile.ShouldBe(GuestProfile.Probe);
        vmm.Exited.IsCompleted.ShouldBeTrue("the probe's VMM was not reaped");
        Directory.Exists($"/proc/{vmm.Pid}").ShouldBeFalse("the probe's VMM is still a process");
        Directory.Exists(spec.Folders.Root).ShouldBeFalse("the probe's machine folder was left behind");
        kvm.Record("doctor probe boot answered Hello; checks 1-7 passed");
    }
}
