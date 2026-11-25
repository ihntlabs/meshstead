using System.Text.RegularExpressions;
using ArchUnitNET.Domain;
using ArchUnitNET.Domain.Dependencies;
using Meshstead.Connections;
using Meshstead.Plugins;
using Meshstead.Plugins.GitHub;
using Meshstead.Plugins.HomeAssistant;
using Meshstead.Tools;
using Meshstead.Web.Tests.Connections;

namespace Meshstead.Web.Tests.Architecture;

/// <summary>
/// The plugin seam (HA-first plan, Task T3; the GitHub Git provider, credential-brokered Git Task 1): a plugin references only
/// <c>Meshstead.Abstractions</c>, only the composition root references a plugin, the core never names one, a plugin makes no HTTP client
/// and opens no socket of its own (it is given the core's client, which signs and guards), and what a plugin brings is registered by
/// <see cref="ToolsServices.AddMeshsteadPlugin"/>, which stops the host for a kind that is not one of the two shapes.
/// </summary>
[Collection("meshstead")]
public partial class PluginBoundaryTests(MeshsteadFixture f)
{
    private const string Plugin = "Meshstead.Plugins.HomeAssistant";
    private const string GitHubPlugin = "Meshstead.Plugins.GitHub";

    // The one line of the core that names each plugin: where the host is composed.
    private const string CompositionLine = "builder.Services.AddMeshsteadPlugin(new Meshstead.Plugins.HomeAssistant.HomeAssistantPlugin());";
    private const string GitHubCompositionLine = "builder.Services.AddMeshsteadPlugin(new Meshstead.Plugins.GitHub.GitHubPlugin());";

    // The plan's pattern, in any case; and, case-sensitive, the plugin's type prefix (HaApi, HaStates) and its tool prefix (ha_get_state),
    // since the plan's pattern alone cannot see a type named HaStates.
    [GeneratedRegex(@"(?i:home.?assistant|\bhass(io)?\b)|\bHa[A-Z]|\bha_[a-z]")]
    private static partial Regex NamesHomeAssistant();

    [GeneratedRegex(@"(?i:github)")]
    private static partial Regex NamesGitHub();

    [Fact]
    public void the_home_assistant_plugin_references_only_abstractions()
    {
        // Given the plugin as it is compiled, and as its project file declares it
        var references = typeof(HomeAssistantPlugin).Assembly.GetReferencedAssemblies().Select(a => a.Name!).ToList();
        var csproj = File.ReadAllText(Path.Combine(RepoRoot(), "src", Plugin, Plugin + ".csproj"));

        // Then it uses Meshstead.Abstractions (the control: the list is the real one), and otherwise only the runtime's own assemblies
        references.ShouldContain("Meshstead.Abstractions");
        references.Where(n => n is not ("Meshstead.Abstractions" or "System" or "netstandard" or "mscorlib") && !n.StartsWith("System.", StringComparison.Ordinal))
            .ShouldBeEmpty();
        // And it can bring in nothing else: no package, no framework, no assembly by path
        foreach (var item in new[] { "PackageReference", "FrameworkReference", "<Reference " })
            csproj.ShouldNotContain(item, Case.Insensitive);
    }

    [Fact]
    public void only_the_composition_root_references_the_plugin()
    {
        // Given every project under src/ but the plugin's own
        var referencing = Directory.EnumerateFiles(Path.Combine(RepoRoot(), "src"), "*.csproj", SearchOption.AllDirectories)
            .Where(p => Path.GetFileNameWithoutExtension(p) != Plugin)
            .Where(p => File.ReadAllText(p).Contains(Plugin, StringComparison.OrdinalIgnoreCase))
            .Select(Path.GetFileNameWithoutExtension)
            .ToList();

        // Then exactly one references the plugin, the web host that composes the core (the control: the rule finds it)
        referencing.ShouldBe(["Meshstead.Web"]);
    }

