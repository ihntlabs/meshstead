using System.Text.Json;

namespace Meshstead.TestSupport;

/// <summary>
/// What NuGet restored for a project under <c>src/</c>: every library in its <c>obj/project.assets.json</c> (its <c>libraries</c> and
/// every target's entries), so a package that arrives through another package counts too, not only the project's own
/// <c>PackageReference</c> items. Ids compare ignoring case, as NuGet's do. The test project that calls this must reference the
/// project, directly or through another, so that building the tests restores it first: a missing file fails, and so does a file that
/// was written for another project file (the assets file names the project it was restored for).
/// </summary>
internal static class RestoredPackages
{
    /// <summary>The library names (the id before the <c>/</c>) restored for <c>src/&lt;project&gt;/&lt;project&gt;.csproj</c>.</summary>
    public static IReadOnlySet<string> Of(string project)
    {
        var folder = Path.Combine(RepoRoot(), "src", project);
        var assets = Path.Combine(folder, "obj", "project.assets.json");
        File.Exists(assets).ShouldBeTrue($"{assets} must exist: build a test project that references {project} first");
        using var doc = JsonDocument.Parse(File.ReadAllText(assets));
        var root = doc.RootElement;
        Path.GetFullPath(root.GetProperty("project").GetProperty("restore").GetProperty("projectPath").GetString()!)
            .ShouldBe(Path.GetFullPath(Path.Combine(folder, project + ".csproj")), $"{assets} was restored for another project file");

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var library in root.GetProperty("libraries").EnumerateObject())
            names.Add(library.Name.Split('/')[0]);
        foreach (var target in root.GetProperty("targets").EnumerateObject())
            foreach (var library in target.Value.EnumerateObject())
                names.Add(library.Name.Split('/')[0]);
        return names;
    }

    /// <summary>The container engine's client packages (<c>Docker.DotNet</c>, <c>Docker.DotNet.Enhanced</c> and their parts) among them.</summary>
    public static string[] Engine(IReadOnlySet<string> restored) =>
        [.. restored.Where(n => n.StartsWith("Docker.DotNet", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.OrdinalIgnoreCase)];

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Meshstead.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Meshstead.slnx not found above " + AppContext.BaseDirectory);
    }
}
