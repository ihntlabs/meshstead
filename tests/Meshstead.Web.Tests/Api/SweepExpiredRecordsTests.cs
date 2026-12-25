using Marten;
using Meshstead.Channels;
using Meshstead.Egress;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Lifecycle;
using Microsoft.Extensions.DependencyInjection;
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
    }
}
