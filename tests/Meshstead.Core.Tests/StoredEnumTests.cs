using Meshstead.Agents;
using Meshstead.Boards;
using Meshstead.Channels;
using Meshstead.Delivery;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Rooms;
using Meshstead.Skills;
using Meshstead.Subagents;
using Meshstead.Tools;
using Meshstead.Vault;

namespace Meshstead.Core.Tests;

/// <summary>
/// Marten stores enums as numbers, in events and in documents, and so do durable messages; a value saved by an older
/// build must read back as the same one. New members go at the end; these numbers never change. (TurnStatus has its own
/// test, <see cref="TurnStatusStorageTests"/>.) <see cref="ToolEffect"/> is not here: it is never stored.
/// </summary>
public class StoredEnumTests
{
    [Theory]
    [InlineData(ToolOutcome.Succeeded, 0)] // ToolCallCompleted, TurnStepRecord, ToolExecuted
    [InlineData(ToolOutcome.Failed, 1)]
    [InlineData(ToolOutcome.Refused, 2)]
    [InlineData(ToolOutcome.Denied, 3)]
    public void tool_outcome_numbers_never_change(ToolOutcome value, int stored) => ((int)value).ShouldBe(stored);

    [Theory]
    [InlineData(StepCallState.Running, 0)] // TurnStepRecord
    [InlineData(StepCallState.AwaitingApproval, 1)]
    [InlineData(StepCallState.Done, 2)]
    public void step_call_state_numbers_never_change(StepCallState value, int stored) => ((int)value).ShouldBe(stored);

    [Theory]
    [InlineData(UndoPoint.Pending, 0)] // WorkspaceCheckpoint
    [InlineData(UndoPoint.Ready, 1)]
    [InlineData(UndoPoint.None, 2)]
    public void undo_point_numbers_never_change(UndoPoint value, int stored) => ((int)value).ShouldBe(stored);

    [Theory]
    [InlineData(FileChanges.Unmeasured, 0)] // WorkspaceCheckpoint: a record whose files were never measured reads as this
    [InlineData(FileChanges.Changed, 1)]
    [InlineData(FileChanges.Unchanged, 2)]
    public void file_changes_numbers_never_change(FileChanges value, int stored) => ((int)value).ShouldBe(stored);

    [Theory]
    [InlineData(TurnMode.Required, 0)] // TurnStarted, TurnWaiting, TurnQueued, TurnRecord, ConversationThread
    [InlineData(TurnMode.Optional, 1)]
    public void turn_mode_numbers_never_change(TurnMode value, int stored) => ((int)value).ShouldBe(stored);

    [Theory]
    [InlineData(AuthorKind.Person, 0)] // MessagePosted, MessageRecord
    [InlineData(AuthorKind.Agent, 1)]
    [InlineData(AuthorKind.Job, 2)]
    [InlineData(AuthorKind.Process, 3)]
    [InlineData(AuthorKind.Subagent, 4)]
    public void author_kind_numbers_never_change(AuthorKind value, int stored) => ((int)value).ShouldBe(stored);

    [Theory]
    [InlineData(JobPart.Trigger, 0)] // MessagePosted, MessageRecord (JobPost)
    [InlineData(JobPart.Output, 1)]
    [InlineData(JobPart.Notice, 2)]
    public void job_part_numbers_never_change(JobPart value, int stored) => ((int)value).ShouldBe(stored);

    [Theory]
    [InlineData(InitiatorKind.Person, 0)] // TurnStarted, TurnRecord, TurnContextWire
    [InlineData(InitiatorKind.Agent, 1)]
    [InlineData(InitiatorKind.Job, 2)]
    [InlineData(InitiatorKind.Process, 3)]
    [InlineData(InitiatorKind.Subagent, 4)]
    [InlineData(InitiatorKind.BoardCard, 5)]
    public void initiator_kind_numbers_never_change(InitiatorKind value, int stored) => ((int)value).ShouldBe(stored);

    [Theory]
    [InlineData(DisengageReason.Dismissed, 0)] // AgentDisengaged
    [InlineData(DisengageReason.Idle, 1)]
    [InlineData(DisengageReason.Drift, 2)]
    public void disengage_reason_numbers_never_change(DisengageReason value, int stored) => ((int)value).ShouldBe(stored);

