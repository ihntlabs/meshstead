using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.MicroVm;
using Meshstead.TestSupport;
using YamlDotNet.RepresentationModel;

namespace Meshstead.Sandbox.MicroVm.Tests;

/// <summary>
/// What <c>deploy/compose.microvm.yaml</c> changes of the base file's sandbox service (the plan's section 6, and row 15's half that
/// is the service's: the shared folder read-only). It holds only what the plan lists; the shared VM folder is bound read-only at the
/// service's own path for it, over the read-write data-folder bind. The default file has no Podman folder to shadow: only
/// <c>compose.containers.yaml</c> adds one.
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
    /// of the service's default VM folder) is bound read-only from the data folder's own <c>vm/shared</c> (where
    /// <c>deploy/vm/build-images.sh</c> writes it).
    /// </summary>
    [Fact]
    public void the_override_binds_the_shared_folder_read_only()
    {
        var egress = Binds(_base).Single(b => b.Target == Scalar((YamlMappingNode)_base.Children["environment"], "Sandbox__EgressDirectory"));
        egress.ReadOnly.ShouldBeFalse("control: the data folder's bind is read-write");
        var shared = Binds(_override).ShouldHaveSingleItem();

        var vm = new SandboxSettings { EgressDirectory = egress.Target }.VmFolder;
        shared.Target.ShouldBe(MachineFolders.Shared(vm));
        shared.Source.ShouldBe(egress.Source + "/vm/shared", "the shared folder is bound from elsewhere than the data folder's own");
        shared.ReadOnly.ShouldBeTrue("the shared folder (root image, kernel, VMM) is writable in the service's container");
        shared.CreateHostPath.ShouldBe("false");
    }

    /// <summary>
    /// What Compose makes of the two files together keeps the seal: three binds (the shared folder read-only), a read-only root, every
    /// capability dropped, none added, no new privileges, no unconfined profile. From <c>docker compose config</c> where Docker is
    /// installed, else from the two files merged by mount target.
    /// </summary>
    [Fact]
    public void the_merged_microvm_service_keeps_the_seal()
    {
        const string stubDir = "/srv/sandbox";
        var merged = ComposeConfig.Available ? FromCompose(stubDir) : FromFiles(stubDir);

        merged.Mounts.ShouldBe([
            new Bind(stubDir, "/run/meshstead-egress", false, "false"),
            new Bind("/etc/localtime", "/etc/localtime", true, "false"),
            new Bind(stubDir + "/vm/shared", "/run/meshstead-egress/vm/shared", true, "false"),
        ], ignoreOrder: true);
        merged.ReadOnlyRoot.ShouldBeTrue();
        merged.CapDrop.ShouldBe(["ALL"]);
        merged.CapAdd.ShouldBeEmpty();
        merged.SecurityOpt.ShouldContain("no-new-privileges:true");
        merged.SecurityOpt.ShouldNotContain(o => o.Contains("unconfined", StringComparison.OrdinalIgnoreCase));
    }

    private sealed record Merged(IReadOnlyList<Bind> Mounts, bool ReadOnlyRoot, IReadOnlyList<string> CapDrop, IReadOnlyList<string> CapAdd, IReadOnlyList<string> SecurityOpt);

    private static Merged FromCompose(string stubDir)
    {
        var env = ComposeConfig.StubEnv + "\nMESHSTEAD_SANDBOX_DIR=" + stubDir;
        var sandbox = ComposeConfig.Render(Deploy, ["compose.yaml", "compose.microvm.yaml"], env).GetProperty("services").GetProperty("sandbox");
        string[] List(string key) => sandbox.TryGetProperty(key, out var node) ? [.. node.EnumerateArray().Select(e => e.GetString()!)] : [];
        return new Merged(
            [.. sandbox.GetProperty("volumes").EnumerateArray().Select(v => new Bind(
                v.GetProperty("source").GetString()!, v.GetProperty("target").GetString()!,
                v.TryGetProperty("read_only", out var ro) && ro.GetBoolean(),
                // Compose leaves create_host_path out of what it renders when it is false (the short form's true is rendered).
                v.TryGetProperty("bind", out var bind) && bind.TryGetProperty("create_host_path", out var create) && create.GetBoolean() ? "true" : "false"))],
            sandbox.GetProperty("read_only").GetBoolean(), List("cap_drop"), List("cap_add"), List("security_opt"));
    }

    private Merged FromFiles(string stubDir)
    {
        // Compose merges a service's binds by target: the override's replace the base's at the same target.
        var binds = Binds(_base).ToDictionary(b => b.Target);
        foreach (var bind in Binds(_override)) binds[bind.Target] = bind;
        var variable = "${MESHSTEAD_SANDBOX_DIR:-/var/lib/meshstead/sandbox}";
        return new Merged(
            [.. binds.Values.Select(b => b with { Source = b.Source.Replace(variable, stubDir) })],
            Scalar(_base, "read_only") == "true", Sequence(_base, "cap_drop"),
            _override.Children.ContainsKey("cap_add") ? Sequence(_override, "cap_add") : _base.Children.ContainsKey("cap_add") ? Sequence(_base, "cap_add") : [],
            Sequence(_base, "security_opt"));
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
