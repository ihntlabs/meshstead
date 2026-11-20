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
    /// text scan of <c>src/</c> finds exactly its definition and its engine call, and the two callers. What it covers:
    /// <list type="bullet">
    /// <item>Every call, <c>CreateContainerAsync</c> followed by <c>(</c>, on any receiver (an alias of the engine's
    /// <c>Containers</c> included) and split over lines or not, adds a match. Where the call has the shape <c>(first, second</c>,
    /// the match also takes the head of the second argument, so the seal's create must build <c>seal.For(...)</c> inside the call:
    /// parameters hoisted into a local (and changed there), wrapped, or built by hand change the match, and fail. The helper's
    /// create passes the local it builds with <c>helper.For</c> two lines up (it reads the name from it), and is pinned as that.</item>
    /// <item>Every other mention of the name, not followed by <c>(</c>: a method group (<c>Func&lt;...&gt; f = x.CreateContainerAsync</c>),
    /// a <c>nameof</c>, a reflection string. Only the two crefs that name it today are allowed.</item>
    /// <item>A raw HTTP create: the literal <c>containers/create</c> (the Docker and libpod paths), in any case, appears nowhere.</item>
    /// </list>
    /// It cannot see a change inside <c>seal.For(...)</c>'s arguments, a chained call on its result, the helper's local between
    /// the two lines, a path built from pieces, or a create run as a process; the client-call goldens record every create's
    /// flags and a hash of its parameters. Files are keyed by name alone, so a call moved to a same-named file elsewhere in
    /// <c>src/</c> is not seen as a move.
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

        // The optional group keeps every call the bare "CreateContainerAsync(" found (a first argument that is not one word, such as
        // a hand-built "new CreateContainerParameters { ... }", still matches up to its "("), and adds the second argument's head.
        Matches(@"[\w.]*CreateContainerAsync\s*\((?:\s*\w+\s*,\s*[\w.]*)?").ShouldBe([
            "HelperContainers.cs: helper.Profile.CreateContainerAsync(docker, parameters",
            "PodmanBackend.cs: seal.Profile.CreateContainerAsync(docker, seal.For",
            "ProfileFile.cs: CreateContainerAsync(",
            "ProfileFile.cs: docker.Containers.CreateContainerAsync(parameters, ct",
        ]);
        Matches(@"Containers\s*\.\s*CreateContainerAsync").ShouldBe(["ProfileFile.cs: Containers.CreateContainerAsync"]);
        // Every mention that is not a call: a method group, a nameof or a string would add a row here.
        Matches(@"[\w.""]*CreateContainerAsync\b(?!\s*\()").ShouldBe([
            "HelperContainers.cs: \"ProfileFile.CreateContainerAsync",
            "ProfileFile.cs: \"CreateContainerAsync",
        ]);
        // A create sent as raw HTTP to the engine's socket (the engine-info probe already speaks raw HTTP for libpod's info).
        Matches(@"(?i)containers/create").ShouldBeEmpty();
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
