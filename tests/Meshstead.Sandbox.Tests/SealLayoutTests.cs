using System.Text.Json;

namespace Meshstead.Sandbox.Tests;

public class SealLayoutTests
{
    private static readonly string[] Forbidden =
        ["Npgsql", "Marten", "WolverineFx", "Microsoft.EntityFrameworkCore"];

    [Fact]
    public void the_sandbox_pulls_in_no_database_package()
    {
        var assets = Path.Combine(RepoRoot(), "src", "Meshstead.Sandbox", "obj", "project.assets.json");
        File.Exists(assets).ShouldBeTrue($"{assets} must exist after restore");
        using var doc = JsonDocument.Parse(File.ReadAllText(assets));
        var root = doc.RootElement;

        var offenders = new List<string>();
        foreach (var lib in root.GetProperty("libraries").EnumerateObject())
            if (IsForbiddenPackage(lib.Name))
                offenders.Add(lib.Name);

        foreach (var target in root.GetProperty("targets").EnumerateObject())
            foreach (var lib in target.Value.EnumerateObject())
                if (IsForbiddenPackage(lib.Name))
                    offenders.Add(lib.Name);

        // The central package version catalog in the assets file lists every centrally managed
        // version and is not a dependency; the "libraries" and "targets" entries are the real ones.
        offenders.Distinct().OrderBy(x => x, StringComparer.Ordinal)
            .ShouldBeEmpty("the sandbox must pull in no database package; found: " + string.Join(", ", offenders));
    }

    // A "Name/Version" library id: the name is everything before the first '/'.
    private static bool IsForbiddenPackage(string libraryId)
    {
        var name = libraryId.Split('/')[0];
        return Forbidden.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase));
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Meshstead.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Meshstead.slnx not found above " + AppContext.BaseDirectory);
    }
}
