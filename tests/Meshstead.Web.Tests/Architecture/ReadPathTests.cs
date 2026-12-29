using Meshstead.Artifacts;
using Meshstead.Connections;
using Meshstead.Devices;
using Meshstead.MailCalendar;
using Meshstead.Rooms;
using Meshstead.Jobs;
using Meshstead.Skills;
using Meshstead.Subagents;
using Meshstead.Tools;
using Meshstead.Vault;

namespace Meshstead.Web.Tests.Architecture;

/// <summary>
/// "Only X may read document Y", checked over the compiled assemblies. A read the source merely
/// mentions in a comment or splits across lines is neither missed nor invented; a real call is found
/// by its resolved generic argument.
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
        new(typeof(Meshstead.Memories.Memory), typeof(Meshstead.Memories.MemoryStore), StoreReads.AnyRead,
            "Memories are read only through MemoryStore, which keeps a turn to its one scope and applies VisibilityPolicy."),
        new(typeof(Meshstead.Memories.LearnedMemory), typeof(Meshstead.Memories.LearnedStore), StoreReads.AnyRead,
            "Learned memories are read only through LearnedStore, which checks that every source message may still be read."),
        new(typeof(Connection), typeof(ConnectionStore), StoreReads.AnyRead,
            "Connections are read only through ConnectionStore, which finds one by org, owner and kind, and opens its secret only for the record it was sealed for."),
        new(typeof(MailCalAccount), typeof(MailCalAccountStore), StoreReads.AnyRead,
            "Mail and calendar accounts are read only through MailCalAccountStore, which applies org and owner scoping and opens secrets only for their bound record."),
        new(typeof(SecretBlob), typeof(ConnectionStore), StoreReads.AnyRead,
            "Sealed secret blobs are read only through the secret-bearing stores (ConnectionStore, OAuthRevocationStore, UserSecretStore, McpServerStore, McpOAuthTokenStore, MailCalAccountStore, InboundWebhookStore, BrowserProfileStore, SshWorkspaceTargetStore, A2aAgentSecretStore), each of which opens a blob only for its own bound record.",
            [typeof(OAuthRevocationStore), typeof(Meshstead.Secrets.UserSecretStore), typeof(Meshstead.Tools.Mcp.McpServerStore), typeof(Meshstead.Tools.Mcp.McpOAuthTokenStore), typeof(MailCalAccountStore), typeof(Meshstead.Tools.Webhooks.InboundWebhookStore), typeof(Meshstead.Tools.BrowserProfiles.BrowserProfileStore), typeof(Meshstead.WorkspaceBindings.SshWorkspaceTargetStore), typeof(Meshstead.Tools.A2a.A2aAgentSecretStore)]),
        new(typeof(PendingOAuthRevocation), typeof(OAuthRevocationStore), StoreReads.AnyRead,
            "Pending OAuth revocations are read only through OAuthRevocationStore, which opens each sealed token payload only for its own bound record."),
        new(typeof(Meshstead.BrowserProfiles.BrowserProfile), typeof(Meshstead.Tools.BrowserProfiles.BrowserProfileStore), StoreReads.AnyRead,
            "Durable browser profiles are read only through BrowserProfileStore, which enforces org, owner, and scope isolation and opens sealed storageState blobs only for their bound record."),
        new(typeof(Meshstead.Webhooks.InboundWebhook), typeof(Meshstead.Tools.Webhooks.InboundWebhookStore), StoreReads.AnyRead,
            "Inbound webhooks are read only through InboundWebhookStore, which enforces org scoping and slug lookup."),
        new(typeof(Meshstead.Webhooks.InboundWebhookStats), typeof(Meshstead.Tools.Webhooks.InboundWebhookStore), StoreReads.AnyRead,
            "Inbound webhook stats are read only through InboundWebhookStore, which enforces org scoping."),
        new(typeof(Meshstead.Webhooks.WebhookDeliveryReceipt), typeof(Meshstead.Tools.Webhooks.InboundWebhookStore), StoreReads.AnyRead,
            "Webhook delivery receipts are read only through InboundWebhookStore for atomic replay protection and cleanup."),
        new(typeof(Meshstead.Webhooks.WebhookPayloadDoc), typeof(Meshstead.Tools.Webhooks.InboundWebhookStore), StoreReads.AnyRead,
            "Webhook payload docs are read only through InboundWebhookStore, which enforces org scoping."),
        new(typeof(Meshstead.Mcp.McpOAuthToken), typeof(Meshstead.Tools.Mcp.McpOAuthTokenStore), StoreReads.AnyRead,
            "Per-person MCP OAuth tokens are read only through McpOAuthTokenStore, which enforces org, person, and server scoping and opens sealed tokens only for their bound record."),
        new(typeof(SubagentRun), typeof(ThreadActivityReader), StoreReads.Queries,
            "Subagent runs are queried only through ThreadActivityReader (with DelegateTaskTool counting active children for its turn or run), keeping org, room, and thread scoping in one place.",
            [typeof(Meshstead.Tools.Subagents.DelegateTaskTool)]),
        new(typeof(SubagentStepRecord), typeof(ThreadActivityReader), StoreReads.AnyRead,
            "Subagent step records are read only through ThreadActivityReader, keeping run and thread scoping in one place."),
        new(typeof(BackgroundProcessWatch), typeof(ThreadActivityReader), StoreReads.Queries,
            "Background process watches are queried only through ThreadActivityReader, keeping org, room, and thread scoping in one place."),
        new(typeof(VaultRequest), typeof(VaultRequestStore), StoreReads.AnyRead,
            "Inline vault requests are read only through VaultRequestStore, which binds each request to its org, room, thread, and target person."),
        new(typeof(Meshstead.Config.AdminConfigRequest), typeof(Meshstead.Tools.Admin.AdminConfigRequestStore), StoreReads.AnyRead,
            "Inline admin config requests are read only through AdminConfigRequestStore, which binds each request to its org, private room, thread, and target admin."),
        new(typeof(Meshstead.MailCalendar.MailCalConfigRequest), typeof(Meshstead.MailCalendar.MailCalConfigRequestStore), StoreReads.AnyRead,
            "Inline personal mail/calendar config requests are read only through MailCalConfigRequestStore, which binds each request to its org, private room, thread, and target person."),
        new(typeof(Meshstead.Knowledge.KnowledgeCollection), typeof(Meshstead.Knowledge.KnowledgeStore), StoreReads.AnyRead,
            "Knowledge collections are read only through KnowledgeStore, which enforces Org, Group, and Personal visibility."),
        new(typeof(Meshstead.Knowledge.KnowledgeDocument), typeof(Meshstead.Knowledge.KnowledgeStore), StoreReads.AnyRead,
            "Knowledge documents are read only through KnowledgeStore, which enforces collection visibility."),
        new(typeof(Meshstead.Knowledge.KnowledgeChunk), typeof(Meshstead.Knowledge.KnowledgeStore), StoreReads.AnyRead,
            "Knowledge chunks are read only through KnowledgeStore, which enforces collection visibility."),
        new(typeof(UserDevice), typeof(UserDeviceStore), StoreReads.AnyRead,
            "Paired companion devices are read only through UserDeviceStore, which enforces org, owner, and revocation scoping."),
        new(typeof(DevicePairingCode), typeof(UserDeviceStore), StoreReads.AnyRead,
            "Device pairing codes are read only through UserDeviceStore, which enforces hash lookup and one-time consumption."),
        new(typeof(Meshstead.Extensions.ExtensionPack), typeof(Meshstead.Tools.Extensions.ExtensionPackStore), StoreReads.AnyRead,
            "Extension packs are read only through ExtensionPackStore, which enforces org scoping."),
        new(typeof(Meshstead.Egress.WorkspaceEgressGrant), typeof(Meshstead.Egress.WorkspaceEgressGrantStore), StoreReads.AnyRead,
            "Workspace egress grants are read only through WorkspaceEgressGrantStore, which enforces org, workspace, and expiry filtering."),
        new(typeof(Meshstead.Egress.EgressApprovalRequest), typeof(Meshstead.Egress.EgressApprovalRequestStore), StoreReads.AnyRead,
            "Egress approval requests are read only through EgressApprovalRequestStore, which enforces org and thread scoping."),
        new(typeof(Meshstead.WorkspaceBindings.WorkspaceBinding), typeof(Meshstead.WorkspaceBindings.WorkspaceBindingStore), StoreReads.AnyRead,
            "Workspace bindings are read only through WorkspaceBindingStore, which enforces org, owner, device, and personal workspace key scoping."),
        new(typeof(Meshstead.WorkspaceBindings.SshWorkspaceTarget), typeof(Meshstead.WorkspaceBindings.SshWorkspaceTargetStore), StoreReads.AnyRead,
            "SSH workspace targets are read only through SshWorkspaceTargetStore, which enforces org/owner scoping and opens sealed SSH private keys only for their bound target."),
        new(typeof(Meshstead.Agents.ExternalAgentSession), typeof(Meshstead.Agents.ExternalAgentSessionStore), StoreReads.AnyRead,
            "External agent sessions are read only through ExternalAgentSessionStore, which enforces org, owner, thread, agent, and device scoping."),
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

    public static TheoryData<string> DeclarativelyGuarded() =>
        new(typeof(Skill).Name, typeof(SkillVersion).Name, typeof(Job).Name, typeof(Connection).Name, typeof(PendingOAuthRevocation).Name, typeof(MailCalAccount).Name, typeof(SecretBlob).Name, typeof(NetworkUse).Name, typeof(Meshstead.Memories.LearnedMemory).Name, typeof(SubagentRun).Name, typeof(SubagentStepRecord).Name, typeof(BackgroundProcessWatch).Name, typeof(VaultRequest).Name, typeof(Meshstead.Config.AdminConfigRequest).Name, typeof(Meshstead.MailCalendar.MailCalConfigRequest).Name, typeof(Meshstead.Knowledge.KnowledgeCollection).Name, typeof(Meshstead.Knowledge.KnowledgeDocument).Name, typeof(Meshstead.Knowledge.KnowledgeChunk).Name, typeof(Meshstead.Webhooks.InboundWebhook).Name, typeof(UserDevice).Name, typeof(DevicePairingCode).Name, typeof(Meshstead.Extensions.ExtensionPack).Name, typeof(Meshstead.Egress.WorkspaceEgressGrant).Name, typeof(Meshstead.Egress.EgressApprovalRequest).Name, typeof(Meshstead.BrowserProfiles.BrowserProfile).Name, typeof(Meshstead.WorkspaceBindings.WorkspaceBinding).Name, typeof(Meshstead.WorkspaceBindings.SshWorkspaceTarget).Name, typeof(Meshstead.Agents.ExternalAgentSession).Name);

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

    // Wolverine's persistence attributes: those that load a document for a parameter (Entity, All, FirstOrDefault, Queryable, the
    // aggregate and document ones). Not Wolverine.Http's [NotBody] and the like, which load nothing.
    private static readonly string[] PersistenceNamespaces = ["Wolverine.Persistence", "Wolverine.Marten", "Wolverine.Http.Marten"];

    private static bool LoadsADocument(Type attribute) =>
        attribute.Namespace is { } ns && PersistenceNamespaces.Any(p => ns == p || ns.StartsWith(p + ".", StringComparison.Ordinal));

    // The parameters in the product assemblies whose type is, or holds, the document and that carry a Wolverine persistence attribute.
    private static List<string> WolverineLoadedParameters(Type document) =>
        ArchitectureModel.Assemblies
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
}
