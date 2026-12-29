using Marten;
using Meshstead.Mcp;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Web.Lifecycle;
using Meshstead.WorkspaceBindings;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class ReconcileOrphanedWorkspacesTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task RunReconcileAsync(DateTimeOffset? occurrence = null) =>
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .SendMessageAndWaitAsync(new ReconcileOrphanedWorkspaces(occurrence ?? f.Clock.GetUtcNow()));

    [Fact]
    public async Task live_workspaces_are_never_tracked_or_deleted()
    {
        var now = f.Clock.GetUtcNow();
        var orgId = Guid.NewGuid();
        var activeRoomId = Guid.NewGuid();
        var archivedRoomId = Guid.NewGuid();
        var activePersonId = Guid.NewGuid();
        var disabledPersonId = Guid.NewGuid();
        var archivedAgentPersonId = Guid.NewGuid();
        var boundMissingRoomId = Guid.NewGuid();

        var activeRoomKey = WorkspaceKey.ForRoom(activeRoomId);
        var archivedRoomKey = WorkspaceKey.ForRoom(archivedRoomId);
        var legacyRoomKey = WorkspaceKey.ForRoom(activeRoomId, "jules");
        var activePersonKey = WorkspaceKey.ForPerson(activePersonId, "jules");
        var disabledPersonKey = WorkspaceKey.ForPerson(disabledPersonId, "jules");
        var archivedAgentPersonKey = WorkspaceKey.ForPerson(archivedAgentPersonId, "deleted-agent");
        var enabledMcpKey = WorkspaceKey.ForMcp(orgId, "my_stdio_tool");
        var disabledMcpKey = WorkspaceKey.ForMcp(orgId, "paused_stdio");
        var boundKey = WorkspaceKey.ForRoom(boundMissingRoomId);

        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        await using (var session = store.LightweightSession())
        {
            session.Store(new Room { Id = activeRoomId, OrgId = orgId, Kind = RoomKind.Shared, Name = "Active" });
            session.Store(new Room { Id = archivedRoomId, OrgId = orgId, Kind = RoomKind.Shared, Name = "Archived", ArchivedAt = now - TimeSpan.FromDays(10) });
            session.Store(new Person { Id = activePersonId, OrgId = orgId, DisplayName = "Active" });
            session.Store(new Person { Id = disabledPersonId, OrgId = orgId, DisplayName = "Disabled", DisabledAt = now - TimeSpan.FromDays(30) });
            session.Store(new Person { Id = archivedAgentPersonId, OrgId = orgId, DisplayName = "Living" });
            session.Store(new McpServer { Id = Guid.NewGuid(), OrgId = orgId, Slug = "my_stdio_tool", Name = "Enabled", Transport = McpTransportKind.Stdio, Enabled = true });
            session.Store(new McpServer { Id = Guid.NewGuid(), OrgId = orgId, Slug = "paused_stdio", Name = "Disabled", Transport = McpTransportKind.Stdio, Enabled = false });
            session.Store(new WorkspaceBinding
            {
                Id = Guid.NewGuid(),
                OrgId = orgId,
                WorkspaceKey = boundKey,
                TargetKind = WorkspaceTargetKind.NodeWorktree,
                OwnerPersonId = activePersonId,
                RoomId = boundMissingRoomId,
                DeviceId = Guid.NewGuid(),
                RootAlias = "repo",
                CreatedAt = now,
                UpdatedAt = now,
            });
            await session.SaveChangesAsync();
        }

        string[] liveKeys =
        [
            activeRoomKey,
            archivedRoomKey,
            legacyRoomKey,
            activePersonKey,
            disabledPersonKey,
            archivedAgentPersonKey,
            enabledMcpKey,
            disabledMcpKey,
            boundKey,
        ];
        foreach (var k in liveKeys)
            f.Sandbox.ExtraWorkspaces.Add(k);

        await RunReconcileAsync();
        f.Clock.Advance(TimeSpan.FromHours(72));
        await RunReconcileAsync();

        f.Sandbox.DeletedWorkspaces.ShouldBeEmpty();
        foreach (var k in liveKeys)
            f.Sandbox.ExtraWorkspaces.ShouldContain(k);

        await using var q = store.QuerySession();
        (await q.Query<OrphanedWorkspaceRecord>().ToListAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task unknown_workspaces_wait_for_grace_period_then_delete_and_prune()
    {
        var orgId = Guid.NewGuid();
        var deletingRoomId = Guid.NewGuid();
        var erasedPersonId = Guid.NewGuid();

        var missingRoomKey = WorkspaceKey.ForRoom(Guid.NewGuid());
        var deletingRoomKey = WorkspaceKey.ForRoom(deletingRoomId);
        var erasedPersonKey = WorkspaceKey.ForPerson(erasedPersonId, "jules");
        var missingPersonKey = WorkspaceKey.ForPerson(Guid.NewGuid(), "jules");
        var deletedMcpKey = WorkspaceKey.ForMcp(orgId, "gone_mcp");
        var httpMcpKey = WorkspaceKey.ForMcp(orgId, "http_only");
        var scratchKey = WorkspaceKey.ForScratch(Guid.NewGuid());

        var seedNow = f.Clock.GetUtcNow();
        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        await using (var session = store.LightweightSession())
        {
            session.Store(new Room { Id = deletingRoomId, OrgId = orgId, Kind = RoomKind.Shared, Name = "Deleting", DeletingAt = seedNow - TimeSpan.FromDays(3) });
            session.Store(new Person { Id = erasedPersonId, OrgId = orgId, DisplayName = Person.ErasedDisplayName, ErasedAt = seedNow - TimeSpan.FromDays(3) });
            session.Store(new McpServer { Id = Guid.NewGuid(), OrgId = orgId, Slug = "http_only", Name = "HTTP", Transport = McpTransportKind.Http, Enabled = true });
            await session.SaveChangesAsync();
        }

        string[] unknownKeys =
        [
            missingRoomKey,
            deletingRoomKey,
            erasedPersonKey,
            missingPersonKey,
            deletedMcpKey,
            httpMcpKey,
            scratchKey,
        ];
        foreach (var k in unknownKeys)
            f.Sandbox.ExtraWorkspaces.Add(k);

        // First sighting: tracked at wall-clock time, nothing deleted.
        var beforeFirst = f.Clock.GetUtcNow();
        await RunReconcileAsync();
        var afterFirst = f.Clock.GetUtcNow();
        f.Sandbox.DeletedWorkspaces.ShouldBeEmpty();
        DateTimeOffset recordedFirstSeen;
        await using (var q = store.QuerySession())
        {
            var records = await q.Query<OrphanedWorkspaceRecord>().ToListAsync();
            records.Select(r => r.Id).Order(StringComparer.Ordinal).ShouldBe(unknownKeys.Order(StringComparer.Ordinal));
            records.ShouldAllBe(r => r.FirstSeenUnknownAt >= beforeFirst && r.FirstSeenUnknownAt <= afterFirst);
            records.ShouldAllBe(r => r.LastSeenUnknownAt == r.FirstSeenUnknownAt && r.RemovalQueuedAt == null);
            recordedFirstSeen = records[0].FirstSeenUnknownAt;
        }

        // Just before grace period ends: LastSeenUnknownAt updated, still nothing deleted.
        f.Clock.Advance(ReconcileOrphanedWorkspacesHandler.GracePeriod - TimeSpan.FromMinutes(1));
        var beforeAlmost = f.Clock.GetUtcNow();
        await RunReconcileAsync();
        var afterAlmost = f.Clock.GetUtcNow();
        f.Sandbox.DeletedWorkspaces.ShouldBeEmpty();
        await using (var q = store.QuerySession())
        {
            var records = await q.Query<OrphanedWorkspaceRecord>().ToListAsync();
            records.ShouldAllBe(r => r.FirstSeenUnknownAt == recordedFirstSeen);
            records.ShouldAllBe(r => r.LastSeenUnknownAt >= beforeAlmost && r.LastSeenUnknownAt <= afterAlmost && r.RemovalQueuedAt == null);
        }

        // Past 48h grace period: RemoveWorkspace cascaded and deletes all unknown workspaces.
        f.Clock.Advance(TimeSpan.FromMinutes(2));
        await RunReconcileAsync();
        f.Sandbox.DeletedWorkspaces.Order(StringComparer.Ordinal).ShouldBe(unknownKeys.Order(StringComparer.Ordinal));
        f.Sandbox.ExtraWorkspaces.ShouldBeEmpty();

        // Next tick: records are pruned cleanly once absent from sandbox.
        f.Clock.Advance(TimeSpan.FromHours(1));
        await RunReconcileAsync();
        await using (var q = store.QuerySession())
            (await q.Query<OrphanedWorkspaceRecord>().ToListAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task backdated_occurrence_uses_wall_clock_time_and_does_not_shorten_grace_period()
    {
        var orphanKey = WorkspaceKey.ForRoom(Guid.NewGuid());
        f.Sandbox.ExtraWorkspaces.Add(orphanKey);

        var staleOccurrence = f.Clock.GetUtcNow() - TimeSpan.FromHours(72);
        var beforeFirst = f.Clock.GetUtcNow();
        await RunReconcileAsync(staleOccurrence);
        var afterFirst = f.Clock.GetUtcNow();

        f.Sandbox.DeletedWorkspaces.ShouldBeEmpty();
        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        await using (var q = store.QuerySession())
        {
            var rec = await q.LoadAsync<OrphanedWorkspaceRecord>(orphanKey);
            rec.ShouldNotBeNull();
            rec.FirstSeenUnknownAt.ShouldBeInRange(beforeFirst, afterFirst);
            rec.LastSeenUnknownAt.ShouldBe(rec.FirstSeenUnknownAt);
            rec.RemovalQueuedAt.ShouldBeNull();
        }

        // Even another tick carrying a far-future occurrence must respect the real wall clock.
        await RunReconcileAsync(f.Clock.GetUtcNow() + TimeSpan.FromHours(72));
        f.Sandbox.DeletedWorkspaces.ShouldBeEmpty();
        await using (var q = store.QuerySession())
        {
            var rec = await q.LoadAsync<OrphanedWorkspaceRecord>(orphanKey);
            rec.ShouldNotBeNull();
            rec.RemovalQueuedAt.ShouldBeNull();
        }
    }

    [Fact]
    public async Task requeue_cooldown_prevents_duplicates_within_25h_and_requeues_after_25h()
    {
        var firstQueuedAt = f.Clock.GetUtcNow();
        var firstSeenAt = firstQueuedAt - ReconcileOrphanedWorkspacesHandler.GracePeriod;
        var orphanKey = WorkspaceKey.ForRoom(Guid.NewGuid());

        f.Sandbox.ExtraWorkspaces.Add(orphanKey);
        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        await using (var session = store.LightweightSession())
        {
            session.Store(new OrphanedWorkspaceRecord
            {
                Id = orphanKey,
                FirstSeenUnknownAt = firstSeenAt,
                LastSeenUnknownAt = firstQueuedAt,
                RemovalQueuedAt = firstQueuedAt,
            });
            await session.SaveChangesAsync();
        }

        // 24h after last queue: still suppressed (strictly beyond WorkspaceRemoval.Retries of 24h11m).
        f.Clock.Advance(TimeSpan.FromHours(24));
        var beforeCooldownCheck = f.Clock.GetUtcNow();
        await RunReconcileAsync();
        var afterCooldownCheck = f.Clock.GetUtcNow();
        f.Sandbox.DeletedWorkspaces.ShouldBeEmpty();
        f.Sandbox.ExtraWorkspaces.ShouldContain(orphanKey);
        await using (var q = store.QuerySession())
        {
            var rec = await q.LoadAsync<OrphanedWorkspaceRecord>(orphanKey);
            rec.ShouldNotBeNull();
            rec.LastSeenUnknownAt.ShouldBeInRange(beforeCooldownCheck, afterCooldownCheck);
            rec.RemovalQueuedAt.ShouldBe(firstQueuedAt);
        }

        // Once >= 25h elapses: re-queued and deleted.
        f.Clock.Advance(TimeSpan.FromHours(1) + TimeSpan.FromMinutes(1));
        var beforeRequeue = f.Clock.GetUtcNow();
        await RunReconcileAsync();
        var afterRequeue = f.Clock.GetUtcNow();
        f.Sandbox.DeletedWorkspaces.ShouldBe([orphanKey]);
        f.Sandbox.ExtraWorkspaces.ShouldNotContain(orphanKey);
        await using (var q = store.QuerySession())
        {
            var rec = await q.LoadAsync<OrphanedWorkspaceRecord>(orphanKey);
            rec.ShouldNotBeNull();
            rec.RemovalQueuedAt.ShouldNotBeNull();
            rec.RemovalQueuedAt.Value.ShouldBeInRange(beforeRequeue, afterRequeue);
        }
    }

    [Fact]
    public async Task sandbox_down_or_older_protocol_is_noop_and_preserves_tracking_records()
    {
        var t0 = f.Clock.GetUtcNow();
        var trackedKey = WorkspaceKey.ForRoom(Guid.NewGuid());
        f.Sandbox.ExtraWorkspaces.Add(trackedKey);

        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        await using (var session = store.LightweightSession())
        {
            session.Store(new OrphanedWorkspaceRecord
            {
                Id = trackedKey,
                FirstSeenUnknownAt = t0 - TimeSpan.FromHours(60),
                LastSeenUnknownAt = t0 - TimeSpan.FromHours(24),
            });
            await session.SaveChangesAsync();
        }

        // Unreachable sandbox.
        f.Sandbox.Down = true;
        await RunReconcileAsync();
        f.Sandbox.DeletedWorkspaces.ShouldBeEmpty();
        await using (var q = store.QuerySession())
        {
            var rec = await q.LoadAsync<OrphanedWorkspaceRecord>(trackedKey);
            rec.ShouldNotBeNull();
            rec.FirstSeenUnknownAt.ShouldBe(t0 - TimeSpan.FromHours(60));
            rec.LastSeenUnknownAt.ShouldBe(t0 - TimeSpan.FromHours(24));
            rec.RemovalQueuedAt.ShouldBeNull();
        }

        // Older sandbox (protocol 11 -> ListWorkspacesAsync returns null).
        f.Sandbox.Down = false;
        f.Sandbox.Protocol = 11;
        f.Clock.Advance(TimeSpan.FromHours(1));
        await RunReconcileAsync();
        f.Sandbox.DeletedWorkspaces.ShouldBeEmpty();
        await using (var q = store.QuerySession())
        {
            var rec = await q.LoadAsync<OrphanedWorkspaceRecord>(trackedKey);
            rec.ShouldNotBeNull();
            rec.LastSeenUnknownAt.ShouldBe(t0 - TimeSpan.FromHours(24));
            rec.RemovalQueuedAt.ShouldBeNull();
        }
    }

    [Fact]
    public async Task tracked_unknown_workspace_that_disappears_on_its_own_is_pruned()
    {
        var leakedScratch = WorkspaceKey.ForScratch(Guid.NewGuid());
        f.Sandbox.ExtraWorkspaces.Add(leakedScratch);

        await RunReconcileAsync();
        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        await using (var q = store.QuerySession())
            (await q.LoadAsync<OrphanedWorkspaceRecord>(leakedScratch)).ShouldNotBeNull();

        // Scratch run finished / delayed retry succeeded on its own before grace period expired.
        f.Sandbox.ExtraWorkspaces.Remove(leakedScratch);
        f.Clock.Advance(TimeSpan.FromHours(1));
        await RunReconcileAsync();

        f.Sandbox.DeletedWorkspaces.ShouldBeEmpty();
        await using (var q = store.QuerySession())
            (await q.LoadAsync<OrphanedWorkspaceRecord>(leakedScratch)).ShouldBeNull();
    }

    [Fact]
    public async Task tracked_unknown_workspace_that_becomes_live_again_is_pruned_without_deleting()
    {
        var orgId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var key = WorkspaceKey.ForRoom(roomId);
        f.Sandbox.ExtraWorkspaces.Add(key);

        await RunReconcileAsync();
        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        await using (var q = store.QuerySession())
            (await q.LoadAsync<OrphanedWorkspaceRecord>(key)).ShouldNotBeNull();

        // Workspace gains a WorkspaceBinding before grace expires.
        var now = f.Clock.GetUtcNow();
        await using (var session = store.LightweightSession())
        {
            session.Store(new WorkspaceBinding
            {
                Id = Guid.NewGuid(),
                OrgId = orgId,
                WorkspaceKey = key,
                TargetKind = WorkspaceTargetKind.NodeWorktree,
                OwnerPersonId = Guid.NewGuid(),
                RoomId = roomId,
                DeviceId = Guid.NewGuid(),
                RootAlias = "repo",
                CreatedAt = now,
                UpdatedAt = now,
            });
            await session.SaveChangesAsync();
        }

        f.Clock.Advance(TimeSpan.FromHours(72));
        await RunReconcileAsync();

        f.Sandbox.DeletedWorkspaces.ShouldBeEmpty();
        f.Sandbox.ExtraWorkspaces.ShouldContain(key);
        await using (var q = store.QuerySession())
            (await q.LoadAsync<OrphanedWorkspaceRecord>(key)).ShouldBeNull();
    }
}
