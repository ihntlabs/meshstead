using System.Xml.Linq;

namespace Meshstead.Web.Tests.Architecture;

/// <summary>
/// Structural boundary guards for <c>Meshstead.NodeProtocol</c> and <c>Meshstead.Node</c>:
/// <list type="bullet">
/// <item><c>Meshstead.NodeProtocol</c> has zero project and zero package references and is AOT-compatible;</item>
/// <item><c>Meshstead.Node</c> references ONLY <c>Meshstead.NodeProtocol</c>, zero NuGet packages, and builds NativeAOT for RID publishes;</item>
/// <item><c>Meshstead.Tools</c> and <c>Meshstead.Agent</c> never reference <c>Meshstead.Web</c> or <c>Meshstead.Node</c>;</item>
/// <item><c>deploy/Dockerfile</c> copies <c>Meshstead.NodeProtocol</c> and never <c>Meshstead.Node</c>.</item>
/// </list>
/// </summary>
public sealed class NodeLayoutTests
{
    [Fact]
    public void node_protocol_has_zero_references_and_is_aot_compatible()
    {
        var csproj = LoadProject("Meshstead.NodeProtocol");
        var (projects, packages) = Closure("Meshstead.NodeProtocol");
        projects.ShouldBeEmpty();
        packages.ShouldBeEmpty();
        csproj.Descendants("IsAotCompatible").Select(e => e.Value).ShouldContain("true");
    }

    [Fact]
    public void node_cli_references_only_node_protocol_and_zero_packages()
    {
        var csproj = LoadProject("Meshstead.Node");
        var (projects, packages) = Closure("Meshstead.Node");
        projects.ShouldBe(["Meshstead.NodeProtocol"]);
        packages.ShouldBeEmpty();
        csproj.Descendants("OutputType").Select(e => e.Value).ShouldContain("Exe");
        csproj.Descendants("PublishAot").ShouldNotBeEmpty();
    }

    [Fact]
    public void core_tools_and_agent_never_reference_node_cli()
    {
        foreach (var project in new[] { "Meshstead.Abstractions", "Meshstead.Core", "Meshstead.Tools", "Meshstead.Agent", "Meshstead.Web" })
        {
            var (projects, _) = Closure(project);
            projects.ShouldNotContain("Meshstead.Node", $"{project} must never reference the standalone CLI executable Meshstead.Node");
        }
    }

    [Fact]
    public void dockerfile_copies_node_protocol_and_never_node_cli()
    {
        var dockerfile = File.ReadAllText(Path.Combine(RepoRoot(), "deploy", "Dockerfile"));
        dockerfile.ShouldContain("src/Meshstead.NodeProtocol/");
        dockerfile.ShouldNotContain("src/Meshstead.Node/");
    }

    private static XDocument LoadProject(string project) =>
        XDocument.Load(Path.Combine(RepoRoot(), "src", project, project + ".csproj"));

    private static (List<string> Projects, List<string> Packages) Closure(string project)
    {
        var src = Path.Combine(RepoRoot(), "src");
        var seen = new SortedSet<string>(StringComparer.Ordinal);
        var packages = new SortedSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>([Path.Combine(src, project, project + ".csproj")]);
        while (queue.Count > 0)
        {
            var file = queue.Dequeue();
            File.Exists(file).ShouldBeTrue($"{file} is referenced but missing");
            var doc = XDocument.Load(file);
            foreach (var package in doc.Descendants("PackageReference").Select(e => (string?)e.Attribute("Include")).OfType<string>())
                packages.Add(package);
            foreach (var reference in doc.Descendants("ProjectReference").Select(e => (string?)e.Attribute("Include")).OfType<string>())
            {
                var path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, reference.Replace('\\', '/')));
                if (seen.Add(Path.GetFileNameWithoutExtension(path))) queue.Enqueue(path);
            }
        }
        return ([.. seen], [.. packages]);
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Meshstead.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Meshstead.slnx not found above " + AppContext.BaseDirectory);
    }
}
