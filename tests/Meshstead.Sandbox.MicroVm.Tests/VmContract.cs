using System.Net.Http.Headers;
using Alba;
using Microsoft.Extensions.DependencyInjection;
using Meshstead.Sandbox.MicroVm;
using Meshstead.TestSupport;
using Meshstead.TestSupport.SandboxContract;
using Microsoft.Extensions.Logging;

namespace Meshstead.Sandbox.MicroVm.Tests;

/// <summary>
/// The contract rows (<c>tests/Shared/SandboxContract/</c>) on the microVM backend, as far as the steps so far wire them (the exec,
/// file and checkpoint rows; the rest, and the suite in the service's own container, are the plan's T7): the sandbox service as it is deployed (the
/// public host builder with <c>Sandbox:Backend=microvm</c>), on this computer's KVM with the kit's root image, with its own prefix. The one
/// thing replaced is the doctor (a test host has no container cap); the KVM probe and the launcher are the product's.
/// Every machine folder it made is removed when it is disposed.
/// </summary>
internal sealed class VmContractFixture : ContractFixture
{
    private const string Token = "vm-contract-token-0123456789abcdefghij";
    private readonly IAlbaHost _host;
    private readonly string _vm;
    private readonly string _prefix;

    private VmContractFixture(IAlbaHost host, string vm, string prefix)
    {
        _host = host;
        _vm = vm;
        _prefix = prefix;
        Client = host.Server.CreateClient();
        Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
    }

    public override HttpClient Client { get; }

    public static async Task<ContractFixture> StartAsync(KvmFixture kvm, int? manifestMilliseconds = null)
    {
        kvm.RequireOrSkip();
        var prefix = VmRig.NewPrefix();
        var builder = SandboxHost.CreateBuilder(
        [
            $"--Sandbox:Token={Token}", "--Sandbox:Backend=microvm", $"--Sandbox:Prefix={prefix}",
            $"--Sandbox:EgressDirectory={Path.GetDirectoryName(kvm.VmDirectory)}", $"--Sandbox:VmDirectory={kvm.VmDirectory}",
            $"--Sandbox:EgressToken={SandboxEgressArgs.Token}", "--Sandbox:EgressCore=127.0.0.1:9",
            $"--Sandbox:KvmGid={VmRig.KvmGid()}", "--Sandbox:WorkspaceDiskGb=2", "--Sandbox:LayerDiskGb=2",
            $"--Sandbox:MemoryMb={MemoryMb}", $"--Sandbox:KeepCheckpoints={KeepCheckpoints}",
            .. manifestMilliseconds is { } ms ? new[] { $"--Sandbox:ManifestMilliseconds={ms}" } : [],
        ],
        // The doctor is the product's in MicroVmDoctorTests and MicroVmDoctorKvmTests; here it is stood in for (a test host has no container cap).
        (_, _) => Task.FromResult<string?>(null));
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IMicroVmHost>(new TestMicroVmHost(new VmmLauncher(), s => KvmProbe.Check(s.KvmGid)));
        var host = await AlbaHost.For(builder, SandboxHost.Configure);
        return new VmContractFixture(host, kvm.VmDirectory, prefix);
    }

    public override async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _host.DisposeAsync();
        // The machine folders of this host's prefix (its VMMs ended with it): each stored key hashes to its folder's name.
        var k = Path.Combine(_vm, "k");
        foreach (var folder in Directory.Exists(k) ? Directory.EnumerateDirectories(k) : [])
        {
            var key = Path.Combine(folder, "host", "key");
            if (File.Exists(key) && MachineFolders.Id16Of(_prefix, File.ReadAllText(key)) == Path.GetFileName(folder))
                Directory.Delete(folder, recursive: true);
        }
    }
}

[Collection("kvm")]
public sealed class VmExecContract(KvmFixture kvm) : ExecContract
{
    protected override Task<ContractFixture> StartAsync() => VmContractFixture.StartAsync(kvm);
}

[Collection("kvm")]
public sealed class VmFileContract(KvmFixture kvm) : FileContract
{
    protected override Task<ContractFixture> StartAsync() => VmContractFixture.StartAsync(kvm);
}

[Collection("kvm")]
public sealed class VmManifestContract(KvmFixture kvm) : ManifestContract
{
    protected override Task<ContractFixture> StartAsync() => VmContractFixture.StartAsync(kvm);
    protected override Task<ContractFixture> StartOutOfTimeAsync() => VmContractFixture.StartAsync(kvm, manifestMilliseconds: 1);
}

[Collection("kvm")]
public sealed class VmCheckpointContract(KvmFixture kvm) : CheckpointContract
{
    protected override Task<ContractFixture> StartAsync() => VmContractFixture.StartAsync(kvm);
}
