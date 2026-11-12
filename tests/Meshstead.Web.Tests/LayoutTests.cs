using System.Text.RegularExpressions;

namespace Meshstead.Web.Tests;

public partial class LayoutTests
{
    // Matches the attribute wherever it sits in a list, e.g. [Authorize, WolverineGet(...)].
    [GeneratedRegex(@"\bWolverine(Get|Post|Put|Delete|Patch)\(")]
    private static partial Regex HttpAttribute();

    // A query over message records, turn steps or thread summaries, typed or raw, with or without a namespace qualifier.
    [GeneratedRegex(@"\bQuery(Async)?\s*<\s*(global::)?([\w]+\.)*(?<type>MessageRecord|TurnStepRecord|ThreadSummaryRecord)\s*>")]
    private static partial Regex MessageRecordQuery();

    private const string ReaderFile = "src/Meshstead.Core/Rooms/MartenConversationReader.cs";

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
        // The pattern must recognise the reader's own queries, or the guard below passes vacuously.
        var readerQueries = MessageRecordQuery().Matches(File.ReadAllText(Path.Combine(root, ReaderFile))).Select(m => m.Groups["type"].Value).Distinct().Order(StringComparer.Ordinal);
        readerQueries.ToList().ShouldBe(["MessageRecord", "ThreadSummaryRecord", "TurnStepRecord"], customMessage: "the pattern no longer matches the reader's own queries");
        var offenders = SourceFiles(root)
            .Select(f => Path.GetRelativePath(root, f).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(f => f != ReaderFile && MessageRecordQuery().IsMatch(File.ReadAllText(Path.Combine(root, f))))
            .Order(StringComparer.Ordinal)
            .ToList();

        offenders.ShouldBeEmpty("Message history, turn steps and summaries are read only through MartenConversationReader, which applies VisibilityPolicy. "
            + "Load by id is fine; a query is not. These files query MessageRecord, TurnStepRecord or ThreadSummaryRecord:\n" + string.Join("\n", offenders));
    }

    [Fact]
    public void single_read_path_covers_summaries()
    {
        // A summary is a record built for one audience: only the reader may choose which one a turn uses.
        MessageRecordQuery().IsMatch("session.Query<ThreadSummaryRecord>()").ShouldBeTrue();
        MessageRecordQuery().IsMatch("q.Query<Meshstead.Rooms.ThreadSummaryRecord>()").ShouldBeTrue();
        var root = RepoRoot();
        var readers = SourceFiles(root)
            .Where(f => MessageRecordQuery().Matches(File.ReadAllText(f)).Any(m => m.Groups["type"].Value == "ThreadSummaryRecord"))
            .Select(f => Path.GetRelativePath(root, f).Replace(Path.DirectorySeparatorChar, '/'))
            .ToList();
        readers.ShouldBe([ReaderFile], "ThreadSummaryRecord is queried only by MartenConversationReader");
    }

    [GeneratedRegex(@"<ProjectReference Include=""[^""]*[\\/](Meshstead\.\w+)\.csproj""")]
    private static partial Regex ProjectReference();

    [Theory]
    [InlineData("Meshstead.Abstractions", "")]
    [InlineData("Meshstead.Core", "Meshstead.Abstractions")]
    [InlineData("Meshstead.Messages", "Meshstead.Abstractions")]
    [InlineData("Meshstead.Agent", "Meshstead.Core,Meshstead.Messages")]
    [InlineData("Meshstead.Tools", "Meshstead.Core,Meshstead.Messages,Meshstead.SandboxProtocol")]
    [InlineData("Meshstead.Web", "Meshstead.Agent,Meshstead.Tools")]
    [InlineData("Meshstead.SandboxProtocol", "")]
    [InlineData("Meshstead.Sandbox", "Meshstead.SandboxProtocol")]
    public void modules_reference_only_what_they_may(string project, string allowed)
    {
        var csproj = File.ReadAllText(Path.Combine(RepoRoot(), "src", project, project + ".csproj"));
        var actual = ProjectReference().Matches(csproj).Select(m => m.Groups[1].Value).Order(StringComparer.Ordinal).ToList();
        var expected = allowed.Split(',', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal).ToList();
        actual.ShouldBe(expected);
    }

