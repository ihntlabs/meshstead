using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace Meshstead.Sandbox.Tests.Seal;

/// <summary>
/// What <c>deploy/compose.yaml</c> lets the sandbox service reach. It holds only a rootless Podman socket, sits on an
/// internal network with the core alone, and gets nothing of the database's. These read the file as written (before
/// Compose interpolates it), so they need no Docker.
/// </summary>
public sealed class ComposeSealTests
{
    private static readonly string[] Widening =
        ["network_mode", "privileged", "cap_add", "pid", "ipc", "extra_hosts", "devices", "ports"];

    private static readonly string[] DatabaseWords = ["ConnectionStrings", "POSTGRES", "Password"];

    private readonly ComposeFile _compose = ComposeFile.Load(Path.Combine(RepoRoot(), "deploy", "compose.yaml"));

    [Fact]
    public void the_file_has_the_three_services()
    {
        _compose.ServiceNames.ShouldBe(["core", "postgres", "sandbox"], ignoreOrder: true);
    }

    [Fact]
    public void the_sandbox_is_on_exactly_the_sandbox_network()
    {
        _compose.Networks("sandbox").ShouldBe(["sandbox"]);
    }

    [Fact]
    public void postgres_is_on_exactly_the_db_network()
    {
        _compose.Networks("postgres").ShouldBe(["db"]);
    }

    [Fact]
    public void the_sandbox_and_postgres_share_no_network()
    {
        _compose.Networks("sandbox").Intersect(_compose.Networks("postgres")).ShouldBeEmpty();
    }

    [Fact]
    public void the_sandbox_asks_for_nothing_that_widens_it()
    {
        var sandbox = _compose.Service("sandbox");
        Widening.Where(key => sandbox.Children.ContainsKey(key)).ShouldBeEmpty();
    }

    [Fact]
    public void the_sandbox_gets_no_database_settings()
    {
        var sandbox = _compose.Service("sandbox");
        sandbox.Children.ContainsKey("env_file").ShouldBeFalse();
        var offending = _compose.Environment("sandbox")
            .Where(e => DatabaseWords.Any(w =>
                e.Key.Contains(w, StringComparison.OrdinalIgnoreCase) || e.Value.Contains(w, StringComparison.OrdinalIgnoreCase)))
            .Select(e => e.Key);
        offending.ShouldBeEmpty();
    }

    [Fact]
    public void the_sandbox_mounts_only_the_podman_socket()
    {
        var mounts = _compose.Mounts("sandbox");
        mounts.Count.ShouldBe(1);
        mounts[0].Target.ShouldBe("/run/podman/podman.sock");
        mounts[0].Source.ShouldNotBeOneOf("core-data", "pg-data");
        mounts[0].Source.ShouldContain("MESHSTEAD_PODMAN_SOCK");
    }

    [Fact]
    public void nothing_mounts_the_docker_socket()
    {
        var offending = _compose.ServiceNames
            .SelectMany(s => _compose.Mounts(s).Select(m => (Service: s, m.Source)))
            .Where(m => m.Source.Contains("docker.sock", StringComparison.OrdinalIgnoreCase))
            .Select(m => m.Service);
        offending.ShouldBeEmpty();
    }

    [Fact]
    public void the_core_does_not_get_the_podman_socket()
    {
        var offending = _compose.Mounts("core")
            .Where(m => (m.Source + " " + m.Target).Contains("podman", StringComparison.OrdinalIgnoreCase)
                || m.Source.Contains("MESHSTEAD_PODMAN_SOCK", StringComparison.Ordinal));
        offending.ShouldBeEmpty();
    }

    [Fact]
    public void the_sandbox_publishes_no_port()
    {
        var sandbox = _compose.Service("sandbox");
        sandbox.Children.ContainsKey("ports").ShouldBeFalse();
        sandbox.Children.ContainsKey("expose").ShouldBeFalse();
    }

