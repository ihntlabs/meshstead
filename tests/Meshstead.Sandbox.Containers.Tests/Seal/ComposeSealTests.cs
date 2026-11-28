using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace Meshstead.Sandbox.Tests.Seal;

/// <summary>
/// What <c>deploy/compose.yaml</c> lets the sandbox service reach. It holds only a rootless Podman socket and the egress folder (and
/// reads the host's time zone file), sits on an
/// internal network with the core alone, and gets nothing of the database's. These read the file as written (before
/// Compose interpolates it), so they need no Docker.
/// </summary>
public sealed class ComposeSealTests
{
    private static readonly string[] Widening =
    [
        "network_mode", "privileged", "cap_add", "pid", "ipc", "extra_hosts", "devices", "ports", "userns_mode",
        "volumes_from", "secrets", "configs",
    ];

    private static readonly string[] DatabaseWords = ["ConnectionStrings", "POSTGRES", "Password"];

    private const string PodmanDirVariable = "MESHSTEAD_PODMAN_DIR";
    private const string PodmanDirSource = "${MESHSTEAD_PODMAN_DIR:?set MESHSTEAD_PODMAN_DIR in .env}";
    private const string PodmanDirTarget = "/run/podman";

    // The egress folder (README, "The sandbox"): made by the sandbox user, mounted into the sandbox alone as a folder.
    private const string EgressDirSource = "${MESHSTEAD_EGRESS_DIR:?set MESHSTEAD_EGRESS_DIR in .env}";
    private const string EgressDirTarget = "/run/meshstead-egress";
    private const string EgressToken = "${MESHSTEAD_EGRESS_TOKEN:?set MESHSTEAD_EGRESS_TOKEN in .env}";

    // The secrets key's folder (deploy/keys.sh, README "Connections and the secrets key"): the one other host path given by
    // a variable, mounted into the core alone, read-only, at this target and nowhere else.
    private const string KeyDirSource = "${MESHSTEAD_KEY_DIR:-/etc/meshstead/keys}";
    private const string KeyDirTarget = "/run/meshstead-keys";

    private readonly ComposeFile _compose = ComposeFile.Load(Path.Combine(RepoRoot(), "deploy", "compose.yaml"));

    [Fact]
    public void the_file_has_the_three_services()
    {
        _compose.ServiceNames.ShouldBe(["core", "postgres", "sandbox"], ignoreOrder: true);
    }

