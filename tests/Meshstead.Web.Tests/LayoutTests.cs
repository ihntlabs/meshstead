using System.Text.RegularExpressions;

namespace Meshstead.Web.Tests;

// File and project layout only. Rules about which type may read or use which other type are
// ArchUnitNET rules over the compiled assemblies, in the Architecture folder.
public partial class LayoutTests
{
    // Matches the attribute wherever it sits in a list, e.g. [Authorize, WolverineGet(...)].
    [GeneratedRegex(@"\bWolverine(Get|Post|Put|Delete|Patch)\(")]
    private static partial Regex HttpAttribute();

    [Fact]
    public void each_http_endpoint_lives_in_its_own_file()
    {
        var root = RepoRoot();
        var counts = SourceFiles(root)
            .Select(f => (File: Path.GetRelativePath(root, f), Count: HttpAttribute().Count(File.ReadAllText(f))))
            .ToList();
        // A pattern that matches nothing passes vacuously; the app has well over 20 endpoints.
        counts.Sum(x => x.Count).ShouldBeGreaterThanOrEqualTo(20, "the endpoint pattern no longer finds the app's endpoints");

        var crowded = counts
            .Where(x => x.Count > 1)
            .Select(x => $"{x.File} ({x.Count} endpoints)")
            .Order(StringComparer.Ordinal)
            .ToList();

        crowded.ShouldBeEmpty("Each HTTP endpoint belongs in its own file; these hold several:\n" + string.Join("\n", crowded));
    }

    // A project's name may have several dotted parts (Meshstead.Plugins.HomeAssistant).
    [GeneratedRegex(@"<ProjectReference Include=""[^""]*[\\/](Meshstead(?:\.\w+)+)\.csproj""")]
    private static partial Regex ProjectReference();

    [Theory]
    [InlineData("Meshstead.Abstractions", "")]
    [InlineData("Meshstead.Core", "Meshstead.Abstractions")]
    [InlineData("Meshstead.Messages", "Meshstead.Abstractions")]
    [InlineData("Meshstead.Agent", "Meshstead.Core,Meshstead.Messages")]
    [InlineData("Meshstead.Tools", "Meshstead.Core,Meshstead.Messages,Meshstead.SandboxProtocol")]
    [InlineData("Meshstead.Identity", "")]
    [InlineData("Meshstead.Web", "Meshstead.Agent,Meshstead.Identity,Meshstead.Plugins.GitHub,Meshstead.Plugins.HomeAssistant,Meshstead.Tools")]
    [InlineData("Meshstead.Plugins.HomeAssistant", "Meshstead.Abstractions")]
    [InlineData("Meshstead.Plugins.GitHub", "Meshstead.Abstractions")]
    [InlineData("Meshstead.SandboxProtocol", "")]
    [InlineData("Meshstead.Sandbox", "Meshstead.Sandbox.Abstractions,Meshstead.Sandbox.Containers,Meshstead.Sandbox.MicroVm,Meshstead.SandboxProtocol")]
    public void modules_reference_only_what_they_may(string project, string allowed)
    {
        var csproj = File.ReadAllText(Path.Combine(RepoRoot(), "src", project, project + ".csproj"));
        var actual = ProjectReference().Matches(csproj).Select(m => m.Groups[1].Value).Order(StringComparer.Ordinal).ToList();
        var expected = allowed.Split(',', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal).ToList();
        actual.ShouldBe(expected);
    }

    [Theory]
    [InlineData("Meshstead.Sandbox")]
    [InlineData("Meshstead.Sandbox.Abstractions")]
    [InlineData("Meshstead.Sandbox.Containers")]
    [InlineData("Meshstead.Sandbox.MicroVm")]
    [InlineData("Meshstead.GuestProtocol")]
    [InlineData("Meshstead.SandboxProtocol")]
    public void the_sandbox_has_no_way_to_the_database(string project)
    {
        var csproj = File.ReadAllText(Path.Combine(RepoRoot(), "src", project, project + ".csproj"));
        foreach (var forbidden in new[] { "Marten", "Npgsql", "Wolverine", "EntityFrameworkCore" })
            csproj.ShouldNotContain(forbidden, Case.Insensitive);
    }

    [Fact]
    public void web_reaches_entity_framework_only_through_the_identity_project()
    {
        var csproj = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Meshstead.Web", "Meshstead.Web.csproj"));
        csproj.ShouldNotContain("EntityFrameworkCore", Case.Insensitive, "Meshstead.Identity owns the EF packages; Web registers Identity through its extension methods");
    }

    [Fact]
    public void abstractions_stays_framework_free()
    {
        var csproj = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Meshstead.Abstractions", "Meshstead.Abstractions.csproj"));
        csproj.ShouldNotContain("PackageReference", Case.Insensitive, "plugins reference only Meshstead.Abstractions; it must pull in no framework");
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