    [Theory]
    [InlineData(RoomKind.Private, 0)] // Room
    [InlineData(RoomKind.Shared, 1)]
    [InlineData(RoomKind.Direct, 2)]
    public void room_kind_numbers_never_change(RoomKind value, int stored) => ((int)value).ShouldBe(stored);

    [Theory]
    [InlineData(RoomEventKind.Created, 0)] // RoomAudit, RoomNotice
    [InlineData(RoomEventKind.OwnerChanged, 1)]
    [InlineData(RoomEventKind.Archived, 2)]
    [InlineData(RoomEventKind.Restored, 3)]
    [InlineData(RoomEventKind.AdminJoined, 4)]
    [InlineData(RoomEventKind.Renamed, 5)]
    [InlineData(RoomEventKind.PeopleChanged, 6)]
    [InlineData(RoomEventKind.AgentsChanged, 7)]
    [InlineData(RoomEventKind.Deleted, 8)]
    [InlineData(RoomEventKind.MachineReset, 9)]
    [InlineData(RoomEventKind.RetentionChanged, 10)]
    public void room_event_kind_numbers_never_change(RoomEventKind value, int stored) => ((int)value).ShouldBe(stored);

    [Theory]
    [InlineData(OrgRole.Admin, 0)] // Person
    [InlineData(OrgRole.Member, 1)]
    public void org_role_numbers_never_change(OrgRole value, int stored) => ((int)value).ShouldBe(stored);

    /// <summary>2 was a role that was removed: a stored 2 is a role this build does not know, so it must never mean one again. A new
    /// role takes 3 or more.</summary>
    [Fact]
    public void org_role_2_is_never_reused() => Enum.IsDefined(typeof(OrgRole), 2).ShouldBeFalse();

    [Theory]
    [InlineData(SkillAuthor.Agent, 0)] // SkillVersion
    [InlineData(SkillAuthor.Reviewer, 1)]
    [InlineData(SkillAuthor.Person, 2)]
    [InlineData(SkillAuthor.Import, 3)]
    public void skill_author_numbers_never_change(SkillAuthor value, int stored) => ((int)value).ShouldBe(stored);

    [Theory]
    [InlineData(SkillChangeKind.Created, 0)] // SkillVersion
    [InlineData(SkillChangeKind.Patched, 1)]
    [InlineData(SkillChangeKind.FileWritten, 2)]
    [InlineData(SkillChangeKind.FileRemoved, 3)]
    [InlineData(SkillChangeKind.Deleted, 5)]
    [InlineData(SkillChangeKind.Forked, 6)]
    [InlineData(SkillChangeKind.Imported, 7)]
    [InlineData(SkillChangeKind.Shared, 8)]
    [InlineData(SkillChangeKind.Restored, 9)]
    public void skill_change_kind_numbers_never_change(SkillChangeKind value, int stored) => ((int)value).ShouldBe(stored);

    [Fact]
    public void skill_change_kind_4_is_never_reused() => Enum.IsDefined(typeof(SkillChangeKind), 4).ShouldBeFalse();

    [Theory]
    [InlineData(SkillEvidence.Unstated, 0)] // SkillVersion
    [InlineData(SkillEvidence.AgentConclusion, 1)]
    [InlineData(SkillEvidence.PersonCorrection, 2)]
    public void skill_evidence_numbers_never_change(SkillEvidence value, int stored) => ((int)value).ShouldBe(stored);

    [Theory]
    [InlineData(DestinationAuditKind.Allowed, 0)] // DestinationAudit
    [InlineData(DestinationAuditKind.Removed, 1)]
    public void destination_audit_kind_numbers_never_change(DestinationAuditKind value, int stored) => ((int)value).ShouldBe(stored);

