using Meshstead.Agents;
using Meshstead.ApiKeys;
using Meshstead.Apps;
using Meshstead.Artifacts;
using Meshstead.Auth;
using Meshstead.Boards;
using Meshstead.BrowserProfiles;
using Meshstead.Channels;
using Meshstead.Config;
using Meshstead.Connections;
using Meshstead.Core.SystemMail;
using Meshstead.Decisions;
using Meshstead.Delivery;
using Meshstead.Devices;
using Meshstead.Egress;
using Meshstead.Gifs;
using Meshstead.ImageGen;
using Meshstead.Jobs;
using Meshstead.Knowledge;
using Meshstead.MailCalendar;
using Meshstead.Mcp;
using Meshstead.Memories;
using Meshstead.Providers;
using Meshstead.Rooms;
using Meshstead.Search;
using Meshstead.Secrets;
using Meshstead.Skills;
using Meshstead.Subagents;
using Meshstead.Vault;
using Meshstead.Voice;
using Meshstead.Webhooks;
using Meshstead.WorkspaceBindings;

namespace Meshstead.Orgs;

/// <summary>How a person-keyed Marten document family is handled during account erasure.</summary>
public enum PersonDataDisposition
{
    /// <summary>Person-owned data deleted in full during account erasure.</summary>
    EraseOwned = 0,

    /// <summary>Shared or tombstone document anonymized in place while preserving shared team context.</summary>
    AnonymizeShared = 1,

    /// <summary>Opaque Guid reference retained for audit trails, billing totals, or shared conversation integrity.</summary>
    KeepAuditOrUsage = 2,
}

/// <summary>
/// Manifest entry describing a Marten document family that holds or references person data.
/// Shared by durable person erasure (<c>D1</c>) and personal data export (<c>D12</c>).
/// </summary>
public sealed record PersonDataEntry(
    string DocumentTypeName,
    Type? DocumentType,
    PersonDataDisposition Disposition,
    bool IncludeInPersonalExport,
    string KeySummary)
{
    public PersonDataEntry(
        Type documentType,
        PersonDataDisposition disposition,
        bool includeInPersonalExport,
        string keySummary)
        : this(documentType.Name, documentType, disposition, includeInPersonalExport, keySummary)
    {
    }

    public PersonDataEntry(
        string documentTypeName,
        PersonDataDisposition disposition,
        bool includeInPersonalExport,
        string keySummary)
        : this(documentTypeName, null, disposition, includeInPersonalExport, keySummary)
    {
    }
}

