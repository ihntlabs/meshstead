using System.Text;
using Meshstead.Sandbox.Abstractions;
using Meshstead.TestSupport;
using YamlDotNet.RepresentationModel;

namespace Meshstead.Sandbox.MicroVm.Tests;

/// <summary>
/// <c>deploy/compose.quickstart.yaml</c>: single-file quickstart stack with named volumes, <c>Sandbox__Backend=container</c>,
/// <c>Meshstead__Quickstart=true</c>, and zero required <c>.env</c> secrets.
/// </summary>
public sealed class QuickstartComposeTests
{
    private static readonly string Deploy = Path.Combine(KvmFixture.RepoRoot(), "deploy");
    private readonly YamlMappingNode _root;
    private readonly YamlMappingNode _services;

    public QuickstartComposeTests()
    {
        var yaml = new YamlStream();
        using var reader = new StreamReader(Path.Combine(Deploy, "compose.quickstart.yaml"));
        yaml.Load(reader);
        _root = (YamlMappingNode)yaml.Documents.Single().RootNode;
        _services = (YamlMappingNode)_root.Children["services"];
    }

    [Fact]
    public void quickstart_compose_runs_with_zero_env_and_container_sandbox()
    {
        _services.Children.Keys.Select(k => ((YamlScalarNode)k).Value)
            .ShouldBe(["core", "postgres", "sandbox"], ignoreOrder: true);

        var core = (YamlMappingNode)_services.Children["core"];
        core.Children.ContainsKey("env_file").ShouldBeFalse("quickstart must not require a .env file");
        var coreEnv = (YamlMappingNode)core.Children["environment"];
        Scalar(coreEnv, "Meshstead__Quickstart").ShouldBe("true");
        Scalar(coreEnv, "Meshstead__Sandbox__Url").ShouldBe("http://sandbox:8090");
        Scalar(coreEnv, "Meshstead__Backup__Days").ShouldBe("${MESHSTEAD_BACKUP_DAYS:-14}");
        Scalar(coreEnv, "Meshstead__Backup__OffBox").ShouldBe("${MESHSTEAD_BACKUP_OFFBOX:+true}");
        Sequence(core, "ports").ShouldBe(["${MESHSTEAD_PORT:-8080}:8080"]);
        Sequence(core, "volumes").ShouldBe(["core-data:/data", "quickstart-secrets:/run/meshstead-secrets"]);

        var sandbox = (YamlMappingNode)_services.Children["sandbox"];
        sandbox.Children.ContainsKey("env_file").ShouldBeFalse();
        var sandboxEnv = (YamlMappingNode)sandbox.Children["environment"];
        Scalar(sandboxEnv, "Sandbox__Backend").ShouldBe(SandboxSettings.BackendContainer);
        var egressDir = Scalar(sandboxEnv, "Sandbox__EgressDirectory");
        var egressOnHost = Scalar(sandboxEnv, "Sandbox__EgressDirectoryOnHost");
        egressDir.ShouldStartWith("/");
        egressDir.ShouldNotStartWith("/run");
        egressDir.ShouldNotStartWith("/var/run");
        egressOnHost.ShouldBe(egressDir);
        Encoding.UTF8.GetByteCount(Path.Join(egressDir, new string('k', 67), EgressSocketNames.Container))
            .ShouldBeLessThanOrEqualTo(107);
        Sequence(sandbox, "volumes").ShouldBe(["sandbox-data:/data/sandbox", "quickstart-secrets:/run/meshstead-secrets"]);

        var sandboxDockerfile = File.ReadAllText(Path.Combine(Deploy, "sandbox.Dockerfile"));
        sandboxDockerfile.ShouldContain("mkdir -p /data/sandbox");
        sandboxDockerfile.ShouldContain("chmod 0700 /data/sandbox");

        var volumes = (YamlMappingNode)_root.Children["volumes"];
        volumes.Children.Keys.Select(k => ((YamlScalarNode)k).Value)
            .ShouldBe(["core-data", "pg-data", "sandbox-data", "quickstart-secrets"], ignoreOrder: true);

        var networks = (YamlMappingNode)_root.Children["networks"];
        Scalar((YamlMappingNode)networks.Children["db"], "internal").ShouldBe("true");
        Scalar((YamlMappingNode)networks.Children["sandbox"], "internal").ShouldBe("true");
    }

    [Fact]
    public void quickstart_compose_renders_with_an_empty_env_file()
    {
        Assert.SkipUnless(ComposeConfig.Available, "docker compose is not installed.");
        var rendered = ComposeConfig.Render(Deploy, ["compose.quickstart.yaml"], env: "");
        var services = rendered.GetProperty("services");
        var coreEnv = services.GetProperty("core").GetProperty("environment");
        coreEnv.GetProperty("Meshstead__Quickstart").GetString().ShouldBe("true");
        coreEnv.GetProperty("Meshstead__Backup__Days").GetString().ShouldBe("14");
        coreEnv.GetProperty("Meshstead__Backup__OffBox").GetString().ShouldBe("");
        services.GetProperty("sandbox").GetProperty("environment").GetProperty("Sandbox__Backend").GetString().ShouldBe("container");

        var overridden = ComposeConfig.Render(Deploy, ["compose.quickstart.yaml"], env: "MESHSTEAD_BACKUP_DAYS=30\nMESHSTEAD_BACKUP_OFFBOX=nas:/b\n");
        var overriddenCoreEnv = overridden.GetProperty("services").GetProperty("core").GetProperty("environment");
        overriddenCoreEnv.GetProperty("Meshstead__Backup__Days").GetString().ShouldBe("30");
        overriddenCoreEnv.GetProperty("Meshstead__Backup__OffBox").GetString().ShouldBe("true");
    }

    private static string Scalar(YamlMappingNode node, string key) => ((YamlScalarNode)node.Children[key]).Value!;

    private static IReadOnlyList<string> Sequence(YamlMappingNode node, string key) =>
        [.. ((YamlSequenceNode)node.Children[key]).Children.Select(c => ((YamlScalarNode)c).Value!)];
}
