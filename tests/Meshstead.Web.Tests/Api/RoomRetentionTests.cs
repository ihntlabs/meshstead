using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Meshstead.Artifacts;
using Meshstead.Boards;
using Meshstead.Channels;
using Meshstead.Config;
using Meshstead.Egress;
using Meshstead.MailCalendar;
using Meshstead.Mcp;
using Meshstead.Memories;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Subagents;
using Meshstead.Tools;
using Meshstead.Vault;
using Meshstead.Web.Admin;
using Meshstead.Web.Chat;
using Meshstead.Web.Lifecycle;
using Npgsql;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class RoomRetentionTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);

    private sealed record OrgSetup(Guid OrgId, Guid Admin, Guid Owner, Guid Member, Guid Outsider, Guid Shared, Guid Direct, Guid Private);

    private async Task<OrgSetup> SetupOrgAsync()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var orgId = await f.OrgOfAsync(admin);
        var owner = (await f.AddPersonAsync(admin, "Owner")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        var outsider = (await f.AddPersonAsync(admin, "Outsider")).PersonId;
        await f.CreateAgentAsync(admin);
        var shared = await f.CreateSharedRoomAsync(owner, "Team Room", [member], ["jules"]);
        var priv = await f.PrivateRoomAsync(owner);

        var dmRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(owner);
            s.Post.Url($"/api/people/{member}/direct-room");
            s.StatusCodeShouldBe(200);
        });
        var direct = (await dmRes.ReadAsJsonAsync<RoomCreated>())!.RoomId;

        return new OrgSetup(orgId, admin, owner, member, outsider, shared, direct, priv);
    }

    private sealed record RoomCreated(Guid RoomId);

    private async Task<(int Status, string? Title)> PutRetentionAsync(Guid caller, Guid roomId, object body)
    {
        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(caller);
            s.Put.Json(body).ToUrl($"/api/rooms/{roomId}/retention");
            s.IgnoreStatusCode();
        });
        var status = res.Context.Response.StatusCode;
        var text = await res.ReadAsTextAsync();
        string? title = null;
        if (text.StartsWith('{'))
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("title", out var t))
                title = t.GetString();
        }
        return (status, title);
    }

    private async Task<List<(string Type, string DataJson)>> ReadRawStreamEventsAsync(Guid streamId)
    {
        var schema = f.Host.DocumentStore().Options.Events.DatabaseSchemaName;
        var rows = new List<(string Type, string DataJson)>();
        await using var connection = new NpgsqlConnection(f.ConnectionString);
        await connection.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            $"SELECT type, data::text FROM {schema}.mt_events WHERE stream_id = @s ORDER BY version",
            connection);
        cmd.Parameters.AddWithValue("s", streamId);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            rows.Add((reader.GetString(0), reader.GetString(1)));
        return rows;
    }

    private sealed class StubExternalMemoryServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        public string BaseUrl { get; }
        public System.Collections.Concurrent.ConcurrentBag<string> DeletedPaths { get; } = [];

        private StubExternalMemoryServer(WebApplication app, string baseUrl)
        {
            _app = app;
            BaseUrl = baseUrl;
        }

        public static async Task<StubExternalMemoryServer> StartAsync()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();

            var baseUrl = $"http://127.0.0.1:{port}";
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls(baseUrl);
            var app = builder.Build();
            var server = new StubExternalMemoryServer(app, baseUrl);

            app.MapDelete("/{**path}", ctx =>
            {
                server.DeletedPaths.Add(ctx.Request.Path.Value ?? "");
                ctx.Response.StatusCode = 200;
                return Task.CompletedTask;
            });

            await app.StartAsync();
            return server;
        }

        public async ValueTask DisposeAsync() => await _app.DisposeAsync();
    }

    private async Task<IArtifactFileStore> PutBlobAsync(Guid threadId, string blobId, string content)
    {
        var files = f.Host.Services.GetRequiredService<IArtifactFileStore>();
        var bytes = System.Text.Encoding.UTF8.GetBytes(content);
        await using var ms = new MemoryStream(bytes);
        await files.WriteAsync(threadId, blobId, ms, bytes.Length, CancellationToken.None);
        return files;
    }

    private async Task BackdateThreadsAsync(DateTimeOffset at, params Guid[] threadIds)
    {
        if (threadIds.Length == 0) return;
        await using var s = f.Host.DocumentStore().LightweightSession();
        foreach (var tid in threadIds)
        {
            var t = await s.LoadAsync<ConversationThread>(tid);
            if (t is null) continue;
            t.StartedAt = at;
            s.Store(t);
        }
        await s.SaveChangesAsync();
    }

    private async Task<bool> BlobExistsAsync(IArtifactFileStore files, Guid threadId, string blobId)
    {
        await using var stream = await files.OpenReadAsync(threadId, blobId, CancellationToken.None);
        return stream is not null;
    }

    [Fact]
    public async Task authority_wall1_bounds_and_audit_notice_rules_hold_across_all_room_kinds()
    {
        var org = await SetupOrgAsync();

        // Bounds validation on allowed caller.
        (await PutRetentionAsync(org.Owner, org.Shared, new { days = -1 })).ShouldBe((400, SetRoomRetentionEndpoint.InvalidRetentionMessage));
        (await PutRetentionAsync(org.Owner, org.Shared, new { days = 3651 })).ShouldBe((400, SetRoomRetentionEndpoint.InvalidRetentionMessage));
        (await PutRetentionAsync(org.Owner, org.Shared, new { })).ShouldBe((400, SetRoomRetentionEndpoint.InvalidRetentionMessage));

        // Shared: member 403, outsider 404, owner 204, non-member admin 204.
        (await PutRetentionAsync(org.Member, org.Shared, new { days = -1 })).Status.ShouldBe(403);
        (await PutRetentionAsync(org.Outsider, org.Shared, new { days = -1 })).Status.ShouldBe(404);
        (await PutRetentionAsync(org.Owner, org.Shared, new { days = 30 })).ShouldBe((204, null));

        // No-op repeat writes nothing extra.
        await using (var q = f.Query())
        {
            (await q.Query<RoomAudit>().CountAsync(a => a.RoomId == org.Shared && a.Kind == RoomEventKind.RetentionChanged)).ShouldBe(1);
            var notice = (await q.Query<RoomNotice>().Where(n => n.RoomId == org.Shared && n.Kind == RoomEventKind.RetentionChanged).ToListAsync()).ShouldHaveSingleItem();
            notice.RetentionDays.ShouldBe(30);
        }
        var noOpTracked = await f.Host.TrackActivity().Timeout(Wait).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            (await PutRetentionAsync(org.Owner, org.Shared, new { days = 30 })).Status.ShouldBe(204);
        }));
        noOpTracked.Sent.MessagesOf<LifecycleNotice>().ShouldBeEmpty();
        await using (var q = f.Query())
            (await q.Query<RoomAudit>().CountAsync(a => a.RoomId == org.Shared && a.Kind == RoomEventKind.RetentionChanged)).ShouldBe(1);

        // Non-member org admin can manage Shared room.
        (await PutRetentionAsync(org.Admin, org.Shared, new { days = 3650 })).Status.ShouldBe(204);
        (await PutRetentionAsync(org.Owner, org.Shared, new { days = 1 })).Status.ShouldBe(204);

        // Direct: both participants 204; non-participant admin and outsider 404; notice written, ZERO audit rows.
        (await PutRetentionAsync(org.Admin, org.Direct, new { days = 14 })).Status.ShouldBe(404);
        (await PutRetentionAsync(org.Outsider, org.Direct, new { days = 14 })).Status.ShouldBe(404);
        (await PutRetentionAsync(org.Member, org.Direct, new { days = 14 })).Status.ShouldBe(204);
        (await PutRetentionAsync(org.Owner, org.Direct, new { days = 7 })).Status.ShouldBe(204);
        await using (var q = f.Query())
        {
            (await q.Query<RoomAudit>().CountAsync(a => a.RoomId == org.Direct)).ShouldBe(0);
            var dmNotices = await q.Query<RoomNotice>().Where(n => n.RoomId == org.Direct && n.Kind == RoomEventKind.RetentionChanged).ToListAsync();
            dmNotices.Select(n => n.RetentionDays).ShouldBe([14, 7], ignoreOrder: true);
        }

        // Private: owner 204; admin and outsider 404; ZERO audit rows and ZERO notice rows.
        (await PutRetentionAsync(org.Admin, org.Private, new { days = 10 })).Status.ShouldBe(404);
        (await PutRetentionAsync(org.Outsider, org.Private, new { days = 10 })).Status.ShouldBe(404);
        (await PutRetentionAsync(org.Owner, org.Private, new { days = 10 })).Status.ShouldBe(204);
        await using (var q = f.Query())
        {
            (await q.Query<RoomAudit>().CountAsync(a => a.RoomId == org.Private)).ShouldBe(0);
            (await q.Query<RoomNotice>().CountAsync(n => n.RoomId == org.Private)).ShouldBe(0);
        }

        // Views expose ChatRetentionDays and notice RetentionDays.
        var roomsRes = await f.Host.Scenario(s => { s.AsPerson(org.Owner); s.Get.Url("/api/rooms"); s.StatusCodeShouldBe(200); });
        var roomViews = (await roomsRes.ReadAsJsonAsync<List<RoomView>>())!;
        roomViews.Single(r => r.Id == org.Shared).ChatRetentionDays.ShouldBe(1);
        roomViews.Single(r => r.Id == org.Direct).ChatRetentionDays.ShouldBe(7);
        roomViews.Single(r => r.Id == org.Private).ChatRetentionDays.ShouldBe(10);

        var adminRoomsRes = await f.Host.Scenario(s => { s.AsPerson(org.Admin); s.Get.Url("/api/admin/rooms"); s.StatusCodeShouldBe(200); });
        var adminViews = (await adminRoomsRes.ReadAsJsonAsync<List<AdminRoomView>>())!;
        adminViews.Single(r => r.Id == org.Shared).ChatRetentionDays.ShouldBe(1);

        var noticeRes = await f.Host.Scenario(s => { s.AsPerson(org.Member); s.Get.Url($"/api/rooms/{org.Direct}/notices"); s.StatusCodeShouldBe(200); });
        var noticeViews = (await noticeRes.ReadAsJsonAsync<List<RoomNoticeView>>())!;
        noticeViews.ShouldContain(n => n.Kind == RoomEventKind.RetentionChanged && n.RetentionDays == 7);

        // Archived shared room rejects edits with 409 Conflict.
        await f.Host.Scenario(s => { s.AsPerson(org.Owner); s.Post.Url($"/api/rooms/{org.Shared}/archive"); s.StatusCodeShouldBe(204); });
        (await PutRetentionAsync(org.Owner, org.Shared, new { days = 0 })).ShouldBe((409, RoomAccess.ArchivedTitle));
    }

    [Fact]
    public async Task live_disable_guard_exits_cleanly_when_retention_turned_off_before_execution()
    {
        var org = await SetupOrgAsync();
        var occurrence = DateTimeOffset.UtcNow;
        var oldAt = occurrence - TimeSpan.FromDays(60);
        var threadId = Guid.NewGuid();
        var msgId = Guid.NewGuid();

        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var room = (await s.LoadAsync<Room>(org.Shared))!;
            room.ChatRetentionDays = 30;
            s.Store(room);

            s.Events.StartStream<ConversationThread>(threadId,
                new ThreadStarted(threadId, org.Shared, org.OrgId, "Old thread", org.Owner),
                new MessagePosted(msgId, threadId, org.Shared, org.OrgId, AuthorKind.Person, org.Owner.ToString(), "Should survive", Scope.Room(new RoomId(org.Shared)).ToString(), oldAt, null));
            await s.SaveChangesAsync();
        }
        await BackdateThreadsAsync(oldAt, threadId);

        // Disable retention before the queued SweepRoomChatRetention runs.
        (await PutRetentionAsync(org.Owner, org.Shared, new { days = 0 })).Status.ShouldBe(204);

        var tracked = await f.Host.TrackActivity().Timeout(Wait)
            .InvokeMessageAndWaitAsync(new SweepRoomChatRetention(org.Shared, occurrence));

        tracked.Sent.MessagesOf<DeleteThread>().ShouldBeEmpty();
        tracked.Sent.MessagesOf<RedactThreadRetentionBatch>().ShouldBeEmpty();
        await using (var q = f.Query())
        {
            (await q.LoadAsync<ConversationThread>(threadId))!.Closed.ShouldBeFalse();
            (await q.LoadAsync<MessageRecord>(msgId)).ShouldNotBeNull();
        }
    }

    [Fact]
    public async Task mode_a_retires_stale_subthreads_and_preserves_protected_threads()
    {
        var org = await SetupOrgAsync();
        await using var extServer = await StubExternalMemoryServer.StartAsync();
        var occurrence = DateTimeOffset.UtcNow;
        var oldAt = occurrence - TimeSpan.FromDays(45);
        var freshAt = occurrence - TimeSpan.FromDays(2);
        var roomScope = Scope.Room(new RoomId(org.Shared)).ToString();

        var mainThreadId = Room.MainThreadIdFor(org.Shared);
        var staleId = Guid.NewGuid();
        var activeSubId = Guid.NewGuid();
        var waitingId = Guid.NewGuid();
        var pausedSubagentId = Guid.NewGuid();
        var pendingEgressId = Guid.NewGuid();
        var openCardId = Guid.NewGuid();
        var doneCardThreadId = Guid.NewGuid();
        var topicLinkId = Guid.NewGuid();

        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var room = (await s.LoadAsync<Room>(org.Shared))!;
            room.ChatRetentionDays = 30;
            room.MainThreadId = mainThreadId;
            s.Store(room);

            s.Store(new ExternalMemoryConfig
            {
                OrgId = org.OrgId,
                ProviderKind = ExternalMemoryProviderKind.Hindsight,
                BaseUrl = extServer.BaseUrl,
                TimeoutSeconds = 3,
            });

            // Main thread (old, must never be closed by Mode A).
            s.Events.StartStream<ConversationThread>(mainThreadId,
                new ThreadStarted(mainThreadId, org.Shared, org.OrgId, "Main", org.Owner));

            // Stale sub-thread (eligible for Mode A) + citing LearnedMemory + ChannelTopicLink.
            var staleMsgId = Guid.NewGuid();
            s.Events.StartStream<ConversationThread>(staleId,
                new ThreadStarted(staleId, org.Shared, org.OrgId, "Stale", org.Owner),
                new MessagePosted(staleMsgId, staleId, org.Shared, org.OrgId, AuthorKind.Person, org.Owner.ToString(), "Old chat", roomScope, oldAt, null));
            s.Store(new LearnedMemory
            {
                Id = Guid.NewGuid(),
                OrgId = org.OrgId,
                Agent = "jules",
                Home = roomScope,
                ThreadId = staleId,
                Text = "Stale learned memory",
                Sources = [staleMsgId],
                At = oldAt,
            });
            s.Store(new ChannelTopicLink
            {
                Id = topicLinkId,
                OrgId = org.OrgId,
                ChannelId = "telegram",
                ExternalSpaceId = "space-1",
                RoomId = org.Shared,
                ActiveThreadId = staleId,
            });

            // Active sub-thread (LastMessageAt > cutoff).
            s.Events.StartStream<ConversationThread>(activeSubId,
                new ThreadStarted(activeSubId, org.Shared, org.OrgId, "Active", org.Owner),
                new MessagePosted(Guid.NewGuid(), activeSubId, org.Shared, org.OrgId, AuthorKind.Person, org.Owner.ToString(), "Recent", roomScope, freshAt, null));

            // Waiting turn sub-thread.
            var waitMsg = Guid.NewGuid();
            s.Events.StartStream<ConversationThread>(waitingId,
                new ThreadStarted(waitingId, org.Shared, org.OrgId, "Waiting", org.Owner),
                new MessagePosted(waitMsg, waitingId, org.Shared, org.OrgId, AuthorKind.Person, org.Owner.ToString(), "Wait here", roomScope, freshAt, null),
                new TurnWaiting(Guid.NewGuid(), waitMsg, "jules", TurnMode.Required, false, freshAt));

            // Paused subagent sub-thread.
            s.Events.StartStream<ConversationThread>(pausedSubagentId,
                new ThreadStarted(pausedSubagentId, org.Shared, org.OrgId, "PausedSub", org.Owner));
            s.Store(new SubagentRun
            {
                Id = Guid.NewGuid(),
                OrgId = org.OrgId,
                RoomId = org.Shared,
                ParentThreadId = pausedSubagentId,
                ParentTurnId = Guid.NewGuid(),
                Status = SubagentStatus.Paused,
                CreatedAt = oldAt,
            });

            // Pending egress approval sub-thread.
            s.Events.StartStream<ConversationThread>(pendingEgressId,
                new ThreadStarted(pendingEgressId, org.Shared, org.OrgId, "PendingEgress", org.Owner));
            s.Store(new EgressApprovalRequest
            {
                Id = Guid.NewGuid(),
                OrgId = org.OrgId,
                RoomId = org.Shared,
                ThreadId = pendingEgressId,
                WorkspaceKey = "room:" + org.Shared,
                Hosts = ["example.com"],
                Status = EgressApprovalStatus.Pending,
                CreatedAt = oldAt,
            });

            // Linked to an open WorkCard (protected).
            s.Events.StartStream<ConversationThread>(openCardId,
                new ThreadStarted(openCardId, org.Shared, org.OrgId, "OpenCard", org.Owner));
            s.Store(new WorkCard
            {
                Id = Guid.NewGuid(),
                OrgId = org.OrgId,
                BoardId = Guid.NewGuid(),
                Number = 1,
                Title = "Open",
                Column = CardColumn.InProgress,
                DispatchStatus = CardDispatchStatus.Idle,
                LinkedThreadId = openCardId,
                CreatedAt = oldAt,
                UpdatedAt = oldAt,
            });

            // Linked to a Done + Idle WorkCard (safe to retire).
            s.Events.StartStream<ConversationThread>(doneCardThreadId,
                new ThreadStarted(doneCardThreadId, org.Shared, org.OrgId, "DoneCard", org.Owner));
            s.Store(new WorkCard
            {
                Id = Guid.NewGuid(),
                OrgId = org.OrgId,
                BoardId = Guid.NewGuid(),
                Number = 2,
                Title = "Done",
                Column = CardColumn.Done,
                DispatchStatus = CardDispatchStatus.Idle,
                LinkedThreadId = doneCardThreadId,
                CreatedAt = oldAt,
                UpdatedAt = oldAt,
            });

            await s.SaveChangesAsync();
        }
        await BackdateThreadsAsync(oldAt, mainThreadId, staleId, activeSubId, waitingId, pausedSubagentId, pendingEgressId, openCardId, doneCardThreadId);

        var tracked = await f.Host.TrackActivity().Timeout(Wait)
            .InvokeMessageAndWaitAsync(new SweepRoomChatRetention(org.Shared, occurrence));

        tracked.Sent.MessagesOf<DeleteThread>().Select(m => m.ThreadId).ShouldBe([staleId, doneCardThreadId], ignoreOrder: true);
        tracked.Sent.MessagesOf<ForgetExternalMemory>().ShouldNotBeEmpty();

        await using var q = f.Query();
        (await q.LoadAsync<ConversationThread>(mainThreadId))!.Closed.ShouldBeFalse();
        (await q.LoadAsync<ConversationThread>(activeSubId))!.Closed.ShouldBeFalse();
        (await q.LoadAsync<ConversationThread>(waitingId))!.Closed.ShouldBeFalse();
        (await q.LoadAsync<ConversationThread>(pausedSubagentId))!.Closed.ShouldBeFalse();
        (await q.LoadAsync<ConversationThread>(pendingEgressId))!.Closed.ShouldBeFalse();
        (await q.LoadAsync<ConversationThread>(openCardId))!.Closed.ShouldBeFalse();

        // Stale & done-card threads are closed and erased with ClearedWorkspace = false.
        (await q.LoadAsync<ThreadDeletion>(staleId))!.ClearedWorkspace.ShouldBeFalse();
        (await q.LoadAsync<ThreadDeletion>(doneCardThreadId))!.ClearedWorkspace.ShouldBeFalse();
        (await q.LoadAsync<ChannelTopicLink>(topicLinkId))!.ActiveThreadId.ShouldBeNull();
    }

    [Fact]
    public async Task mode_b_prunes_main_stream_masks_all_event_types_preserves_slow_and_waiting_turns_and_survives_rebuild()
    {
        var org = await SetupOrgAsync();
        await using var extServer = await StubExternalMemoryServer.StartAsync();
        var occurrence = DateTimeOffset.UtcNow;
        var oldAt = occurrence - TimeSpan.FromDays(60);
        var freshAt = occurrence - TimeSpan.FromDays(2);
        var roomScope = Scope.Room(new RoomId(org.Shared)).ToString();
        var mainThreadId = Room.MainThreadIdFor(org.Shared);

        var oldMsgId = Guid.NewGuid();
        var oldTurnId = Guid.NewGuid();
        var oldSummaryId = Guid.NewGuid();
        var continuedSummaryId = Guid.NewGuid();
        var oldAttId = ArtifactIds.New();
        var oldChatArtifactId = ArtifactIds.New();
        var oldStepImgId = ArtifactIds.New();
        var oldMcpBlobId = ArtifactIds.New();
        var oldSubagentRunId = Guid.NewGuid();
        var oldLearnedId = Guid.NewGuid();

        var slowTriggerId = Guid.NewGuid();
        var slowTurnId = Guid.NewGuid();
        var slowReplyId = Guid.NewGuid();
        var slowArtifactId = ArtifactIds.New();

        var waitingTriggerId = Guid.NewGuid();
        var waitingTurnId = Guid.NewGuid();
        var recentMsgId = Guid.NewGuid();

        var files = await PutBlobAsync(mainThreadId, oldAttId, "secret-att-bytes");
        await PutBlobAsync(mainThreadId, oldChatArtifactId, "secret-chat-artifact");
        await PutBlobAsync(mainThreadId, oldStepImgId, "secret-step-image");
        await PutBlobAsync(mainThreadId, oldMcpBlobId, "<html>secret-mcp-app</html>");
        await PutBlobAsync(mainThreadId, slowArtifactId, "keep-slow-artifact");

        var mcpDataJson = new McpAppPartData(
            Guid.NewGuid(), "srv", "Server", "tool", "ui://app", "SecretMcpTitle",
            oldMcpBlobId, "text/html", null, false, false,
            "{\"secret\":\"McpInputSecret\"}", "McpResultSecret", null, false, false).ToJson();

        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var room = (await s.LoadAsync<Room>(org.Shared))!;
            room.ChatRetentionDays = 30;
            room.MainThreadId = mainThreadId;
            s.Store(room);

            s.Store(new ExternalMemoryConfig
            {
                OrgId = org.OrgId,
                ProviderKind = ExternalMemoryProviderKind.Hindsight,
                BaseUrl = extServer.BaseUrl,
                TimeoutSeconds = 3,
            });

            var fileAtt = new MessageAttachment(oldAttId, "secret.txt", "text/plain", AttachmentKind.File, 16, "sha");

            // Build main thread stream with every maskable event type + slow turn + waiting trigger.
            s.Events.StartStream<ConversationThread>(mainThreadId,
                new ThreadStarted(mainThreadId, org.Shared, org.OrgId, "Main", org.Owner),
                new ThreadContinuedFrom(continuedSummaryId, mainThreadId, org.Shared, org.OrgId, Guid.NewGuid(), "Prev", [org.Owner, org.Member], "ContinuedSecretSummary", oldAt, [new ChecklistItem("c0", "ContinuedSecretTask")]),
                new MessagePosted(oldMsgId, mainThreadId, org.Shared, org.OrgId, AuthorKind.Person, org.Owner.ToString(), "OldSecretMessageText", roomScope, oldAt, null, Attachments: [fileAtt]),
                new MessageEdited(oldMsgId, mainThreadId, org.Shared, org.OrgId, "OldSecretEditedText", oldAt.AddMinutes(1)),
                new TurnStarted(oldTurnId, org.Owner, "jules", oldMsgId, TurnMode.Required, oldAt.AddMinutes(2), Audience: [org.Owner, org.Member]),
                new TurnSteered(oldTurnId, org.Owner, "SteerSecretNote", oldAt.AddMinutes(2)),
                new TurnChecklistUpdated(oldTurnId, "jules", [new ChecklistItem("c1", "ChecklistSecretItem")], oldAt.AddMinutes(2), Audience: [org.Owner, org.Member]),
                new TurnStepRetried(oldTurnId, 1, 1, "RetrySecretReason", oldAt.AddMinutes(2)),
                new TurnStepDecided(oldTurnId, 1, oldMsgId, "jules", "StepSecretText", [new RequestedCall("call-1", "shell", "{\"cmd\":\"ToolArgSecret\"}")], new TokenUsage("openai", "gpt-5", 100, 50, 10), oldAt.AddMinutes(3), UnpostedText: "UnpostedSecret", Reasoning: "ReasoningSecret", AdvisorGuidance: "AdvisorSecretGuidance", OrgId: org.OrgId, PersonId: org.Owner),
                new ToolCallCompleted(oldTurnId, 1, "call-1", ToolOutcome.Succeeded, "ToolOutputSecret", roomScope, false, oldAt.AddMinutes(3), Images: [new StepImageRef(oldStepImgId, "step.png", "image/png")]),
                new TurnPartAdded(oldTurnId, 1, oldMcpBlobId, TurnPartKinds.McpApp, 1, "call-1", "PartSummarySecret", mcpDataJson, roomScope, oldAt.AddMinutes(3)),
                new TurnPartAdded(oldTurnId, 1, oldChatArtifactId, TurnPartKinds.File, 1, "call-1", "ChatArtifactSecret", new FilePartData(oldChatArtifactId, "secret.txt", "text/plain", 20, new string('a', 64), FileDisplay.Text, false, FileProvenance.Workspace()).ToJson(), roomScope, oldAt.AddMinutes(3)),
                new ApprovalRequested(oldTurnId, 1, "call-ap", "jules", "shell", "{\"arg\":\"ApprovalArgSecret\"}", org.Owner, "ApprovalTargetSecret", [org.Owner], "ApprovalReasonSecret", oldAt.AddMinutes(10), oldAt.AddMinutes(3), TurnKey: "tk-1", StandingLabel: "StandingSecret", TurnLabel: "TurnLabelSecret"),
                new ApprovalDecided(oldTurnId, 1, "call-ap", true, org.Owner, null, "granted", oldAt.AddMinutes(3), Mode: ApprovalModes.Turn, AllowTool: "shell", AllowTarget: "room:target", AllowKey: "tk-1"),
                new TurnFailed(oldTurnId, "TurnFailedSecretReason"),
                new ThreadCompacted(oldSummaryId, mainThreadId, org.Shared, org.OrgId, oldTurnId, "jules", [org.Owner, org.Member], 6, "CompactedSecretSummary", new TokenUsage("openai", "gpt-5", 40, 20, 0), oldAt.AddMinutes(4)),
                // Slow turn: expired trigger, but in-window reply message -> turn steps/artifacts MUST survive.
                new MessagePosted(slowTriggerId, mainThreadId, org.Shared, org.OrgId, AuthorKind.Person, org.Owner.ToString(), "SlowTriggerExpired", roomScope, oldAt.AddHours(1), null),
                new TurnStarted(slowTurnId, org.Owner, "jules", slowTriggerId, TurnMode.Required, oldAt.AddHours(1)),
                new TurnStepDecided(slowTurnId, 1, slowTriggerId, "jules", "SlowTurnStepKeep", [], new TokenUsage("openai", "gpt-5", 10, 5, 0), freshAt, OrgId: org.OrgId, PersonId: org.Owner),
                new TurnPartAdded(slowTurnId, 1, slowArtifactId, TurnPartKinds.File, 1, "slow-c", "SlowArt", new FilePartData(slowArtifactId, "keep.txt", "text/plain", 18, new string('b', 64), FileDisplay.Text, false, FileProvenance.Workspace()).ToJson(), roomScope, freshAt),
                new MessagePosted(slowReplyId, mainThreadId, org.Shared, org.OrgId, AuthorKind.Agent, "jules", "SlowReplyFresh", roomScope, freshAt, slowTurnId),
                new TurnCompleted(slowTurnId),
                // Waiting turn (no TurnRecord!) protects waitingTriggerId and recentMsgId.
                new MessagePosted(waitingTriggerId, mainThreadId, org.Shared, org.OrgId, AuthorKind.Person, org.Owner.ToString(), "WaitingTriggerKeep", roomScope, oldAt.AddHours(2), null),
                new TurnWaiting(waitingTurnId, waitingTriggerId, "jules", TurnMode.Required, false, freshAt),
                new MessagePosted(recentMsgId, mainThreadId, org.Shared, org.OrgId, AuthorKind.Person, org.Owner.ToString(), "RecentKeep", roomScope, freshAt, null));

            s.Store(new ChatAttachment { Id = oldAttId, ThreadId = mainThreadId, RoomId = org.Shared, OrgId = org.OrgId, UploadedBy = org.Owner, MessageId = oldMsgId, FileName = "secret.txt", MediaType = "text/plain", Size = 16, Scope = roomScope, CreatedAt = oldAt });
            s.Store(new Meshstead.Delivery.Delivery { Id = Guid.NewGuid(), OrgId = org.OrgId, PersonId = org.Owner, RoomId = org.Shared, ThreadId = mainThreadId, MessageId = oldMsgId, Body = "OldSecretMessageText", CreatedAt = oldAt });
            s.Store(new ChannelMessageLink { Id = Guid.NewGuid(), OrgId = org.OrgId, PersonId = org.Owner, ChannelId = "telegram", ExternalSpaceId = "s", ExternalMessageId = "e1", RoomId = org.Shared, ThreadId = mainThreadId, CreatedAt = oldAt });
            s.Store(new ChannelApprovalAction { Id = "act-1", OrgId = org.OrgId, PersonId = org.Owner, RoomId = org.Shared, ThreadId = mainThreadId, TurnId = oldTurnId, CallId = "call-ap", ExpiresAt = oldAt.AddMinutes(10) });
            s.Store(new TurnLeaseRecord { Id = oldTurnId, ThreadId = mainThreadId, UpdatedAt = oldAt });
            s.Store(new EgressApprovalRequest { Id = Guid.NewGuid(), OrgId = org.OrgId, RoomId = org.Shared, ThreadId = mainThreadId, Status = EgressApprovalStatus.Denied, CreatedAt = oldAt });
            s.Store(new VaultRequest { Id = Guid.NewGuid(), OrgId = org.OrgId, RoomId = org.Shared, ThreadId = mainThreadId, TurnId = oldTurnId, TargetPersonId = org.Owner, SecretName = "K", Status = VaultRequestStatus.Cancelled, CreatedAt = oldAt });
            s.Store(new AdminConfigRequest { Id = Guid.NewGuid(), OrgId = org.OrgId, RoomId = org.Shared, ThreadId = mainThreadId, TurnId = oldTurnId, TargetPersonId = org.Admin, Status = AdminConfigRequestStatus.Cancelled, CreatedAt = oldAt });
            s.Store(new MailCalConfigRequest { Id = Guid.NewGuid(), OrgId = org.OrgId, RoomId = org.Shared, ThreadId = mainThreadId, TurnId = oldTurnId, TargetPersonId = org.Owner, Status = MailCalConfigRequestStatus.Cancelled, CreatedAt = oldAt });
            s.Store(new NetworkUse { Id = Guid.NewGuid(), OrgId = org.OrgId, RoomId = org.Shared, ThreadId = mainThreadId, Agent = "jules", ClosedAt = oldAt, Scope = roomScope });
            s.Store(new ToolRun { Id = ToolRun.IdFor(oldTurnId, "call-1"), ThreadId = mainThreadId, Tool = "shell", StartedAt = oldAt });
            s.Store(new Artifact { Id = ToolRun.IdFor(oldTurnId, "call-1"), OrgId = org.OrgId, ThreadId = mainThreadId, Name = "shell", Scope = roomScope, Text = "ToolArtifactSecret", CreatedInTurn = oldTurnId, CreatedAt = oldAt });
            s.Store(new SubagentRun { Id = oldSubagentRunId, OrgId = org.OrgId, RoomId = org.Shared, ParentThreadId = mainThreadId, ParentTurnId = oldTurnId, Status = SubagentStatus.Completed, CreatedAt = oldAt });
            s.Store(new SubagentStepRecord { Id = $"{oldSubagentRunId:N}:1", RunId = oldSubagentRunId, ParentThreadId = mainThreadId, Step = 1 });
            s.Store(new LearnedMemory { Id = oldLearnedId, OrgId = org.OrgId, Agent = "jules", Home = roomScope, ThreadId = mainThreadId, Text = "MemoryFromExpired", Sources = [oldMsgId], At = oldAt });
            await s.SaveChangesAsync();
        }

        // Capture ProviderCallRecord totals before pruning (210 from old turn/compaction + 15 from slow turn = 225).
        long totalTokensBefore;
        await using (var q = f.Query())
            totalTokensBefore = (await q.Query<ProviderCallRecord>().Where(p => p.OrgId == org.OrgId).ToListAsync()).Sum(p => (p.InputTokens ?? 0) + (p.OutputTokens ?? 0));
        totalTokensBefore.ShouldBe(225L);

        var tracked = await f.Host.TrackActivity().Timeout(Wait)
            .InvokeMessageAndWaitAsync(new SweepRoomChatRetention(org.Shared, occurrence));

        tracked.Sent.MessagesOf<ForgetExternalMemory>().ShouldNotBeEmpty();

        // Raw mt_events check: ZERO expired secret strings remain anywhere on the stream.
        var rawEvents = await ReadRawStreamEventsAsync(mainThreadId);
        string[] forbidden =
        [
            "OldSecretMessageText",
            "OldSecretEditedText",
            "SteerSecretNote",
            "ChecklistSecretItem",
            "RetrySecretReason",
            "StepSecretText",
            "ToolArgSecret",
            "UnpostedSecret",
            "ReasoningSecret",
            "AdvisorSecretGuidance",
            "ToolOutputSecret",
            "PartSummarySecret",
            "McpInputSecret",
            "McpResultSecret",
            "ChatArtifactSecret",
            "ApprovalArgSecret",
            "ApprovalTargetSecret",
            "ApprovalReasonSecret",
            "StandingSecret",
            "TurnLabelSecret",
            "TurnFailedSecretReason",
            "CompactedSecretSummary",
            "ContinuedSecretSummary",
            "ContinuedSecretTask",
        ];
        foreach (var row in rawEvents)
        {
            foreach (var secret in forbidden)
                row.DataJson.ShouldNotContain(secret, Case.Sensitive, $"Event {row.Type} leaked {secret}");
        }

        // Check blobs deleted for expired items and kept for slow turn.
        (await BlobExistsAsync(files, mainThreadId, oldAttId)).ShouldBeFalse();
        (await BlobExistsAsync(files, mainThreadId, oldChatArtifactId)).ShouldBeFalse();
        (await BlobExistsAsync(files, mainThreadId, oldStepImgId)).ShouldBeFalse();
        (await BlobExistsAsync(files, mainThreadId, oldMcpBlobId)).ShouldBeFalse();
        (await BlobExistsAsync(files, mainThreadId, slowArtifactId)).ShouldBeTrue();

        // Check waiting trigger, slow turn reply/artifact, and recent message survive; expired docs are gone.
        await using (var q = f.Query())
        {
            (await q.LoadAsync<ConversationThread>(mainThreadId))!.Closed.ShouldBeFalse();
            (await q.LoadAsync<MessageRecord>(oldMsgId)).ShouldBeNull();
            (await q.LoadAsync<MessageRecord>(slowTriggerId)).ShouldBeNull();
            (await q.LoadAsync<MessageRecord>(slowReplyId)).ShouldNotBeNull();
            (await q.LoadAsync<MessageRecord>(waitingTriggerId)).ShouldNotBeNull();
            (await q.LoadAsync<MessageRecord>(recentMsgId)).ShouldNotBeNull();

            (await q.LoadAsync<ChatAttachment>(oldAttId)).ShouldBeNull();
            (await q.LoadAsync<ChatArtifact>(oldChatArtifactId)).ShouldBeNull();
            (await q.LoadAsync<ChatArtifact>(slowArtifactId)).ShouldNotBeNull();
            (await q.LoadAsync<ThreadSummaryRecord>(oldSummaryId)).ShouldBeNull();
            (await q.LoadAsync<ThreadSummaryRecord>(continuedSummaryId)).ShouldBeNull();
            (await q.LoadAsync<TurnLeaseRecord>(oldTurnId)).ShouldBeNull();
            (await q.LoadAsync<SubagentRun>(oldSubagentRunId)).ShouldBeNull();
            (await q.Query<SubagentStepRecord>().CountAsync(x => x.RunId == oldSubagentRunId)).ShouldBe(0);
            (await q.Query<ToolRun>().CountAsync(x => x.Id == ToolRun.IdFor(oldTurnId, "call-1"))).ShouldBe(0);
            (await q.Query<Artifact>().CountAsync(x => x.Id == ToolRun.IdFor(oldTurnId, "call-1"))).ShouldBe(0);
            (await q.Query<LearnedMemory>().CountAsync(x => x.Id == oldLearnedId)).ShouldBe(0);
            (await q.Query<ForgottenSource>().CountAsync(x => x.ThreadId == mainThreadId && x.MessageId == oldMsgId)).ShouldBe(0);
            (await q.Query<ChannelMessageLink>().CountAsync(x => x.ThreadId == mainThreadId)).ShouldBe(0);
            (await q.Query<ChannelApprovalAction>().CountAsync(x => x.ThreadId == mainThreadId)).ShouldBe(0);
            (await q.Query<EgressApprovalRequest>().CountAsync(x => x.ThreadId == mainThreadId)).ShouldBe(0);
            (await q.Query<VaultRequest>().CountAsync(x => x.ThreadId == mainThreadId)).ShouldBe(0);
            (await q.Query<AdminConfigRequest>().CountAsync(x => x.ThreadId == mainThreadId)).ShouldBe(0);
            (await q.Query<MailCalConfigRequest>().CountAsync(x => x.ThreadId == mainThreadId)).ShouldBe(0);

            var scrubbedTurn = (await q.LoadAsync<TurnRecord>(oldTurnId)).ShouldNotBeNull();
            scrubbedTurn.SteeringNotes.ShouldBeEmpty();
            scrubbedTurn.LastAdvisorGuidance.ShouldBeNull();
            scrubbedTurn.Checklist.ShouldBeEmpty();
            scrubbedTurn.PassReason.ShouldBeNull();
            scrubbedTurn.OpenCalls.ShouldBeEmpty();
            scrubbedTurn.Allowances.ShouldBeEmpty();

            var liveThread = (await q.LoadAsync<ConversationThread>(mainThreadId)).ShouldNotBeNull();
            liveThread.ActiveChecklists.ShouldNotContainKey("jules");
        }

        // Full Marten projection rebuilds never resurrect deleted rows and preserve ProviderCallRecord totals.
        using (var daemon = await f.Host.DocumentStore().BuildProjectionDaemonAsync())
        {
            await daemon.RebuildProjectionAsync<MessageRecordProjection>(CancellationToken.None);
            await daemon.RebuildProjectionAsync<ConversationThread>(CancellationToken.None);
            await daemon.RebuildProjectionAsync<TurnRecordProjection>(CancellationToken.None);
            await daemon.RebuildProjectionAsync<TurnStepRecordProjection>(CancellationToken.None);
            await daemon.RebuildProjectionAsync<ThreadSummaryRecordProjection>(CancellationToken.None);
            await daemon.RebuildProjectionAsync<ChatArtifactProjection>(CancellationToken.None);
            await daemon.RebuildProjectionAsync<ProviderCallRecordProjection>(CancellationToken.None);
        }

        await using (var q = f.Query())
        {
            (await q.LoadAsync<MessageRecord>(oldMsgId)).ShouldBeNull();
            (await q.LoadAsync<ThreadSummaryRecord>(oldSummaryId)).ShouldBeNull();
            (await q.LoadAsync<ThreadSummaryRecord>(continuedSummaryId)).ShouldBeNull();
            (await q.LoadAsync<ChatArtifact>(oldChatArtifactId)).ShouldBeNull();
            (await q.LoadAsync<ChatArtifact>(slowArtifactId)).ShouldNotBeNull();

            var rebuiltTurn = (await q.LoadAsync<TurnRecord>(oldTurnId)).ShouldNotBeNull();
            rebuiltTurn.SteeringNotes.ShouldAllBe(n => string.IsNullOrEmpty(n.Text));
            rebuiltTurn.LastAdvisorGuidance.ShouldBeNull();
            rebuiltTurn.Checklist.ShouldBeEmpty();

            var rebuiltThread = (await q.LoadAsync<ConversationThread>(mainThreadId)).ShouldNotBeNull();
            rebuiltThread.ActiveChecklists.ShouldNotContainKey("jules");

            var totalTokensAfter = (await q.Query<ProviderCallRecord>().Where(p => p.OrgId == org.OrgId).ToListAsync()).Sum(p => (p.InputTokens ?? 0) + (p.OutputTokens ?? 0));
            totalTokensAfter.ShouldBe(totalTokensBefore);
        }

        // Replaying RedactThreadRetentionBatch is idempotent.
        await f.Host.TrackActivity().Timeout(Wait)
            .InvokeMessageAndWaitAsync(new RedactThreadRetentionBatch(mainThreadId, [oldMsgId, slowTriggerId], [oldTurnId], [oldSummaryId, continuedSummaryId]));
        (await ReadRawStreamEventsAsync(mainThreadId)).ShouldBe(rawEvents);
    }

    [Fact]
    public async Task bounded_multi_batch_self_requeues_and_terminates_cleanly()
    {
        var org = await SetupOrgAsync();
        var occurrence = DateTimeOffset.UtcNow;
        var oldAt = occurrence - TimeSpan.FromDays(45);
        var freshAt = occurrence - TimeSpan.FromDays(1);
        var roomScope = Scope.Room(new RoomId(org.Shared)).ToString();
        var mainThreadId = Room.MainThreadIdFor(org.Shared);

        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var room = (await s.LoadAsync<Room>(org.Shared))!;
            room.ChatRetentionDays = 30;
            room.MainThreadId = mainThreadId;
            s.Store(room);

            // 12 stale sub-threads (> MaxThreadsPerPass = 10)
            var staleIds = new List<Guid>(12);
            for (var i = 0; i < 12; i++)
            {
                var tid = Guid.NewGuid();
                staleIds.Add(tid);
                s.Events.StartStream<ConversationThread>(tid,
                    new ThreadStarted(tid, org.Shared, org.OrgId, $"Stale {i}", org.Owner));
            }

            // 55 expired messages in MainThreadId (> MaxMessagesPerPass = 50)
            var mainEvents = new List<object>
            {
                new ThreadStarted(mainThreadId, org.Shared, org.OrgId, "Main", org.Owner),
            };
            for (var i = 0; i < 55; i++)
                mainEvents.Add(new MessagePosted(Guid.NewGuid(), mainThreadId, org.Shared, org.OrgId, AuthorKind.Person, org.Owner.ToString(), $"Msg {i}", roomScope, oldAt.AddSeconds(i), null));
            mainEvents.Add(new MessagePosted(Guid.NewGuid(), mainThreadId, org.Shared, org.OrgId, AuthorKind.Person, org.Owner.ToString(), "Fresh", roomScope, freshAt, null));
            s.Events.StartStream<ConversationThread>(mainThreadId, mainEvents.ToArray());
            await s.SaveChangesAsync();
            await BackdateThreadsAsync(oldAt, [mainThreadId, .. staleIds]);
        }

        await f.Host.TrackActivity().Timeout(Wait)
            .InvokeMessageAndWaitAsync(new SweepRoomChatRetention(org.Shared, occurrence));

        await using (var q = f.Query())
        {
            var openThreads = await q.Query<ConversationThread>()
                .Where(t => t.RoomId == org.Shared && t.ClosedAt == null)
                .ToListAsync();
            openThreads.ShouldHaveSingleItem().Id.ShouldBe(mainThreadId);

            var remainingMsgs = await q.Query<MessageRecord>()
                .Where(m => m.ThreadId == mainThreadId)
                .ToListAsync();
            remainingMsgs.ShouldHaveSingleItem().Text.ShouldBe("Fresh");
        }

        // Now verify termination when only protected old messages remain (no self-requeue).
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var stream = await s.Events.FetchForExclusiveWriting<ConversationThread>(mainThreadId);
            var triggerId = Guid.NewGuid();
            stream.AppendOne(new MessagePosted(triggerId, mainThreadId, org.Shared, org.OrgId, AuthorKind.Person, org.Owner.ToString(), "Protected old", roomScope, oldAt, null));
            stream.AppendOne(new TurnWaiting(Guid.NewGuid(), triggerId, "jules", TurnMode.Required, false, freshAt));
            await s.SaveChangesAsync();
        }

        var blockedTracked = await f.Host.TrackActivity().Timeout(Wait)
            .InvokeMessageAndWaitAsync(new SweepRoomChatRetention(org.Shared, occurrence));
        blockedTracked.Sent.MessagesOf<SweepRoomChatRetention>().ShouldBeEmpty();
    }

    [Fact]
    public async Task settled_last_queued_does_not_freeze_mode_b_and_head_metadata_resets_to_surviving_or_null()
    {
        var org = await SetupOrgAsync();
        var occurrence = DateTimeOffset.UtcNow;
        var oldAt = occurrence - TimeSpan.FromDays(60);
        var roomScope = Scope.Room(new RoomId(org.Shared)).ToString();
        var mainThreadId = Room.MainThreadIdFor(org.Shared);
        var msg1Id = Guid.NewGuid();
        var msg2Id = Guid.NewGuid();
        var settledTurnId = Guid.NewGuid();
        var settledTurn2Id = Guid.NewGuid();
        var freshMsgId = Guid.NewGuid();
        var freshAt = occurrence - TimeSpan.FromDays(1);

        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var room = (await s.LoadAsync<Room>(org.Shared))!;
            room.ChatRetentionDays = 30;
            room.MainThreadId = mainThreadId;
            s.Store(room);

            // Populate LastQueued via TurnQueued then settle the turns (LastQueued is never cleared on TurnCompleted).
            s.Events.StartStream<ConversationThread>(mainThreadId,
                new ThreadStarted(mainThreadId, org.Shared, org.OrgId, "Main", org.Owner),
                new MessagePosted(msg1Id, mainThreadId, org.Shared, org.OrgId, AuthorKind.Person, org.Owner.ToString(), "Old queued 1", roomScope, oldAt, null),
                new TurnQueued(settledTurnId, "jules", msg1Id, TurnMode.Required),
                new TurnStarted(settledTurnId, org.Owner, "jules", msg1Id, TurnMode.Required, oldAt),
                new TurnCompleted(settledTurnId),
                new MessagePosted(msg2Id, mainThreadId, org.Shared, org.OrgId, AuthorKind.Person, org.Owner.ToString(), "Old queued 2", roomScope, oldAt.AddMinutes(5), null),
                new TurnQueued(settledTurn2Id, "jules", msg2Id, TurnMode.Required),
                new TurnStarted(settledTurn2Id, org.Owner, "jules", msg2Id, TurnMode.Required, oldAt.AddMinutes(5)),
                new TurnCompleted(settledTurn2Id));
            await s.SaveChangesAsync();
        }
        await BackdateThreadsAsync(oldAt, mainThreadId);

        // Pass 1: all messages are old (and LastQueued still points to msg2Id!). Must prune both and reset head to null.
        await f.Host.TrackActivity().Timeout(Wait)
            .InvokeMessageAndWaitAsync(new SweepRoomChatRetention(org.Shared, occurrence));

        await using (var q = f.Query())
        {
            (await q.LoadAsync<MessageRecord>(msg1Id)).ShouldBeNull();
            (await q.LoadAsync<MessageRecord>(msg2Id)).ShouldBeNull();
            var thread = (await q.LoadAsync<ConversationThread>(mainThreadId)).ShouldNotBeNull();
            thread.LastMessageId.ShouldBeNull();
            thread.LastMessageAt.ShouldBeNull();
        }

        // Pass 2: insert a fresh message followed by an expired-timestamp message (so LastMessageId points to the expired one).
        var oldTailId = Guid.NewGuid();
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var stream = await s.Events.FetchForExclusiveWriting<ConversationThread>(mainThreadId);
            stream.AppendOne(new MessagePosted(freshMsgId, mainThreadId, org.Shared, org.OrgId, AuthorKind.Person, org.Owner.ToString(), "Surviving fresh", roomScope, freshAt, null));
            stream.AppendOne(new MessagePosted(oldTailId, mainThreadId, org.Shared, org.OrgId, AuthorKind.Person, org.Owner.ToString(), "Old tail", roomScope, oldAt.AddMinutes(10), null));
            await s.SaveChangesAsync();
        }

        await f.Host.TrackActivity().Timeout(Wait)
            .InvokeMessageAndWaitAsync(new SweepRoomChatRetention(org.Shared, occurrence));

        await using (var q = f.Query())
        {
            (await q.LoadAsync<MessageRecord>(oldTailId)).ShouldBeNull();
            (await q.LoadAsync<MessageRecord>(freshMsgId)).ShouldNotBeNull();
            var thread = (await q.LoadAsync<ConversationThread>(mainThreadId)).ShouldNotBeNull();
            thread.LastMessageId.ShouldBe(freshMsgId);
            thread.LastMessageAt.ShouldNotBeNull();
            Math.Abs((thread.LastMessageAt.Value - freshAt).TotalSeconds).ShouldBeLessThan(1);
        }
    }

    [Fact]
    public void retention_and_redaction_messages_route_to_their_durable_queues()
    {
        var runtime = f.Host.GetRuntime();

        var sweepFanOut = new SweepRoomRetention(DateTimeOffset.UtcNow);
        var sweepRoom = new SweepRoomChatRetention(Guid.NewGuid(), DateTimeOffset.UtcNow);
        runtime.RoutingFor(typeof(SweepRoomRetention)).RouteForPublish(sweepFanOut, null)
            .ShouldHaveSingleItem().Destination!.ToString().ShouldBe($"local://{SweepRoomRetention.Queue}/");
        runtime.RoutingFor(typeof(SweepRoomChatRetention)).RouteForPublish(sweepRoom, null)
            .ShouldHaveSingleItem().Destination!.ToString().ShouldBe($"local://{SweepRoomRetention.Queue}/");

        var retentionQueue = runtime.Endpoints.EndpointFor(new Uri($"local://{SweepRoomRetention.Queue}/")).ShouldNotBeNull();
        retentionQueue.Mode.ShouldBe(EndpointMode.Durable);
        retentionQueue.MaxDegreeOfParallelism.ShouldBe(2);

        var threadId = Guid.NewGuid();
        var redactOne = new RedactMessage(threadId, Guid.NewGuid());
        var redactBatch = new RedactThreadRetentionBatch(threadId, [], [], []);
        var destOne = runtime.RoutingFor(typeof(RedactMessage)).RouteForPublish(redactOne, null).ShouldHaveSingleItem().Destination!.ToString();
        var destBatch = runtime.RoutingFor(typeof(RedactThreadRetentionBatch)).RouteForPublish(redactBatch, null).ShouldHaveSingleItem().Destination!.ToString();
        destOne.ShouldStartWith($"local://{RedactMessage.Queue}");
        destBatch.ShouldBe(destOne);
    }
}
