using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Boards;
using Meshstead.Devices;
using Meshstead.Messages;
using Meshstead.Node;
using Meshstead.NodeProtocol;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;
using Meshstead.Web.Admin;
using Meshstead.Web.Boards;
using Meshstead.Web.Chat;
using Meshstead.Web.Devices;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public sealed class ExternalAcpAgentsTests(MeshsteadFixture f) : IAsyncLifetime
{
    private string _tempRoot = "";
    private string _fakeHome = "";
    private string _repoDir = "";
    private string _configDir = "";
    private string _mockScriptPath = "";

    public async ValueTask InitializeAsync()
    {
        await f.ResetAsync();
        _tempRoot = Path.Combine(Path.GetTempPath(), "meshstead-acp-it-" + Guid.NewGuid().ToString("N")[..8]);
        _fakeHome = Path.Combine(_tempRoot, "home");
        _repoDir = Path.Combine(_fakeHome, "src", "myrepo");
        _configDir = Path.Combine(_fakeHome, ".config", "meshstead-node");
        Directory.CreateDirectory(_repoDir);
        Directory.CreateDirectory(_configDir);
        _mockScriptPath = Path.Combine(_tempRoot, "mock_acp.py");
        await File.WriteAllTextAsync(_mockScriptPath, MockAcpPythonScript);
    }

    public ValueTask DisposeAsync()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
        return ValueTask.CompletedTask;
    }

    private NodeWebSocketConnector TestServerWebSocketConnector() =>
        (uri, token, ct) =>
        {
            var wsClient = f.Host.Server.CreateWebSocketClient();
            wsClient.ConfigureRequest = req => req.Headers.Authorization = "Bearer " + token;
            return wsClient.ConnectAsync(uri, ct);
        };

    private async Task<NodePairExchangeResponse> PairDeviceAsync(Guid ownerId, string name = "DevBox")
    {
        var pairCodeRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(ownerId);
            s.Post.Json(new CreatePairCodeRequest(name)).ToUrl("/api/me/devices/pair-codes");
            s.StatusCodeShouldBe(200);
        });
        var created = pairCodeRes.ReadAsJson<PairCodeCreatedView>()!;

        var exchangeRes = await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.Post.Json(new NodePairExchangeRequest(created.Code, name, "Linux", "X64", "0.4.0-test"))
                .ToUrl("/api/node/pair/exchange");
            s.StatusCodeShouldBe(200);
        });
        return exchangeRes.ReadAsJson<NodePairExchangeResponse>()!;
    }

    private async Task<(SignalRNodeClient Client, LocalApprovalQueue Approvals, CancellationTokenSource Cts, Task RunTask)> ConnectAcpNodeAsync(
        Guid ownerId,
        NodePairExchangeResponse paired,
        params LocalAcpAgentConfig[] acpAgents)
    {
        var policy = NodePolicy.Create(new NodePolicyConfig
        {
            WorkspacePosture = NodeWorkspacePosture.DevToolchain,
            WorkspaceRoots = [new NodeWorkspaceRootConfig("myrepo", _repoDir)],
            AcpAgents = [.. acpAgents],
            ApprovalTimeoutSeconds = 30,
        }, _fakeHome, _configDir);

        var approvals = new LocalApprovalQueue();
        var wsExec = new NodeWorkspaceExecutor(policy);
        var acpRunner = new NodeAcpRunner(policy, wsExec, approvals, paired.DeviceName, paired.Token);
        var fileExec = new NodeFileToolExecutor(policy, approvals, paired.DeviceName, paired.Token);
        var creds = new NodeCredentials(
            f.Host.Server.BaseAddress.ToString().TrimEnd('/'),
            paired.HubPath,
            paired.DeviceId,
            paired.DeviceName,
            paired.Token,
            paired.TokenPrefix,
            DateTimeOffset.UtcNow);
        var client = new SignalRNodeClient(
            creds,
            policy,
            fileExec,
            TestServerWebSocketConnector(),
            workspaceExecutor: wsExec,
            acpRunner: acpRunner);

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runTask = Task.Run(() => client.RunOnceAsync(cts.Token, connected));
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await WaitUntilAsync(async () =>
        {
            var res = await f.Host.Scenario(s => { s.AsPerson(ownerId); s.Get.Url("/api/me/devices"); s.StatusCodeShouldBe(200); });
            var body = res.ReadAsJson<MyDevicesResponse>();
            return body?.Devices.Any(d => d.Id == paired.DeviceId && d.Online && (d.AcpAgents?.Count ?? 0) == acpAgents.Length) == true;
        });

        return (client, approvals, cts, runTask);
    }

    private static async Task DisconnectAsync(CancellationTokenSource cts, Task runTask)
    {
        await cts.CancelAsync();
        try { await runTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        cts.Dispose();
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> predicate, int timeoutMs = 8_000)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await predicate()) return;
            await Task.Delay(50);
        }
        throw new TimeoutException("Timed out waiting for condition.");
    }

    [Fact]
    public async Task hello_upserts_owner_only_acp_agents_and_hides_them_from_other_members_and_admins()
    {
        var admin1 = (await f.SetupOrgAsync("Owner Admin")).PersonId;
        var admin2 = (await f.AddPersonAsync(admin1, "Other Admin")).PersonId;
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin1);
            s.Put.Json(new { role = "Admin" }).ToUrl($"/api/admin/people/{admin2}/role");
            s.StatusCodeShouldBe(204);
        });
        var member = (await f.AddPersonAsync(admin1, "Member")).PersonId;
        var orgId = await f.OrgOfAsync(admin1);

        var paired = await PairDeviceAsync(member, "Member Laptop");
        var expectedAgentId = ExternalAgentIds.ForPersonalNode(paired.DeviceId, "coder");

        var node1 = await ConnectAcpNodeAsync(
            member,
            paired,
            new LocalAcpAgentConfig("coder", NodeAcpPresetKind.Custom, "Local Coder", "myrepo", "python3", [_mockScriptPath]));

        Guid ownerThreadId = Guid.Empty;
        try
        {
            // Owner sees the agent in GET /api/agents and GET /api/me/devices.
            await WaitUntilAsync(async () =>
            {
                var ownerAgentsRes = await f.Host.Scenario(s => { s.AsPerson(member); s.Get.Url("/api/agents"); s.StatusCodeShouldBe(200); });
                var ownerAgents = ownerAgentsRes.ReadAsJson<List<AgentView>>()!;
                return ownerAgents.Any(a => a.Id == expectedAgentId);
            });

            var ownerAgentsRes = await f.Host.Scenario(s => { s.AsPerson(member); s.Get.Url("/api/agents"); s.StatusCodeShouldBe(200); });
            var ownerAgent = ownerAgentsRes.ReadAsJson<List<AgentView>>()!.Single(a => a.Id == expectedAgentId);
            ownerAgent.Runtime.ShouldBe("ExternalAcp");
            ownerAgent.IsPersonalExternal.ShouldBeTrue();
            ownerAgent.External.ShouldNotBeNull();
            ownerAgent.External.DeviceId.ShouldBe(paired.DeviceId);
            ownerAgent.External.DeviceOnline.ShouldBeTrue();
            ownerAgent.External.DevicePaused.ShouldBeFalse();
            ownerAgent.External.DefaultWorkspaceRootAlias.ShouldBe("myrepo");

            var devicesRes = await f.Host.Scenario(s => { s.AsPerson(member); s.Get.Url("/api/me/devices"); s.StatusCodeShouldBe(200); });
            var advertised = devicesRes.ReadAsJson<MyDevicesResponse>()!.Devices.Single(d => d.Id == paired.DeviceId).AcpAgents;
            advertised.ShouldNotBeNull();
            advertised.Single().AgentId.ShouldBe(expectedAgentId);
            advertised.Single().Slug.ShouldBe("coder");

            // Neither another member NOR an Org Admin sees the personal ACP agent.
            foreach (var other in new[] { admin1, admin2 })
            {
                var otherAgentsRes = await f.Host.Scenario(s => { s.AsPerson(other); s.Get.Url("/api/agents"); s.StatusCodeShouldBe(200); });
                otherAgentsRes.ReadAsJson<List<AgentView>>()!.ShouldNotContain(a => a.Id == expectedAgentId);

                var otherSkillsUnreadRes = await f.Host.Scenario(s => { s.AsPerson(other); s.Get.Url("/api/skills/unread"); s.StatusCodeShouldBe(200); });
                (await otherSkillsUnreadRes.ReadAsTextAsync()).ShouldNotContain(expectedAgentId);

                var otherModelsRes = await f.Host.Scenario(s => { s.AsPerson(other); s.Get.Url("/v1/models"); s.StatusCodeShouldBe(200); });
                (await otherModelsRes.ReadAsTextAsync()).ShouldNotContain(expectedAgentId);

                await f.Host.Scenario(s =>
                {
                    s.AsPerson(other);
                    s.Post.Url($"/api/agents/{expectedAgentId}/private-room");
                    s.StatusCodeShouldBe(404);
                });

                await f.Host.Scenario(s =>
                {
                    s.AsPerson(other);
                    s.Put.Json(new UpdateAgent("Hijack", "", "external-acp", "custom"))
                        .ToUrl($"/api/agents/{expectedAgentId}");
                    s.StatusCodeShouldBe(404);
                });

                await f.Host.Scenario(s =>
                {
                    s.AsPerson(other);
                    s.Delete.Url($"/api/agents/{expectedAgentId}");
                    s.StatusCodeShouldBe(404);
                });
            }

            // Owner sees their own agent in /api/skills/unread; /v1/models excludes personal external ACP agents even for the owner.
            var ownerSkillsUnreadRes = await f.Host.Scenario(s => { s.AsPerson(member); s.Get.Url("/api/skills/unread"); s.StatusCodeShouldBe(200); });
            (await ownerSkillsUnreadRes.ReadAsTextAsync()).ShouldContain(expectedAgentId);
            var ownerModelsRes = await f.Host.Scenario(s => { s.AsPerson(member); s.Get.Url("/v1/models"); s.StatusCodeShouldBe(200); });
            (await ownerModelsRes.ReadAsTextAsync()).ShouldNotContain(expectedAgentId);

            // Owner CAN open their own private 1:1 room.
            var ownerRoomRes = await f.Host.Scenario(s =>
            {
                s.AsPerson(member);
                s.Post.Url($"/api/agents/{expectedAgentId}/private-room");
                s.StatusCodeShouldBe(200);
            });
            var ownerRoomId = ownerRoomRes.ReadAsJson<RoomCreated>()!.RoomId;
            ownerThreadId = await f.StartThreadAsync(member, ownerRoomId, "Archive Check Thread");
        }
        finally
        {
            await DisconnectAsync(node1.Cts, node1.RunTask);
        }

        // Reconnect with empty Agents list -> previously advertised agent is archived.
        var node2 = await ConnectAcpNodeAsync(member, paired);
        try
        {
            await WaitUntilAsync(async () =>
            {
                await using var q = f.Query();
                var doc = await q.LoadAsync<AgentDefinition>(expectedAgentId);
                return doc?.ArchivedAt is not null;
            });

            // Archived ACP agent returns 404 on private-room and queues 0 turns on thread message post.
            await f.Host.Scenario(s =>
            {
                s.AsPerson(member);
                s.Post.Url($"/api/agents/{expectedAgentId}/private-room");
                s.StatusCodeShouldBe(404);
            });

            var archivedTracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(10)).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            {
                await f.Host.Scenario(s =>
                {
                    s.AsPerson(member);
                    s.Post.Json(new { text = "Hello archived agent" }).ToUrl($"/api/threads/{ownerThreadId}/messages");
                    s.StatusCodeShouldBe(202);
                });
            }));
            archivedTracked.Sent.MessagesOf<RunTurn>().ShouldBeEmpty();
            archivedTracked.Sent.MessagesOf<RunExternalAgentTurn>().ShouldBeEmpty();
        }
        finally
        {
            await DisconnectAsync(node2.Cts, node2.RunTask);
        }

        // Edit DisplayName/Soul on the archived doc, then reconnect advertising it again -> unarchived & edits preserved!
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var doc = (await s.LoadAsync<AgentDefinition>(expectedAgentId))!;
            doc.OrgId.ShouldBe(orgId);
            doc.DisplayName = "Custom Name";
            doc.Soul = "Keep this soul.";
            s.Store(doc);
            await s.SaveChangesAsync();
        }

        var node3 = await ConnectAcpNodeAsync(
            member,
            paired,
            new LocalAcpAgentConfig("coder", NodeAcpPresetKind.Custom, "Local Coder", "myrepo", "python3", [_mockScriptPath]));
        try
        {
            await WaitUntilAsync(async () =>
            {
                await using var q = f.Query();
                var doc = await q.LoadAsync<AgentDefinition>(expectedAgentId);
                return doc is { ArchivedAt: null, DisplayName: "Custom Name", Soul: "Keep this soul." };
            });
        }
        finally
        {
            await DisconnectAsync(node3.Cts, node3.RunTask);
        }
    }

    [Fact]
    public async Task prohibited_surfaces_reject_personal_external_agents_even_for_owner_admin()
    {
        var admin = (await f.SetupOrgAsync("Owner Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        await f.CreateAgentAsync(admin);

        var paired = await PairDeviceAsync(admin, "Admin Laptop");
        var agentId = ExternalAgentIds.ForPersonalNode(paired.DeviceId, "coder");
        var node = await ConnectAcpNodeAsync(
            admin,
            paired,
            new LocalAcpAgentConfig("coder", NodeAcpPresetKind.Custom, "Admin Coder", "myrepo", "python3", [_mockScriptPath]));

        try
        {
            await WaitUntilAsync(async () =>
            {
                await using var q = f.Query();
                return await q.LoadAsync<AgentDefinition>(agentId) is not null;
            });

            // 1. Shared room create & SetRoomAgents -> 400
            var sharedRoomRes = await f.Host.Scenario(s =>
            {
                s.AsPerson(admin);
                s.Post.Json(new { name = "Bad Shared Room", people = new[] { member }, agents = new[] { agentId } })
                    .ToUrl("/api/rooms");
                s.StatusCodeShouldBe(400);
            });
            (await sharedRoomRes.ReadAsTextAsync()).ShouldContain("private 1-on-1 chat");

            var room = await f.CreateSharedRoomAsync(admin, "Good Shared Room", [member], ["jules"]);
            var setAgentsRes = await f.Host.Scenario(s =>
            {
                s.AsPerson(admin);
                s.Put.Json(new[] { agentId }).ToUrl($"/api/rooms/{room}/agents");
                s.StatusCodeShouldBe(400);
            });
            (await setAgentsRes.ReadAsTextAsync()).ShouldContain("private 1-on-1 chat");

            // 2. Scheduled job -> 400
            var jobRes = await f.Host.Scenario(s =>
            {
                s.AsPerson(admin);
                s.Post.Json(new
                {
                    name = "Forbidden Job",
                    agent = agentId,
                    cron = "0 9 * * *",
                    instruction = "Do work",
                }).ToUrl("/api/jobs");
                s.StatusCodeShouldBe(400);
            });
            (await jobRes.ReadAsTextAsync()).ShouldContain("unattended scheduled jobs");

            // 3. Work board settings & card assignee -> 400
            var boardRes = await f.Host.Scenario(s =>
            {
                s.AsPerson(admin);
                s.Post.Json(new { name = "Board" }).ToUrl("/api/boards");
                s.StatusCodeShouldBe(201);
            });
            var boardId = boardRes.ReadAsJson<BoardCreatedResponse>()!.Board.Id;

            var boardSettingsRes = await f.Host.Scenario(s =>
            {
                s.AsPerson(admin);
                s.Put.Json(new { reviewerAgentId = agentId }).ToUrl($"/api/boards/{boardId}/settings");
                s.StatusCodeShouldBe(400);
            });
            (await boardSettingsRes.ReadAsTextAsync()).ShouldContain("shared work boards");

            var cardRes = await f.Host.Scenario(s =>
            {
                s.AsPerson(admin);
                s.Post.Json(new { title = "Card", assigneeId = agentId, assigneeKind = "Agent" })
                    .ToUrl($"/api/boards/{boardId}/cards");
                s.StatusCodeShouldBe(400);
            });
            (await cardRes.ReadAsTextAsync()).ShouldContain("shared work boards");

            // 4. API key default agent -> 400
            await f.Host.Scenario(s =>
            {
                s.AsPerson(admin);
                s.Post.Json(new { name = "My Key", defaultAgentId = agentId }).ToUrl("/api/me/api-keys");
                s.StatusCodeShouldBe(400);
            });

            // 5. PUT /api/agents/{id} refuses mutating provider/model/tools/routing (400), allows name/soul edit (204)
            await f.Host.Scenario(s =>
            {
                s.AsPerson(admin);
                s.Put.Json(new UpdateAgent("Renamed", "Soul", "openai", "gpt-4o"))
                    .ToUrl($"/api/agents/{agentId}");
                s.StatusCodeShouldBe(400);
            });

            await f.Host.Scenario(s =>
            {
                s.AsPerson(admin);
                s.Put.Json(new UpdateAgent("Renamed", "New soul", "external-acp", "custom"))
                    .ToUrl($"/api/agents/{agentId}");
                s.StatusCodeShouldBe(204);
            });
        }
        finally
        {
            await DisconnectAsync(node.Cts, node.RunTask);
        }
    }

    [Fact]
    public async Task admin_toggle_external_node_agents_archives_agents_and_deletes_sessions()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        var orgId = await f.OrgOfAsync(admin);

        // Member gets 403.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Put.Json(new ExternalNodeAgentsSettingRequest(false)).ToUrl("/api/admin/external-node-agents");
            s.StatusCodeShouldBe(403);
        });

        var paired = await PairDeviceAsync(member, "Member Box");
        var agentId = ExternalAgentIds.ForPersonalNode(paired.DeviceId, "coder");
        var node = await ConnectAcpNodeAsync(
            member,
            paired,
            new LocalAcpAgentConfig("coder", NodeAcpPresetKind.Custom, "Coder", "myrepo", "python3", [_mockScriptPath]));

        try
        {
            await WaitUntilAsync(async () =>
            {
                await using var q = f.Query();
                return await q.LoadAsync<AgentDefinition>(agentId) is not null;
            });

            // Seed an ExternalAgentSession.
            var sessionAccess = f.Host.Services.GetRequiredService<IExternalAgentSessionAccess>();
            var threadId = Guid.NewGuid();
            await sessionAccess.SaveAsync(new ExternalAgentSession
            {
                OrgId = orgId,
                OwnerPersonId = member,
                ThreadId = threadId,
                AgentId = agentId,
                DeviceId = paired.DeviceId,
                AcpSessionId = "sess-to-delete",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            }, CancellationToken.None);

            // Admin disables external node agents.
            await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            {
                var res = await f.Host.Scenario(s =>
                {
                    s.AsPerson(admin);
                    s.Put.Json(new ExternalNodeAgentsSettingRequest(false)).ToUrl("/api/admin/external-node-agents");
                    s.StatusCodeShouldBe(200);
                });
                res.ReadAsJson<ExternalNodeAgentsSettingView>()!.AllowExternalNodeAgents.ShouldBeFalse();
            }));

            var orgRes = await f.Host.Scenario(s =>
            {
                s.AsPerson(admin);
                s.Get.Url("/api/admin/org");
                s.StatusCodeShouldBe(200);
            });
            orgRes.ReadAsJson<OrgSettingsView>()!.AllowExternalNodeAgents.ShouldBeFalse();

            await using var q = f.Query();
            (await q.LoadAsync<AgentDefinition>(agentId))!.ArchivedAt.ShouldNotBeNull();
            (await new ExternalAgentSessionStore(q).ListByOrgAsync(orgId, CancellationToken.None)).ShouldBeEmpty();
        }
        finally
        {
            await DisconnectAsync(node.Cts, node.RunTask);
        }
    }

    [Fact]
    public async Task live_node_hub_executes_acp_turn_streams_plan_and_dual_surface_permissions_and_resumes_session()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        var orgId = await f.OrgOfAsync(admin);

        var paired = await PairDeviceAsync(member, "WSL Workstation");
        var agentId = ExternalAgentIds.ForPersonalNode(paired.DeviceId, "coder");
        var node = await ConnectAcpNodeAsync(
            member,
            paired,
            new LocalAcpAgentConfig("coder", NodeAcpPresetKind.Custom, "Mock Coder", "myrepo", "python3", [_mockScriptPath]));

        try
        {
            await WaitUntilAsync(async () =>
            {
                await using var q = f.Query();
                return await q.LoadAsync<AgentDefinition>(agentId) is not null;
            });

            var roomRes = await f.Host.Scenario(s =>
            {
                s.AsPerson(member);
                s.Post.Url($"/api/agents/{agentId}/private-room");
                s.StatusCodeShouldBe(200);
            });
            var roomId = roomRes.ReadAsJson<RoomCreated>()!.RoomId;
            var threadId = await f.StartThreadAsync(member, roomId, "ACP Live Test");

            // Turn 1: triggers plan + permission_request; resolve via WEB grant endpoint!
            var postTask = Task.Run(async () =>
            {
                await f.Host.Scenario(s =>
                {
                    s.AsPerson(member);
                    s.Post.Json(new { text = "PLEASE_ASK_PERM web turn 1" }).ToUrl($"/api/threads/{threadId}/messages");
                    s.StatusCodeShouldBe(202);
                });
            });
            await postTask;

            // Wait for the server-side ApprovalRequested card to appear on the thread.
            PendingApproval? pending = null;
            await WaitUntilAsync(async () =>
            {
                await using var q = f.Query();
                var thread = await q.Events.AggregateStreamAsync<ConversationThread>(threadId);
                pending = thread?.PendingApprovals.Values.FirstOrDefault(p => p.Target == AcpApprovals.Target);
                return pending is not null;
            }, timeoutMs: 12_000);

            pending.ShouldNotBeNull();
            pending.TurnKey.ShouldBe(AcpApprovals.TurnKey);

            // Grant from Web API -> pushes DeliverAcpPermissionDecision to node, resolves local prompt, finishes turn!
            await f.Host.Scenario(s =>
            {
                s.AsPerson(member);
                s.Post.Url($"/api/threads/{threadId}/approvals/{pending.TurnId}/{pending.CallId}/grant?mode=once");
                s.StatusCodeShouldBe(204);
            });

            // Wait for Turn 1 reply + ExternalAgentSession persistence + TurnChecklistUpdated event.
            ExternalAgentSession? savedSession = null;
            await WaitUntilAsync(async () =>
            {
                await using var q = f.Query();
                var events = await q.Events.FetchStreamAsync(threadId);
                var msgs = events.Select(e => e.Data).OfType<MessagePosted>().Where(m => m.AuthorKind == AuthorKind.Agent).ToList();
                var hasPlan = events.Select(e => e.Data).OfType<TurnChecklistUpdated>().Any();
                savedSession = await new ExternalAgentSessionStore(q).GetAsync(orgId, threadId, agentId, paired.DeviceId, CancellationToken.None);
                return msgs.Count >= 1 && hasPlan && savedSession is not null;
            }, timeoutMs: 15_000);

            savedSession.ShouldNotBeNull();
            var sessionId1 = savedSession.AcpSessionId;
            sessionId1.ShouldStartWith("sess-");

            var events1 = await f.ThreadEventsAsync(threadId);
            var agentMsg1 = events1.OfType<MessagePosted>().First(m => m.AuthorKind == AuthorKind.Agent);
            agentMsg1.Text.ShouldContain("approved:allow_once");

            // Turn 2: triggers permission_request; resolve LOCALLY on node! Verifies session resume too!
            await f.Host.Scenario(s =>
            {
                s.AsPerson(member);
                s.Post.Json(new { text = "PLEASE_ASK_PERM local turn 2" }).ToUrl($"/api/threads/{threadId}/messages");
                s.StatusCodeShouldBe(202);
            });

            string? localPromptId = null;
            await WaitUntilAsync(() =>
            {
                var items = node.Approvals.ListPending();
                if (items.Count > 0)
                {
                    localPromptId = items[0].ApprovalId;
                    return Task.FromResult(true);
                }
                return Task.FromResult(false);
            }, timeoutMs: 12_000);

            // Wait until the Web card is also created before resolving locally so we assert dual-surface close.
            await WaitUntilAsync(async () =>
            {
                await using var q = f.Query();
                var thread = await q.Events.AggregateStreamAsync<ConversationThread>(threadId);
                return thread?.PendingApprovals.Values.Any(p => p.Target == AcpApprovals.Target) == true;
            }, timeoutMs: 12_000);

            node.Approvals.TryResolve(localPromptId!, NodeApprovalDecision.AllowOnce).ShouldBeTrue();

            await WaitUntilAsync(async () =>
            {
                await using var q = f.Query();
                var thread = await q.Events.AggregateStreamAsync<ConversationThread>(threadId);
                var events = await q.Events.FetchStreamAsync(threadId);
                var msgs = events.Select(e => e.Data).OfType<MessagePosted>().Where(m => m.AuthorKind == AuthorKind.Agent).ToList();
                return msgs.Count >= 2 && (thread?.PendingApprovals.Count ?? -1) == 0;
            }, timeoutMs: 15_000);

            var events2 = await f.ThreadEventsAsync(threadId);
            var agentMsg2 = events2.OfType<MessagePosted>().Where(m => m.AuthorKind == AuthorKind.Agent).Last();
            agentMsg2.Text.ShouldContain($"resumed:{sessionId1}");
            agentMsg2.Text.ShouldContain("approved:allow_once");
        }
        finally
        {
            await DisconnectAsync(node.Cts, node.RunTask);
        }
    }

    private const string MockAcpPythonScript = """
import json, sys, uuid

sessions = {}

def send(obj):
    sys.stdout.write(json.dumps(obj) + "\n")
    sys.stdout.flush()

for line in sys.stdin:
    line = line.strip()
    if not line:
        continue
    msg = json.loads(line)
    method = msg.get("method")
    mid = msg.get("id")
    params = msg.get("params") or {}

    if method == "initialize":
        send({"jsonrpc": "2.0", "id": mid, "result": {
            "protocolVersion": 1,
            "agentCapabilities": {"loadSession": True},
        }})
    elif method == "session/new":
        sid = "sess-" + uuid.uuid4().hex[:8]
        sessions[sid] = {"loaded": False}
        send({"jsonrpc": "2.0", "id": mid, "result": {"sessionId": sid}})
    elif method == "session/load":
        sid = params.get("sessionId")
        if sid:
            sessions[sid] = {"loaded": True}
            send({"jsonrpc": "2.0", "id": mid, "result": {"sessionId": sid}})
        else:
            send({"jsonrpc": "2.0", "id": mid, "error": {"code": -32000, "message": "not found"}})
    elif method == "session/prompt":
        sid = params.get("sessionId")
        prompt_items = params.get("prompt") or []
        text = " ".join(p.get("text", "") for p in prompt_items if isinstance(p, dict))
        prefix = f"resumed:{sid} " if sessions.get(sid, {}).get("loaded") else "fresh "

        send({"jsonrpc": "2.0", "method": "session/update", "params": {
            "sessionId": sid,
            "update": {
                "sessionUpdate": "plan",
                "entries": [
                    {"content": "Read request", "status": "completed"},
                    {"content": "Execute action", "status": "in_progress"},
                ],
            },
        }})

        outcome_text = prefix
        if "PLEASE_ASK_PERM" in text:
            perm_id = "perm-req-1"
            send({"jsonrpc": "2.0", "id": perm_id, "method": "session/request_permission", "params": {
                "sessionId": sid,
                "toolCall": {"title": "Run mock command", "kind": "execute"},
                "options": [
                    {"optionId": "allow_once", "name": "Allow once", "kind": "allow_once"},
                    {"optionId": "allow_always", "name": "Allow turn", "kind": "allow_always"},
                    {"optionId": "reject_once", "name": "Deny", "kind": "reject_once"},
                ],
            }})
            resp_line = sys.stdin.readline()
            resp = json.loads(resp_line)
            opt = resp.get("result", {}).get("outcome", {}).get("optionId", "cancelled")
            outcome_text += f"approved:{opt}"
        else:
            outcome_text += "ok"

        send({"jsonrpc": "2.0", "method": "session/update", "params": {
            "sessionId": sid,
            "update": {
                "sessionUpdate": "agent_message_chunk",
                "content": {"type": "text", "text": outcome_text},
            },
        }})
        send({"jsonrpc": "2.0", "id": mid, "result": {"stopReason": "end_turn"}})
""";
}
