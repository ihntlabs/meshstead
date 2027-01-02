using System.Reflection;
using Meshstead.Jobs;
using Meshstead.Messages;
using Meshstead.Turns;
using Wolverine.Attributes;
using Wolverine.Util;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// Durable and scheduled messages are stored by name. A message type's name must not change when the type
/// is renamed or moved, or messages already queued are stranded; so each carries an explicit, versioned alias.
/// </summary>
public class MessageNameTests
{
    [Theory]
    [InlineData(typeof(DecideNext), "meshstead.turn.decide.v1")]
    [InlineData(typeof(CompactThread), "meshstead.turn.compact.v1")]
    [InlineData(typeof(CheckTurn), "meshstead.turn.check.v1")]
    [InlineData(typeof(ResumeTurn), "meshstead.turn.resume.v1")]
    [InlineData(typeof(ExpireApproval), "meshstead.approval.expire.v1")]
    [InlineData(typeof(Meshstead.Web.Chat.RoomPeopleChanged), "meshstead.room.people-changed.v1")]
    [InlineData(typeof(BroadcastMessage), "meshstead.chat.broadcast-message.v1")]
    [InlineData(typeof(RedactMessage), "meshstead.chat.redact-message.v1")]
    [InlineData(typeof(Meshstead.Web.Chat.EngagementChanged), "meshstead.thread.engagement-changed.v1")]
    [InlineData(typeof(Meshstead.Web.Chat.LifecycleNotice), "meshstead.lifecycle.notice.v1")]
    [InlineData(typeof(Meshstead.Web.Chat.StandingApprovalTakenBackNotice), "meshstead.standing-approval.taken-back.v1")]
    [InlineData(typeof(Meshstead.Web.Chat.BroadcastMessageSuperseded), "meshstead.message.superseded.v1")]
    [InlineData(typeof(Meshstead.Web.Chat.DeleteOrphanThreadBlobs), "meshstead.chat.delete-orphan-thread-blobs.v1")]
    [InlineData(typeof(SettleCheckpoint), "meshstead.turn.settle-checkpoint.v1")]
    [InlineData(typeof(Meshstead.Skills.ReviewSkills), "meshstead.skills.review.v1")]
    [InlineData(typeof(JobsTick), "meshstead.job.tick.v1")]
    [InlineData(typeof(ClaimJob), "meshstead.job.claim.v1")]
    [InlineData(typeof(RunJob), "meshstead.job.run.v1")]
    [InlineData(typeof(JobRunEnded), "meshstead.job.run-ended.v1")]
    [InlineData(typeof(JobPausedByAdmin), "meshstead.job.paused-by-admin.v1")]
    [InlineData(typeof(RunCheck), "meshstead.job.run-check.v1")]
    [InlineData(typeof(CheckDone), "meshstead.job.check-done.v1")]
    [InlineData(typeof(WorkspaceNetworkTurnedOff), "meshstead.egress.network-turned-off.v1")]
    [InlineData(typeof(Meshstead.Web.Lifecycle.DeleteRoom), "meshstead.room.delete.v1")]
    [InlineData(typeof(Meshstead.Web.Lifecycle.ErasePerson), "meshstead.person.erase.v1")]
    [InlineData(typeof(Meshstead.Web.Lifecycle.EraseIdentityUser), "meshstead.person.erase-identity.v1")]
    [InlineData(typeof(Meshstead.Web.Lifecycle.DeleteThread), "meshstead.thread.delete.v1")]
    [InlineData(typeof(Meshstead.Web.Lifecycle.RoomArchived), "meshstead.room.archived.v1")]
    [InlineData(typeof(Meshstead.Web.Lifecycle.SweepDeletedThread), "meshstead.thread.sweep-deleted.v1")]
    [InlineData(typeof(Meshstead.Web.Lifecycle.RemoveCheckpointFiles), "meshstead.workspace.remove-checkpoints.v1")]
    [InlineData(typeof(RemoveWorkspace), "meshstead.workspace.remove.v1")]
    [InlineData(typeof(Meshstead.Web.Lifecycle.StopWorkspace), "meshstead.workspace.stop.v1")]
    [InlineData(typeof(DeleteKnowledgeClone), "meshstead.knowledge.delete-clone.v1")]
    [InlineData(typeof(SweepExpiredTurnBaselines), "meshstead.workspace.sweep-expired-turn-baselines.v1")]
    [InlineData(typeof(SweepExpiredRecords), "meshstead.lifecycle.sweep-expired-records.v1")]
    [InlineData(typeof(SweepRoomRetention), "meshstead.lifecycle.sweep-room-retention.v1")]
    [InlineData(typeof(SweepRoomChatRetention), "meshstead.lifecycle.sweep-room-chat-retention.v1")]
    [InlineData(typeof(RedactThreadRetentionBatch), "meshstead.chat.redact-thread-retention-batch.v1")]
    [InlineData(typeof(RollupProviderCalls), "meshstead.lifecycle.rollup-provider-calls.v1")]
    [InlineData(typeof(ReconcileOrphanedWorkspaces), "meshstead.lifecycle.reconcile-orphaned-workspaces.v1")]
    [InlineData(typeof(MemoryAdded), "meshstead.memory.added.v1")]
    [InlineData(typeof(Meshstead.Memories.ForgetExternalMemory), "meshstead.memory.forget-external.v1")]
    [InlineData(typeof(RequestDelivery), "meshstead.delivery.request.v1")]
    [InlineData(typeof(SendWebPush), "meshstead.delivery.web-push.v1")]
    [InlineData(typeof(SendChannelDelivery), "meshstead.delivery.channel.v1")]
    [InlineData(typeof(StartSubagentRun), "meshstead.subagent.start.v1")]
    [InlineData(typeof(RunSubagentStep), "meshstead.subagent.step.v1")]
    [InlineData(typeof(SubagentRunCompleted), "meshstead.subagent.completed.v1")]
    [InlineData(typeof(CheckSubagentRun), "meshstead.subagent.check.v1")]
    [InlineData(typeof(ResumeSubagentRun), "meshstead.subagent.resume.v1")]
    [InlineData(typeof(RequestBoardCardDelivery), "meshstead.boards.card-delivery.v1")]
    [InlineData(typeof(CheckOrgSpendAlert), "meshstead.cost.check-alert.v1")]
    [InlineData(typeof(SweepExpiredDevicePairingCodes), "meshstead.devices.sweep-expired-codes.v1")]
    [InlineData(typeof(OrgPersonalDevicesDisabled), "meshstead.devices.org-disabled.v1")]
    [InlineData(typeof(OrgDirectNodeWorkspacesDisabled), "meshstead.devices.org-direct-node-workspaces-disabled.v1")]
    [InlineData(typeof(OrgExternalNodeAgentsDisabled), "meshstead.devices.org-external-node-agents-disabled.v1")]
    [InlineData(typeof(RunExternalAgentTurn), "meshstead.turns.run-external-agent-turn.v1")]
    [InlineData(typeof(CleanupNodeWorkspace), "meshstead.workspaces.cleanup-node-workspace.v1")]
    [InlineData(typeof(OrgLanBridgesDisabled), "meshstead.devices.org-lan-bridges-disabled.v1")]
    [InlineData(typeof(OrgWorkspaceHostsDisabled), "meshstead.devices.org-workspace-hosts-disabled.v1")]
    [InlineData(typeof(OrgSshWorkspacesDisabled), "meshstead.workspaces.org-ssh-workspaces-disabled.v1")]
    [InlineData(typeof(OrgPersonalSshWorkspacesDisabled), "meshstead.workspaces.personal-ssh-workspaces-disabled.v1")]
    [InlineData(typeof(RunA2aAgentTurn), "meshstead.turns.run-a2a-agent-turn.v1")]
    [InlineData(typeof(UserDeviceRevoked), "meshstead.devices.revoked.v1")]
    [InlineData(typeof(AdminConfigRequestCreated), "meshstead.admin.config-request-created.v1")]
    [InlineData(typeof(AdminConfigRequestUpdated), "meshstead.admin.config-request-updated.v1")]
    [InlineData(typeof(MailCalConfigRequestCreated), "meshstead.mailcal.config-request-created.v1")]
    [InlineData(typeof(MailCalConfigRequestUpdated), "meshstead.mailcal.config-request-updated.v1")]
    [InlineData(typeof(EgressApprovalRequestCreated), "meshstead.egress.approval-request-created.v1")]
    [InlineData(typeof(EgressApprovalRequestUpdated), "meshstead.egress.approval-request-updated.v1")]
    [InlineData(typeof(Meshstead.Messages.Apps.DeleteAppBundles), "meshstead.apps.delete-bundles.v1")]
    [InlineData(typeof(Meshstead.Messages.Apps.DeleteAppFileBlob), "meshstead.apps.delete-file-blob.v1")]
    [InlineData(typeof(CardDeleted), "meshstead.board.card-deleted.v1")]
    [InlineData(typeof(RevokeUpstreamOAuthGrant), "meshstead.oauth.revoke-upstream.v1")]
    [InlineData(typeof(RunOllamaModelPull), "meshstead.providers.run-ollama-pull.v1")]
    // RunTurn keeps the name messages already queued under it carry (its default, the type's full name).
    [InlineData(typeof(RunTurn), "Meshstead.Turns.RunTurn")]
    public void new_messages_have_stable_names(Type type, string name) =>
        type.ToMessageTypeName().ShouldBe(name);