    [Theory]
    [InlineData(FallbackReason.NotAnswering, 0)] // TurnProviderSwitched, TurnRecord
    [InlineData(FallbackReason.UsageLimit, 1)]
    [InlineData(FallbackReason.KeyRefused, 2)]
    [InlineData(FallbackReason.ModelMissing, 3)]
    [InlineData(FallbackReason.Unusable, 4)]
    [InlineData(FallbackReason.HighEffort, 5)]
    [InlineData(FallbackReason.DoomLoop, 6)]
    [InlineData(FallbackReason.VerificationFailed, 7)]
    [InlineData(FallbackReason.ContextOverflow, 8)]
    [InlineData(FallbackReason.ClassifiedComplex, 9)]
    [InlineData(FallbackReason.ManualEscalation, 10)]
    [InlineData(FallbackReason.SpendCap, 11)]
    public void fallback_reason_numbers_never_change(FallbackReason value, int stored) => ((int)value).ShouldBe(stored);

    [Theory]
    [InlineData(OrgAuditKind.JobsPaused, 0)] // OrgAudit
    [InlineData(OrgAuditKind.JobsResumed, 1)]
    [InlineData(OrgAuditKind.JobPaused, 2)]
    [InlineData(OrgAuditKind.WorkspaceNetworkOn, 3)]
    [InlineData(OrgAuditKind.WorkspaceNetworkOff, 4)]
    [InlineData(OrgAuditKind.WorkspaceNetworkAllowlist, 7)]
    [InlineData(OrgAuditKind.RecoveryInviteIssued, 8)]
    [InlineData(OrgAuditKind.SkillReviewModelUpdated, 14)]
    [InlineData(OrgAuditKind.WorkspaceEgressGranted, 18)]
    [InlineData(OrgAuditKind.WorkspaceEgressGrantRevoked, 19)]
    [InlineData(OrgAuditKind.ToolOutputRetentionUpdated, 20)]
    [InlineData(OrgAuditKind.PersonErased, 21)]
    [InlineData(OrgAuditKind.AuditRetentionUpdated, 22)]
    [InlineData(OrgAuditKind.PersonTotpReset, 23)]
    [InlineData(OrgAuditKind.OllamaModelPullStarted, 24)]
    [InlineData(OrgAuditKind.OllamaModelPullCancelled, 25)]
    [InlineData(OrgAuditKind.OllamaModelRemoved, 26)]
    public void org_audit_kind_numbers_never_change(OrgAuditKind value, int stored) => ((int)value).ShouldBe(stored);

    [Theory]
    [InlineData(OllamaModelPullStatus.Queued, 0)] // OllamaModelPull
    [InlineData(OllamaModelPullStatus.Running, 1)]
    [InlineData(OllamaModelPullStatus.Succeeded, 2)]
    [InlineData(OllamaModelPullStatus.Failed, 3)]
    [InlineData(OllamaModelPullStatus.Cancelled, 4)]
    public void ollama_model_pull_status_numbers_never_change(OllamaModelPullStatus value, int stored) => ((int)value).ShouldBe(stored);

    [Theory]
    [InlineData(Meshstead.Egress.WorkspaceEgressGrantScope.Temporary, 0)]
    [InlineData(Meshstead.Egress.WorkspaceEgressGrantScope.Workspace, 1)]
    public void workspace_egress_grant_scope_numbers_never_change(Meshstead.Egress.WorkspaceEgressGrantScope value, int stored) => ((int)value).ShouldBe(stored);

    [Theory]
    [InlineData(Meshstead.Egress.EgressApprovalStatus.Pending, 0)]
    [InlineData(Meshstead.Egress.EgressApprovalStatus.ApprovedOnce, 1)]
    [InlineData(Meshstead.Egress.EgressApprovalStatus.ApprovedWorkspace, 2)]
    [InlineData(Meshstead.Egress.EgressApprovalStatus.Denied, 3)]
    public void egress_approval_status_numbers_never_change(Meshstead.Egress.EgressApprovalStatus value, int stored) => ((int)value).ShouldBe(stored);

    [Fact]
    public void org_audit_kind_5_and_6_are_never_reused()
    {
        Enum.IsDefined(typeof(OrgAuditKind), 5).ShouldBeFalse();
        Enum.IsDefined(typeof(OrgAuditKind), 6).ShouldBeFalse();
    }