    [Fact]
    public void the_sandbox_does_not_run_as_root()
    {
        var user = _compose.Scalar("sandbox", "user");
        user.ShouldNotBeNull("the sandbox must set user: the host user that owns the Podman socket");
        ComposeFile.IsRoot(user).ShouldBeFalse($"user '{user}' is root or defaults to root");
    }

    [Fact]
    public void the_internal_networks_are_internal()
    {
        foreach (var network in new[] { "db", "sandbox" })
        {
            _compose.NetworkIsInternal(network).ShouldBeTrue($"network {network} must be internal: true");
            _compose.ServiceNames
                .Where(s => _compose.Networks(s).Contains(network) && _compose.Service(s).Children.ContainsKey("network_mode"))
                .ShouldBeEmpty();
        }
    }

    // --- the helper itself ---------------------------------------------------------------------------------------

    [Fact]
    public void the_helper_reads_a_missing_networks_key_as_default()
    {
        var compose = ComposeFile.Parse("""
            services:
              bare:
                image: x
              listed:
                image: x
                networks: [a, b]
              mapped:
                image: x
                networks:
                  a:
                  b:
                    aliases: [c]
            """);
        compose.Networks("bare").ShouldBe(["default"]);
        compose.Networks("listed").ShouldBe(["a", "b"]);
        compose.Networks("mapped").ShouldBe(["a", "b"]);
    }

    [Fact]
    public void the_helper_reads_both_forms_of_environment()
    {
        var compose = ComposeFile.Parse("""
            services:
              mapped:
                image: x
                environment:
                  A: "1"
                  B:
              listed:
                image: x
                environment:
                  - A=1
                  - B
            """);
        var expected = new Dictionary<string, string> { ["A"] = "1", ["B"] = "" };
        compose.Environment("mapped").ShouldBe(expected);
        compose.Environment("listed").ShouldBe(expected);
    }

    [Fact]
    public void the_helper_reads_both_forms_of_volumes()
    {
        var compose = ComposeFile.Parse("""
            services:
              s:
                image: x
                volumes:
                  - ${SOCK:?set SOCK}:/run/x.sock:ro
                  - data:/data
                  - type: bind
                    source: /var/run/docker.sock
                    target: /var/run/docker.sock
            """);
        compose.Mounts("s").ShouldBe([
            new ComposeFile.Mount("${SOCK:?set SOCK}", "/run/x.sock"),
            new ComposeFile.Mount("data", "/data"),
            new ComposeFile.Mount("/var/run/docker.sock", "/var/run/docker.sock"),
        ]);
    }

    [Theory]
    [InlineData("0", true)]
    [InlineData("root", true)]
    [InlineData("0:0", true)]
    [InlineData("root:1002", true)]
    [InlineData("${UID:-0}:${GID:-0}", true)]
    [InlineData("${UID-root}", true)]
    [InlineData("${UID:?set UID}:${GID:?set GID}", false)]
    [InlineData("1002:1002", false)]
    public void the_helper_knows_root(string user, bool root)
    {
        ComposeFile.IsRoot(user).ShouldBe(root);
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Meshstead.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Meshstead.slnx not found above " + AppContext.BaseDirectory);
    }
}

/// <summary>A Compose file as written, read the way Compose reads it where these tests need it.</summary>
internal sealed partial class ComposeFile
{
    public sealed record Mount(string Source, string Target);

    private readonly YamlMappingNode _root;

    private ComposeFile(YamlMappingNode root) => _root = root;

    public static ComposeFile Load(string path) => Parse(File.ReadAllText(path));

