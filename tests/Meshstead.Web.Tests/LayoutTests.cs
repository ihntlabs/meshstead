namespace Meshstead.Web.Tests;

/// <summary>What the sandbox projects may not reference.</summary>
public class LayoutTests
{
    [Theory]
    [InlineData("Meshstead.Sandbox")]
    [InlineData("Meshstead.Sandbox.Abstractions")]
    [InlineData("Meshstead.Sandbox.MicroVm")]
    [InlineData("Meshstead.GuestProtocol")]
    [InlineData("Meshstead.SandboxProtocol")]
    [InlineData("Meshstead.NodeProtocol")]
    [InlineData("Meshstead.Node")]
    public void the_sandbox_has_no_way_to_the_database(string project)
    {
        var csproj = File.ReadAllText(Path.Combine(RepoRoot(), "src", project, project + ".csproj"));
        foreach (var forbidden in new[] { "Marten", "Npgsql", "Wolverine", "EntityFrameworkCore" })
            csproj.ShouldNotContain(forbidden, Case.Insensitive);
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Meshstead.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Meshstead.slnx not found above " + AppContext.BaseDirectory);
    }
}