    [Theory]
    [InlineData(DeliveryKind.AgentReply, 0)]
    [InlineData(DeliveryKind.JobPost, 1)]
    [InlineData(DeliveryKind.ApprovalRequested, 2)]
    [InlineData(DeliveryKind.JobNotice, 3)]
    public void delivery_kind_numbers_never_change(DeliveryKind value, int stored) => ((int)value).ShouldBe(stored);

    [Theory]
    [InlineData(ChannelDeliveryState.Pending, 0)]
    [InlineData(ChannelDeliveryState.Sent, 1)]
    [InlineData(ChannelDeliveryState.Failed, 2)]
    [InlineData(ChannelDeliveryState.Skipped, 3)]
    public void channel_delivery_state_numbers_never_change(ChannelDeliveryState value, int stored) => ((int)value).ShouldBe(stored);

    [Theory]
    [InlineData(ChannelSendOutcome.Sent, 0)]
    [InlineData(ChannelSendOutcome.Unreachable, 1)]
    [InlineData(ChannelSendOutcome.TransientFailure, 2)]
    [InlineData(ChannelSendOutcome.PermanentFailure, 3)]
    public void channel_send_outcome_numbers_never_change(ChannelSendOutcome value, int stored) => ((int)value).ShouldBe(stored);

    [Theory]
    [InlineData(ChannelMessageDirection.Inbound, 0)]
    [InlineData(ChannelMessageDirection.Outbound, 1)]
    public void channel_message_direction_numbers_never_change(ChannelMessageDirection value, int stored) => ((int)value).ShouldBe(stored);

    [Theory]
    [InlineData(Meshstead.Secrets.UserSecretKind.Token, 0)] // UserSecret
    [InlineData(Meshstead.Secrets.UserSecretKind.Login, 1)]
    public void user_secret_kind_numbers_never_change(Meshstead.Secrets.UserSecretKind value, int stored) => ((int)value).ShouldBe(stored);

    [Theory]
    [InlineData(Meshstead.Mcp.McpAuthKind.None, 0)] // McpServer
    [InlineData(Meshstead.Mcp.McpAuthKind.Bearer, 1)]
    [InlineData(Meshstead.Mcp.McpAuthKind.Header, 2)]
    public void mcp_auth_kind_numbers_never_change(Meshstead.Mcp.McpAuthKind value, int stored) => ((int)value).ShouldBe(stored);

    [Theory]
    [InlineData(Meshstead.Mcp.McpTransportKind.Http, 0)] // McpServer
    [InlineData(Meshstead.Mcp.McpTransportKind.Stdio, 1)]
    public void mcp_transport_kind_numbers_never_change(Meshstead.Mcp.McpTransportKind value, int stored) => ((int)value).ShouldBe(stored);

    [Theory]
    [InlineData(SubagentStatus.Queued, 0)]
    [InlineData(SubagentStatus.Running, 1)]
    [InlineData(SubagentStatus.WaitingOnChild, 2)]
    [InlineData(SubagentStatus.Completed, 3)]
    [InlineData(SubagentStatus.Failed, 4)]
    [InlineData(SubagentStatus.Cancelled, 5)]
    [InlineData(SubagentStatus.Paused, 6)]
    public void subagent_status_numbers_never_change(SubagentStatus value, int stored) => ((int)value).ShouldBe(stored);

    [Theory]
    [InlineData(CardColumn.Backlog, 0)]
    [InlineData(CardColumn.Ready, 1)]
    [InlineData(CardColumn.InProgress, 2)]
    [InlineData(CardColumn.InReview, 3)]
    [InlineData(CardColumn.Blocked, 4)]
    [InlineData(CardColumn.Done, 5)]
    public void card_column_numbers_never_change(CardColumn value, int stored) => ((int)value).ShouldBe(stored);

    [Theory]
    [InlineData(CardPriority.Low, 0)]
    [InlineData(CardPriority.Medium, 1)]
    [InlineData(CardPriority.High, 2)]
    [InlineData(CardPriority.Urgent, 3)]
    public void card_priority_numbers_never_change(CardPriority value, int stored) => ((int)value).ShouldBe(stored);