    [Fact]
    public void the_github_plugin_references_only_abstractions()
    {
        // Given the plugin as it is compiled, and as its project file declares it
        var references = typeof(GitHubPlugin).Assembly.GetReferencedAssemblies().Select(a => a.Name!).ToList();
        var csproj = File.ReadAllText(Path.Combine(RepoRoot(), "src", GitHubPlugin, GitHubPlugin + ".csproj"));

        // Then it uses Meshstead.Abstractions (the control: the list is the real one), and otherwise only the runtime's own assemblies
        references.ShouldContain("Meshstead.Abstractions");
        references.Where(n => n is not ("Meshstead.Abstractions" or "System" or "netstandard" or "mscorlib") && !n.StartsWith("System.", StringComparison.Ordinal))
            .ShouldBeEmpty();
        // And it can bring in nothing else: no package, no framework, no assembly by path
        foreach (var item in new[] { "PackageReference", "FrameworkReference", "<Reference " })
            csproj.ShouldNotContain(item, Case.Insensitive);
    }

    [Fact]
    public void only_the_composition_root_references_the_github_plugin()
    {
        // Given every project under src/ but the plugin's own
        var referencing = Directory.EnumerateFiles(Path.Combine(RepoRoot(), "src"), "*.csproj", SearchOption.AllDirectories)
            .Where(p => Path.GetFileNameWithoutExtension(p) != GitHubPlugin)
            .Where(p => File.ReadAllText(p).Contains(GitHubPlugin, StringComparison.OrdinalIgnoreCase))
            .Select(Path.GetFileNameWithoutExtension)
            .ToList();

        // Then exactly one references the plugin, the web host that composes the core (the control: the rule finds it)
        referencing.ShouldBe(["Meshstead.Web"]);
    }

    [Fact]
    public void nothing_in_the_core_sets_up_github()
    {
        // Given every source file under src/, and the lines of each that name GitHub
        var root = RepoRoot();
        var pluginFolder = Path.Combine(root, "src", GitHubPlugin) + Path.DirectorySeparatorChar;
        var naming = SourceFiles(root)
            .Select(file => (File: file, Lines: File.ReadAllLines(file).Where(l => NamesGitHub().IsMatch(l)).Select(l => l.Trim()).ToList()))
            .Where(x => x.Lines.Count > 0)
            .ToList();

        // Then the plugin's own files name it (the control: the pattern finds what it looks for)
        naming.Where(x => x.File.StartsWith(pluginFolder, StringComparison.Ordinal)).ShouldNotBeEmpty();
        // And outside the plugin, but for the platform prompt's one sentence about gh, which is GitHub's own command (owner, 2026-11-24),
        // only the lines that named GitHub before this plugin existed - the secret-key shape that
        // recognizes a GitHub PAT, and a source attribution - plus the one in Program.cs that adds the plugin
        naming.Where(x => !x.File.StartsWith(pluginFolder, StringComparison.Ordinal))
            .Where(x => Path.GetFileName(x.File) != "PlatformPrompt.cs")
            .Select(x => $"{Path.GetRelativePath(root, x.File)}: {string.Join(" | ", x.Lines)}")
            .Order(StringComparer.Ordinal)
            .ShouldBe(
            [
                Path.Combine("src", "Meshstead.Sandbox.Containers", "SeccompProfile.cs") + ": /// Derived from containers/container-libs (https://github.com/containers/container-libs), Apache-2.0: the license text",
                Path.Combine("src", "Meshstead.Tools", "BuiltIn", "KeyShapes.cs") + ": | github_pat_[A-Za-z0-9_]{22,} | + \"|(?<v>github_pat_[A-Za-z0-9_]{22,})\" | /// or a bare token there (<c>https://\u2026@github.com</c>).",
                $"{Path.Combine("src", "Meshstead.Web", "Program.cs")}: {GitHubCompositionLine}",
            ]);
    }

