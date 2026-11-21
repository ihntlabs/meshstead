using Microsoft.Extensions.Configuration;
using Meshstead.TestSupport.SandboxContract;

namespace Meshstead.Sandbox.Tests.Seal;

/// <summary>
/// The contract rows (<c>tests/Shared/SandboxContract/</c>) on the container backend: the sandbox service as it is deployed (the
/// public host builder), on this machine's rootless Podman, with its own prefix, removed with everything it made at the end of each row.
/// </summary>
internal sealed class PodmanContractFixture : ContractFixture
{
    private readonly PodmanFixture _podman;
    private readonly string _prefix;
    private readonly IAlbaHost _host;

    private PodmanContractFixture(PodmanFixture podman, string prefix, IAlbaHost host)
    {
        _podman = podman;
        _prefix = prefix;
        _host = host;
        Client = PodmanFixture.Client(host);
    }

    public override HttpClient Client { get; }

    public static async Task<ContractFixture> StartAsync(PodmanFixture podman, int? manifestMilliseconds = null)
    {
        var prefix = podman.NewPrefix();
        var host = await podman.StartHostAsync(prefix, b => b.Configuration.AddInMemoryCollection(
        [
            new("Sandbox:MemoryMb", MemoryMb.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new("Sandbox:KeepCheckpoints", KeepCheckpoints.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            .. manifestMilliseconds is { } ms
                ? (IEnumerable<KeyValuePair<string, string?>>)[new("Sandbox:ManifestMilliseconds", ms.ToString(System.Globalization.CultureInfo.InvariantCulture))]
                : [],
        ]));
        return new PodmanContractFixture(podman, prefix, host);
    }

    public override async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _host.DisposeAsync();
        await _podman.RemoveAllAsync(_prefix);
    }
}

[Collection("podman")]
public sealed class PodmanExecContract(PodmanFixture podman) : ExecContract
{
    protected override Task<ContractFixture> StartAsync() => PodmanContractFixture.StartAsync(podman);
}

[Collection("podman")]
public sealed class PodmanFileContract(PodmanFixture podman) : FileContract
{
    protected override Task<ContractFixture> StartAsync() => PodmanContractFixture.StartAsync(podman);
}

[Collection("podman")]
public sealed class PodmanLimitContract(PodmanFixture podman) : LimitContract
{
    protected override Task<ContractFixture> StartAsync() => PodmanContractFixture.StartAsync(podman);
}

[Collection("podman")]
public sealed class PodmanCheckpointContract(PodmanFixture podman) : CheckpointContract
{
    protected override Task<ContractFixture> StartAsync() => PodmanContractFixture.StartAsync(podman);
}

[Collection("podman")]
public sealed class PodmanManifestContract(PodmanFixture podman) : ManifestContract
{
    protected override Task<ContractFixture> StartAsync() => PodmanContractFixture.StartAsync(podman);
    protected override Task<ContractFixture> StartOutOfTimeAsync() => PodmanContractFixture.StartAsync(podman, manifestMilliseconds: 40);
}
