using Meshstead.Agents;
using Meshstead.Channels;
using Meshstead.Connections;
using Meshstead.Egress;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Rooms;
using Meshstead.Tools;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class SweepExpiredRecordsTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task sweep_deletes_expired_operational_records_and_keeps_active_ones()
    {
        var now = f.Clock.GetUtcNow();
        var orgId = Guid.NewGuid();
        var personId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var threadId = Guid.NewGuid();

        var oldDeliveryId = Guid.NewGuid();
        var freshDeliveryId = Guid.NewGuid();
        var expiredActionId = $"expired-{Guid.NewGuid():N}";
        var activeActionId = $"active-{Guid.NewGuid():N}";
        var oldEgressReqId = Guid.NewGuid();
        var pendingEgressReqId = Guid.NewGuid();
        var expiredGrantId = Guid.NewGuid();
        var permanentGrantId = Guid.NewGuid();
        var oldWatchId = $"ws:{Guid.NewGuid():N}";
        var activeWatchId = $"ws:{Guid.NewGuid():N}";
        var oldUsedInviteId = $"inv-used-{Guid.NewGuid():N}";
        var oldExpiredInviteId = $"inv-exp-{Guid.NewGuid():N}";
        var freshInviteId = $"inv-fresh-{Guid.NewGuid():N}";
        var oldLinkCodeId = $"lc-old-{Guid.NewGuid():N}";
        var freshLinkCodeId = $"lc-fresh-{Guid.NewGuid():N}";
        var oldEmailTokenId = $"et-old-{Guid.NewGuid():N}";
        var freshEmailTokenId = $"et-fresh-{Guid.NewGuid():N}";
        var expiredTurnLeaseId = Guid.NewGuid();
        var freshTurnLeaseId = Guid.NewGuid();

        using var revScope = f.Host.Services.CreateScope();
        var revStore = revScope.ServiceProvider.GetRequiredService<OAuthRevocationStore>();
        var expiredRev = revStore.Prepare(
            new OrgId(orgId),
            "google",
            OAuthRevocationProtocol.Rfc7009,
            "https://oauth2.googleapis.com/revoke",
            useGuardedTransport: false,
            new PendingOAuthRevocationPayload(RefreshToken: "rt-expired-sweep"),
            now - TimeSpan.FromDays(8))!;
        var freshRev = revStore.Prepare(
            new OrgId(orgId),
            "google",
            OAuthRevocationProtocol.Rfc7009,
            "https://oauth2.googleapis.com/revoke",
            useGuardedTransport: false,
            new PendingOAuthRevocationPayload(RefreshToken: "rt-fresh-sweep"),
            now - TimeSpan.FromDays(2))!;

        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        await using (var session = store.LightweightSession())
        {
            session.Store(new Meshstead.Delivery.Delivery
            {
                Id = oldDeliveryId, OrgId = orgId, PersonId = personId, RoomId = roomId, ThreadId = threadId,
                SourceKey = "old", CreatedAt = now - TimeSpan.FromDays(31),
            });
            session.Store(new Meshstead.Delivery.Delivery
            {
                Id = freshDeliveryId, OrgId = orgId, PersonId = personId, RoomId = roomId, ThreadId = threadId,
                SourceKey = "fresh", CreatedAt = now - TimeSpan.FromDays(5),
            });
            session.Store(new ChannelApprovalAction
            {
                Id = expiredActionId, OrgId = orgId, PersonId = personId, RoomId = roomId, ThreadId = threadId,
                ExpiresAt = now - TimeSpan.FromMinutes(1),
            });
            session.Store(new ChannelApprovalAction
            {
                Id = activeActionId, OrgId = orgId, PersonId = personId, RoomId = roomId, ThreadId = threadId,
                ExpiresAt = now + TimeSpan.FromMinutes(30),
            });
            session.Store(new EgressApprovalRequest
            {
                Id = oldEgressReqId, OrgId = orgId, RoomId = roomId, ThreadId = threadId,
                Status = EgressApprovalStatus.Denied,
                CreatedAt = now - TimeSpan.FromDays(95),
                DecidedAt = now - TimeSpan.FromDays(91),
            });
            session.Store(new EgressApprovalRequest
            {
                Id = pendingEgressReqId, OrgId = orgId, RoomId = roomId, ThreadId = threadId,
                Status = EgressApprovalStatus.Pending,
                CreatedAt = now - TimeSpan.FromDays(120),
            });
            session.Store(new WorkspaceEgressGrant
            {
                Id = expiredGrantId, OrgId = orgId, WorkspaceKey = "r-1", HostPattern = "a.test",
                Scope = WorkspaceEgressGrantScope.Temporary,
                GrantedAt = now - TimeSpan.FromDays(3),
                ExpiresAt = now - TimeSpan.FromDays(2),
            });
            session.Store(new WorkspaceEgressGrant
            {
                Id = permanentGrantId, OrgId = orgId, WorkspaceKey = "r-1", HostPattern = "b.test",
                Scope = WorkspaceEgressGrantScope.Workspace,
                GrantedAt = now - TimeSpan.FromDays(300),
                ExpiresAt = null,
            });
            session.Store(new BackgroundProcessWatch
            {
                Id = oldWatchId, OrgId = orgId, RoomId = roomId, ThreadId = threadId,
                Status = BackgroundProcessWatchStatus.Completed,
                StartedAt = now - TimeSpan.FromDays(9),
                CompletedAt = now - TimeSpan.FromDays(8),
            });
            session.Store(new BackgroundProcessWatch
            {
                Id = activeWatchId, OrgId = orgId, RoomId = roomId, ThreadId = threadId,
                Status = BackgroundProcessWatchStatus.Watching,
                StartedAt = now - TimeSpan.FromDays(10),
            });
            session.Store(new Invite
            {
                Id = oldUsedInviteId, PersonId = personId,
                ExpiresAt = now + TimeSpan.FromDays(2),
                UsedAt = now - TimeSpan.FromDays(31),
            });
            session.Store(new Invite
            {
                Id = oldExpiredInviteId, PersonId = personId,
                ExpiresAt = now - TimeSpan.FromDays(31),
            });
            session.Store(new Invite
            {
                Id = freshInviteId, PersonId = personId,
                ExpiresAt = now + TimeSpan.FromHours(24),
            });
            session.Store(new ChannelLinkCode
            {
                Id = oldLinkCodeId, OrgId = orgId, PersonId = personId, ChannelId = "telegram",
                CreatedAt = now - TimeSpan.FromDays(32),
                ExpiresAt = now - TimeSpan.FromDays(31),
            });
            session.Store(new ChannelLinkCode
            {
                Id = freshLinkCodeId, OrgId = orgId, PersonId = personId, ChannelId = "telegram",
                CreatedAt = now,
                ExpiresAt = now + TimeSpan.FromMinutes(10),
            });
            session.Store(new EmailVerificationToken
            {
                Id = oldEmailTokenId, OrgId = orgId, PersonId = personId, Email = "a@test.local",
                CreatedAt = now - TimeSpan.FromDays(32),
                ExpiresAt = now - TimeSpan.FromDays(31),
            });
            session.Store(new EmailVerificationToken
            {
                Id = freshEmailTokenId, OrgId = orgId, PersonId = personId, Email = "a@test.local",
                CreatedAt = now,
                ExpiresAt = now + TimeSpan.FromHours(24),
            });
            session.Store(new TurnLeaseRecord
            {
                Id = expiredTurnLeaseId,
                ThreadId = threadId,
                LastActivityAt = now - TimeSpan.FromHours(25),
                UpdatedAt = now - TimeSpan.FromHours(25),
            });
            session.Store(new TurnLeaseRecord
            {
                Id = freshTurnLeaseId,
                ThreadId = threadId,
                LastActivityAt = now - TimeSpan.FromMinutes(5),
                UpdatedAt = now - TimeSpan.FromMinutes(5),
            });
            expiredRev.Execute(session);
            freshRev.Execute(session);
            await session.SaveChangesAsync();
        }

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .SendMessageAndWaitAsync(new SweepExpiredRecords(now));

        await using var q = store.QuerySession();
        (await q.LoadAsync<Meshstead.Delivery.Delivery>(oldDeliveryId)).ShouldBeNull();
        (await q.LoadAsync<Meshstead.Delivery.Delivery>(freshDeliveryId)).ShouldNotBeNull();
        (await q.LoadAsync<ChannelApprovalAction>(expiredActionId)).ShouldBeNull();
        (await q.LoadAsync<ChannelApprovalAction>(activeActionId)).ShouldNotBeNull();
        (await q.LoadAsync<EgressApprovalRequest>(oldEgressReqId)).ShouldBeNull();
        (await q.LoadAsync<EgressApprovalRequest>(pendingEgressReqId)).ShouldNotBeNull();
        (await q.LoadAsync<WorkspaceEgressGrant>(expiredGrantId)).ShouldBeNull();
        (await q.LoadAsync<WorkspaceEgressGrant>(permanentGrantId)).ShouldNotBeNull();
        (await q.LoadAsync<BackgroundProcessWatch>(oldWatchId)).ShouldBeNull();
        (await q.LoadAsync<BackgroundProcessWatch>(activeWatchId)).ShouldNotBeNull();
        (await q.LoadAsync<Invite>(oldUsedInviteId)).ShouldBeNull();
        (await q.LoadAsync<Invite>(oldExpiredInviteId)).ShouldBeNull();
        (await q.LoadAsync<Invite>(freshInviteId)).ShouldNotBeNull();
        (await q.LoadAsync<ChannelLinkCode>(oldLinkCodeId)).ShouldBeNull();
        (await q.LoadAsync<ChannelLinkCode>(freshLinkCodeId)).ShouldNotBeNull();
        (await q.LoadAsync<EmailVerificationToken>(oldEmailTokenId)).ShouldBeNull();
        (await q.LoadAsync<EmailVerificationToken>(freshEmailTokenId)).ShouldNotBeNull();
        (await q.LoadAsync<TurnLeaseRecord>(expiredTurnLeaseId)).ShouldBeNull();
        (await q.LoadAsync<TurnLeaseRecord>(freshTurnLeaseId)).ShouldNotBeNull();
        (await q.LoadAsync<PendingOAuthRevocation>(expiredRev.Record.Id)).ShouldBeNull();
        (await q.LoadAsync<SecretBlob>(expiredRev.Blob.Id)).ShouldBeNull();
        (await q.LoadAsync<PendingOAuthRevocation>(freshRev.Record.Id)).ShouldNotBeNull();
        (await q.LoadAsync<SecretBlob>(freshRev.Blob.Id)).ShouldNotBeNull();
    }

    [Fact]
    public async Task sweep_respects_per_org_tool_output_retention_days_and_zero_indefinite_keep()
    {
        var now = f.Clock.GetUtcNow();
        var org7 = new Organization { Id = Guid.NewGuid(), Name = "SevenDayOrg", ToolOutputRetentionDays = 7 };
        var org90 = new Organization { Id = Guid.NewGuid(), Name = "NinetyDayOrg", ToolOutputRetentionDays = 90 };
        var orgIndefinite = new Organization { Id = Guid.NewGuid(), Name = "KeepUntilDeleteOrg", ToolOutputRetentionDays = 0 };
        var orgDefault = new Organization { Id = Guid.NewGuid(), Name = "DefaultOrg", ToolOutputRetentionDays = null };
        var orphanOrgId = Guid.NewGuid();

        static Artifact MakeArtifact(string id, Guid orgId, DateTimeOffset createdAt) => new()
        {
            Id = id,
            OrgId = orgId,
            Kind = Artifact.ToolResult,
            Name = "terminal",
            Scope = $"org:{orgId}",
            Text = "payload",
            Length = 7,
            CreatedInTurn = Guid.NewGuid(),
            CreatedAt = createdAt,
        };

        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        await using (var session = store.LightweightSession())
        {
            session.Store(org7, org90, orgIndefinite, orgDefault);
            session.Store(
                MakeArtifact("org7-expired", org7.Id, now - TimeSpan.FromDays(8)),
                MakeArtifact("org7-fresh", org7.Id, now - TimeSpan.FromDays(5)),
                MakeArtifact("org90-active", org90.Id, now - TimeSpan.FromDays(45)),
                MakeArtifact("org90-expired", org90.Id, now - TimeSpan.FromDays(91)),
                MakeArtifact("org0-ancient", orgIndefinite.Id, now - TimeSpan.FromDays(400)),
                MakeArtifact("default-expired", orgDefault.Id, now - TimeSpan.FromDays(31)),
                MakeArtifact("default-fresh", orgDefault.Id, now - TimeSpan.FromDays(20)),
                MakeArtifact("orphan-expired", orphanOrgId, now - TimeSpan.FromDays(31)),
                MakeArtifact("orphan-fresh", orphanOrgId, now - TimeSpan.FromDays(10)));
            await session.SaveChangesAsync();
        }

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .SendMessageAndWaitAsync(new SweepExpiredRecords(now));

        var remainingIds = (await f.AllArtifactsAsync()).Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
        remainingIds.ShouldContain("org7-fresh");
        remainingIds.ShouldNotContain("org7-expired");
        remainingIds.ShouldContain("org90-active");
        remainingIds.ShouldNotContain("org90-expired");
        remainingIds.ShouldContain("org0-ancient");
        remainingIds.ShouldContain("default-fresh");
        remainingIds.ShouldNotContain("default-expired");
        remainingIds.ShouldContain("orphan-fresh");
        remainingIds.ShouldNotContain("orphan-expired");
    }

    [Fact]
    public async Task sweep_keeps_audit_rows_by_default_and_prunes_only_orgs_with_audit_retention_set()
    {
        var now = f.Clock.GetUtcNow();
        var actor = Guid.NewGuid();
        var roomId = Guid.NewGuid();

        var orgDefault = new Organization { Id = Guid.NewGuid(), Name = "DefaultKeepAuditOrg", AuditRetentionDays = null };
        var orgZero = new Organization { Id = Guid.NewGuid(), Name = "ExplicitKeepAuditOrg", AuditRetentionDays = 0 };
        var org90 = new Organization { Id = Guid.NewGuid(), Name = "Prune90AuditOrg", AuditRetentionDays = 90 };

        var oldAt = now - TimeSpan.FromDays(95);
        var freshAt = now - TimeSpan.FromDays(30);

        var defaultOrgAudit = OrgAudit.Of(orgDefault.Id, OrgAuditKind.OrgRenamed, actor, oldAt);
        var zeroOrgAudit = OrgAudit.Of(orgZero.Id, OrgAuditKind.OrgRenamed, actor, oldAt);
        var zeroRoomAudit = new RoomAudit { Id = Guid.NewGuid(), OrgId = orgZero.Id, RoomId = roomId, Kind = RoomEventKind.Created, Actor = actor, At = oldAt };
        var zeroAgentAudit = AgentAudit.Of(orgZero.Id, "jules", AgentAuditKind.Created, actor, oldAt);
        var zeroDestAudit = DestinationAudit.Of(orgZero.Id, DestinationAuditKind.Allowed, actor, "api.internal", 443, oldAt);

        var prunedOrgAudit = OrgAudit.Of(org90.Id, OrgAuditKind.OrgRenamed, actor, oldAt);
        var prunedRoomAudit = new RoomAudit { Id = Guid.NewGuid(), OrgId = org90.Id, RoomId = roomId, Kind = RoomEventKind.Created, Actor = actor, At = oldAt };
        var prunedAgentAudit = AgentAudit.Of(org90.Id, "jules", AgentAuditKind.Created, actor, oldAt);
        var prunedDestAudit = DestinationAudit.Of(org90.Id, DestinationAuditKind.Allowed, actor, "old.internal", 443, oldAt);

        var freshOrgAudit = OrgAudit.Of(org90.Id, OrgAuditKind.OrgRenamed, actor, freshAt);
        var freshRoomAudit = new RoomAudit { Id = Guid.NewGuid(), OrgId = org90.Id, RoomId = roomId, Kind = RoomEventKind.Renamed, Actor = actor, At = freshAt };
        var freshAgentAudit = AgentAudit.Of(org90.Id, "jules", AgentAuditKind.Updated, actor, freshAt);
        var freshDestAudit = DestinationAudit.Of(org90.Id, DestinationAuditKind.Allowed, actor, "new.internal", 443, freshAt);

        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        await using (var session = store.LightweightSession())
        {
            session.Store(orgDefault, orgZero, org90);
            session.Store(defaultOrgAudit, zeroOrgAudit, prunedOrgAudit, freshOrgAudit);
            session.Store(zeroRoomAudit, prunedRoomAudit, freshRoomAudit);
            session.Store(zeroAgentAudit, prunedAgentAudit, freshAgentAudit);
            session.Store(zeroDestAudit, prunedDestAudit, freshDestAudit);
            await session.SaveChangesAsync();
        }

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .SendMessageAndWaitAsync(new SweepExpiredRecords(now));

        await using var q = store.QuerySession();
        // Default (null) and explicit 0 orgs keep all audit rows indefinitely
        (await q.LoadAsync<OrgAudit>(defaultOrgAudit.Id)).ShouldNotBeNull();
        (await q.LoadAsync<OrgAudit>(zeroOrgAudit.Id)).ShouldNotBeNull();
        (await q.LoadAsync<RoomAudit>(zeroRoomAudit.Id)).ShouldNotBeNull();
        (await q.LoadAsync<AgentAudit>(zeroAgentAudit.Id)).ShouldNotBeNull();
        (await q.LoadAsync<DestinationAudit>(zeroDestAudit.Id)).ShouldNotBeNull();

        // Org with 90-day retention prunes >90d rows across all 4 audit families
        (await q.LoadAsync<OrgAudit>(prunedOrgAudit.Id)).ShouldBeNull();
        (await q.LoadAsync<RoomAudit>(prunedRoomAudit.Id)).ShouldBeNull();
        (await q.LoadAsync<AgentAudit>(prunedAgentAudit.Id)).ShouldBeNull();
        (await q.LoadAsync<DestinationAudit>(prunedDestAudit.Id)).ShouldBeNull();

        // Org with 90-day retention keeps fresh rows
        (await q.LoadAsync<OrgAudit>(freshOrgAudit.Id)).ShouldNotBeNull();
        (await q.LoadAsync<RoomAudit>(freshRoomAudit.Id)).ShouldNotBeNull();
        (await q.LoadAsync<AgentAudit>(freshAgentAudit.Id)).ShouldNotBeNull();
        (await q.LoadAsync<DestinationAudit>(freshDestAudit.Id)).ShouldNotBeNull();
    }

    [Fact]
    public async Task sweep_prunes_ollama_model_pulls_and_ollama_audit_kinds_at_boundaries()
    {
        // Truncate to whole seconds so exact-boundary comparisons cannot flip when Postgres
        // rounds 100ns JSONB ticks to 1us while Npgsql truncates the DateTimeOffset parameter.
        var rawNow = f.Clock.GetUtcNow();
        var now = new DateTimeOffset(rawNow.Year, rawNow.Month, rawNow.Day, rawNow.Hour, rawNow.Minute, rawNow.Second, TimeSpan.Zero);
        var orgId = Guid.NewGuid();
        var actor = Guid.NewGuid();
        var org = new Organization { Id = orgId, Name = "OllamaSweepOrg", AuditRetentionDays = 30 };

        static OllamaModelPull MakePull(Guid orgId, Guid actor, string model, OllamaModelPullStatus status, DateTimeOffset updatedAt)
        {
            var id = Guid.NewGuid();
            var isActive = status is OllamaModelPullStatus.Queued or OllamaModelPullStatus.Running;
            return new OllamaModelPull
            {
                Id = id,
                OrgId = orgId,
                ProviderName = "ollama",
                ModelName = model,
                ActiveKey = isActive
                    ? OllamaModelPull.LiveActiveKey("ollama", model)
                    : OllamaModelPull.TerminalActiveKey("ollama", model, id),
                Status = status,
                Phase = status.ToString(),
                RequestedBy = actor,
                StartedAt = updatedAt - TimeSpan.FromMinutes(1),
                UpdatedAt = updatedAt,
                CompletedAt = isActive ? null : updatedAt,
            };
        }

        var terminalExpired = MakePull(orgId, actor, "m-term-exp:latest", OllamaModelPullStatus.Succeeded, now - TimeSpan.FromDays(7));
        var terminalFailedExpired = MakePull(orgId, actor, "m-fail-exp:latest", OllamaModelPullStatus.Failed, now - TimeSpan.FromDays(8));
        var terminalFresh = MakePull(orgId, actor, "m-term-fresh:latest", OllamaModelPullStatus.Cancelled, now - TimeSpan.FromDays(7) + TimeSpan.FromMinutes(1));
        var activeQueuedExpired = MakePull(orgId, actor, "m-q-exp:latest", OllamaModelPullStatus.Queued, now - TimeSpan.FromHours(6));
        var activeRunningExpired = MakePull(orgId, actor, "m-r-exp:latest", OllamaModelPullStatus.Running, now - TimeSpan.FromHours(6) - TimeSpan.FromMinutes(5));
        var activeRunningFresh = MakePull(orgId, actor, "m-r-fresh:latest", OllamaModelPullStatus.Running, now - TimeSpan.FromHours(6) + TimeSpan.FromMinutes(1));

        var oldAt = now - TimeSpan.FromDays(31);
        var freshAt = now - TimeSpan.FromDays(10);
        var oldStarted = OrgAudit.Of(orgId, OrgAuditKind.OllamaModelPullStarted, actor, oldAt);
        var oldCancelled = OrgAudit.Of(orgId, OrgAuditKind.OllamaModelPullCancelled, actor, oldAt);
        var oldRemoved = OrgAudit.Of(orgId, OrgAuditKind.OllamaModelRemoved, actor, oldAt);
        var freshStarted = OrgAudit.Of(orgId, OrgAuditKind.OllamaModelPullStarted, actor, freshAt);
        var freshCancelled = OrgAudit.Of(orgId, OrgAuditKind.OllamaModelPullCancelled, actor, freshAt);
        var freshRemoved = OrgAudit.Of(orgId, OrgAuditKind.OllamaModelRemoved, actor, freshAt);

        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        await using (var session = store.LightweightSession())
        {
            session.Store(org);
            session.Store(
                terminalExpired,
                terminalFailedExpired,
                terminalFresh,
                activeQueuedExpired,
                activeRunningExpired,
                activeRunningFresh);
            session.Store(oldStarted, oldCancelled, oldRemoved, freshStarted, freshCancelled, freshRemoved);
            await session.SaveChangesAsync();
        }

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .SendMessageAndWaitAsync(new SweepExpiredRecords(now));

        await using var q = store.QuerySession();
        (await q.LoadAsync<OllamaModelPull>(terminalExpired.Id)).ShouldBeNull();
        (await q.LoadAsync<OllamaModelPull>(terminalFailedExpired.Id)).ShouldBeNull();
        (await q.LoadAsync<OllamaModelPull>(terminalFresh.Id)).ShouldNotBeNull();
        (await q.LoadAsync<OllamaModelPull>(activeQueuedExpired.Id)).ShouldBeNull();
        (await q.LoadAsync<OllamaModelPull>(activeRunningExpired.Id)).ShouldBeNull();
        (await q.LoadAsync<OllamaModelPull>(activeRunningFresh.Id)).ShouldNotBeNull();

        (await q.LoadAsync<OrgAudit>(oldStarted.Id)).ShouldBeNull();
        (await q.LoadAsync<OrgAudit>(oldCancelled.Id)).ShouldBeNull();
        (await q.LoadAsync<OrgAudit>(oldRemoved.Id)).ShouldBeNull();
        (await q.LoadAsync<OrgAudit>(freshStarted.Id)).ShouldNotBeNull();
        (await q.LoadAsync<OrgAudit>(freshCancelled.Id)).ShouldNotBeNull();
        (await q.LoadAsync<OrgAudit>(freshRemoved.Id)).ShouldNotBeNull();
    }
}