    public static ComposeFile Parse(string yaml)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        stream.Documents.Count.ShouldBe(1);
        return new ComposeFile((YamlMappingNode)stream.Documents[0].RootNode);
    }

    private YamlMappingNode Services => (YamlMappingNode)_root.Children["services"];

    public IReadOnlyList<string> ServiceNames => Services.Children.Keys.Select(Text).ToList();

    public YamlMappingNode Service(string name)
    {
        Services.Children.TryGetValue(name, out var node).ShouldBeTrue($"no service '{name}'");
        return (YamlMappingNode)node!;
    }

    public string? Scalar(string service, string key) =>
        Service(service).Children.TryGetValue(key, out var node) ? Text(node) : null;

    /// <summary>A service's networks: a list or a map of them; no <c>networks:</c> key is <c>[default]</c>, as in Compose.</summary>
    public IReadOnlyList<string> Networks(string service) =>
        Service(service).Children.TryGetValue("networks", out var node)
            ? node switch
            {
                YamlSequenceNode list => list.Children.Select(Text).ToList(),
                YamlMappingNode map => map.Children.Keys.Select(Text).ToList(),
                _ => throw new InvalidOperationException($"{service}.networks is neither a list nor a map"),
            }
            : ["default"];

    /// <summary>A service's environment, from its map form (<c>K: v</c>) or its list form (<c>- K=v</c>); no value is "".</summary>
    public IReadOnlyDictionary<string, string> Environment(string service)
    {
        if (!Service(service).Children.TryGetValue("environment", out var node)) return new Dictionary<string, string>();
        return node switch
        {
            YamlMappingNode map => map.Children.ToDictionary(e => Text(e.Key), e => Text(e.Value)),
            YamlSequenceNode list => list.Children.Select(Text)
                .Select(e => e.Split('=', 2))
                .ToDictionary(p => p[0], p => p.Length > 1 ? p[1] : ""),
            _ => throw new InvalidOperationException($"{service}.environment is neither a list nor a map"),
        };
    }

    /// <summary>A service's volumes: short form <c>source:target[:mode]</c> (colons inside <c>${…}</c> are not separators) or long form.</summary>
    public IReadOnlyList<Mount> Mounts(string service)
    {
        if (!Service(service).Children.TryGetValue("volumes", out var node)) return [];
        return ((YamlSequenceNode)node).Children.Select(v => v switch
        {
            YamlMappingNode map => new Mount(
                map.Children.TryGetValue("source", out var s) ? Text(s) : "",
                map.Children.TryGetValue("target", out var t) ? Text(t) : ""),
            _ => ShortMount(Text(v)),
        }).ToList();
    }

    public bool NetworkIsInternal(string network) =>
        _root.Children.TryGetValue("networks", out var networks)
        && ((YamlMappingNode)networks).Children.TryGetValue(network, out var node)
        && node is YamlMappingNode map
        && map.Children.TryGetValue("internal", out var flag)
        && Text(flag) == "true";

    /// <summary>
    /// The user part of <c>user[:group]</c> is <c>0</c> or <c>root</c>, or an interpolation that falls back to one of them.
    /// A required variable (<c>${X:?…}</c>) has no fallback: Compose refuses to run without it.
    /// </summary>
    public static bool IsRoot(string user)
    {
        var name = SplitOutsideBraces(user)[0];
        if (name is "0" or "root") return true;
        var fallback = Fallback().Match(name);
        return fallback.Success && fallback.Groups[1].Value is "0" or "root";
    }

    private static Mount ShortMount(string spec)
    {
        var parts = SplitOutsideBraces(spec);
        return parts.Count == 1 ? new Mount("", parts[0]) : new Mount(parts[0], parts[1]);
    }

    private static List<string> SplitOutsideBraces(string text)
    {
        var parts = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '{') depth++;
            else if (text[i] == '}') depth--;
            else if (text[i] == ':' && depth == 0)
            {
                parts.Add(text[start..i]);
                start = i + 1;
            }
        }
        parts.Add(text[start..]);
        return parts;
    }

    private static string Text(YamlNode node) => node is YamlScalarNode scalar ? scalar.Value ?? "" : node.ToString();

    [GeneratedRegex(@"^\$\{\w+:?-([^}]*)\}$")]
    private static partial Regex Fallback();
}
