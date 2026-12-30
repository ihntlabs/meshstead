using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meshstead.Agents;
using Meshstead.Artifacts;
using Meshstead.Knowledge;
using Meshstead.Memories;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;
using Meshstead.Web.Chat;
using Meshstead.Web.Lifecycle;
using Meshstead.Web.Tests.Api;
using Npgsql;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Chat;

[Collection("meshstead")]
public class BranchAndRegenerateTests(MeshsteadFixture f) : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<Guid> PostMessageAsync(
        Guid person,
        Guid threadId,
        string text,
        string[]? attachmentIds = null,
        ReasoningEffort? reasoningEffort = null)
    {
        Guid messageId = Guid.Empty;
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            var res = await f.Host.Scenario(s =>
            {
                s.AsPerson(person);
                s.Post.Json(new { text, attachmentIds, reasoningEffort }).ToUrl($"/api/threads/{threadId}/messages");
                s.StatusCodeShouldBe(202);
            });
            messageId = JsonDocument.Parse(await res.ReadAsTextAsync()).RootElement.GetProperty("messageId").GetGuid();
        }));
        return messageId;
    }

    private async Task<string> UploadAttachmentAsync(Guid person, Guid threadId, string content, string fileName = "note.txt")
    {
        using var client = f.Host.Server.CreateClient();
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(Encoding.UTF8.GetBytes(content));
        fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse("text/plain");
        form.Add(fileContent, "file", fileName);
        using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/threads/{threadId}/attachments") { Content = form };
        req.Headers.Add(TestAuthHandler.HeaderName, person.ToString());
        using var resp = await client.SendAsync(req);
        resp.StatusCode.ShouldBe(HttpStatusCode.Created);
        var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("attachmentId").GetString()!;
    }

    private async Task<byte[]> DownloadAttachmentAsync(Guid person, Guid threadId, string attachmentId, HttpStatusCode expect = HttpStatusCode.OK)
    {
        using var client = f.Host.Server.CreateClient();
        using var req = new HttpRequestMessage(HttpMethod.Get, $"/api/threads/{threadId}/attachments/{attachmentId}");
        req.Headers.Add(TestAuthHandler.HeaderName, person.ToString());
        using var resp = await client.SendAsync(req);
        resp.StatusCode.ShouldBe(expect);
        return expect == HttpStatusCode.OK ? await resp.Content.ReadAsByteArrayAsync() : [];
    }

    private async Task<List<MessageView>> ReadMessagesAsync(Guid person, Guid threadId, int last = 100, long? beforeVersion = null)
    {
        var url = beforeVersion is { } bv
            ? $"/api/threads/{threadId}/messages?last={last}&beforeVersion={bv}"
            : $"/api/threads/{threadId}/messages?last={last}";
        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            s.Get.Url(url);
            s.StatusCodeShouldBe(200);
        });
        return JsonSerializer.Deserialize<List<MessageView>>(await res.ReadAsTextAsync(), Web).ShouldNotBeNull();
    }

    private async Task<List<ThreadView>> ListThreadsAsync(Guid person, Guid roomId, bool hidden = false)
    {
        var url = hidden ? $"/api/rooms/{roomId}/threads?hidden=true" : $"/api/rooms/{roomId}/threads";
        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            s.Get.Url(url);
            s.StatusCodeShouldBe(200);
        });
        return JsonSerializer.Deserialize<List<ThreadView>>(await res.ReadAsTextAsync(), Web).ShouldNotBeNull();
    }

    [Fact]
    public async Task regenerate_and_edit_resend_responses_expose_exact_expected_json_keys()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        f.Model.Script(
            new FakeStep("Attempt one"),
            new FakeStep("Attempt two"),
            new FakeStep("After edit"),
            new FakeStep("Mid branch reply"),
            new FakeStep("Regen branch reply"));

        // 1. In-place Regenerate (202) — also verify live SignalR messageSuperseded event payload
        var triggerId = await PostMessageAsync(fam.Jeff, fam.GThread, "@jules say hi");
        var firstReply = (await f.AgentMessagesAsync(fam.GThread)).Single();
        var firstTurn = firstReply.TurnId!.Value;

        await using var jeffHub = await HubClient.ConnectAsync(f, fam.Jeff);
        await jeffHub.JoinAsync(fam.GThread);

        string regenInPlaceJson = "";
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            var res = await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Url($"/api/threads/{fam.GThread}/turns/{firstTurn}/regenerate");
                s.StatusCodeShouldBe(202);
            });
            regenInPlaceJson = await res.ReadAsTextAsync();
        }));
        var regenDoc = JsonDocument.Parse(regenInPlaceJson).RootElement;
        var regenInPlaceKeys = regenDoc.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToList();
        regenInPlaceKeys.ShouldBe(["branchTitle", "branchedFromMessageId", "branchedFromThreadId", "outcome", "supersededMessageId", "threadId", "turnId"]);

        var replacementTurnId = regenDoc.GetProperty("turnId").GetGuid();
        var supersededEvent = await jeffHub.WaitForAsync((name, p) =>
            name == ChatHub.MessageSuperseded && p.GetProperty("messageId").GetGuid() == firstReply.Id);
        supersededEvent.GetProperty("threadId").GetGuid().ShouldBe(fam.GThread);
        supersededEvent.GetProperty("kind").GetString().ShouldBe("Regenerate");
        supersededEvent.GetProperty("replacementTurnId").GetGuid().ShouldBe(replacementTurnId);

        // 2. In-place Edit & Resend (200)
        string editInPlaceJson = "";
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            var res = await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Json(new { text = "@jules say hello again" }).ToUrl($"/api/threads/{fam.GThread}/messages/{triggerId}/resend");
                s.StatusCodeShouldBe(200);
            });
            editInPlaceJson = await res.ReadAsTextAsync();
        }));
        var editInPlaceKeys = JsonDocument.Parse(editInPlaceJson).RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToList();
        editInPlaceKeys.ShouldBe(["branchTitle", "branchedFromMessageId", "branchedFromThreadId", "editedAt", "messageId", "outcome", "queuedTurns", "supersededMessageIds", "text", "threadId"]);

        // Add a later person message so the next operations take Path B (Branched).
        await PostMessageAsync(fam.Amanda, fam.GThread, "Later message from Amanda");

        // 3. Branched Edit & Resend (201)
        string editBranchJson = "";
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            var res = await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Json(new { text = "@jules branched edit" }).ToUrl($"/api/threads/{fam.GThread}/messages/{triggerId}/resend");
                s.StatusCodeShouldBe(201);
            });
            editBranchJson = await res.ReadAsTextAsync();
        }));
        var editBranchKeys = JsonDocument.Parse(editBranchJson).RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToList();
        editBranchKeys.ShouldBe(["branchTitle", "branchedFromMessageId", "branchedFromThreadId", "editedAt", "messageId", "outcome", "queuedTurns", "supersededMessageIds", "text", "threadId"]);

        // 4. Branched Regenerate (201) on Jeff's earlier reply (now followed by Amanda's message)
        var jeffReplyTurn = (await f.AgentMessagesAsync(fam.GThread))
            .Last(m => m.InReplyTo == triggerId && m.SupersededAt == null)
            .TurnId!.Value;
        string regenBranchJson = "";
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            var res = await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Url($"/api/threads/{fam.GThread}/turns/{jeffReplyTurn}/regenerate");
                s.StatusCodeShouldBe(201);
            });
            regenBranchJson = await res.ReadAsTextAsync();
        }));
        var regenBranchKeys = JsonDocument.Parse(regenBranchJson).RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToList();
        regenBranchKeys.ShouldBe(["branchTitle", "branchedFromMessageId", "branchedFromThreadId", "outcome", "supersededMessageId", "threadId", "turnId"]);
    }

    [Fact]
    public async Task regenerate_attempts_reader_handles_pre_g1_jsonb_rows_without_superseded_keys()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var triggerId = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "Old trigger");
        var legacyReplyId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var roomScope = Scope.Room(new RoomId(fam.G)).ToString();

        // Project a real agent reply, then strip SupersededAt / SupersededKind keys in Postgres to simulate a pre-G1 JSONB row.
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Events.Append(
                fam.GThread,
                new MessagePosted(legacyReplyId, fam.GThread, fam.G, orgId, AuthorKind.Agent, "jules", "Legacy reply", roomScope, now, null, InReplyTo: triggerId));
            await s.SaveChangesAsync();
        }

        var schema = f.Host.DocumentStore().Options.DatabaseSchemaName;
        await using (var conn = new NpgsqlConnection(f.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"UPDATE {schema}.mt_doc_messagerecord SET data = data - 'SupersededAt' - 'SupersededKind' - 'supersededAt' - 'supersededKind' WHERE id = @id";
            cmd.Parameters.AddWithValue("id", legacyReplyId);
            (await cmd.ExecuteNonQueryAsync()).ShouldBe(1);
        }

        using var scope = f.Host.Services.CreateScope();
        var reader = scope.ServiceProvider.GetRequiredService<IConversationReader>();
        var snapshots = scope.ServiceProvider.GetRequiredService<IOrgSnapshotSource>();
        var org = await snapshots.GetAsync(new OrgId(orgId), CancellationToken.None);

        var attempts = await reader.ReadRegeneratedAttemptsAsync(
            new ThreadId(fam.GThread),
            [triggerId],
            new HashSet<PersonId> { new(fam.Jeff) },
            org,
            CancellationToken.None);

        attempts.ShouldContain(a => a.Id == legacyReplyId && a.Text == "Legacy reply");

        var retire = await reader.ReadAttemptGroupForRetirementAsync(
            new ThreadId(fam.GThread),
            triggerId,
            onlyAgentAuthorId: null,
            CancellationToken.None);
        retire.ShouldContain(r => r.MessageId == legacyReplyId && !r.AlreadySuperseded);
    }

    [Fact]
    public async Task main_thread_can_be_branched_and_list_threads_filters_hidden_and_deleted_branches()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var mainRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/rooms/{fam.G}/main-thread");
            s.StatusCodeShouldBe(200);
        });
        var mainThreadId = JsonDocument.Parse(await mainRes.ReadAsTextAsync()).RootElement.GetProperty("threadId").GetGuid();

        var m1 = await f.SeedMessageAsync(mainThreadId, fam.Jeff, "Main message one");
        await f.SeedMessageAsync(mainThreadId, fam.Amanda, "Main message two");

        var branch1Res = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { messageId = m1, title = "Side exploration" }).ToUrl($"/api/threads/{mainThreadId}/branch");
            s.StatusCodeShouldBe(201);
        });
        var branch1 = JsonSerializer.Deserialize<ThreadBranchedResponse>(await branch1Res.ReadAsTextAsync(), Web).ShouldNotBeNull();
        branch1.BranchedFromThreadId.ShouldBe(mainThreadId);
        branch1.BranchedFromMessageId.ShouldBe(m1);

        // Main thread untouched; branch carries only verbatim history up to m1.
        (await ReadMessagesAsync(fam.Jeff, mainThreadId)).Count.ShouldBe(2);
        var branchMessages = await ReadMessagesAsync(fam.Amanda, branch1.ThreadId);
        branchMessages.ShouldHaveSingleItem().Text.ShouldBe("Main message one");

        // Rename branch1 -> parent's Branch link reflects live title.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { title = "Renamed exploration" }).ToUrl($"/api/threads/{branch1.ThreadId}/title");
            s.StatusCodeShouldBe(204);
        });

        var listJeff = await ListThreadsAsync(fam.Jeff, fam.G);
        var mainView = listJeff.Single(t => t.Id == mainThreadId);
        mainView.Branches.ShouldNotBeNull().ShouldHaveSingleItem().Title.ShouldBe("Renamed exploration");
        var childView = listJeff.Single(t => t.Id == branch1.ThreadId);
        childView.BranchedFromThreadId.ShouldBe(mainThreadId);
        childView.BranchedFromMessageId.ShouldBe(m1);

        // Amanda hides branch1 -> hidden branch disappears from Amanda's parent Branches list, still visible to Jeff.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Put.Url($"/api/threads/{branch1.ThreadId}/hidden");
            s.StatusCodeShouldBe(204);
        });

        var listAmanda = await ListThreadsAsync(fam.Amanda, fam.G);
        listAmanda.Single(t => t.Id == mainThreadId).Branches.ShouldBeNull();
        (await ListThreadsAsync(fam.Jeff, fam.G)).Single(t => t.Id == mainThreadId).Branches.ShouldNotBeNull().Count.ShouldBe(1);

        // Delete branch1 -> disappears for Jeff too.
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Delete.Url($"/api/threads/{branch1.ThreadId}");
                s.StatusCodeShouldBe(202);
            });
        }));

        (await ListThreadsAsync(fam.Jeff, fam.G)).Single(t => t.Id == mainThreadId).Branches.ShouldBeNull();
    }

    [Fact]
    public async Task wall1_private_message_branch_and_regenerate_refuse_409_and_hub_hydrates_attempts_for_room_audience_only()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var now = DateTimeOffset.UtcNow;

        // Seed a private person:<jeff> message in the shared room plus a private agent reply to it.
        var privateTriggerId = Guid.NewGuid();
        var privateReplyId = Guid.NewGuid();
        var publicReplyId = Guid.NewGuid();
        var roomScope = Scope.Room(new RoomId(fam.G)).ToString();
        var privateScope = Scope.Person(new PersonId(fam.Jeff)).ToString();
        var privateTurnId = Guid.NewGuid();

        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Events.Append(
                fam.GThread,
                new MessagePosted(privateTriggerId, fam.GThread, fam.G, orgId, AuthorKind.Person, fam.Jeff.ToString(), "Jeff secret prompt", privateScope, now, null),
                new TurnStarted(privateTurnId, fam.Jeff, "jules", privateTriggerId, At: now, Audience: [fam.Jeff]),
                new MessagePosted(privateReplyId, fam.GThread, fam.G, orgId, AuthorKind.Agent, "jules", "Jeff secret attempt 1", privateScope, now.AddSeconds(1), privateTurnId, InReplyTo: privateTriggerId),
                new MessageSuperseded(privateReplyId, fam.GThread, fam.G, orgId, fam.Jeff, now.AddSeconds(2), SupersedeKind.Regenerate),
                new TurnCompleted(privateTurnId),
                new MessagePosted(publicReplyId, fam.GThread, fam.G, orgId, AuthorKind.Agent, "jules", "Public room reply", roomScope, now.AddSeconds(3), Guid.NewGuid(), InReplyTo: privateTriggerId));
            await s.SaveChangesAsync();
        }

        // Branching private message in shared room -> 409 with exact copy.
        var branchRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { messageId = privateTriggerId }).ToUrl($"/api/threads/{fam.GThread}/branch");
            s.StatusCodeShouldBe(409);
        });
        (await branchRes.ReadAsTextAsync()).ShouldContain(ThreadBrancher.PrivateBranchRefusal);

        // Amanda cannot see Jeff's private message -> 404.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Json(new { messageId = privateTriggerId }).ToUrl($"/api/threads/{fam.GThread}/branch");
            s.StatusCodeShouldBe(404);
        });

        // Regenerate Path B on turn answering private message -> 409 with exact copy.
        await f.SeedMessageAsync(fam.GThread, fam.Amanda, "Public follow-up");
        var regenRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/threads/{fam.GThread}/turns/{privateTurnId}/regenerate");
            s.StatusCodeShouldBe(409);
        });
        (await regenRes.ReadAsTextAsync()).ShouldContain(ThreadBrancher.PrivateRegenerateRefusal);

        // Wall-1 hub hydration: connect Amanda and Jeff, trigger BroadcastMessage for publicReplyId,
        // and verify `attempts` is NOT populated with Jeff's private attempt!
        await using var amandaHub = await HubClient.ConnectAsync(f, fam.Amanda);
        await amandaHub.JoinAsync(fam.GThread);
        await using var jeffHub = await HubClient.ConnectAsync(f, fam.Jeff);
        await jeffHub.JoinAsync(fam.GThread);

        await using (var q = f.Query())
        {
            var rec = (await q.LoadAsync<MessageRecord>(publicReplyId)).ShouldNotBeNull();
            using var scope = f.Host.Services.CreateScope();
            var notifier = scope.ServiceProvider.GetRequiredService<HubTurnNotifier>();
            await notifier.MessagePosted(rec);
        }

        var amandaPayload = await amandaHub.WaitForAsync((n, p) => n == "messagePosted" && p.GetProperty("messageId").GetGuid() == publicReplyId);
        var jeffPayload = await jeffHub.WaitForAsync((n, p) => n == "messagePosted" && p.GetProperty("messageId").GetGuid() == publicReplyId);

        amandaPayload.ToString().ShouldNotContain("Jeff secret attempt 1");
        jeffPayload.ToString().ShouldNotContain("Jeff secret attempt 1");
        if (amandaPayload.TryGetProperty("attempts", out var amandaAttempts))
            amandaAttempts.ValueKind.ShouldBe(JsonValueKind.Null);
        if (jeffPayload.TryGetProperty("attempts", out var jeffAttempts))
            jeffAttempts.ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task off_record_mid_thread_edit_resend_inherits_off_record_and_emits_no_duplicate_turn_queued()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        f.Model.Script(
            new FakeStep("Initial reply"),
            new FakeStep("Branched off-record reply"));

        // Put source thread off-record.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { offRecord = true }).ToUrl($"/api/threads/{fam.GThread}/record");
            s.StatusCodeShouldBe(204);
        });

        var triggerId = await PostMessageAsync(fam.Jeff, fam.GThread, "@jules off record prompt");
        await PostMessageAsync(fam.Amanda, fam.GThread, "Later message");

        EditAndResendResult? branchResult = null;
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            var res = await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Json(new { text = "@jules edited off record" }).ToUrl($"/api/threads/{fam.GThread}/messages/{triggerId}/resend");
                s.StatusCodeShouldBe(201);
            });
            branchResult = JsonSerializer.Deserialize<EditAndResendResult>(await res.ReadAsTextAsync(), Web);
        }));

        branchResult.ShouldNotBeNull();
        branchResult.Outcome.ShouldBe(EditResendOutcome.Branched);
        branchResult.QueuedTurns.ShouldBe(1);

        var branchEvents = await f.ThreadEventsAsync(branchResult.ThreadId);
        branchEvents.OfType<TurnQueued>().Count().ShouldBe(1);
        var postedEdited = branchEvents.OfType<MessagePosted>().Single(m => m.MessageId == branchResult.MessageId);
        postedEdited.OffRecord.ShouldBeTrue();

        await using var q = f.Query();
        var branchThread = (await q.LoadAsync<ConversationThread>(branchResult.ThreadId)).ShouldNotBeNull();
        branchThread.OffRecord.ShouldBeTrue();
    }

    [Fact]
    public async Task attachment_clone_preserves_scope_sha256_isolates_delete_and_orphan_sweep_reaps_folder()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        const string bodyText = "branchable attachment bytes";
        var attId = await UploadAttachmentAsync(fam.Jeff, fam.GThread, bodyText, "spec.txt");
        var msgId = await PostMessageAsync(fam.Jeff, fam.GThread, "See attached", [attId]);

        var branchRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { messageId = msgId }).ToUrl($"/api/threads/{fam.GThread}/branch");
            s.StatusCodeShouldBe(201);
        });
        var branch = JsonSerializer.Deserialize<ThreadBranchedResponse>(await branchRes.ReadAsTextAsync(), Web).ShouldNotBeNull();

        await using var q = f.Query();
        var parentAtt = (await q.LoadAsync<ChatAttachment>(attId)).ShouldNotBeNull();
        var branchAtt = (await q.Query<ChatAttachment>().Where(a => a.ThreadId == branch.ThreadId).ToListAsync()).ShouldHaveSingleItem();
        branchAtt.Id.ShouldNotBe(parentAtt.Id);
        branchAtt.Scope.ShouldBe(parentAtt.Scope);
        branchAtt.Sha256.ShouldBe(parentAtt.Sha256);
        branchAtt.Size.ShouldBe(parentAtt.Size);

        // Fetchable on branch by Amanda too.
        var branchBytes = await DownloadAttachmentAsync(fam.Amanda, branch.ThreadId, branchAtt.Id);
        Encoding.UTF8.GetString(branchBytes).ShouldBe(bodyText);

        // Deleting parent message deletes parent attachment only; branch attachment stays fetchable!
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Delete.Url($"/api/threads/{fam.GThread}/messages/{msgId}");
                s.StatusCodeShouldBe(204);
            });
        }));

        await DownloadAttachmentAsync(fam.Jeff, fam.GThread, attId, HttpStatusCode.NotFound);
        Encoding.UTF8.GetString(await DownloadAttachmentAsync(fam.Amanda, branch.ThreadId, branchAtt.Id)).ShouldBe(bodyText);

        // Orphan folder sweep: write a blob under a non-existent threadId and run SweepOrphanedDraftAttachments.
        using var scope = f.Host.Services.CreateScope();
        var files = scope.ServiceProvider.GetRequiredService<IArtifactFileStore>();
        var orphanThreadId = Guid.NewGuid();
        var orphanAttId = ArtifactIds.New();
        await using (var ms = new MemoryStream(Encoding.UTF8.GetBytes("orphan")))
            (await files.WriteAsync(orphanThreadId, orphanAttId, ms, 1024, CancellationToken.None)).ShouldNotBeNull();

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(
            new SweepOrphanedDraftAttachments(DateTimeOffset.UtcNow.AddDays(2)));

        (await files.OpenReadAsync(orphanThreadId, orphanAttId, CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task debounced_optional_turn_blocks_in_place_regenerate_and_edit_resend_with_409()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        f.Model.Script(new FakeStep("First reply"));
        var triggerId = await PostMessageAsync(fam.Jeff, fam.GThread, "@jules start");
        var firstTurnId = (await f.AgentMessagesAsync(fam.GThread)).Single().TurnId!.Value;

        // Append a pending Optional TurnQueued directly to simulate a debounced listening turn in flight.
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Events.Append(fam.GThread, new TurnQueued(Guid.NewGuid(), "jules", triggerId, TurnMode.Optional));
            await s.SaveChangesAsync();
        }

        var regenRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/threads/{fam.GThread}/turns/{firstTurnId}/regenerate");
            s.StatusCodeShouldBe(409);
        });
        (await regenRes.ReadAsTextAsync()).ShouldContain(ThreadBrancher.ActiveTurnRefusal);

        var resendRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { text = "@jules edit while debounced" }).ToUrl($"/api/threads/{fam.GThread}/messages/{triggerId}/resend");
            s.StatusCodeShouldBe(409);
        });
        (await resendRes.ReadAsTextAsync()).ShouldContain(ThreadBrancher.ActiveTurnRefusal);
    }

    [Fact]
    public async Task sticky_escalated_and_explicit_reasoning_effort_survive_regenerate_and_edit_resend()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var agent = (await s.LoadAsync<AgentDefinition>("jules"))!;
            agent.EscalationModel = new ProviderChoice("fake", "escalated-model");
            s.Store(agent);
            await s.SaveChangesAsync();
        }

        f.Model.Script(
            new FakeStep("Base reply"),
            new FakeStep("Escalated reply"),
            new FakeStep("Regenerated escalated reply"),
            new FakeStep("Resent with effort"));

        var triggerId = await PostMessageAsync(fam.Jeff, fam.GThread, "@jules think hard", reasoningEffort: ReasoningEffort.High);
        var baseTurnId = (await f.AgentMessagesAsync(fam.GThread)).Single().TurnId!.Value;

        // Escalate baseTurnId -> creates escalated turn.
        Guid escalatedTurnId = Guid.Empty;
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            var esc = await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Url($"/api/threads/{fam.GThread}/turns/{baseTurnId}/escalate");
                s.StatusCodeShouldBe(202);
            });
            escalatedTurnId = JsonDocument.Parse(await esc.ReadAsTextAsync()).RootElement.GetProperty("turnId").GetGuid();
        }));

        // Verify EscalateTurn appended TurnSuperseded for baseTurnId.
        await using (var q = f.Query())
        {
            var baseTurn = (await q.LoadAsync<TurnRecord>(baseTurnId)).ShouldNotBeNull();
            baseTurn.SupersededAt.ShouldNotBeNull();
            var escTurn = (await q.LoadAsync<TurnRecord>(escalatedTurnId)).ShouldNotBeNull();
            escTurn.Escalated.ShouldBeTrue();
        }

        // Regenerate the escalated turn -> ForceEscalate stays true AND ReasoningEffort stays High.
        Guid regenTurnId = Guid.Empty;
        var regenTracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            var res = await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Url($"/api/threads/{fam.GThread}/turns/{escalatedTurnId}/regenerate");
                s.StatusCodeShouldBe(202);
            });
            regenTurnId = JsonDocument.Parse(await res.ReadAsTextAsync()).RootElement.GetProperty("turnId").GetGuid();
        }));

        var regenRun = regenTracked.Sent.MessagesOf<RunTurn>().Single(r => r.TurnId == regenTurnId);
        regenRun.ForceEscalate.ShouldBeTrue();
        regenRun.ReasoningEffort.ShouldBe(ReasoningEffort.High);

        // Edit & resend in place -> explicit ReasoningEffort stays High.
        var resendTracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Json(new { text = "@jules think even harder" }).ToUrl($"/api/threads/{fam.GThread}/messages/{triggerId}/resend");
                s.StatusCodeShouldBe(200);
            });
        }));

        var resendRun = resendTracked.Sent.MessagesOf<RunTurn>().Single();
        resendRun.ReasoningEffort.ShouldBe(ReasoningEffort.High);
    }

    [Fact]
    public async Task pagination_stays_at_most_101_and_surfaces_fallback_replies_and_stopped_turns_on_tail_trigger()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var now = DateTimeOffset.UtcNow;
        var roomScope = Scope.Room(new RoomId(fam.G)).ToString();

        // Seed 105 messages so last=101 hits pagination boundary.
        for (var i = 1; i <= 104; i++)
            await f.SeedMessageAsync(fam.GThread, fam.Jeff, $"History {i}");
        var tailTriggerId = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "Tail trigger");

        var supersededTurnId = Guid.NewGuid();
        var supersededReplyId = Guid.NewGuid();
        var stoppedTurnId = Guid.NewGuid();

        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Events.Append(
                fam.GThread,
                // Regenerate-superseded reply for "jules" with no active replacement -> FallbackReplies on tail trigger.
                new TurnStarted(supersededTurnId, fam.Jeff, "jules", tailTriggerId, At: now, Audience: [fam.Jeff, fam.Amanda]),
                new MessagePosted(supersededReplyId, fam.GThread, fam.G, orgId, AuthorKind.Agent, "jules", "Earlier fallback attempt", roomScope, now.AddSeconds(1), supersededTurnId, InReplyTo: tailTriggerId),
                new TurnCompleted(supersededTurnId),
                new TurnSuperseded(supersededTurnId, fam.GThread, fam.G, orgId, fam.Jeff, now.AddSeconds(2), SupersedeKind.Regenerate),
                new MessageSuperseded(supersededReplyId, fam.GThread, fam.G, orgId, fam.Jeff, now.AddSeconds(2), SupersedeKind.Regenerate),
                // Stopped turn for another agent "aria" -> StoppedTurns on tail trigger (visible to speaker Jeff only).
                new TurnStarted(stoppedTurnId, fam.Jeff, "aria", tailTriggerId, At: now.AddSeconds(3), Audience: [fam.Jeff, fam.Amanda]),
                new TurnPassed(stoppedTurnId, StopReasons.Stopped));
            await s.SaveChangesAsync();
        }

        var jeffPage = await ReadMessagesAsync(fam.Jeff, fam.GThread, last: 101);
        jeffPage.Count.ShouldBe(101);
        var tail = jeffPage[^1];
        tail.MessageId.ShouldBe(tailTriggerId);
        tail.FallbackReplies.ShouldNotBeNull().ShouldHaveSingleItem().MessageId.ShouldBe(supersededReplyId);
        tail.FallbackReplies![0].Superseded.ShouldBe(true);
        tail.StoppedTurns.ShouldNotBeNull().ShouldHaveSingleItem().TurnId.ShouldBe(stoppedTurnId);

        // Non-speaker Amanda sees FallbackReplies (public room message) but NOT Jeff's StoppedTurns.
        var amandaPage = await ReadMessagesAsync(fam.Amanda, fam.GThread, last: 101);
        amandaPage.Count.ShouldBe(101);
        amandaPage[^1].FallbackReplies.ShouldNotBeNull().ShouldHaveSingleItem().MessageId.ShouldBe(supersededReplyId);
        amandaPage[^1].StoppedTurns.ShouldBeNull();
    }

    [Fact]
    public async Task learned_memory_citing_superseded_reply_is_retired()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var orgId = await f.OrgOfAsync(fam.Jeff);
        f.Model.Script(new FakeStep("Original fact"), new FakeStep("Revised fact"));

        await PostMessageAsync(fam.Jeff, fam.GThread, "@jules tell me a fact");
        var firstReply = (await f.AgentMessagesAsync(fam.GThread)).Single();

        // Store a LearnedMemory citing firstReply.Id.
        var mem = new LearnedMemory
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            Agent = "jules",
            Home = Scope.Room(new RoomId(fam.G)).ToString(),
            ThreadId = fam.GThread,
            Text = "Fact learned from original reply",
            Sources = [firstReply.Id],
            At = DateTimeOffset.UtcNow,
        };
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Store(mem);
            await s.SaveChangesAsync();
        }

        // Regenerate supersedes firstReply -> LearnedStore.UsableAsync must no longer return mem.
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Url($"/api/threads/{fam.GThread}/turns/{firstReply.TurnId}/regenerate");
                s.StatusCodeShouldBe(202);
            });
        }));

        using var scope = f.Host.Services.CreateScope();
        var learnedStore = scope.ServiceProvider.GetRequiredService<LearnedStore>();
        var snapshots = scope.ServiceProvider.GetRequiredService<IOrgSnapshotSource>();
        var org = await snapshots.GetAsync(new OrgId(orgId), CancellationToken.None);
        var usable = await learnedStore.UsableAsync(
            new HashSet<PersonId> { new(fam.Jeff), new(fam.Amanda) },
            org,
            [mem],
            CancellationToken.None);
        usable.ShouldNotContain(m => m.Id == mem.Id);
    }

    [Fact]
    public async Task edit_resend_masks_events_excludes_artifacts_parts_exports_and_delete_retires_full_group()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var orgId = await f.OrgOfAsync(fam.Jeff);
        f.Model.Script(
            new FakeStep("Secret attempt 1"),
            new FakeStep("Secret attempt 2"),
            new FakeStep("After edit reply"));

        var triggerId = await PostMessageAsync(fam.Jeff, fam.GThread, "@jules produce artifacts");
        var reply1 = (await f.AgentMessagesAsync(fam.GThread)).Single();
        var turn1Id = reply1.TurnId!.Value;

        // Attach a ChatArtifact file part, UI card part, citation part, and preview part to turn1Id.
        var artifactId = ArtifactIds.New();
        var roomScope = Scope.Room(new RoomId(fam.G)).ToString();
        using (var scope = f.Host.Services.CreateScope())
        {
            var files = scope.ServiceProvider.GetRequiredService<IArtifactFileStore>();
            await using var ms = new MemoryStream(Encoding.UTF8.GetBytes("retired file bytes"));
            (await files.WriteAsync(fam.GThread, artifactId, ms, 1024, CancellationToken.None)).ShouldNotBeNull();
        }
        var partAt = DateTimeOffset.UtcNow;
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Events.Append(
                fam.GThread,
                new TurnPartAdded(turn1Id, 1, artifactId, TurnPartKinds.File, TurnPartKinds.FileVersion, "c1", "File: report.txt",
                    new FilePartData(artifactId, "report.txt", "text/plain", 18, new string('a', 64), FileDisplay.Text, Source: true, FileProvenance.FromTool("file_tool")).ToJson(), roomScope, partAt),
                new TurnPartAdded(turn1Id, 1, $"ui-{turn1Id:N}", TurnPartKinds.UiCard, TurnPartKinds.UiCardVersion, "c2", "Card",
                    JsonSerializer.Serialize(new { title = "Status", blocks = Array.Empty<object>() }), roomScope, partAt),
                new TurnPartAdded(turn1Id, 1, $"cit-{turn1Id:N}", TurnPartKinds.KnowledgeCitation, TurnPartKinds.KnowledgeCitationVersion, "c3", "Citation",
                    new KnowledgeCitationPartData(Guid.NewGuid(), "kb", "KB", "path.md", "Doc", null).ToJson(), roomScope, partAt),
                new TurnPartAdded(turn1Id, 1, $"prv-{turn1Id:N}", TurnPartKinds.Preview, TurnPartKinds.PreviewVersion, "c4", "Preview",
                    new PreviewPartData("jules", 3000, "/", "Preview").ToJson(), roomScope, partAt));
            await s.SaveChangesAsync();
        }

        // Regenerate once -> reply2 (reply1 is now Regenerate-superseded).
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Url($"/api/threads/{fam.GThread}/turns/{turn1Id}/regenerate");
                s.StatusCodeShouldBe(202);
            });
        }));

        var repliesBeforeResend = await f.AgentMessagesAsync(fam.GThread);
        repliesBeforeResend.Count.ShouldBe(2);
        var reply2 = repliesBeforeResend.Last();

        // While only Regenerate-superseded, DownloadZip excludes turn1's artifact, while live /files still shows it for attempt cycling.
        using (var scope = f.Host.Services.CreateScope())
        {
            var q = scope.ServiceProvider.GetRequiredService<Marten.IQuerySession>();
            var artStore = scope.ServiceProvider.GetRequiredService<ChatArtifactStore>();
            var reader = scope.ServiceProvider.GetRequiredService<IConversationReader>();
            var snapshots = scope.ServiceProvider.GetRequiredService<IOrgSnapshotSource>();
            var org = await snapshots.GetAsync(new OrgId(orgId), CancellationToken.None);
            var threadDoc = (await q.LoadAsync<ConversationThread>(fam.GThread))!;
            var roomDoc = (await q.LoadAsync<Room>(fam.G))!;
            var authors = await AuthorNames.LoadAsync(q, orgId, CancellationToken.None);

            (await artStore.ListForViewerAsync(fam.GThread, new PersonId(fam.Jeff), org, CancellationToken.None))
                .ShouldContain(a => a.Id == artifactId);

            var zipPlan = await DownloadZip.PlanThreadAsync(threadDoc, roomDoc, new PersonId(fam.Jeff), org, authors, q, artStore, reader, CancellationToken.None);
            zipPlan.Files.ShouldNotContain(a => a.Id == artifactId);
            zipPlan.Transcript.ShouldNotBeNull().ShouldNotContain("Secret attempt 1");
        }

        // In-place Edit & Resend -> retires BOTH reply1 and reply2, masks their mt_events payloads, deletes artifact & hides parts!
        EditAndResendResult? resendResult = null;
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            var res = await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Json(new { text = "@jules edited prompt" }).ToUrl($"/api/threads/{fam.GThread}/messages/{triggerId}/resend");
                s.StatusCodeShouldBe(200);
            });
            resendResult = JsonSerializer.Deserialize<EditAndResendResult>(await res.ReadAsTextAsync(), Web);
        }));

        resendResult.ShouldNotBeNull();
        resendResult.SupersededMessageIds.ShouldNotBeNull();
        resendResult.SupersededMessageIds.ShouldContain(reply1.Id);
        resendResult.SupersededMessageIds.ShouldContain(reply2.Id);

        // Verify D2 masking in mt_events: neither "Secret attempt 1" nor "Secret attempt 2" remains in raw event payloads.
        var rawEvents = await f.ThreadEventsAsync(fam.GThread);
        rawEvents.OfType<MessagePosted>().Where(m => m.MessageId == reply1.Id || m.MessageId == reply2.Id)
            .ShouldAllBe(m => m.Text == "");

        // Verify artifact doc and blob deleted, and all TurnPartAdded GET endpoints filter retired turn1Id.
        using (var scope = f.Host.Services.CreateScope())
        {
            var files = scope.ServiceProvider.GetRequiredService<IArtifactFileStore>();
            (await files.OpenReadAsync(fam.GThread, artifactId, CancellationToken.None)).ShouldBeNull();
        }
        await using (var q = f.Query())
        {
            (await q.LoadAsync<ChatAttachment>(artifactId)).ShouldBeNull();
            (await q.LoadAsync<ChatArtifact>(artifactId)).ShouldBeNull();
        }

        foreach (var path in new[] { "ui-parts", "citations", "previews" })
        {
            var partRes = await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Get.Url($"/api/threads/{fam.GThread}/{path}");
                s.StatusCodeShouldBe(200);
            });
            (await partRes.ReadAsTextAsync()).ShouldNotContain(turn1Id.ToString());
        }

        // Finally, admin DeleteMessage on the remaining agent reply retires its entire attempt group cleanly.
        var finalReply = (await f.AgentMessagesAsync(fam.GThread)).Last();
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Delete.Url($"/api/threads/{fam.GThread}/messages/{finalReply.Id}");
                s.StatusCodeShouldBe(204);
            });
        }));

        await using (var q = f.Query())
        {
            var threadDoc = (await q.LoadAsync<ConversationThread>(fam.GThread))!;
            threadDoc.RetiredTurns.ShouldContain(finalReply.TurnId!.Value);
        }
    }

    [Fact]
    public async Task skipped_regenerate_turn_is_excluded_from_fallback_and_next_regenerate_advances_chain()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var orgId = await f.OrgOfAsync(fam.Jeff);
        f.Model.Script(
            new FakeStep("Attempt one"),
            new FakeStep("Attempt three"));

        var triggerId = await PostMessageAsync(fam.Jeff, fam.GThread, "@jules say something");
        var reply1 = (await f.AgentMessagesAsync(fam.GThread)).Single();
        var t1 = reply1.TurnId!.Value;
        var t2 = TurnIds.ForRegenerate(t1).Value;
        var t3 = TurnIds.ForRegenerate(t2).Value;
        var now = DateTimeOffset.UtcNow;

        // Simulate T1 superseded by a regenerate attempt T2 that was queued then skipped (cannot-run).
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Events.Append(
                fam.GThread,
                new TurnSuperseded(t1, fam.GThread, fam.G, orgId, fam.Jeff, now, SupersedeKind.Regenerate),
                new MessageSuperseded(reply1.Id, fam.GThread, fam.G, orgId, fam.Jeff, now, SupersedeKind.Regenerate),
                new TurnQueued(t2, "jules", triggerId, TurnMode.Required),
                new TurnSkipped(t2, "jules", triggerId, "cannot-run"));
            await s.SaveChangesAsync();
        }

        // ReadMessages FallbackReplies must NOT hand out skipped T2; it falls back to non-skipped T1.
        var page = await ReadMessagesAsync(fam.Jeff, fam.GThread);
        var fallback = page[^1].FallbackReplies.ShouldNotBeNull().ShouldHaveSingleItem();
        fallback.MessageId.ShouldBe(reply1.Id);
        fallback.TurnId.ShouldBe(t1);

        // Regenerating again must skip past dead T2, derive T3 = ForRegenerate(T2), queue it, and complete.
        Guid? returnedTurnId = null;
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            var res = await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Url($"/api/threads/{fam.GThread}/turns/{fallback.TurnId}/regenerate");
                s.StatusCodeShouldBe(202);
            });
            returnedTurnId = JsonDocument.Parse(await res.ReadAsTextAsync()).RootElement.GetProperty("turnId").GetGuid();
        }));

        returnedTurnId.ShouldBe(t3);
        var replies = await f.AgentMessagesAsync(fam.GThread);
        replies.Last().TurnId.ShouldBe(t3);
        replies.Last().Text.ShouldBe("Attempt three");

        await using (var q = f.Query())
        {
            (await q.LoadAsync<TurnRecord>(t2)).ShouldNotBeNull().Status.ShouldBe(TurnStatus.Skipped);
            (await q.LoadAsync<TurnRecord>(t3)).ShouldNotBeNull().Status.ShouldBe(TurnStatus.Completed);
        }
    }
}