    [Fact]
    public void the_file_uses_no_merge_keys_anchors_or_aliases()
    {
        // The reader does not resolve `<<: *x`, so a merged env_file or volume would get past every other test.
        _compose.MergesAnchorsAndAliases().ShouldBeEmpty();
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
    public void the_sandbox_mounts_only_the_podman_folder_the_egress_folder_and_the_time_zone()
    {
        // The two folders writable (the service writes its seccomp profile into one and binds the workspaces' sockets in the other); the
        // host's time zone read-only, for the nightly backups' hour. All long form: a missing source must fail the start, not become a
        // root-owned folder on the host.
        _compose.Mounts("sandbox").ShouldBe([
            new ComposeFile.Mount(PodmanDirSource, PodmanDirTarget, CreatesHostPath: false, ReadOnly: false),
            new ComposeFile.Mount(EgressDirSource, EgressDirTarget, CreatesHostPath: false, ReadOnly: false),
            new ComposeFile.Mount("/etc/localtime", "/etc/localtime", CreatesHostPath: false, ReadOnly: true),
        ]);
    }

    /// <summary>
    /// The base image's <c>/etc/localtime</c> is a symlink naming UTC: the bind would land on the file it points to, and .NET, which takes
    /// the zone from the symlink's name, would go on answering UTC. The runtime stage removes it, as root, so the bind lands in its place.
    /// </summary>
    [Fact]
    public void the_sandbox_image_leaves_etc_localtime_to_the_bind()
    {
        var lines = File.ReadAllLines(Path.Combine(RepoRoot(), "deploy", "sandbox.Dockerfile"));
        var runtime = Array.FindLastIndex(lines, l => l.StartsWith("FROM ", StringComparison.Ordinal));
        var user = Array.FindIndex(lines, runtime, l => l.StartsWith("USER ", StringComparison.Ordinal));
        runtime.ShouldBeGreaterThan(0);
        user.ShouldBeGreaterThan(runtime, "the runtime stage drops root");
        lines[runtime..user].ShouldContain(l => l.StartsWith("RUN ", StringComparison.Ordinal) && l.Contains("rm -f /etc/localtime", StringComparison.Ordinal),
            "the runtime stage removes the image's /etc/localtime before USER");
    }

    [Fact]
    public void the_sandbox_is_told_its_podman_folder_on_the_host()
    {
        // The seccomp profile is written into the mounted folder and passed to Podman by its host path: the same text as
        // the mount's source, so under Compose the two cannot disagree.
        _compose.Mounts("sandbox").ShouldContain(m => m.Source == PodmanDirSource && m.Target == PodmanDirTarget);
        _compose.Environment("sandbox").ShouldContainKeyAndValue("Sandbox__SharedDirectoryOnHost", PodmanDirSource);
    }

    /// <summary>
    /// The egress folder is mounted as a folder, never as a socket file (a file bind pins one inode, and the service makes a folder per
    /// workspace in it), into the sandbox alone, at the path the service is told, with the mount's own source as its host path, so the folder
    /// Podman later mounts into a workspace is the one the service made its socket in.
    /// </summary>
    [Fact]
    public void the_egress_folder_is_mounted_as_a_folder_not_a_socket()
    {
        var sandbox = _compose.Environment("sandbox");
        _compose.Mounts("sandbox").ShouldContain(m => m.Source == EgressDirSource && m.Target == EgressDirTarget);
        sandbox.ShouldContainKeyAndValue("Sandbox__EgressDirectory", EgressDirTarget);
        sandbox.ShouldContainKeyAndValue("Sandbox__EgressDirectoryOnHost", EgressDirSource);
        _compose.ServiceNames.Where(s => s != "sandbox")
            .SelectMany(s => _compose.Mounts(s))
            .Where(m => m.Source.Contains("MESHSTEAD_EGRESS_DIR", StringComparison.Ordinal) || m.Target == EgressDirTarget)
            .ShouldBeEmpty();
    }

    /// <summary>
    /// The egress token is the core's and the sandbox's, from one variable compose refuses to start without, and no other service's; the
    /// sandbox frames its connections for the core's listener on the sandbox network.
    /// </summary>
    [Fact]
    public void the_core_and_the_sandbox_share_the_egress_token_and_nothing_else_gets_it()
    {
        _compose.Environment("core").ShouldContainKeyAndValue("Meshstead__Egress__Token", EgressToken);
        _compose.Environment("sandbox").ShouldContainKeyAndValue("Sandbox__EgressToken", EgressToken);
        _compose.Environment("sandbox").ShouldContainKeyAndValue("Sandbox__EgressCore", "core:8091");
        _compose.Environment("postgres").Values.ShouldNotContain(v => v.Contains("MESHSTEAD_EGRESS", StringComparison.Ordinal));
    }

    /// <summary>
    /// Only the core publishes a port, and only 8080 (as 8780 on the machine): its egress listener (8091) and the sandbox's API are reached
    /// over the internal networks only, so nothing outside the machine reaches either.
    /// </summary>
    [Fact]
    public void the_core_publishes_8080_only()
    {
        _compose.Sequence("core", "ports").ShouldBe(["8780:8080"]);
        _compose.ServiceNames.Where(s => s != "core" && _compose.Service(s).Children.ContainsKey("ports")).ShouldBeEmpty();
        _compose.ServiceNames.Where(s => _compose.Service(s).Children.ContainsKey("expose")).ShouldBeEmpty();
    }

    [Fact]
    public void every_service_rotates_its_logs()
    {
        // So no service's log can fill the root filesystem that Postgres's data shares.
        foreach (var service in _compose.ServiceNames)
        {
            _compose.Service(service).Children.TryGetValue("logging", out var node).ShouldBeTrue($"{service} sets no logging");
            var logging = (YamlMappingNode)node!;
            ((YamlScalarNode)logging.Children["driver"]).Value.ShouldBe("json-file", service);
            var options = (YamlMappingNode)logging.Children["options"];
            ((YamlScalarNode)options.Children["max-size"]).Value.ShouldBe("10m", service);
            ((YamlScalarNode)options.Children["max-file"]).Value.ShouldBe("5", service);
        }
    }

    [Fact]
    public void the_sandbox_reaches_podman_through_that_mount()
    {
        _compose.Environment("sandbox").ShouldContainKeyAndValue("Sandbox__Endpoint", $"unix://{PodmanDirTarget}/podman.sock");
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
    public void nothing_mounts_the_host_root_or_its_runtime_directories()
    {
        // A host path given by a variable can't be checked here, so the only ones allowed are the sandbox's Podman directory and
        // egress folder, and the core's read-only secrets key folder.
        var offending = _compose.ServiceNames
            .SelectMany(s => _compose.Mounts(s).Select(m => (Service: s, m.Source, m.Target, m.ReadOnly)))
            .Where(m => IsHostRuntimePath(m.Source)
                || (m.Source.Contains("${", StringComparison.Ordinal)
                    && !(m.Service == "sandbox" && m.Source.StartsWith("${" + PodmanDirVariable + ":?", StringComparison.Ordinal))
                    && !(m.Service == "sandbox" && m.Source == EgressDirSource && m.Target == EgressDirTarget)
                    && !(m.Service == "core" && m.Source == KeyDirSource && m.Target == KeyDirTarget && m.ReadOnly)))
            .Select(m => $"{m.Service}: {m.Source}");
        offending.ShouldBeEmpty();
    }

    [Fact]
    public void only_the_core_gets_the_secrets_key_and_only_to_read()
    {
        var keyMounts = _compose.ServiceNames
            .SelectMany(s => _compose.Mounts(s).Select(m => (Service: s, Mount: m)))
            .Where(m => m.Mount.Source.Contains("MESHSTEAD_KEY_DIR", StringComparison.Ordinal)
                || m.Mount.Source.Contains("meshstead/keys", StringComparison.Ordinal)
                || m.Mount.Target == KeyDirTarget)
            .ToList();
        var key = keyMounts.ShouldHaveSingleItem();
        key.Service.ShouldBe("core");
        key.Mount.Source.ShouldBe(KeyDirSource);
        key.Mount.Target.ShouldBe(KeyDirTarget);
        key.Mount.ReadOnly.ShouldBeTrue();
    }

    [Fact]
    public void the_core_does_not_get_the_podman_socket()
    {
        var offending = _compose.Mounts("core")
            .Where(m => (m.Source + " " + m.Target).Contains("podman", StringComparison.OrdinalIgnoreCase)
                || m.Source.Contains(PodmanDirVariable, StringComparison.Ordinal));
        offending.ShouldBeEmpty();
    }

    [Fact]
    public void the_core_runs_with_the_connector_floor_settings()
    {
        // The core's web_fetch floor knows the compose bridges and the host's own addresses only through these two. The
        // empty default ("${X:-}") keeps a missing key from stopping the stack; the other services have no connector.
        string[] keys = ["Meshstead__Egress__FloorFromInterfaces", "Meshstead__Egress__HostAddresses"];
        var core = _compose.Environment("core");
        core.ShouldContainKeyAndValue(keys[0], "true");
        core.ShouldContainKeyAndValue(keys[1], "${MESHSTEAD_HOST_ADDRESSES:-}");
        _compose.ServiceNames.Where(s => s != "core")
            .Where(s => keys.Any(k => _compose.Environment(s).ContainsKey(k)))
            .ShouldBeEmpty();
    }

    [Fact]
    public void the_sandbox_does_not_run_as_root()
    {
        var user = _compose.Scalar("sandbox", "user");
        user.ShouldNotBeNull("the sandbox must set user: the host user that owns the Podman socket");
        ComposeFile.IsRoot(user).ShouldBeFalse($"user '{user}' is root, in the root group, or defaults to one of them");
    }

    [Fact]
    public void the_sandbox_has_a_read_only_root()
    {
        _compose.Scalar("sandbox", "read_only").ShouldBe("true");
    }

    [Fact]
    public void the_sandbox_drops_every_capability()
    {
        _compose.Sequence("sandbox", "cap_drop").ShouldContain("ALL");
    }

    [Fact]
    public void the_sandbox_cannot_gain_privileges()
    {
        var options = _compose.Sequence("sandbox", "security_opt");
        options.ShouldContain("no-new-privileges:true");
        options.Where(o => o.Contains("unconfined", StringComparison.OrdinalIgnoreCase)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("core")]
    [InlineData("sandbox")]
    public void the_dotnet_services_run_under_an_init(string service)
    {
        // dotnet as PID 1 ignores its own abort: a failed start spins instead of exiting, so the restart policy never acts.
        _compose.Scalar(service, "init").ShouldBe("true");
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

    private static bool IsHostRuntimePath(string source)
    {
        if (!source.StartsWith('/')) return false;
        var path = source.TrimEnd('/'); // "/" becomes ""
        return path is "" or "/run" or "/var/run"
            || path.StartsWith("/run/", StringComparison.Ordinal)
            || path.StartsWith("/var/run/", StringComparison.Ordinal);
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
                  - type: bind
                    source: /srv
                    target: /srv
                    bind:
                      create_host_path: false
            """);
        compose.Mounts("s").ShouldBe([
            new ComposeFile.Mount("${SOCK:?set SOCK}", "/run/x.sock", CreatesHostPath: true, ReadOnly: true),
            new ComposeFile.Mount("data", "/data", CreatesHostPath: true, ReadOnly: false),
            new ComposeFile.Mount("/var/run/docker.sock", "/var/run/docker.sock", CreatesHostPath: true, ReadOnly: false),
            new ComposeFile.Mount("/srv", "/srv", CreatesHostPath: false, ReadOnly: false),
        ]);
    }

    [Fact]
    public void the_helper_reads_both_forms_of_read_only()
    {
        var compose = ComposeFile.Parse("""
            services:
              s:
                image: x
                volumes:
                  - /a:/a:ro
                  - /b:/b:ro,z
                  - type: bind
                    source: /c
                    target: /c
                    read_only: true
                  - /d:/d
                  - /e:/e:rw
                  - type: bind
                    source: /f
                    target: /f
                    read_only: false
                  - type: bind
                    source: /g
                    target: /g
                  - type: bind
                    source: /h
                    target: /h
                    read_only: True
                  - type: bind
                    source: /i
                    target: /i
                    read_only: yes
                  - /j:/j:z,ro
            """);
        compose.Mounts("s").Select(m => (m.Target, m.ReadOnly)).ShouldBe([
            ("/a", true), ("/b", true), ("/c", true), ("/d", false), ("/e", false), ("/f", false), ("/g", false),
            ("/h", true), ("/i", true), ("/j", true),
        ]);
    }

    [Fact]
    public void the_helper_finds_merge_keys_anchors_and_aliases()
    {
        var compose = ComposeFile.Parse("""
            x-common: &common
              env_file: .env
            services:
              merged:
                <<: *common
                image: x
              aliased:
                image: x
                environment: *common
              anchored:
                image: &img x
              plain:
                image: x
                environment:
                  A: "1"
            networks:
              n: &net
                internal: true
            """);
        compose.MergesAnchorsAndAliases().ShouldBe(
            ["services.merged: merge key", "services.merged: anchor or alias", "services.aliased: anchor or alias", "services.anchored: anchor or alias", "networks.n: anchor or alias"],
            ignoreOrder: true);
        ComposeFile.Parse("services:\n  plain:\n    image: x\n").MergesAnchorsAndAliases().ShouldBeEmpty();
    }

    [Theory]
    [InlineData("0", true)]
    [InlineData("root", true)]
    [InlineData("0:0", true)]
    [InlineData("root:1002", true)]
    [InlineData("1002:0", true)]
    [InlineData("1002:root", true)]
    [InlineData("${UID:-0}:${GID:-0}", true)]
    [InlineData("${UID:?set UID}:${GID:-0}", true)]
    [InlineData("${UID-root}", true)]
    [InlineData("${UID:?set UID}:${GID:?set GID}", false)]
    [InlineData("1002:1002", false)]
    [InlineData("1002", false)]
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
    /// <summary>
    /// CreatesHostPath: Compose makes a missing source directory, which the short form always implies. ReadOnly: long form
    /// <c>read_only: true</c>, or short form whose mode holds <c>ro</c>.
    /// </summary>
    public sealed record Mount(string Source, string Target, bool CreatesHostPath, bool ReadOnly);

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

    /// <summary>A list-valued key (<c>cap_drop</c>, <c>security_opt</c>); a missing key is empty.</summary>
    public IReadOnlyList<string> Sequence(string service, string key) =>
        Service(service).Children.TryGetValue(key, out var node)
            ? node is YamlSequenceNode list
                ? list.Children.Select(Text).ToList()
                : throw new InvalidOperationException($"{service}.{key} is not a list")
            : [];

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
                map.Children.TryGetValue("target", out var t) ? Text(t) : "",
                CreatesHostPath: !(map.Children.TryGetValue("bind", out var bind) && bind is YamlMappingNode b
                    && b.Children.TryGetValue("create_host_path", out var create) && Text(create) == "false"),
                // As Compose reads a YAML boolean: any case of true, and the older yes and on.
                ReadOnly: map.Children.TryGetValue("read_only", out var readOnly) && Text(readOnly).ToLowerInvariant() is "true" or "yes" or "on"),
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
    /// Every service and top-level network that holds a <c>&lt;&lt;</c> merge key or an anchored node. An alias is the
    /// anchored node itself once loaded, so finding the anchor finds the alias, wherever the anchor was written.
    /// </summary>
    public IReadOnlyList<string> MergesAnchorsAndAliases()
    {
        var found = new List<string>();
        foreach (var section in new[] { "services", "networks" })
        {
            if (!_root.Children.TryGetValue(section, out var node) || node is not YamlMappingNode entries) continue;
            if (!entries.Anchor.IsEmpty) found.Add($"{section}: anchor or alias");
            foreach (var (key, value) in entries.Children)
            {
                var all = new[] { key }.Concat(value.AllNodes).ToList();
                if (all.OfType<YamlMappingNode>().Any(m => m.Children.Keys.Any(k => Text(k) == "<<")))
                    found.Add($"{section}.{Text(key)}: merge key");
                if (all.Any(n => !n.Anchor.IsEmpty))
                    found.Add($"{section}.{Text(key)}: anchor or alias");
            }
        }
        return found;
    }

    /// <summary>
    /// The user or the group of <c>user[:group]</c> is <c>0</c> or <c>root</c>, or an interpolation that falls back to one
    /// of them. A required variable (<c>${X:?…}</c>) has no fallback: Compose refuses to run without it.
    /// </summary>
    public static bool IsRoot(string user) => SplitOutsideBraces(user).Take(2).Any(IsRootPart);

    private static bool IsRootPart(string part)
    {
        if (part is "0" or "root") return true;
        var fallback = Fallback().Match(part);
        return fallback.Success && fallback.Groups[1].Value is "0" or "root";
    }

    private static Mount ShortMount(string spec)
    {
        var parts = SplitOutsideBraces(spec);
        var readOnly = parts.Count > 2 && parts[2].Split(',').Contains("ro");
        return parts.Count == 1
            ? new Mount("", parts[0], CreatesHostPath: true, ReadOnly: false)
            : new Mount(parts[0], parts[1], CreatesHostPath: true, ReadOnly: readOnly);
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
