using Meshstead.Artifacts;
using Meshstead.Connections;
using Meshstead.Rooms;
using Meshstead.Jobs;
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
        new(typeof(Job), typeof(JobStore), StoreReads.AnyRead,
            "Jobs are read only through JobStore, which applies the owner and the org (and the org's switch, for what is due)."),
        new(typeof(NetworkUse), typeof(NetworkUseStore), StoreReads.AnyRead,
            "Network use is read only through NetworkUseStore, which reads a person's own workspaces and the rooms they are in, and applies VisibilityPolicy to each row's label."),
        new(typeof(InternalDestination), typeof(InternalDestinations), StoreReads.AnyRead,
            "Internal destinations are read only through InternalDestinations, which matches exactly one org, host and port: the private-address refusal is lifted for what it finds. (The admin's remove also has Wolverine load one by id, to delete it: the next test pins that as the only such load.)"),
        new(typeof(Connection), typeof(ConnectionStore), StoreReads.AnyRead,
            "Connections are read only through ConnectionStore, which finds one by org, owner and kind, and opens its secret only for the record it was sealed for."),
        new(typeof(SecretBlob), typeof(ConnectionStore), StoreReads.AnyRead,
            "A connection's sealed secret is read only through ConnectionStore, which opens it only for the connection it was sealed for."),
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

    public static TheoryData<string> DeclarativelyGuarded() =>
        new(typeof(Skill).Name, typeof(SkillVersion).Name, typeof(Job).Name, typeof(Connection).Name, typeof(SecretBlob).Name, typeof(NetworkUse).Name);

    [Theory]
    [MemberData(nameof(DeclarativelyGuarded))]
    public void a_guarded_document_is_never_loaded_by_a_wolverine_attribute(string document)
    {
        // [Entity], [Aggregate], [ReadAggregate] and their kin load in Wolverine's generated code, which no scan of the compiled
        // assemblies sees (the generated handlers are built at run time). So the declaration is what is checked: no parameter of
        // a document that is read only through its store carries a Wolverine persistence attribute.
        var type = Rules.Single(r => r.Name == document).Document;
        WolverineLoadedParameters(type).ShouldBeEmpty(
            $"{type.Name} is read only through its store; never ask Wolverine to load it for a parameter ([Entity], [Aggregate], ...):\n");
    }

    [Fact]
    public void an_internal_destination_is_loaded_by_a_wolverine_attribute_only_by_the_admins_remove()
    {
        // The scan of IL cannot see a declarative load, so the declaration is what is checked, as above. Unlike a skill or a job, an entry has
        // one such load on purpose: the admin's remove loads the entry by the route's id to delete it, and checks its org before it does
        // (RemoveNetworkDestinationEndpoint.Validate). Any other parameter that has Wolverine load an entry skips InternalDestinations.
        WolverineLoadedParameters(typeof(InternalDestination)).ShouldBe(["Meshstead.Web.Admin.RemoveNetworkDestinationEndpoint.Delete(destination)"]);
    }

    [Fact]
    public void the_wolverine_attribute_scan_sees_a_declarative_load()
    {
        // The control for the check above: a document that IS loaded this way (DeleteProviderEndpoint's [Entity]) is found,
        // so an empty answer for the skills means something.
        WolverineLoadedParameters(typeof(Meshstead.Providers.StoredProvider)).ShouldNotBeEmpty();
    }

    // The two scans above pass when they find nothing, so each is shown a violation it must report: JobReadViolation, a type of
    // this assembly (which the product architecture does not load) that reads a Job and has Wolverine load one.
    private static readonly Lazy<ArchUnitNET.Domain.Architecture> FixtureModel = new(() =>
        new ArchUnitNET.Loader.ArchLoader().LoadAssemblies(typeof(Job).Assembly, typeof(JobReadViolation).Assembly).Build());

    [Fact]
    public void the_job_rule_reports_a_read_of_a_job_from_outside_its_reader()
    {
        var fixtures = FixtureModel.Value.Types.Where(t => t.FullName.StartsWith(typeof(JobReadViolation).FullName!, StringComparison.Ordinal));

        Rules.Single(r => r.Name == nameof(Job)).Violations(fixtures).ShouldBe(
        [
            "Meshstead.Web.Tests.Architecture.JobReadViolation.LoadsById calls LoadAsync<Job>",
            "Meshstead.Web.Tests.Architecture.JobReadViolation.Queries calls Query<Job>",
        ]);
    }

    [Fact]
    public void the_wolverine_scan_reports_an_entity_load_of_a_job_and_nothing_else()
    {
        var found = WolverineLoadedParameters(typeof(Job), [typeof(JobReadViolation).Assembly])
            .Where(p => p.StartsWith(typeof(JobReadViolation).FullName!, StringComparison.Ordinal));

        found.ShouldBe(["Meshstead.Web.Tests.Architecture.JobReadViolation.LoadedByEntity(job)"]);
    }

    [Fact]
    public void the_scan_flags_the_persistence_attributes_and_not_not_body()
    {
        // [NotBody] marks a parameter a Load supplies (one that called the store), which is the house template, not a load: the
        // scan must not flag it. Every attribute that makes Wolverine load a document must be flagged.
        Type[] loads =
        [
            typeof(Wolverine.Persistence.EntityAttribute), typeof(Wolverine.Persistence.AllAttribute),
            typeof(Wolverine.Persistence.FirstOrDefaultAttribute), typeof(Wolverine.Persistence.QueryableAttribute),
            typeof(Wolverine.Marten.ReadAggregateAttribute), typeof(Wolverine.Marten.WriteAggregateAttribute),
            typeof(Wolverine.Http.Marten.AggregateAttribute), typeof(Wolverine.Http.Marten.DocumentAttribute),
        ];
        loads.Where(t => !LoadsADocument(t)).ShouldBeEmpty();
        LoadsADocument(typeof(Wolverine.Http.NotBodyAttribute)).ShouldBeFalse();
    }

    // Wolverine's persistence attributes: those that load a document for a parameter (Entity, All, FirstOrDefault, Queryable, the
    // aggregate and document ones). Not Wolverine.Http's [NotBody] and the like, which load nothing.
    private static readonly string[] PersistenceNamespaces = ["Wolverine.Persistence", "Wolverine.Marten", "Wolverine.Http.Marten"];

    private static bool LoadsADocument(Type attribute) =>
        attribute.Namespace is { } ns && PersistenceNamespaces.Any(p => ns == p || ns.StartsWith(p + ".", StringComparison.Ordinal));

    // The parameters in the product assemblies whose type is, or holds, the document and that carry a Wolverine persistence attribute.
    private static List<string> WolverineLoadedParameters(Type document, IEnumerable<System.Reflection.Assembly>? assemblies = null) =>
        (assemblies ?? ArchitectureModel.Assemblies)
            .SelectMany(a => a.GetTypes())
            .SelectMany(t => t.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
                | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly))
            .SelectMany(m => m.GetParameters().Select(p => (Method: m, Parameter: p)))
            .Where(x => Mentions(x.Parameter.ParameterType, document)
                && x.Parameter.GetCustomAttributes(inherit: false).Any(a => LoadsADocument(a.GetType())))
            .Select(x => $"{x.Method.DeclaringType?.FullName}.{x.Method.Name}({x.Parameter.Name})")
            .Order(StringComparer.Ordinal)
            .ToList();

    private static bool Mentions(Type type, Type document) =>
        type == document || (type.IsGenericType && type.GetGenericArguments().Any(a => Mentions(a, document))) || (type.HasElementType && Mentions(type.GetElementType()!, document));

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