    [Theory]
    [InlineData(AssigneeKind.Agent, 0)]
    [InlineData(AssigneeKind.Person, 1)]
    public void assignee_kind_numbers_never_change(AssigneeKind value, int stored) => ((int)value).ShouldBe(stored);

    [Theory]
    [InlineData(CardDispatchStatus.Idle, 0)]
    [InlineData(CardDispatchStatus.Queued, 1)]
    [InlineData(CardDispatchStatus.Running, 2)]
    [InlineData(CardDispatchStatus.WaitingApproval, 3)]
    [InlineData(CardDispatchStatus.Failed, 4)]
    public void card_dispatch_status_numbers_never_change(CardDispatchStatus value, int stored) => ((int)value).ShouldBe(stored);

    [Theory]
    [InlineData(AttachmentKind.Image, 0)] // ChatAttachment, MessagePosted, MessageRecord
    [InlineData(AttachmentKind.Audio, 1)]
    [InlineData(AttachmentKind.File, 2)]
    public void attachment_kind_numbers_never_change(AttachmentKind value, int stored) => ((int)value).ShouldBe(stored);

    [Theory]
    [InlineData(VaultRequestStatus.Pending, 0)] // VaultRequest
    [InlineData(VaultRequestStatus.Submitted, 1)]
    [InlineData(VaultRequestStatus.Cancelled, 2)]
    public void vault_request_status_numbers_never_change(VaultRequestStatus value, int stored) => ((int)value).ShouldBe(stored);

    [Theory]
    [InlineData(Meshstead.Config.AdminConfigRequestStatus.Pending, 0)] // AdminConfigRequest
    [InlineData(Meshstead.Config.AdminConfigRequestStatus.Submitted, 1)]
    [InlineData(Meshstead.Config.AdminConfigRequestStatus.Cancelled, 2)]
    public void admin_config_request_status_numbers_never_change(Meshstead.Config.AdminConfigRequestStatus value, int stored) => ((int)value).ShouldBe(stored);

    [Theory]
    [InlineData(Meshstead.Config.AdminConfigTarget.Provider, 0)] // AdminConfigRequest
    [InlineData(Meshstead.Config.AdminConfigTarget.Search, 1)]
    [InlineData(Meshstead.Config.AdminConfigTarget.Voice, 2)]
    [InlineData(Meshstead.Config.AdminConfigTarget.ImageGen, 3)]
    [InlineData(Meshstead.Config.AdminConfigTarget.Channel, 4)]
    [InlineData(Meshstead.Config.AdminConfigTarget.McpServer, 5)]
    public void admin_config_target_numbers_never_change(Meshstead.Config.AdminConfigTarget value, int stored) => ((int)value).ShouldBe(stored);

    [Theory]
    [InlineData(Meshstead.MailCalendar.MailCalConfigRequestStatus.Pending, 0)] // MailCalConfigRequest
    [InlineData(Meshstead.MailCalendar.MailCalConfigRequestStatus.Submitted, 1)]
    [InlineData(Meshstead.MailCalendar.MailCalConfigRequestStatus.Cancelled, 2)]
    public void mail_cal_config_request_status_numbers_never_change(Meshstead.MailCalendar.MailCalConfigRequestStatus value, int stored) => ((int)value).ShouldBe(stored);

    [Theory]
    [InlineData(Meshstead.MailCalendar.MailCalConfigTarget.ImapSmtp, 0)] // MailCalConfigRequest
    [InlineData(Meshstead.MailCalendar.MailCalConfigTarget.CalDav, 1)]
    [InlineData(Meshstead.MailCalendar.MailCalConfigTarget.Fastmail, 2)]
    public void mail_cal_config_target_numbers_never_change(Meshstead.MailCalendar.MailCalConfigTarget value, int stored) => ((int)value).ShouldBe(stored);

    [Theory]
    [InlineData(ReasoningEffort.Low, 1)] // AgentDefinition, TurnStarted, TurnRecord, RunTurn
    [InlineData(ReasoningEffort.Medium, 2)]
    [InlineData(ReasoningEffort.High, 3)]
    public void reasoning_effort_numbers_never_change(ReasoningEffort value, int stored) => ((int)value).ShouldBe(stored);
}