    [Fact]
    public void run_turn_carries_its_legacy_name_as_an_explicit_alias_not_as_a_default_that_a_rename_would_change()
    {
        // The name theory above reads the same string whether it is pinned or merely the type's current full name; only the
        // attribute keeps it when the type is renamed or moved, and a queued RunTurn is then stranded.
        typeof(RunTurn).GetCustomAttribute<MessageIdentityAttribute>().ShouldNotBeNull().Alias.ShouldBe("Meshstead.Turns.RunTurn");
    }

    [Fact]
    public void every_durable_message_type_carries_an_alias()
    {
        Assembly[] assemblies = [typeof(RunTurn).Assembly, typeof(Meshstead.Tools.ToolsModule).Assembly, typeof(IThreadMessage).Assembly, typeof(Program).Assembly];
        // Every local queue is durable (UseDurableLocalQueues), so every type a Wolverine message handler takes is stored
        // by name: the first parameter of Handle/HandleAsync on a static *Handler class, Wolverine's naming convention.
        // HTTP endpoints are not handlers by that convention, and neither is an ASP.NET AuthorizationHandler (not static).
        var handled = assemblies.SelectMany(a => a.GetTypes())
            .Where(t => t is { IsAbstract: true, IsSealed: true } && t.Name.EndsWith("Handler", StringComparison.Ordinal))
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static).Where(m => m.Name is "Handle" or "HandleAsync"))
            .Select(m => m.GetParameters()[0].ParameterType);
        var durable = assemblies.SelectMany(a => a.GetTypes())
            .Where(t => t is { IsAbstract: false, IsInterface: false })
            .Where(t => typeof(IThreadMessage).IsAssignableFrom(t) || t == typeof(ExecuteTool))
            .Concat(handled)
            .Distinct()
            .ToList();
        // The guard would pass on an empty list, or on one that never looked at the web assembly.
        durable.ShouldContain(typeof(DecideNext));
        durable.ShouldContain(typeof(CompactThread));
        durable.ShouldContain(typeof(ExecuteTool));
        durable.ShouldContain(typeof(ResumeTurn));
        durable.ShouldContain(typeof(ExpireApproval));
        durable.ShouldContain(typeof(Meshstead.Web.Chat.RoomPeopleChanged));
        durable.ShouldContain(typeof(BroadcastMessage));
        durable.ShouldContain(typeof(RedactMessage));
        durable.ShouldContain(typeof(Meshstead.Web.Chat.EngagementChanged));
        durable.ShouldNotContain(typeof(Meshstead.Web.Auth.OrgPersonRequirement));

        durable.ShouldContain(typeof(RunTurn));
        durable.ShouldContain(typeof(JobsTick));
        durable.ShouldContain(typeof(ClaimJob));
        durable.ShouldContain(typeof(RunJob));
        durable.ShouldContain(typeof(JobRunEnded));
        durable.ShouldContain(typeof(RunCheck));
        durable.ShouldContain(typeof(CheckDone));

        // RunTurn alone keeps its unversioned legacy name (run_turn_carries_its_legacy_name...); every other type is versioned.
        var missing = durable
            .Where(t => t.GetCustomAttribute<MessageIdentityAttribute>() is not { Alias: { } alias }
                        || (t == typeof(RunTurn)
                            ? alias != "Meshstead.Turns.RunTurn"
                            : !alias.StartsWith("meshstead.", StringComparison.Ordinal) || !alias.EndsWith(".v1", StringComparison.Ordinal)))
            .Select(t => t.FullName)
            .ToList();
        missing.ShouldBeEmpty("These durable message types need [MessageIdentity(\"meshstead.<area>.<name>.v1\")]");
    }
}
