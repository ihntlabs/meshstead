using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Mcp;
using Meshstead.Memories;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Tools.Mcp;
using Meshstead.Tools.Memories;
using Meshstead.Web.Admin;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public sealed class ExternalMemoryTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private const string Route = "/api/admin/memory-provider";
    private const string SecretKey = "ext-mem-secret-key-9999";

    private sealed class LocalExternalServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        public string BaseUrl { get; }
        public int HealthStatus { get; set; } = 200;
        public int RecallStatus { get; set; } = 200;
        public string RecallBody { get; set; } = """{"memories":[{"id":"ext-1","text":"External fact: likes espresso"}]}""";
        public List<(string Path, string Body, string? Auth)> Requests { get; } = [];

        private LocalExternalServer(WebApplication app, string baseUrl)
        {
            _app = app;
            BaseUrl = baseUrl;
        }

        public static async Task<LocalExternalServer> StartAsync()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();

            var baseUrl = $"http://127.0.0.1:{port}";
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls(baseUrl);
            var app = builder.Build();
            var server = new LocalExternalServer(app, baseUrl);

            app.MapGet("/health", ctx =>
            {
                server.Requests.Add(("/health", "", ctx.Request.Headers.Authorization));
                ctx.Response.StatusCode = server.HealthStatus;
                return Task.CompletedTask;
            });

            app.MapPost("/v1/default/banks/{bank}/memories/recall", async ctx =>
            {
                var bank = Uri.UnescapeDataString(ctx.Request.RouteValues["bank"]?.ToString() ?? "");
                using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
                var body = await reader.ReadToEndAsync();
                server.Requests.Add(("/recall", $"{bank}:{body}", ctx.Request.Headers.Authorization));
                ctx.Response.StatusCode = server.RecallStatus;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync(server.RecallBody);
            });

            app.MapPost("/v1/default/banks/{bank}/memories", async ctx =>
            {
                var bank = Uri.UnescapeDataString(ctx.Request.RouteValues["bank"]?.ToString() ?? "");
                using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
                var body = await reader.ReadToEndAsync();
                server.Requests.Add(("/retain", $"{bank}:{body}", ctx.Request.Headers.Authorization));
                ctx.Response.StatusCode = 200;
            });

            app.MapDelete("/v1/default/banks/{bank}/documents/{docId}", ctx =>
            {
                var bank = Uri.UnescapeDataString(ctx.Request.RouteValues["bank"]?.ToString() ?? "");
                var docId = Uri.UnescapeDataString(ctx.Request.RouteValues["docId"]?.ToString() ?? "");
                server.Requests.Add(("/delete-doc", $"{bank}:{docId}", ctx.Request.Headers.Authorization));
                ctx.Response.StatusCode = 200;
                return Task.CompletedTask;
            });

            app.MapDelete("/v1/default/banks/{bank}", ctx =>
            {
                var bank = Uri.UnescapeDataString(ctx.Request.RouteValues["bank"]?.ToString() ?? "");
                server.Requests.Add(("/delete-bank", bank, ctx.Request.Headers.Authorization));
                ctx.Response.StatusCode = 200;
                return Task.CompletedTask;
            });

            await app.StartAsync();
            return server;
        }

        public async ValueTask DisposeAsync() => await _app.DisposeAsync();
    }

    [Fact]
    public async Task admin_crud_and_secret_scrubbing_work_and_members_are_forbidden()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;

        // Initial GET is None
        var initial = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url(Route);
            s.StatusCodeShouldBeOk();
        });
        var initialJson = await initial.ReadAsJsonAsync<ExternalMemoryProviderView>();
        initialJson!.ProviderKind.ShouldBe("None");
        initialJson.ApiKeySet.ShouldBeFalse();

        // Member is forbidden on all endpoints
        await f.Host.Scenario(s => { s.AsPerson(member); s.Get.Url(Route); s.StatusCodeShouldBe(403); });
        await f.Host.Scenario(s => { s.AsPerson(member); s.Put.Json(new { providerKind = "Hindsight", baseUrl = "https://h.test" }).ToUrl(Route); s.StatusCodeShouldBe(403); });
        await f.Host.Scenario(s => { s.AsPerson(member); s.Delete.Url(Route); s.StatusCodeShouldBe(403); });
        await f.Host.Scenario(s => { s.AsPerson(member); s.Post.Json(new { }).ToUrl($"{Route}/test"); s.StatusCodeShouldBe(403); });

        // Invalid PUT returns 400
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new { providerKind = "Hindsight", baseUrl = "not-a-url" }).ToUrl(Route);
            s.StatusCodeShouldBe(400);
        });

        // Valid PUT stores encrypted key and never echoes raw key
        var putCmd = new PutMemoryProvider("Hindsight", "https://hindsight.example.com", "org-prefix", SecretKey, "Augment", 5);
        putCmd.ToString().ShouldNotContain(SecretKey);

        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(putCmd).ToUrl(Route);
            s.StatusCodeShouldBe(204);
        });

        var getRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url(Route);
            s.StatusCodeShouldBeOk();
        });
        var rawText = await getRes.ReadAsTextAsync();
        rawText.ShouldNotContain(SecretKey);
        var view = JsonSerializer.Deserialize<ExternalMemoryProviderView>(rawText, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        view.ProviderKind.ShouldBe("Hindsight");
        view.BaseUrl.ShouldBe("https://hindsight.example.com");
        view.BankPrefix.ShouldBe("org-prefix");
        view.ApiKeySet.ShouldBeTrue();
        view.ApiKeyLast4.ShouldBe("9999");
        view.Mode.ShouldBe("Augment");
        view.TimeoutSeconds.ShouldBe(5);

        // Secret scrubbing: IKnownSecrets includes the decrypted key
        var knownSecrets = f.Host.Services.GetServices<IKnownSecrets>();
        var allSecrets = new List<string>();
        foreach (var src in knownSecrets)
            allSecrets.AddRange(await src.ListAsync(CancellationToken.None));
        allSecrets.ShouldContain(SecretKey);

        // DELETE clears config
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Delete.Url(Route);
            s.StatusCodeShouldBe(204);
        });

        var afterDelete = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url(Route);
            s.StatusCodeShouldBeOk();
        });
        (await afterDelete.ReadAsJsonAsync<ExternalMemoryProviderView>())!.ProviderKind.ShouldBe("None");
    }

    [Fact]
    public async Task test_endpoint_recall_augmentation_fallback_on_500_and_durable_sync_dispatch()
    {
        await using var extServer = await LocalExternalServer.StartAsync();
        var setup = await f.SetupOrgAsync("Admin");
        var admin = setup.PersonId;

        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new
            {
                providerKind = "Hindsight",
                baseUrl = extServer.BaseUrl,
                bankPrefix = "mesh",
                apiKey = SecretKey,
                mode = "Augment",
                timeoutSeconds = 3,
            }).ToUrl(Route);
            s.StatusCodeShouldBe(204);
        });

        // Test connection endpoint succeeds (200)
        var testOk = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new { }).ToUrl($"{Route}/test");
            s.StatusCodeShouldBeOk();
        });
        var testOkView = await testOk.ReadAsJsonAsync<ExternalMemoryTestView>();
        testOkView!.Configured.ShouldBeTrue();
        testOkView.Reachable.ShouldBeTrue();
        testOkView.StatusCode.ShouldBe(200);

        // Test connection endpoint reports unreachable on 500
        extServer.HealthStatus = 500;
        var testFail = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new { }).ToUrl($"{Route}/test");
            s.StatusCodeShouldBeOk();
        });
        var testFailView = await testFail.ReadAsJsonAsync<ExternalMemoryTestView>();
        testFailView!.Configured.ShouldBeTrue();
        testFailView.Reachable.ShouldBeFalse();
        testFailView.StatusCode.ShouldBe(500);

        // Create a private room/thread/turn to test MemorySaveTool + MemorySearchTool
        await using var q = f.Query();
        var person = (await q.LoadAsync<Person>(admin))!;
        var orgId = person.OrgId;
        const string agentId = "ext-agent";
        var roomId = Room.PrivateRoomId(new PersonId(admin), new AgentId(agentId));
        var threadId = Guid.NewGuid();
        var turnId = Guid.NewGuid();
        var msgId = Guid.NewGuid();

        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            session.Store(new AgentDefinition { Id = agentId, OrgId = orgId, DisplayName = "ExtAgent", Provider = "echo", Model = "m" });
            session.Events.StartStream<ConversationThread>(threadId,
                new ThreadStarted(threadId, roomId, orgId, "Ext Memory Test", admin));
            session.Store(new MessageRecord
            {
                Id = msgId, OrgId = orgId, RoomId = roomId, ThreadId = threadId,
                AuthorId = admin.ToString(), AuthorKind = AuthorKind.Person, Text = "Remember I like espresso"
            });
            session.Store(new TurnRecord
            {
                Id = turnId, ThreadId = threadId,
                Agent = agentId, TriggerMessageId = msgId, Status = TurnStatus.Started
            });
            await session.SaveChangesAsync();
        }

        var ctx = new TurnContext(
            new OrgId(orgId), new RoomId(roomId), new ThreadId(threadId), new PersonId(admin),
            new HashSet<PersonId> { new(admin) }, new AgentId(agentId), null,
            [new Initiator(InitiatorKind.Person, admin.ToString())], new TurnId(turnId));

        // Save memory via MemorySaveTool -> dispatches SyncExternalMemory -> external /retain receives it
        var saveTool = new MemorySaveTool(TimeProvider.System);
        var saveCall = new ToolCall("c1", MemoryTools.Save, """{"text":"User prefers dark roast coffee"}""");
        var tracked = await f.Host.ExecuteAndWaitAsync(async () =>
        {
            await using var scope = f.Host.Services.CreateAsyncScope();
            var result = await saveTool.InvokeAsync(saveCall, ctx, scope.ServiceProvider, CancellationToken.None);
            result.Outcome.ShouldBe(ToolOutcome.Succeeded);
        });
        tracked.Sent.MessagesOf<SyncExternalMemory>().ShouldNotBeEmpty();
        extServer.Requests.Any(r => r.Path == "/retain" && r.Body.Contains("User prefers dark roast coffee")).ShouldBeTrue();

        // Search memory in Augment mode -> returns both Marten note and external memory entry
        var searchTool = new MemorySearchTool();
        var searchCall = new ToolCall("c2", MemoryTools.Search, """{"query":"dark roast"}""");
        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var res = await searchTool.InvokeAsync(searchCall, ctx, scope.ServiceProvider, CancellationToken.None);
            res.Outcome.ShouldBe(ToolOutcome.Succeeded);
            res.Content.ShouldContain("User prefers dark roast coffee");
            res.Content.ShouldContain("External fact: likes espresso");
        }

        // External server returns 500 -> graceful fallback to Marten note without error
        extServer.RecallStatus = 500;
        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var res = await searchTool.InvokeAsync(searchCall, ctx, scope.ServiceProvider, CancellationToken.None);
            res.Outcome.ShouldBe(ToolOutcome.Succeeded);
            res.Content.ShouldContain("User prefers dark roast coffee");
            res.Content.ShouldNotContain("External fact: likes espresso");
        }

        // Held secret in query is NOT sent to external /recall
        extServer.RecallStatus = 200;
        var recallCountBeforeSecret = extServer.Requests.Count(r => r.Path == "/recall");
        var secretSearchCall = new ToolCall("c3", MemoryTools.Search, $$"""{"query":"lookup {{SecretKey}}"}""");
        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            await searchTool.InvokeAsync(secretSearchCall, ctx, scope.ServiceProvider, CancellationToken.None);
        }
        extServer.Requests.Count(r => r.Path == "/recall").ShouldBe(recallCountBeforeSecret);

        // Off-record thread does NOT send query to external /recall
        var offRecordThreadId = Guid.NewGuid();
        var offRecordTurnId = Guid.NewGuid();
        var offRecordMsgId = Guid.NewGuid();
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            session.Events.StartStream<ConversationThread>(offRecordThreadId,
                new ThreadStarted(offRecordThreadId, roomId, orgId, "Off Record", admin));
            session.Store(new MessageRecord
            {
                Id = offRecordMsgId, OrgId = orgId, RoomId = roomId, ThreadId = offRecordThreadId,
                AuthorId = admin.ToString(), AuthorKind = AuthorKind.Person, Text = "Secret off record",
                OffRecord = true
            });
            session.Store(new TurnRecord
            {
                Id = offRecordTurnId, ThreadId = offRecordThreadId,
                Agent = agentId, TriggerMessageId = offRecordMsgId, Status = TurnStatus.Started
            });
            await session.SaveChangesAsync();
        }
        var offRecordCtx = ctx with { Thread = new ThreadId(offRecordThreadId), Turn = new TurnId(offRecordTurnId) };
        var recallCountBeforeOffRecord = extServer.Requests.Count(r => r.Path == "/recall");
        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            await searchTool.InvokeAsync(searchCall, offRecordCtx, scope.ServiceProvider, CancellationToken.None);
        }
        extServer.Requests.Count(r => r.Path == "/recall").ShouldBe(recallCountBeforeOffRecord);

        // ReplaceRecall mode uses external memories, and falls back to Marten on 500
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new
            {
                providerKind = "Hindsight",
                baseUrl = extServer.BaseUrl,
                bankPrefix = "mesh",
                mode = "ReplaceRecall",
                timeoutSeconds = 3,
            }).ToUrl(Route);
            s.StatusCodeShouldBe(204);
        });
        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var res = await searchTool.InvokeAsync(searchCall, ctx, scope.ServiceProvider, CancellationToken.None);
            res.Outcome.ShouldBe(ToolOutcome.Succeeded);
            res.Content.ShouldContain("External fact: likes espresso");
            res.Content.ShouldNotContain("User prefers dark roast coffee");
        }
        extServer.RecallStatus = 500;
        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var res = await searchTool.InvokeAsync(searchCall, ctx, scope.ServiceProvider, CancellationToken.None);
            res.Outcome.ShouldBe(ToolOutcome.Succeeded);
            res.Content.ShouldContain("User prefers dark roast coffee");
        }

        // Cross-user private bank-key isolation: Person B gets distinct private:{personB} bankKey
        extServer.RecallStatus = 200;
        var member = (await f.AddPersonAsync(admin, "MemberB")).PersonId;
        var memberRoomId = Room.PrivateRoomId(new PersonId(member), new AgentId(agentId));
        var memberThreadId = Guid.NewGuid();
        var memberTurnId = Guid.NewGuid();
        var memberMsgId = Guid.NewGuid();
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            session.Events.StartStream<ConversationThread>(memberThreadId,
                new ThreadStarted(memberThreadId, memberRoomId, orgId, "MemberB Private", member));
            session.Store(new MessageRecord
            {
                Id = memberMsgId, OrgId = orgId, RoomId = memberRoomId, ThreadId = memberThreadId,
                AuthorId = member.ToString(), AuthorKind = AuthorKind.Person, Text = "Hi"
            });
            session.Store(new TurnRecord
            {
                Id = memberTurnId, ThreadId = memberThreadId,
                Agent = agentId, TriggerMessageId = memberMsgId, Status = TurnStatus.Started
            });
            await session.SaveChangesAsync();
        }
        var memberCtx = new TurnContext(
            new OrgId(orgId), new RoomId(memberRoomId), new ThreadId(memberThreadId), new PersonId(member),
            new HashSet<PersonId> { new(member) }, new AgentId(agentId), null,
            [new Initiator(InitiatorKind.Person, member.ToString())], new TurnId(memberTurnId));

        await f.Host.ExecuteAndWaitAsync(async () =>
        {
            await using var scope = f.Host.Services.CreateAsyncScope();
            var r = await saveTool.InvokeAsync(
                new ToolCall("c4", MemoryTools.Save, """{"text":"MemberB likes matcha"}"""),
                memberCtx, scope.ServiceProvider, CancellationToken.None);
            r.Outcome.ShouldBe(ToolOutcome.Succeeded);
        });
        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            await searchTool.InvokeAsync(new ToolCall("c5", MemoryTools.Search, """{"query":"matcha"}"""), memberCtx, scope.ServiceProvider, CancellationToken.None);
        }
        var adminBank = $"mesh:org:{orgId:N}:private:{admin:N}";
        var memberBank = $"mesh:org:{orgId:N}:private:{member:N}";
        extServer.Requests.Any(r => r.Path == "/retain" && r.Body.Contains(memberBank) && !r.Body.Contains(adminBank)).ShouldBeTrue();
        extServer.Requests.Any(r => r.Path == "/recall" && r.Body.Contains(memberBank) && !r.Body.Contains(adminBank)).ShouldBeTrue();
    }

    [Fact]
    public async Task test_endpoint_validates_bad_url_and_does_not_exfiltrate_key_to_different_origin()
    {
        await using var otherServer = await LocalExternalServer.StartAsync();
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;

        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new
            {
                providerKind = "Hindsight",
                baseUrl = "https://original.example.com",
                apiKey = SecretKey,
                mode = "Augment",
                timeoutSeconds = 3,
            }).ToUrl(Route);
            s.StatusCodeShouldBe(204);
        });

        // Invalid BaseUrl returns 400
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new { providerKind = "Hindsight", baseUrl = "not-a-url" }).ToUrl($"{Route}/test");
            s.StatusCodeShouldBe(400);
        });

        // Testing against a different origin MUST NOT send the stored API key
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new { providerKind = "Hindsight", baseUrl = otherServer.BaseUrl }).ToUrl($"{Route}/test");
            s.StatusCodeShouldBeOk();
        });
        otherServer.Requests.Count.ShouldBe(1);
        otherServer.Requests[0].Path.ShouldBe("/health");
        otherServer.Requests[0].Auth.ShouldBeNull();
    }

    [Fact]
    public async Task forget_cascades_across_memory_learned_tool_thread_and_room_deletes_and_discloses_unsupported_mcp()
    {
        await using var extServer = await LocalExternalServer.StartAsync();
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var orgId = await f.OrgOfAsync(admin);
        var agentId = "ext-forget-agent";
        var privateRoomId = Room.PrivateRoomId(new PersonId(admin), new AgentId(agentId));
        var sharedRoomId = Guid.NewGuid();
        var threadId = Guid.NewGuid();
        var noteHttpId = Guid.NewGuid();
        var noteToolId = Guid.NewGuid();
        var learnedHttpId = Guid.NewGuid();
        var learnedThreadId = Guid.NewGuid();
        var roomNoteId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new
            {
                providerKind = "Hindsight",
                baseUrl = extServer.BaseUrl,
                bankPrefix = "mesh",
                apiKey = SecretKey,
                mode = "Augment",
                timeoutSeconds = 3,
            }).ToUrl(Route);
            s.StatusCodeShouldBe(204);
        });

        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Store(new AgentDefinition { Id = agentId, OrgId = orgId, DisplayName = "ExtAgent", Provider = "echo", Model = "m" });
            session.Store(new Room { Id = privateRoomId, OrgId = orgId, Name = "Private", Kind = RoomKind.Private, Owner = admin, People = [admin], Agents = [agentId] });
            session.Store(new Room { Id = sharedRoomId, OrgId = orgId, Name = "Shared Forget Room", Kind = RoomKind.Shared, Owner = admin, People = [admin], Agents = [agentId] });
            session.Events.StartStream<ConversationThread>(threadId, new ThreadStarted(threadId, privateRoomId, orgId, "Forget Thread", admin));
            var msgId = Guid.NewGuid();
            var turnId = Guid.NewGuid();
            session.Store(new MessageRecord { Id = msgId, OrgId = orgId, RoomId = privateRoomId, ThreadId = threadId, Scope = Scope.Room(new RoomId(privateRoomId)).ToString(), AuthorId = admin.ToString(), AuthorKind = AuthorKind.Person, Text = "Fact" });
            session.Store(new TurnRecord { Id = turnId, ThreadId = threadId, Agent = agentId, TriggerMessageId = msgId, Status = TurnStatus.Started });
            session.Store(new Memory { Id = noteHttpId, OrgId = orgId, Scope = Scope.Person(new PersonId(admin)).ToString(), Text = "HTTP note", SavedBy = admin, Agent = agentId, At = now, ThreadId = threadId });
            session.Store(new Memory { Id = noteToolId, OrgId = orgId, Scope = Scope.Person(new PersonId(admin)).ToString(), Text = "Tool note", SavedBy = admin, Agent = agentId, At = now, ThreadId = threadId });
            session.Store(new Memory { Id = roomNoteId, OrgId = orgId, Scope = Scope.Room(new RoomId(sharedRoomId)).ToString(), Text = "Room note", SavedBy = admin, Agent = agentId, At = now });
            session.Store(new LearnedMemory { Id = learnedHttpId, OrgId = orgId, Home = Scope.Person(new PersonId(admin)).ToString(), Agent = agentId, ThreadId = threadId, Text = "HTTP learned", Sources = [msgId], At = now });
            session.Store(new LearnedMemory { Id = learnedThreadId, OrgId = orgId, Home = Scope.Person(new PersonId(admin)).ToString(), Agent = agentId, ThreadId = threadId, Text = "Thread learned", Sources = [msgId], At = now });
            await session.SaveChangesAsync();
        }

        // Hindsight supports forget -> /api/me/known reports false.
        var knownHindsight = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url("/api/me/known");
            s.StatusCodeShouldBeOk();
        })).ReadAsJsonAsync<Meshstead.Web.Memories.KnownPage>();
        knownHindsight!.ExternalMemoryWithoutDeletion.ShouldBeFalse();

        // 1. DELETE /api/me/memories/{id}
        await f.Host.ExecuteAndWaitAsync(async () =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(admin);
                s.Delete.Url($"/api/me/memories/{noteHttpId}");
                s.StatusCodeShouldBe(204);
            });
        });
        extServer.Requests.Any(r => r.Path == "/delete-doc" && r.Body.EndsWith(ExternalMemoryDocumentId.ForNote(noteHttpId), StringComparison.Ordinal)).ShouldBeTrue();

        // 2. DELETE /api/me/learned/{id}
        await f.Host.ExecuteAndWaitAsync(async () =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(admin);
                s.Delete.Url($"/api/me/learned/{learnedHttpId}");
                s.StatusCodeShouldBe(204);
            });
        });
        extServer.Requests.Any(r => r.Path == "/delete-doc" && r.Body.EndsWith(ExternalMemoryDocumentId.ForLearned(learnedHttpId), StringComparison.Ordinal)).ShouldBeTrue();

        // 3. memory_forget tool
        var ctx = new TurnContext(
            new OrgId(orgId), new RoomId(privateRoomId), new ThreadId(threadId), new PersonId(admin),
            new HashSet<PersonId> { new(admin) }, new AgentId(agentId), null,
            [new Initiator(InitiatorKind.Person, admin.ToString())], new TurnId(Guid.NewGuid()));
        await f.Host.ExecuteAndWaitAsync(async () =>
        {
            await using var scope = f.Host.Services.CreateAsyncScope();
            var tool = new MemoryForgetTool(TimeProvider.System);
            var res = await tool.InvokeAsync(new ToolCall("f1", MemoryTools.Forget, $$"""{"id":"{{noteToolId}}"}"""), ctx, scope.ServiceProvider, CancellationToken.None);
            res.Outcome.ShouldBe(ToolOutcome.Succeeded);
        });
        extServer.Requests.Any(r => r.Path == "/delete-doc" && r.Body.EndsWith(ExternalMemoryDocumentId.ForNote(noteToolId), StringComparison.Ordinal)).ShouldBeTrue();

        // 4. DeleteThread cascades ForgetExternalMemory for remaining LearnedMemory in thread.
        await f.Host.ExecuteAndWaitAsync(async () =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(admin);
                s.Delete.Url($"/api/threads/{threadId}");
                s.StatusCodeShouldBe(202);
            });
        });
        extServer.Requests.Any(r => r.Path == "/delete-doc" && r.Body.EndsWith(ExternalMemoryDocumentId.ForLearned(learnedThreadId), StringComparison.Ordinal)).ShouldBeTrue();

        // 5. DeleteRoom cascades ForgetExternalMemory with DeleteEntireBank on dedicated unmapped room bank.
        await f.Host.ExecuteAndWaitAsync(async () =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(admin);
                s.Delete.Url($"/api/rooms/{sharedRoomId}");
                s.StatusCodeShouldBe(202);
            });
        });
        var expectedRoomBank = $"mesh:org:{orgId:N}:room:{sharedRoomId:N}";
        extServer.Requests.Any(r => r.Path == "/delete-bank" && r.Body == expectedRoomBank).ShouldBeTrue();

        // MCP provider without McpForgetTool sets SupportsForget: false, externalMemoryWithoutDeletion: true, and returns NotSupported.
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Store(new McpServer
            {
                Id = Guid.NewGuid(),
                OrgId = orgId,
                Slug = "mem0",
                Name = "Mem0",
                Transport = McpTransportKind.Stdio,
                Command = "mem0-mcp",
                Enabled = true,
                Tools =
                [
                    new McpToolSpec("search", "mcp_mem0_search", "Search memories", "{}", ToolEffect.Read, ReadOnlyHint: true, DestructiveHint: false),
                    new McpToolSpec("add", "mcp_mem0_add", "Add memory", "{}", ToolEffect.Write, ReadOnlyHint: false, DestructiveHint: false),
                    new McpToolSpec("delete_memory", "mcp_mem0_delete_memory", "Delete memory", "{}", ToolEffect.Write, ReadOnlyHint: false, DestructiveHint: true),
                ],
            });
            await session.SaveChangesAsync();
        }
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new
            {
                providerKind = "Mcp",
                mcpServerSlug = "mem0",
                mcpRecallTool = "search",
                mcpRetainTool = "add",
                mcpForgetTool = (string?)null,
                mode = "Augment",
                timeoutSeconds = 3,
            }).ToUrl(Route);
            s.StatusCodeShouldBe(204);
        });
        var mcpViewNoForget = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url(Route);
            s.StatusCodeShouldBeOk();
        })).ReadAsJsonAsync<ExternalMemoryProviderView>();
        mcpViewNoForget!.SupportsForget.ShouldBeFalse();
        var knownMcp = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url("/api/me/known");
            s.StatusCodeShouldBeOk();
        })).ReadAsJsonAsync<Meshstead.Web.Memories.KnownPage>();
        knownMcp!.ExternalMemoryWithoutDeletion.ShouldBeTrue();

        var docId = ExternalMemoryDocumentId.ForNote(Guid.NewGuid());
        var privateScopeKey = ExternalMemoryScopeKey.ForPrivate(orgId, admin);
        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var extProvider = scope.ServiceProvider.GetRequiredService<IExternalMemoryProvider>();
            var noForgetRes = await extProvider.ForgetAsync(
                new ExternalMemoryForgetRequest(orgId, privateScopeKey, [docId], PersonId: admin, IsPrivateChat: true),
                CancellationToken.None);
            noForgetRes.Outcome.ShouldBe(ExternalMemoryForgetOutcome.NotSupported);
        }

        // MCP provider WITH McpForgetTool sets SupportsForget: true, externalMemoryWithoutDeletion: false, and invokes the configured tool.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new
            {
                providerKind = "Mcp",
                mcpServerSlug = "mem0",
                mcpRecallTool = "search",
                mcpRetainTool = "add",
                mcpForgetTool = "delete_memory",
                mcpForgetIdArg = "memory_id",
                mcpScopeArg = "bank_id",
                mode = "Augment",
                timeoutSeconds = 3,
            }).ToUrl(Route);
            s.StatusCodeShouldBe(204);
        });
        var mcpViewWithForget = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url(Route);
            s.StatusCodeShouldBeOk();
        })).ReadAsJsonAsync<ExternalMemoryProviderView>();
        mcpViewWithForget!.SupportsForget.ShouldBeTrue();
        var knownMcpWithForget = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url("/api/me/known");
            s.StatusCodeShouldBeOk();
        })).ReadAsJsonAsync<Meshstead.Web.Memories.KnownPage>();
        knownMcpWithForget!.ExternalMemoryWithoutDeletion.ShouldBeFalse();

        var fakeStdio = new RecordingMcpStdioClient();
        var mcpProvider = new McpExternalMemoryProvider(
            f.Host.DocumentStore(),
            f.Host.Services.GetRequiredService<IServiceScopeFactory>(),
            fakeStdio,
            NullLogger<McpExternalMemoryProvider>.Instance);
        var forgetRes = await mcpProvider.ForgetAsync(
            new ExternalMemoryForgetRequest(orgId, privateScopeKey, [docId], PersonId: admin, IsPrivateChat: true),
            CancellationToken.None);
        forgetRes.Outcome.ShouldBe(ExternalMemoryForgetOutcome.Deleted);
        forgetRes.DeletedCount.ShouldBe(1);
        var call = fakeStdio.Calls.ShouldHaveSingleItem();
        call.ToolName.ShouldBe("delete_memory");
        using var argsDoc = JsonDocument.Parse(call.ArgumentsJson);
        argsDoc.RootElement.GetProperty("memory_id").GetString().ShouldBe(docId);
        argsDoc.RootElement.GetProperty("bank_id").GetString().ShouldBe(privateScopeKey);
    }

    private sealed class RecordingMcpStdioClient : IMcpStdioClient
    {
        public List<(string ToolName, string ArgumentsJson)> Calls { get; } = [];

        public Task<McpSyncResult> DiscoverToolsAsync(
            OrgId org,
            string slug,
            string command,
            IReadOnlyList<string> args,
            IReadOnlyDictionary<string, string> env,
            CancellationToken ct,
            IReadOnlyDictionary<string, string>? plainEnv = null) =>
            Task.FromResult(new McpSyncResult([]));

        public Task<McpCallResult> CallToolAsync(
            OrgId org,
            RoomId? room,
            McpServer server,
            IReadOnlyDictionary<string, string> env,
            string remoteToolName,
            string argumentsJson,
            CancellationToken ct,
            IReadOnlyDictionary<string, string>? plainEnv = null,
            string? workspaceKeyOverride = null,
            IMcpElicitationHandler? elicitationHandler = null)
        {
            Calls.Add((remoteToolName, argumentsJson));
            return Task.FromResult(new McpCallResult(IsError: false, Content: "deleted"));
        }
    }
}
