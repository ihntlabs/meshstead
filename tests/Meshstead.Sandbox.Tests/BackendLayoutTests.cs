using System.Xml.Linq;

namespace Meshstead.Sandbox.Tests;

/// <summary>
/// The sandbox's projects keep their backends apart (the microVM plan, §2), read from the project files themselves (every
/// ProjectReference followed, every PackageReference collected), so no build of a project outside this test's graph is needed:
/// <list type="bullet">
/// <item>Abstractions (the seam) references only the protocol project, and no container engine package;</item>
/// <item>the microVM backend reaches only Abstractions and the protocol projects: no container engine package, not the host,
/// not the container backend;</item>
/// <item>no backend references the host;</item>
/// <item>the guest agent, which runs inside every microVM, references only the guest protocol, and the protocol nothing.</item>
/// </list>
/// (The host's own types are held to the seam by a later row, once the container code has moved behind it.)
/// </summary>
public sealed class BackendLayoutTests
{
    private const string Abstractions = "Meshstead.Sandbox.Abstractions";
    private const string MicroVm = "Meshstead.Sandbox.MicroVm";
    private const string Host = "Meshstead.Sandbox";
    private const string Containers = "Meshstead.Sandbox.Containers";
    private static readonly string[] ProtocolProjects = ["Meshstead.SandboxProtocol", "Meshstead.GuestProtocol"];

    [Fact]
    public void the_seam_references_only_the_protocol()
    {
        var (projects, packages) = Closure(Abstractions);
        projects.ShouldBe(["Meshstead.SandboxProtocol"]);
        packages.ShouldNotContain(p => p.StartsWith("Docker.DotNet", StringComparison.Ordinal));
    }

    [Fact]
    public void the_microvm_backend_reaches_no_container_engine_and_not_the_host()
    {
        var (projects, packages) = Closure(MicroVm);
        projects.ShouldContain(Abstractions);
        projects.ShouldAllBe(p => p == Abstractions || ProtocolProjects.Contains(p));
        projects.ShouldNotContain(Host);
        projects.ShouldNotContain(Containers);
        packages.ShouldNotContain(p => p.StartsWith("Docker.DotNet", StringComparison.Ordinal), "the microVM backend must not use a container engine");
    }

    [Fact]
    public void the_guest_agent_references_only_the_guest_protocol()
    {
        var (projects, packages) = Closure("Meshstead.GuestAgent");
        projects.ShouldBe(["Meshstead.GuestProtocol"]);
        packages.ShouldBeEmpty();
        Closure("Meshstead.GuestProtocol").Projects.ShouldBeEmpty();
        Closure("Meshstead.GuestProtocol").Packages.ShouldBeEmpty();
    }

    [Fact]
    public void no_backend_references_the_host()
    {
        foreach (var backend in new[] { Abstractions, MicroVm })
            Closure(backend).Projects.ShouldNotContain(Host, backend);
    }

    /// <summary>Every project <paramref name="project"/> reaches by ProjectReference, and every package any of them references directly.</summary>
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
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "Meshstead.slnx"))) dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("Meshstead.slnx not found above " + AppContext.BaseDirectory);
    }
}