    [Theory]
    [InlineData("Meshstead.Sandbox")]
    [InlineData("Meshstead.SandboxProtocol")]
    public void the_sandbox_has_no_way_to_the_database(string project)
    {
        var csproj = File.ReadAllText(Path.Combine(RepoRoot(), "src", project, project + ".csproj"));
        foreach (var forbidden in new[] { "Marten", "Npgsql", "Wolverine", "EntityFrameworkCore" })
            csproj.ShouldNotContain(forbidden, Case.Insensitive);
    }

    [Fact]
    public void tools_module_never_names_another_modules_types()
    {
        var root = RepoRoot();
        var files = Directory.EnumerateFiles(Path.Combine(root, "src", "Meshstead.Tools"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj")).ToList();
        files.ShouldNotBeEmpty("the guard would pass on an empty folder");
        string[] forbidden = ["Meshstead.Rooms", "Meshstead.Agents", "Meshstead.Turns", "Meshstead.Providers", "Meshstead.Addressing"];
        var offenders = files.Where(f => forbidden.Any(File.ReadAllText(f).Contains)).Select(f => Path.GetRelativePath(root, f)).ToList();
        offenders.ShouldBeEmpty();
    }

    [Fact]
    public void abstractions_stays_framework_free()
    {
        var csproj = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Meshstead.Abstractions", "Meshstead.Abstractions.csproj"));
        csproj.ShouldNotContain("PackageReference", Case.Insensitive, "plugins reference only Meshstead.Abstractions; it must pull in no framework");
    }

    // A typed read from the document store: Query<T>, QueryAsync<T>, LoadAsync<T>, LoadManyAsync<T>.
    [GeneratedRegex(@"\b(Query|QueryAsync|LoadAsync|LoadManyAsync)\s*<\s*(global::)?([\w.]+\.)?(\w+)\s*>")]
    private static partial Regex TypedRead();

    [Fact]
    public void tools_module_reads_only_its_own_documents()
    {
        // The pattern must recognise a read of another module's document, or the guard passes vacuously.
        TypedRead().Match("await session.Query<Person>().ToListAsync()").Groups[4].Value.ShouldBe("Person");
        TypedRead().Match("session.LoadAsync<Meshstead.Circles.Circle>(id)").Groups[4].Value.ShouldBe("Circle");

        string[] own = ["Artifact", "SharedList", "ToolRun", "WorkspaceTaint", "WorkspaceCheckpoint"];
        var root = RepoRoot();
        var offenders = Directory.EnumerateFiles(Path.Combine(root, "src", "Meshstead.Tools"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            .SelectMany(f => TypedRead().Matches(File.ReadAllText(f)).Select(m => (File: Path.GetRelativePath(root, f), Type: m.Groups[4].Value)))
            .Where(x => !own.Contains(x.Type))
            .Select(x => $"{x.File} reads {x.Type}")
            .ToList();
        offenders.ShouldBeEmpty("Meshstead.Tools may read only its own documents (Artifact, SharedList, ToolRun, WorkspaceTaint, WorkspaceCheckpoint); people, circles and rooms reach it as a CircleSnapshot.");
    }

    private const string ListStoreFile = "src/Meshstead.Tools/Lists/ListStore.cs";

    [Fact]
    public void shared_lists_are_queried_only_by_the_list_store()
    {
        var root = RepoRoot();
        File.Exists(Path.Combine(root, ListStoreFile)).ShouldBeTrue($"{ListStoreFile} moved; update this guard");
        bool ReadsLists(string text) => TypedRead().Matches(text).Any(m => m.Groups[4].Value == "SharedList");
        // The pattern must recognise the store's own reads, or the guard below passes vacuously.
        ReadsLists(File.ReadAllText(Path.Combine(root, ListStoreFile))).ShouldBeTrue("the pattern no longer matches the list store's own reads");

        var offenders = SourceFiles(root)
            .Select(f => Path.GetRelativePath(root, f).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(f => f != ListStoreFile && ReadsLists(File.ReadAllText(Path.Combine(root, f))))
            .Order(StringComparer.Ordinal)
            .ToList();

        offenders.ShouldBeEmpty("Lists are read only through ListStore, which applies VisibilityPolicy for the whole audience. "
            + "These files read SharedList:\n" + string.Join("\n", offenders));
    }

    private const string ArtifactStoreFile = "src/Meshstead.Tools/Artifacts/ArtifactStore.cs";

    [Fact]
    public void artifacts_are_queried_only_by_the_artifact_store()
    {
        var root = RepoRoot();
        File.Exists(Path.Combine(root, ArtifactStoreFile)).ShouldBeTrue($"{ArtifactStoreFile} moved; update this guard");
        bool ReadsArtifacts(string text) => TypedRead().Matches(text).Any(m => m.Groups[4].Value == "Artifact");
        // The pattern must recognise the store's own reads, or the guard below passes vacuously.
        ReadsArtifacts(File.ReadAllText(Path.Combine(root, ArtifactStoreFile))).ShouldBeTrue("the pattern no longer matches the artifact store's own reads");

        var offenders = SourceFiles(root)
            .Select(f => Path.GetRelativePath(root, f).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(f => f != ArtifactStoreFile && ReadsArtifacts(File.ReadAllText(Path.Combine(root, f))))
            .Order(StringComparer.Ordinal)
            .ToList();

        offenders.ShouldBeEmpty("Artifacts are read only through ArtifactStore, which applies VisibilityPolicy for the whole audience. "
            + "These files read Artifact:\n" + string.Join("\n", offenders));
    }

    private const string CheckpointStoreFile = "src/Meshstead.Tools/Sandbox/CheckpointStore.cs";

    [Fact]
    public void checkpoints_are_queried_only_by_the_checkpoint_store()
    {
        var root = RepoRoot();
        File.Exists(Path.Combine(root, CheckpointStoreFile)).ShouldBeTrue($"{CheckpointStoreFile} moved; update this guard");
        bool ReadsCheckpoints(string text) => TypedRead().Matches(text).Any(m => m.Groups[4].Value == "WorkspaceCheckpoint");
        // The pattern must recognise the store's own reads, or the guard below passes vacuously.
        ReadsCheckpoints(File.ReadAllText(Path.Combine(root, CheckpointStoreFile))).ShouldBeTrue("the pattern no longer matches the checkpoint store's own reads");

        var offenders = SourceFiles(root)
            .Select(f => Path.GetRelativePath(root, f).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(f => f != CheckpointStoreFile && ReadsCheckpoints(File.ReadAllText(Path.Combine(root, f))))
            .Order(StringComparer.Ordinal)
            .ToList();

        offenders.ShouldBeEmpty("Checkpoint records are read only through CheckpointStore, which decides who may see, undo and redo them. "
            + "These files read WorkspaceCheckpoint:\n" + string.Join("\n", offenders));
    }

    private const string WorkspacesFile = "src/Meshstead.Tools/Sandbox/Workspaces.cs";

    [Fact]
    public void workspace_taint_is_queried_only_by_workspaces()
    {
        var root = RepoRoot();
        File.Exists(Path.Combine(root, WorkspacesFile)).ShouldBeTrue($"{WorkspacesFile} moved; update this guard");
        bool ReadsTaint(string text) => TypedRead().Matches(text).Any(m => m.Groups[4].Value == "WorkspaceTaint");
        // The pattern must recognise Workspaces' own reads, or the guard below passes vacuously.
        ReadsTaint(File.ReadAllText(Path.Combine(root, WorkspacesFile))).ShouldBeTrue("the pattern no longer matches Workspaces' own reads");

        var offenders = SourceFiles(root)
            .Select(f => Path.GetRelativePath(root, f).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(f => f != WorkspacesFile && ReadsTaint(File.ReadAllText(Path.Combine(root, f))))
            .Order(StringComparer.Ordinal)
            .ToList();

        offenders.ShouldBeEmpty("A workspace's taint is read only through Workspaces, which every sandbox tool goes through. "
            + "These files read WorkspaceTaint:\n" + string.Join("\n", offenders));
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