    [Fact]
    public void nothing_in_the_core_names_home_assistant()
    {
        // Given every source file under src/, and the lines of each that name Home Assistant
        var root = RepoRoot();
        var pluginFolder = Path.Combine(root, "src", Plugin) + Path.DirectorySeparatorChar;
        var naming = SourceFiles(root)
            .Select(file => (File: file, Lines: File.ReadAllLines(file).Where(l => NamesHomeAssistant().IsMatch(l)).Select(l => l.Trim()).ToList()))
            .Where(x => x.Lines.Count > 0)
            .ToList();

        // Then the plugin's own files name it (the control: the pattern finds what it looks for)
        naming.Where(x => x.File.StartsWith(pluginFolder, StringComparison.Ordinal)).ShouldNotBeEmpty();
        // And outside the plugin exactly one line names it: the one in Program.cs that adds the plugin
        naming.Where(x => !x.File.StartsWith(pluginFolder, StringComparison.Ordinal))
            .Select(x => $"{Path.GetRelativePath(root, x.File)}: {string.Join(" | ", x.Lines)}")
            .ShouldBe([$"{Path.Combine("src", "Meshstead.Web", "Program.cs")}: {CompositionLine}"]);
    }

    [Theory]
    // Each plugin; a type of its own that calls the client it is given (the control that the rule sees real calls); and the type that
    // call lands on - HttpClient's SendAsync is declared on its base HttpMessageInvoker, so the target is named per plugin.
    [InlineData(Plugin, typeof(HaApi), "System.Net.Http.HttpClient")]
    [InlineData(GitHubPlugin, typeof(GitHubKind), "System.Net.Http.HttpMessageInvoker")]
    public void a_plugin_makes_no_http_client_of_its_own(string plugin, Type control, string called)
    {
        // Given every call the plugin's types make, and every type they depend on in any way
        var types = ArchitectureModel.TypesIn(plugin).ToList();
        var calls = types
            .SelectMany(t => t.Members.SelectMany(m => m.Dependencies.OfType<MethodCallDependency>().Select(c => (Caller: t, Call: c))))
            .ToList();
        var dependencies = types
            .SelectMany(t => t.Dependencies.Concat(t.Members.SelectMany(m => m.Dependencies)).Select(d => (Caller: t, Target: d.Target)))
            .ToList();
        string[] makers = ["System.Net.Http.HttpClient", "System.Net.Http.HttpClientHandler", "System.Net.Http.SocketsHttpHandler", "System.Net.Http.HttpMessageInvoker"];
        string[] networks = ["System.Net.Sockets.", "System.Net.WebSockets.", "System.Net.Quic."];

        // Then it uses the client it is given (the control: the rule sees the kind's calls on it)
        calls.ShouldContain(x => x.Caller.FullName.StartsWith(control.FullName!, StringComparison.Ordinal)
            && x.Call.Target.FullName == called);
        // And it never constructs a client or a handler
        calls.Where(x => x.Call.TargetMember is MethodMember { MethodForm: MethodForm.Constructor } && makers.Contains(x.Call.Target.FullName))
            .Select(x => $"{x.Caller.FullName} makes a {x.Call.Target.Name}")
            .ShouldBeEmpty();
        // And it touches no socket, web socket or QUIC type at all, which would reach the network around the core's client
        dependencies.Where(x => networks.Any(n => x.Target.FullName.StartsWith(n, StringComparison.Ordinal)))
            .Select(x => $"{x.Caller.FullName} uses {x.Target.FullName}")
            .Distinct()
            .ShouldBeEmpty();
    }

    [Fact]
    public void home_assistant_is_registered_as_an_address_kind()
    {
        // Given the host as it is composed
        var kinds = f.Host.Services.GetServices<IConnectionKind>().ToList();

        // Then its Home Assistant kind is the address kind: no catalog hosts, an address field, a bearer token, and the card's copy
        kinds.Select(k => k.Id).Order(StringComparer.Ordinal).ShouldBe(["github", "home_assistant"]);
        var kind = kinds.Single(k => k.Id == "home_assistant").ShouldBeOfType<HomeAssistantKind>();
        kind.DisplayName.ShouldBe("Home Assistant");
        kind.Hosts.ShouldBeEmpty();
        kind.Auth.ShouldBe(ConnectionAuth.Bearer);
        kind.SecretLabel.ShouldBe("Long-lived access token");
        kind.SecretHelp.ShouldBe("In Home Assistant, open your profile (bottom left), choose the Security tab, and under Long-lived access tokens choose Create token. Copy it straight away: Home Assistant shows it once.");
        kind.HelpUrl.ShouldBe("https://www.home-assistant.io/docs/authentication/");
        kind.AddressLabel.ShouldBe("Address");
        kind.AddressHelp.ShouldBe("The address you open Home Assistant at, such as http://192.168.1.20:8123. Use its IP address: names ending in .local may not work here.");
    }