/// <summary>
/// Authoritative catalog of every Marten document type carrying person data or person foreign keys.
/// Enforced against compiled assemblies by <c>IdiomGuardTests.person_eraser_covers_every_person_keyed_document</c>.
/// </summary>
public static class PersonDataCatalog
{
    public static IReadOnlyList<PersonDataEntry> Entries { get; } =
    [
        // ---- EraseOwned: Auth, sessions & tokens ----
        new(typeof(UserSession), PersonDataDisposition.EraseOwned, false, "PersonId"),
        new(typeof(UserTotp), PersonDataDisposition.EraseOwned, false, "Id == personId, PersonId"),
        new(typeof(ExternalLoginLink), PersonDataDisposition.EraseOwned, false, "PersonId (OIDC issuer and subject)"),
        new(typeof(Invite), PersonDataDisposition.EraseOwned, false, "PersonId"),
        new(typeof(EmailVerificationToken), PersonDataDisposition.EraseOwned, false, "PersonId"),
        new(typeof(OidcFlowState), PersonDataDisposition.EraseOwned, false, "LinkPersonId, ReauthPersonId"),
        new(typeof(OAuthConnectFlowState), PersonDataDisposition.EraseOwned, false, "PersonId"),
        new(typeof(PersonalApiKey), PersonDataDisposition.EraseOwned, false, "PersonId"),

        // ---- EraseOwned: Secrets, connections & inline credential requests ----
        new("Connection", PersonDataDisposition.EraseOwned, false, "Owner == personId (via ConnectionStore)"),
        new(typeof(UserSecret), PersonDataDisposition.EraseOwned, false, "Owner == personId (via UserSecretStore)"),
        new("SecretBlob", PersonDataDisposition.EraseOwned, false, "Owner == personId (via secret stores and DeleteWhere backstop)"),
        new(typeof(McpOAuthToken), PersonDataDisposition.EraseOwned, false, "PersonId (via McpOAuthTokenStore)"),
        new(typeof(MailCalAccount), PersonDataDisposition.EraseOwned, true, "Owner == personId where Scope == Personal (via MailCalAccountStore)"),
        new(typeof(BrowserProfile), PersonDataDisposition.EraseOwned, false, "Owner == personId (Personal and person-owned Job profiles via BrowserProfileStore)"),
        new(typeof(VaultRequest), PersonDataDisposition.EraseOwned, false, "TargetPersonId"),
        new(typeof(AdminConfigRequest), PersonDataDisposition.EraseOwned, false, "TargetPersonId"),
        new(typeof(MailCalConfigRequest), PersonDataDisposition.EraseOwned, false, "TargetPersonId"),

        // ---- EraseOwned: Devices, push & messaging channels ----
        new(typeof(UserDevice), PersonDataDisposition.EraseOwned, true, "PersonId where Kind == Personal (org LanBridge and WorkspaceHost preserved)"),
        new(typeof(DevicePairingCode), PersonDataDisposition.EraseOwned, false, "PersonId"),
        new(typeof(PushDevice), PersonDataDisposition.EraseOwned, false, "PersonId"),
        new(typeof(ChannelAccount), PersonDataDisposition.EraseOwned, true, "PersonId"),
        new(typeof(ChannelLinkCode), PersonDataDisposition.EraseOwned, false, "PersonId"),
        new(typeof(ChannelApprovalAction), PersonDataDisposition.EraseOwned, false, "PersonId"),
        new(typeof(ChannelMessageLink), PersonDataDisposition.EraseOwned, false, "PersonId"),
        new(typeof(ChannelTopicLink), PersonDataDisposition.EraseOwned, false, "PersonId or erased RoomId"),
        new(typeof(Meshstead.Delivery.Delivery), PersonDataDisposition.EraseOwned, false, "PersonId"),

        // ---- EraseOwned: Preferences, cursors & inbox state ----
        new(typeof(HiddenThread), PersonDataDisposition.EraseOwned, false, "PersonId"),
        new(typeof(ThreadReadCursor), PersonDataDisposition.EraseOwned, false, "PersonId"),
        new(typeof(RoomNotificationPref), PersonDataDisposition.EraseOwned, true, "PersonId or erased RoomId"),
        new(typeof(ThreadNotificationPref), PersonDataDisposition.EraseOwned, true, "PersonId"),
        new("SkillDigestRead", PersonDataDisposition.EraseOwned, false, "PersonId"),
        new(typeof(JobInboxState), PersonDataDisposition.EraseOwned, false, "Id == personId"),
        new(typeof(PersonChatOrganization), PersonDataDisposition.EraseOwned, true, "Id == personId"),

        // ---- EraseOwned: Jobs & standing approvals ----
        new(typeof(Job), PersonDataDisposition.EraseOwned, true, "Owner == personId"),
        new(typeof(JobOutage), PersonDataDisposition.EraseOwned, false, "Owner == personId"),
        new(typeof(StandingApprovalRule), PersonDataDisposition.EraseOwned, true, "Owner == personId or Target == erased room scope"),

        // ---- EraseOwned: Personal memories & private skills ----
        new(typeof(Memory), PersonDataDisposition.EraseOwned, true, "Scope == person:<id> or erased room scope"),
        new(typeof(LearnedMemory), PersonDataDisposition.EraseOwned, true, "Home == person:<id>, About == personId, or erased room home"),
        new(typeof(Skill), PersonDataDisposition.EraseOwned, true, "PrivateTo == personId or Reach == erased room"),
        new(typeof(SkillVersion), PersonDataDisposition.EraseOwned, true, "SkillId of PrivateTo == personId or Reach == erased room"),
        new(typeof(SkillReview), PersonDataDisposition.EraseOwned, false, "RoomId in erased private/direct rooms"),

        // ---- EraseOwned: Personal apps, knowledge, boards, agents, workspaces & lists ----
        new(typeof(MeshsteadApp), PersonDataDisposition.EraseOwned, true, "OwnerPersonId == personId where ScopeKind == Personal"),
        new(typeof(AppStateDocument), PersonDataDisposition.EraseOwned, true, "AppId of erased personal MeshsteadApp"),
        new(typeof(AppFileDocument), PersonDataDisposition.EraseOwned, true, "AppId of erased personal MeshsteadApp"),
        new(typeof(KnowledgeCollection), PersonDataDisposition.EraseOwned, true, "OwnerPersonId == personId where ScopeKind == Personal"),
        new(typeof(KnowledgeDocument), PersonDataDisposition.EraseOwned, true, "CollectionId of erased personal KnowledgeCollection"),
        new(typeof(KnowledgeChunk), PersonDataDisposition.EraseOwned, false, "CollectionId of erased personal KnowledgeCollection"),
        new(typeof(SshWorkspaceTarget), PersonDataDisposition.EraseOwned, true, "OwnerPersonId == personId"),
        new(typeof(WorkspaceBinding), PersonDataDisposition.EraseOwned, true, "OwnerPersonId == personId where RoomId == null (personal p-* bindings) or erased RoomId (shared-room bindings preserved)"),
        new(typeof(AgentDefinition), PersonDataDisposition.EraseOwned, true, "OwnerPersonId == personId where Runtime == ExternalAcp"),
        new(typeof(ExternalAgentSession), PersonDataDisposition.EraseOwned, false, "OwnerPersonId == personId"),
        new("WorkspaceCheckpoint", PersonDataDisposition.EraseOwned, false, "Scope == person:<id> or Workspace prefix p-<personId:N>-"),
        new("NetworkUse", PersonDataDisposition.EraseOwned, false, "Scope == person:<id> or erased RoomId"),
        new(typeof(WorkspaceEgressGrant), PersonDataDisposition.EraseOwned, false, "WorkspaceKey prefix p-<personId:N>- or erased RoomId"),
        new("SharedList", PersonDataDisposition.EraseOwned, true, "Scope == person:<id> or erased room scope"),
        new("Artifact", PersonDataDisposition.EraseOwned, false, "Scope == person:<id>"),
        new(typeof(ChatArtifact), PersonDataDisposition.EraseOwned, true, "Scope == person:<id> or ThreadId in erased rooms"),
        new("CardWorkflowSaga", PersonDataDisposition.EraseOwned, false, "CardId of erased personal WorkCard"),

        // ---- AnonymizeShared: Tombstone, memberships & shared resources ----
        new(typeof(Person), PersonDataDisposition.AnonymizeShared, true, "Id == personId (scrubbed in place to Deleted user tombstone)"),
        new(typeof(OrgGroup), PersonDataDisposition.AnonymizeShared, false, "Members, Managers, ExternalMembers"),
        new(typeof(Room), PersonDataDisposition.AnonymizeShared, true, "Private and all-erased Direct rooms deleted; Shared rooms remove member and hand on Owner; surviving Direct rooms archived"),
        new(typeof(WorkBoard), PersonDataDisposition.AnonymizeShared, true, "Personal Scope == person:<id> deleted; shared CreatedByName scrubbed to Deleted user"),
        new(typeof(WorkCard), PersonDataDisposition.AnonymizeShared, true, "Personal board cards deleted; shared CreatedByName, Assignee, Comments, and AuditTrail scrubbed"),
        new(typeof(WorkCardCommentRecord), PersonDataDisposition.AnonymizeShared, true, "Personal board comments deleted; shared AuthorName scrubbed to Deleted user"),
        new(typeof(ExternalMemoryConfig), PersonDataDisposition.AnonymizeShared, false, "Sweep pass removes BankMappings for erased private personId and ErasedRoomIds after ForgetExternalMemory drains"),

        // ---- KeepAuditOrUsage: Opaque Guid audit, cost & shared conversation records ----
        new(typeof(PersonErasure), PersonDataDisposition.KeepAuditOrUsage, false, "Id == personId, RequestedBy (zero PII)"),
        new(typeof(OrgAudit), PersonDataDisposition.KeepAuditOrUsage, false, "Actor, Subject (opaque Guid audit trail)"),
        new(typeof(RoomAudit), PersonDataDisposition.KeepAuditOrUsage, false, "Actor, Subject (opaque Guid audit trail)"),
        new(typeof(RoomNotice), PersonDataDisposition.KeepAuditOrUsage, false, "Actor, Subject (erased for deleted rooms; opaque Guid in shared rooms)"),
        new(typeof(AgentAudit), PersonDataDisposition.KeepAuditOrUsage, false, "Actor (opaque Guid audit trail)"),
        new("DestinationAudit", PersonDataDisposition.KeepAuditOrUsage, false, "Actor (opaque Guid audit trail)"),
        new(typeof(ProviderCallRecord), PersonDataDisposition.KeepAuditOrUsage, false, "PersonId retained for org cost totals; resolves to Deleted user"),
        new(typeof(BackgroundProviderCallRecord), PersonDataDisposition.KeepAuditOrUsage, false, "PersonId (when attributed) retained for org cost totals; resolves to Deleted user"),
        new(typeof(ProviderCallDailyRollup), PersonDataDisposition.KeepAuditOrUsage, false, "PersonId retained in daily org cost rollups; resolves to Deleted user"),
        new(typeof(RoomDeletion), PersonDataDisposition.KeepAuditOrUsage, false, "RequestedBy (opaque Guid)"),
        new(typeof(ThreadDeletion), PersonDataDisposition.KeepAuditOrUsage, false, "RequestedBy (opaque Guid)"),
        new(typeof(EgressApprovalRequest), PersonDataDisposition.KeepAuditOrUsage, false, "RequestedBy, DecidedBy (erased with private threads; opaque Guid in shared threads)"),
        new(typeof(ConversationThread), PersonDataDisposition.KeepAuditOrUsage, true, "Erased in private/all-erased-direct rooms; StartedBy Guid retained in shared rooms"),
        new(typeof(MessageRecord), PersonDataDisposition.KeepAuditOrUsage, true, "Erased in private/all-erased-direct rooms; SpeakerId resolves dynamically to Deleted user in shared rooms"),
        new(typeof(TurnRecord), PersonDataDisposition.KeepAuditOrUsage, false, "Erased in private/all-erased-direct rooms; Speaker Guid retained in shared rooms"),
        new(typeof(ChatAttachment), PersonDataDisposition.KeepAuditOrUsage, true, "Erased in private/all-erased-direct rooms; shared attachments retained with shared messages"),
        new(typeof(BackgroundProcessWatch), PersonDataDisposition.KeepAuditOrUsage, false, "Erased in private/all-erased-direct rooms; SpeakerId Guid in shared rooms"),
        new(typeof(SubagentRun), PersonDataDisposition.KeepAuditOrUsage, false, "Erased in private/all-erased-direct rooms; SpeakerId Guid in shared rooms"),
        new(typeof(ChannelConfig), PersonDataDisposition.KeepAuditOrUsage, false, "UpdatedBy (opaque admin Guid)"),
        new(typeof(ChannelBridgeConfig), PersonDataDisposition.KeepAuditOrUsage, false, "UpdatedBy (opaque admin Guid)"),
        new(typeof(CostGovernanceConfig), PersonDataDisposition.KeepAuditOrUsage, false, "UpdatedBy (opaque admin Guid)"),
        new(typeof(DecisionClassifierSetting), PersonDataDisposition.KeepAuditOrUsage, false, "UpdatedBy (opaque admin Guid)"),
        new(typeof(EmbeddingConfig), PersonDataDisposition.KeepAuditOrUsage, false, "UpdatedBy (opaque admin Guid)"),
        new(typeof(GifSetting), PersonDataDisposition.KeepAuditOrUsage, false, "UpdatedBy (opaque admin Guid)"),
        new(typeof(ImageGenSetting), PersonDataDisposition.KeepAuditOrUsage, false, "UpdatedBy (opaque admin Guid)"),
        new(typeof(InboundWebhook), PersonDataDisposition.KeepAuditOrUsage, false, "CreatedBy (opaque admin Guid)"),
        new(typeof(SearchSetting), PersonDataDisposition.KeepAuditOrUsage, false, "UpdatedBy (opaque admin Guid)"),
        new("StoredProvider", PersonDataDisposition.KeepAuditOrUsage, false, "UpdatedBy (opaque admin Guid)"),
        new(typeof(SystemEmailSetting), PersonDataDisposition.KeepAuditOrUsage, false, "UpdatedByPersonId (opaque admin Guid)"),
        new(typeof(VoiceSettings), PersonDataDisposition.KeepAuditOrUsage, false, "UpdatedBy (opaque admin Guid)"),
        new(typeof(OllamaModelPull), PersonDataDisposition.KeepAuditOrUsage, false, "RequestedBy (opaque admin Guid; swept after 7 days)"),
    ];
}
