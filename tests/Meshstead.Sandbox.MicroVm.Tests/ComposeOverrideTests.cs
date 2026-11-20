using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.MicroVm;
using YamlDotNet.RepresentationModel;

namespace Meshstead.Sandbox.MicroVm.Tests;

/// <summary>
/// What <c>deploy/compose.microvm.yaml</c> changes of the base file's sandbox service (the plan's section 6, and row 15's half that
/// is the service's: the shared folder read-only). It holds only what the plan lists; the shared VM folder is bound read-only at the
/// service's own path for it, over the read-write egress bind; and the engine socket's folder is shadowed, at the base file's
/// target, by an empty read-only folder. Compose merges binds by target, so the shadow replaces the Podman bind (seen with
/// <c>docker compose config</c>; this row reads the files).
/// </summary>
public sealed class ComposeOverrideTests
{
    private static readonly string Deploy = Path.Combine(KvmFixture.RepoRoot(), "deploy");
    private readonly YamlMappingNode _override;
    private readonly YamlMappingNode _base = Sandbox(Path.Combine(Deploy, "compose.yaml"), out _);
    private readonly IReadOnlyList<string> _services;

    public ComposeOverrideTests() => _override = Sandbox(Path.Combine(Deploy, "compose.microvm.yaml"), out _services);

    [Fact]
    public void the_override_holds_only_what_the_plan_lists()
    {
        _services.ShouldBe(["sandbox"]);
        _override.Children.Keys.Select(k => ((YamlScalarNode)k).Value).ShouldBe(
            ["devices", "group_add", "mem_limit", "memswap_limit", "cpus", "init", "volumes", "environment"], ignoreOrder: true);
        Sequence(_override, "devices").ShouldBe(["/dev/kvm:/dev/kvm"]);
        var gid = Sequence(_override, "group_add").ShouldHaveSingleItem();
        gid.ShouldStartWith("${MESHSTEAD_KVM_GID:?");
        var environment = (YamlMappingNode)_override.Children["environment"];
        environment.Children.ShouldHaveSingleItem();
        Scalar(environment, "Sandbox__KvmGid").ShouldBe(gid, "the doctor's kvm group is not the group the service is given");
        Scalar(_override, "memswap_limit").ShouldBe(Scalar(_override, "mem_limit"), "the service and its machines may swap");
        Scalar(_override, "mem_limit").ShouldStartWith("${MESHSTEAD_SANDBOX_LIMIT_MB:?");
        Scalar(_override, "cpus").ShouldStartWith("${MESHSTEAD_SANDBOX_CPUS:?");
        // PID 1 is the service itself, which is not dumpable: docker-init's /proc/1/environ would show its tokens.
        Scalar(_override, "init").ShouldBe("false");
        Scalar(_base, "init").ShouldBe("true", "control: the base file runs an init as PID 1");
    }

    /// <summary>
    /// Row 15's half that is the service's: the folder the root image, the kernel and the VMM sit in (<see cref="MachineFolders.Shared"/>
    /// of the service's default VM folder) is bound read-only from the egress folder's own <c>vm/shared</c>; and the engine socket's
    /// folder is hidden behind an empty read-only one at the base file's target.
    /// </summary>
    [Fact]
    public void the_override_binds_the_shared_folder_read_only_and_hides_the_engine_socket()
    {
        var egress = Binds(_base).Single(b => b.Target == Scalar((YamlMappingNode)_base.Children["environment"], "Sandbox__EgressDirectory"));
        var engine = Binds(_base).Single(b => Scalar((YamlMappingNode)_base.Children["environment"], "Sandbox__Endpoint") == "unix://" + b.Target + "/podman.sock");
        egress.ReadOnly.ShouldBeFalse("control: the egress bind is read-write");
        var binds = Binds(_override);
        binds.Count.ShouldBe(2);

        var vm = new SandboxSettings { EgressDirectory = egress.Target }.VmFolder;
        var shared = binds.Single(b => b.Target == MachineFolders.Shared(vm));
        shared.Source.ShouldBe(egress.Source + "/vm/shared", "the shared folder is bound from elsewhere than the egress folder's own");
        shared.ReadOnly.ShouldBeTrue("the shared folder (root image, kernel, VMM) is writable in the service's container");
        shared.CreateHostPath.ShouldBe("false");

        var shadow = binds.Single(b => b != shared);
        shadow.Target.ShouldBe(engine.Target, "the engine socket's folder is not shadowed at the base file's target");
        shadow.Source.ShouldBe(egress.Source + "/vm/shared/empty");
        shadow.ReadOnly.ShouldBeTrue("the engine socket's shadow is writable");
        shadow.CreateHostPath.ShouldBe("false");
    }

    private sealed record Bind(string Source, string Target, bool ReadOnly, string? CreateHostPath);

    private static List<Bind> Binds(YamlMappingNode service) =>
    [
        .. ((YamlSequenceNode)service.Children["volumes"]).Children.Cast<YamlMappingNode>().Select(v =>
        {
            Scalar(v, "type").ShouldBe("bind");
            return new Bind(Scalar(v, "source"), Scalar(v, "target"), v.Children.ContainsKey("read_only") && Scalar(v, "read_only") == "true",
                v.Children.TryGetValue("bind", out var bind) ? Scalar((YamlMappingNode)bind, "create_host_path") : null);
        }),
    ];

    private static YamlMappingNode Sandbox(string path, out IReadOnlyList<string> services)
    {
        var yaml = new YamlStream();
        using (var reader = new StreamReader(path)) yaml.Load(reader);
        var all = (YamlMappingNode)((YamlMappingNode)yaml.Documents.Single().RootNode).Children["services"];
        services = [.. all.Children.Keys.Select(k => ((YamlScalarNode)k).Value!)];
        return (YamlMappingNode)all.Children["sandbox"];
    }

    private static string Scalar(YamlMappingNode node, string key) => ((YamlScalarNode)node.Children[key]).Value!;

    private static IReadOnlyList<string> Sequence(YamlMappingNode node, string key) =>
        [.. ((YamlSequenceNode)node.Children[key]).Children.Select(c => ((YamlScalarNode)c).Value!)];
}