    [Fact]
    public void github_is_registered_as_a_git_catalog_kind()
    {
        // Given the host as it is composed
        var kinds = f.Host.Services.GetServices<IConnectionKind>().ToList();

        // Then its GitHub kind is the Git catalog kind: the API and Git hosts, a bearer check, and the Git descriptor the broker reads
        var kind = kinds.Single(k => k.Id == "github").ShouldBeOfType<GitHubKind>();
        kind.DisplayName.ShouldBe("GitHub");
        kind.Hosts.ShouldBe(["api.github.com", "github.com", "uploads.github.com"]);
        kind.AddressLabel.ShouldBeNull();
        kind.AddressHelp.ShouldBeNull();
        kind.Auth.ShouldBe(ConnectionAuth.Bearer);
        kind.SecretLabel.ShouldBe("Personal access token");
        kind.GitHost.ShouldBe("github.com");
        kind.HttpsRemotePrefix.ShouldBe("https://github.com/");
        kind.GitAuthentication.ShouldBe(GitConnectionAuth.BasicAccountPassword);
    }

    [Theory]
    // The control: a kind that asks for an address and a catalog kind, from one plugin, are both registered.
    [InlineData("an address kind and a catalog kind", "")]
    [InlineData("a kind with catalog hosts and an address field", nameof(TestBothKind))]
    [InlineData("a kind with neither catalog hosts nor an address field", nameof(TestNeitherKind))]
    [InlineData("a second plugin's kind that takes a registered kind's id", nameof(TestAddressKind) + "," + nameof(TestAddressKindTwin))]
    public void a_kind_that_is_not_one_shape_or_whose_id_is_taken_stops_startup(string situation, string named)
    {
        // Given the plugins of the situation
        IMeshsteadPlugin[] plugins = situation switch
        {
            "an address kind and a catalog kind" => [new TestPlugin(typeof(TestAddressKind), typeof(TestCatalogKind))],
            "a kind with catalog hosts and an address field" => [new TestPlugin(typeof(TestBothKind))],
            "a kind with neither catalog hosts nor an address field" => [new TestPlugin(typeof(TestNeitherKind))],
            "a second plugin's kind that takes a registered kind's id" => [new TestPlugin(typeof(TestAddressKind)), new TestPlugin(typeof(TestAddressKindTwin))],
            _ => throw new ArgumentOutOfRangeException(nameof(situation)),
        };
        var services = new ServiceCollection();

        // When the host is composed with them
        var composing = () => { foreach (var plugin in plugins) services.AddMeshsteadPlugin(plugin); };

        // Then a kind of the wrong shape, or a taken id, stops it, naming the types; the control registers both kinds
        if (named.Length == 0)
        {
            composing();
            using var provider = services.BuildServiceProvider();
            provider.GetServices<IConnectionKind>().Select(k => k.Id).Order(StringComparer.Ordinal).ShouldBe(["test_address", "test_catalog"]);
            return;
        }
        var stop = Should.Throw<InvalidOperationException>(composing);
        foreach (var type in named.Split(','))
            stop.Message.ShouldContain($"{typeof(TestAddressKind).Namespace}.{type}");
    }

    private sealed class TestPlugin(params Type[] kinds) : IMeshsteadPlugin
    {
        public string Id => "test";
        public IReadOnlyList<Type> Tools => [];
        public IReadOnlyList<Type> ConnectionKinds => kinds;
    }

    private static IEnumerable<string> SourceFiles(string root) =>
        Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"));

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Meshstead.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Meshstead.slnx not found above " + AppContext.BaseDirectory);
    }
}
