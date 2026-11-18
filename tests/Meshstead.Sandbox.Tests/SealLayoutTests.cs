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

    /// <summary>
    /// Every container is created through <c>ProfileFile.CreateContainerAsync</c>, with the seal's or a helper's own flags: a
    /// scan of <c>src/</c> finds exactly its definition and its engine call, and the two callers. A call split over lines or
    /// made through a local variable adds a match, and fails.
    /// </summary>
    [Fact]
    public void only_the_profile_file_creates_containers()
    {
        var sep = Path.DirectorySeparatorChar;
        var sources = Directory.EnumerateFiles(Path.Combine(RepoRoot(), "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{sep}obj{sep}", StringComparison.Ordinal) && !f.Contains($"{sep}bin{sep}", StringComparison.Ordinal))
            .Select(f => (File: Path.GetFileName(f), Text: File.ReadAllText(f))).ToList();
        string[] Matches(string pattern) => sources
            .SelectMany(s => System.Text.RegularExpressions.Regex.Matches(s.Text, pattern).Select(m => $"{s.File}: {m.Value}"))
            .Order(StringComparer.Ordinal).ToArray();

        Matches(@"[\w.]*CreateContainerAsync\s*\(").ShouldBe([
            "Checkpoints.cs: helper.Profile.CreateContainerAsync(",
            "ProfileFile.cs: CreateContainerAsync(",
            "ProfileFile.cs: docker.Containers.CreateContainerAsync(",
            "WorkspaceContainers.cs: seal.Profile.CreateContainerAsync(",
        ]);
        Matches(@"Containers\s*\.\s*CreateContainerAsync").ShouldBe(["ProfileFile.cs: Containers.CreateContainerAsync"]);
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
