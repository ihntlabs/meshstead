using Meshstead.Artifacts;
using Meshstead.Rooms;
using Meshstead.Skills;
using Meshstead.Tools;

namespace Meshstead.Web.Tests.Architecture;

/// <summary>
/// "Only X may read document Y", checked over the compiled assemblies. A read the source merely
/// mentions in a comment or splits across lines is neither missed nor invented; a real call is found
/// by its resolved generic argument (see <see cref="GenericInstantiationTests"/>).
/// </summary>
public class ReadPathTests
{
    /// <summary>
    /// Each document type, the one type allowed to read it, and which store calls count as a read.
    /// To guard another document, add a row.
    /// </summary>
    private static readonly ReadRule[] Rules =
    [
        // Message history, turn steps and summaries: a summary is a record built for one audience, so only the
        // reader may choose which one a turn uses. Load by id is fine; a query is not.
        new(typeof(MessageRecord), typeof(MartenConversationReader), StoreReads.Queries,
            "Message history, turn steps and summaries are read only through MartenConversationReader, which applies VisibilityPolicy. Load by id is fine; a query is not."),
        new(typeof(TurnStepRecord), typeof(MartenConversationReader), StoreReads.Queries,
            "Message history, turn steps and summaries are read only through MartenConversationReader, which applies VisibilityPolicy. Load by id is fine; a query is not."),
        new(typeof(ThreadSummaryRecord), typeof(MartenConversationReader), StoreReads.Queries,
            "A summary is a record built for one audience: only MartenConversationReader may choose which one a turn uses."),
        new(typeof(SharedList), typeof(ListStore), StoreReads.AnyRead,
            "Lists are read only through ListStore, which applies VisibilityPolicy for the whole audience."),
        new(typeof(Artifact), typeof(ArtifactStore), StoreReads.AnyRead,
            "Artifacts are read only through ArtifactStore, which applies VisibilityPolicy for the whole audience."),
        new(typeof(ChatArtifact), typeof(ChatArtifactStore), StoreReads.AnyRead,
            "A file shared into a chat is read only through ChatArtifactStore, which applies VisibilityPolicy for the viewer and checks the thread."),
        new(typeof(WorkspaceTaint), typeof(Workspaces), StoreReads.AnyRead,
            "A workspace's taint is read only through Workspaces, which every sandbox tool goes through."),
        new(typeof(WorkspaceCheckpoint), typeof(CheckpointStore), StoreReads.AnyRead,
            "Checkpoint records are read only through CheckpointStore, which decides who may see, undo and redo them."),
        new(typeof(Skill), typeof(SkillStore), StoreReads.AnyRead,
            "Skills are read only through SkillStore, which applies SkillReach."),
        new(typeof(SkillVersion), typeof(SkillStore), StoreReads.AnyRead,
            "Skills are read only through SkillStore, which applies SkillReach."),
    ];

    public static TheoryData<string> RuleNames() => new(Rules.Select(r => r.Name));

    [Theory]
    [MemberData(nameof(RuleNames))]
    public void a_document_is_read_only_by_its_reader(string document)
    {
        var rule = Rules.Single(r => r.Name == document);

        // The rule must see the reader's own reads, or the check below passes by matching nothing.
        rule.ReadsByReader().ShouldNotBeEmpty(
            $"{rule.AllowedReader.Name} no longer reads {rule.Document.Name} in a way this rule recognises ({string.Join("/", rule.Methods)}); the rule would pass vacuously");

        rule.Violations().ShouldBeEmpty(
            $"{rule.Why} Only {rule.AllowedReader.Name} may {string.Join("/", rule.Methods)} {rule.Document.Name}; these also do:\n");
    }

    [Fact]
    public void the_message_reader_queries_all_three_of_its_documents()
    {
        // The old guard pinned exactly this set; with one rule per document, it is the three rules' vacuity checks together.
        var queried = Rules.Where(r => r.AllowedReader == typeof(MartenConversationReader)).Select(r => r.Document.Name).Order(StringComparer.Ordinal);
        queried.ShouldBe(["MessageRecord", "ThreadSummaryRecord", "TurnStepRecord"]);
    }

    [Fact]
    public void every_ruled_reader_and_document_is_in_the_loaded_architecture()
    {
        foreach (var rule in Rules)
        {
            ArchitectureModel.Find(rule.Document);
            ArchitectureModel.Find(rule.AllowedReader);
        }
    }

    [Fact]
    public void every_store_read_names_a_concrete_document_type()
    {
        // A generic helper that queries <T> hides which document it reads from every rule above.
        var reads = StoreReads.In(ArchitectureModel.Source.Types, StoreReads.AnyRead).ToList();
        reads.ShouldNotBeEmpty("no store reads found at all; the rules would pass vacuously");
        reads.Where(r => r.IsUnresolved).Select(r => r.ToString()).Order(StringComparer.Ordinal).ToList()
            .ShouldBeEmpty("These reads take a generic type argument, so the read-path rules cannot tell which document they read:\n");
    }
}
