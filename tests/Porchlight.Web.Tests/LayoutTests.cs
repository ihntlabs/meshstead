using System.Text.RegularExpressions;

namespace Porchlight.Web.Tests;

public partial class LayoutTests
{
    // Matches the attribute wherever it sits in a list, e.g. [Authorize, WolverineGet(...)].
    [GeneratedRegex(@"\bWolverine(Get|Post|Put|Delete|Patch)\(")]
    private static partial Regex HttpAttribute();

    // A query over message records, typed or raw, with or without a namespace qualifier.
    [GeneratedRegex(@"\bQuery(Async)?\s*<\s*(global::)?([\w]+\.)*MessageRecord\s*>")]
    private static partial Regex MessageRecordQuery();

    private const string ReaderFile = "src/Porchlight.Core/Rooms/MartenConversationReader.cs";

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

    [Fact]
    public void single_read_path_for_message_records()
    {
        var root = RepoRoot();
        File.Exists(Path.Combine(root, ReaderFile)).ShouldBeTrue($"{ReaderFile} moved; update this guard");
        // The pattern must recognise the one legitimate query, or the guard below passes vacuously.
        MessageRecordQuery().IsMatch(File.ReadAllText(Path.Combine(root, ReaderFile))).ShouldBeTrue("the pattern no longer matches the reader's own query");
        var offenders = SourceFiles(root)
            .Select(f => Path.GetRelativePath(root, f).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(f => f != ReaderFile && MessageRecordQuery().IsMatch(File.ReadAllText(Path.Combine(root, f))))
            .Order(StringComparer.Ordinal)
            .ToList();

        offenders.ShouldBeEmpty("Message history is read only through MartenConversationReader, which applies VisibilityPolicy. "
            + "Load by id is fine; a query is not. These files query MessageRecord:\n" + string.Join("\n", offenders));
    }

    private static IEnumerable<string> SourceFiles(string root) =>
        Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"));

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Porchlight.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Porchlight.slnx not found above " + AppContext.BaseDirectory);
    }
}
