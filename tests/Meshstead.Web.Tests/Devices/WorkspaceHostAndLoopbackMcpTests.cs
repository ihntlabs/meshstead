using System.Diagnostics;
using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Devices;
using Meshstead.Knowledge;
using Meshstead.Memories;
using Meshstead.Messages;
using Meshstead.Node;
using Meshstead.NodeProtocol;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Turns;
using Meshstead.Web.Admin;
using Meshstead.Web.Chat;
using Meshstead.Web.Devices;
using Meshstead.Web.Knowledge;
using Meshstead.Web.WorkspaceBindings;
using Meshstead.WorkspaceBindings;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Devices;

[Collection("meshstead")]
public sealed class WorkspaceHostAndLoopbackMcpTests(MeshsteadFixture f) : IAsyncLifetime
{
    private string _tempRoot = "";
    private string _fakeHome = "";
    private string _repoDir = "";
    private string _configDir = "";
    private string _mockLoopbackScriptPath = "";

    public async ValueTask InitializeAsync()
    {
        await f.ResetAsync();
        _tempRoot = Path.Combine(Path.GetTempPath(), "meshstead-s3-it-" + Guid.NewGuid().ToString("N")[..8]);
        _fakeHome = Path.Combine(_tempRoot, "home");
        _repoDir = Path.Combine(_fakeHome, "src", "teamrepo");
        _configDir = Path.Combine(_fakeHome, ".config", "meshstead-node");
        Directory.CreateDirectory(_repoDir);
        Directory.CreateDirectory(_configDir);
        InitGitRepo(_repoDir);
        _mockLoopbackScriptPath = Path.Combine(_tempRoot, "mock_loopback_acp.py");
        await File.WriteAllTextAsync(_mockLoopbackScriptPath, MockLoopbackAcpPythonScript);
    }

    public ValueTask DisposeAsync()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
        return ValueTask.CompletedTask;
    }

    private static void InitGitRepo(string dir)
    {
        RunGit(dir, "init");
        RunGit(dir, "config user.email test@example.local");
        RunGit(dir, "config user.name Test");
        File.WriteAllText(Path.Combine(dir, "README.md"), "# team repo\n");
        RunGit(dir, "add README.md");
        RunGit(dir, "commit -m init");
    }

    private static void RunGit(string dir, string args)
    {
        using var proc = Process.Start(new ProcessStartInfo("git", args)
        {
            WorkingDirectory = dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        proc.WaitForExit(10_000);
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"git {args} failed: {proc.StandardError.ReadToEnd()}");
    }

    private NodeWebSocketConnector TestServerWebSocketConnector() =>
        (uri, token, ct) =>
        {
            var wsClient = f.Host.Server.CreateWebSocketClient();
            wsClient.ConfigureRequest = req => req.Headers.Authorization = "Bearer " + token;
            return wsClient.ConnectAsync(uri, ct);
        };

    private async Task<NodePairExchangeResponse> PairPersonalDeviceAsync(Guid ownerId, string name = "DevLaptop")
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
            s.Post.Json(new NodePairExchangeRequest(created.Code, name, "Linux", "X64", "0.5.0-test"))
                .ToUrl("/api/node/pair/exchange");
            s.StatusCodeShouldBe(200);
        });
        return exchangeRes.ReadAsJson<NodePairExchangeResponse>()!;
    }

    private async Task<(WorkspaceHostPairCodeCreatedView Created, NodePairExchangeResponse Paired)> PairWorkspaceHostAsync(
        Guid adminId,
        string name = "BuildBox",
        WorkspaceHostScopeInput? scope = null)
    {
        var pairCodeRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(adminId);
            s.Post.Json(new CreateWorkspaceHostPairCodeRequest(name, scope))
                .ToUrl("/api/admin/workspace-hosts/pair-codes");
            s.StatusCodeShouldBe(200);
        });
        var created = pairCodeRes.ReadAsJson<WorkspaceHostPairCodeCreatedView>()!;

        var exchangeRes = await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.Post.Json(new NodePairExchangeRequest(created.Code, name, "Linux", "X64", "0.5.0-test"))
                .ToUrl("/api/node/pair/exchange");
            s.StatusCodeShouldBe(200);
        });
        var paired = exchangeRes.ReadAsJson<NodePairExchangeResponse>()!;
        return (created, paired);
    }

    private async Task<(SignalRNodeClient Client, CancellationTokenSource Cts, Task RunTask)> ConnectPersonalAcpNodeAsync(
        Guid ownerId,
        NodePairExchangeResponse paired,
        params LocalAcpAgentConfig[] acpAgents)
    {
        var policy = NodePolicy.Create(new NodePolicyConfig
        {
            WorkspacePosture = NodeWorkspacePosture.DevToolchain,
            WorkspaceRoots = [new NodeWorkspaceRootConfig("teamrepo", _repoDir)],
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

        return (client, cts, runTask);
    }

    private async Task<(SignalRNodeClient Client, CancellationTokenSource Cts, Task RunTask)> ConnectWorkspaceHostAsync(
        Guid adminId,
        NodePairExchangeResponse paired,
        NodeWorkspacePosture posture = NodeWorkspacePosture.DevToolchain,
        bool allowGitWorktrees = true,
        NodeWorkspaceRootConfig[]? roots = null,
        LocalAcpAgentConfig[]? acpAgents = null)
    {
        var policy = NodePolicy.Create(new NodePolicyConfig
        {
            Profile = NodeDeviceProfile.WorkspaceHost,
            WorkspacePosture = posture,
            AllowGitWorktrees = allowGitWorktrees,
            WorkspaceRoots = roots is not null ? [.. roots] : [],
            AcpAgents = acpAgents is not null ? [.. acpAgents] : [],
            ApprovalTimeoutSeconds = 30,
        }, _fakeHome, _configDir);

        var approvals = new LocalApprovalQueue();
        var wsExec = new NodeWorkspaceExecutor(policy);
        var acpRunner = acpAgents is { Length: > 0 }
            ? new NodeAcpRunner(policy, wsExec, approvals, paired.DeviceName, paired.Token)
            : null;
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
            var res = await f.Host.Scenario(s => { s.AsPerson(adminId); s.Get.Url("/api/admin/workspace-hosts"); s.StatusCodeShouldBe(200); });
            var body = res.ReadAsJson<AdminWorkspaceHostsResponse>();
            return body?.Hosts.Any(h => h.Id == paired.DeviceId && h.Online) == true;
        });

        return (client, cts, runTask);
    }

    private static async Task DisconnectAsync(CancellationTokenSource cts, Task runTask)
    {
        await cts.CancelAsync();
        try { await runTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        cts.Dispose();
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> predicate, int timeoutMs = 10_000)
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
    public async Task loopback_mcp_e2e_executes_allowed_tools_emits_render_card_blocks_forbidden_and_rejects_stale_calls()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        var orgId = await f.OrgOfAsync(admin);

        // Seed an org knowledge collection and document containing a searchable phrase.
        var col = (await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new { name = "Platform Docs", scopeKind = "Org" }).ToUrl("/api/knowledge/collections");
            s.StatusCodeShouldBe(201);
        })).ReadAsJson<KnowledgeCollectionView>()!;

        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new
            {
                path = "notes/loopback.md",
                content = "# Loopback Guide\nThe magic beacon phrase is AURORA-LOOPBACK-7741 for testing.\n",
            }).ToUrl($"/api/knowledge/collections/{col.Id}/documents");
            s.StatusCodeShouldBe(200);
        });

        var paired = await PairPersonalDeviceAsync(member, "Member Box");
        var agentId = ExternalAgentIds.ForPersonalNode(paired.DeviceId, "loopbot");
        var node = await ConnectPersonalAcpNodeAsync(
            member,
            paired,
            new LocalAcpAgentConfig("loopbot", NodeAcpPresetKind.Custom, "Loopbot", "teamrepo", "python3", [_mockLoopbackScriptPath]));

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
            var threadId = await f.StartThreadAsync(member, roomId, "Loopback Test");

            // Trigger a real turn through the HTTP message endpoint -> Wolverine -> RunExternalAgentTurnHandler -> NodeBridge -> NodeHub -> NodeAcpLoopbackMcpServer!
            await f.Host.Scenario(s =>
            {
                s.AsPerson(member);
                s.Post.Json(new { text = "Test loopback tools" }).ToUrl($"/api/threads/{threadId}/messages");
                s.StatusCodeShouldBe(202);
            });

            await WaitUntilAsync(async () =>
            {
                await using var q = f.Query();
                var evs = await q.Events.FetchStreamAsync(threadId);
                return evs.Select(e => e.Data).OfType<MessagePosted>().Any(m => m.AuthorKind == AuthorKind.Agent);
            }, timeoutMs: 20_000);

            var events = await f.ThreadEventsAsync(threadId);
            var agentMsg = events.OfType<MessagePosted>().LastOrDefault(m => m.AuthorKind == AuthorKind.Agent);
            agentMsg.ShouldNotBeNull();

            // Assert tools/list exposed allowed tools and excluded forbidden tools.
            agentMsg.Text.ShouldContain("listed_knowledge_search=True");
            agentMsg.Text.ShouldContain("listed_memory_save=True");
            agentMsg.Text.ShouldContain("listed_list_add=True");
            agentMsg.Text.ShouldContain("listed_render_card=True");
            agentMsg.Text.ShouldContain("listed_terminal=False");
            agentMsg.Text.ShouldContain("listed_admin_users=False");

            // Assert allowed calls succeeded with real platform data.
            agentMsg.Text.ShouldContain("knowledge_ok=True");
            agentMsg.Text.ShouldContain("AURORA-LOOPBACK-7741");
            agentMsg.Text.ShouldContain("memory_ok=True");
            agentMsg.Text.ShouldContain("list_ok=True");
            agentMsg.Text.ShouldContain("card_ok=True");

            // Assert forbidden tools were rejected fail-closed.
            agentMsg.Text.ShouldContain("terminal_err=True");
            agentMsg.Text.ShouldContain("admin_err=True");

            // Assert render_card emitted a real TurnPartAdded event in the thread stream.
            var partAdded = events.OfType<TurnPartAdded>().FirstOrDefault(p => p.Kind == TurnPartKinds.UiCard);
            partAdded.ShouldNotBeNull();
            partAdded.DataJson.ShouldContain("Loopback Status Card");

            // Assert memory_save persisted a real Memory document.
            await using (var q = f.Query())
            {
                var memories = await q.Query<Memory>().Where(m => m.OrgId == orgId).ToListAsync();
                memories.ShouldContain(m => m.Text.Contains("AURORA-MEM-992", StringComparison.Ordinal));
            }

            // Assert stale loopback tool call after turn exit fails closed on NodeConnectionRegistry / NodeHub.
            var registry = f.Host.Services.GetRequiredService<NodeConnectionRegistry>();
            registry.TryGetLiveConnectionId(paired.DeviceId, out var connId).ShouldBeTrue();
            var staleResult = await registry.InvokeAcpLoopbackToolAsync(
                connId,
                new NodeAcpLoopbackToolCallRequest("acp-stale-finished-turn", "req-stale", "current_time", "{}"),
                CancellationToken.None);
            staleResult.Ok.ShouldBeFalse();
            staleResult.IsError.ShouldBeTrue();
            staleResult.Content.ShouldContain("No active ACP turn");
        }
        finally
        {
            await DisconnectAsync(node.Cts, node.RunTask);
        }
    }

    [Fact]
    public async Task workspace_host_e2e_enforces_desktop_lock_shared_room_scope_binding_ws_run_and_disable_cascade()
    {
        var admin = (await f.SetupOrgAsync("Org Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Room Member")).PersonId;
        var outsider = (await f.AddPersonAsync(admin, "Outsider")).PersonId;
        var orgId = await f.OrgOfAsync(admin);
        await f.CreateAgentAsync(admin);

        var allowedRoom = await f.CreateSharedRoomAsync(admin, "Allowed Eng", [member], ["jules"]);
        var unscopedRoom = await f.CreateSharedRoomAsync(admin, "Unscoped Ops", [member], ["jules"]);

        // 1. Pair WorkspaceHost via admin endpoint.
        var (created, paired) = await PairWorkspaceHostAsync(admin, "CI Runner Host");
        created.CliCommand.ShouldContain("--profile workspace-host");
        created.CliCommand.ShouldContain(created.Code);

        // 2. Non-Off desktop capability on WorkspaceHost must hard-abort NodeHub.Hello.
        {
            var wsUri = new UriBuilder(new Uri(f.Host.Server.BaseAddress, NodeLimits.HubPath)) { Scheme = "ws" }.Uri;
            var wsClient = f.Host.Server.CreateWebSocketClient();
            wsClient.ConfigureRequest = req => req.Headers.Authorization = "Bearer " + paired.Token;
            using var ws = await wsClient.ConnectAsync(wsUri, CancellationToken.None);

            await ws.SendAsync(SignalRFraming.HandshakeFrame, System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None);
            var buf = new byte[4096];
            _ = await ws.ReceiveAsync(buf, CancellationToken.None);

            var rogueHello = new NodeHello(
                NodeLimits.ProtocolVersion,
                "0.5.0-rogue",
                "Linux",
                "X64",
                "rogue-host",
                new NodePosture(
                    Files: NodeFilesPosture.AllowInRoots, // disallowed on WorkspaceHost!
                    Shell: NodeShellPosture.Off,
                    AllowedRootCount: 1,
                    Profile: NodeDeviceProfile.WorkspaceHost,
                    WorkspacePosture: NodeWorkspacePosture.DevToolchain,
                    AllowGitWorktrees: true),
                Capabilities: [NodeToolNames.Exec],
                Profile: NodeDeviceProfile.WorkspaceHost,
                WorkspacePosture: NodeWorkspacePosture.DevToolchain,
                AllowGitWorktrees: true,
                WorkspaceRoots: [new NodeAdvertisedWorkspaceRoot("rogue-root", true, "rogue-root")]);

            await ws.SendAsync(SignalRFraming.EncodeHello(rogueHello), System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None);

            // Server must abort the socket promptly (skipping any SignalR ping/close-payload frames).
            var aborted = false;
            try
            {
                using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (ws.State == System.Net.WebSockets.WebSocketState.Open && !waitCts.IsCancellationRequested)
                {
                    var recv = await ws.ReceiveAsync(buf, waitCts.Token);
                    if (recv.MessageType == System.Net.WebSockets.WebSocketMessageType.Close)
                    {
                        aborted = true;
                        break;
                    }
                    // SignalR sends a Close frame JSON {"type":7,...}\x1e before closing the transport.
                    var text = System.Text.Encoding.UTF8.GetString(buf, 0, recv.Count);
                    if (text.Contains("\"type\":7", StringComparison.Ordinal))
                    {
                        aborted = true;
                        break;
                    }
                }
            }
            catch
            {
                aborted = true;
            }
            aborted.ShouldBeTrue("NodeHub.Hello must hard-abort WorkspaceHost with non-Off desktop capability.");

            var hostsCheck = (await f.Host.Scenario(s =>
            {
                s.AsPerson(admin);
                s.Get.Url("/api/admin/workspace-hosts");
                s.StatusCodeShouldBe(200);
            })).ReadAsJson<AdminWorkspaceHostsResponse>()!;
            hostsCheck.Hosts.Single(h => h.Id == paired.DeviceId).WorkspaceRoots.ShouldBeEmpty();
        }

        // 3. Connect legitimate headless WorkspaceHost with Git root + org-shared ACP agent.
        var hostConn = await ConnectWorkspaceHostAsync(
            admin,
            paired,
            posture: NodeWorkspacePosture.DevToolchain,
            allowGitWorktrees: true,
            roots: [new NodeWorkspaceRootConfig("teamrepo", _repoDir)],
            acpAgents: [new LocalAcpAgentConfig("team-coder", NodeAcpPresetKind.Custom, "Team Coder", "teamrepo", "python3", [_mockLoopbackScriptPath])]);

        var sharedAgentId = ExternalAgentIds.ForWorkspaceHost(paired.DeviceId, "team-coder");
        try
        {
            await WaitUntilAsync(async () =>
            {
                await using var q = f.Query();
                return await q.LoadAsync<AgentDefinition>(sharedAgentId) is { OwnerPersonId: null, ArchivedAt: null };
            });

            // 4. Admin listing exposes display leaf (not raw host path) and advertised ACP agent.
            var listRes = (await f.Host.Scenario(s =>
            {
                s.AsPerson(admin);
                s.Get.Url("/api/admin/workspace-hosts");
                s.StatusCodeShouldBe(200);
            })).ReadAsJson<AdminWorkspaceHostsResponse>()!;
            var hostView = listRes.Hosts.Single(h => h.Id == paired.DeviceId);
            hostView.Online.ShouldBeTrue();
            hostView.WorkspacePosture.ShouldBe("DevToolchain");
            hostView.AllowGitWorktrees.ShouldBeTrue();
            hostView.WorkspaceRoots.Single().Alias.ShouldBe("teamrepo");
            hostView.WorkspaceRoots.Single().Path.ShouldBe("teamrepo"); // leaf only, never raw _repoDir!
            hostView.AcpAgents.Single().Slug.ShouldBe("team-coder");

            // 5. Private room ID rejected in WorkspaceHost scope, org-shared wh-* agent rejected on private-room endpoint.
            var privateRoomId = await f.PrivateRoomAsync(admin);
            await f.Host.Scenario(s =>
            {
                s.AsPerson(admin);
                s.Put.Json(new WorkspaceHostScopeInput(
                    RoomScope: "SelectedRooms",
                    AllowedRoomIds: [privateRoomId],
                    AllowedBoardIds: [],
                    AllowScheduledJobs: false,
                    AllowSubagents: true))
                    .ToUrl($"/api/admin/workspace-hosts/{paired.DeviceId}/scope");
                s.StatusCodeShouldBe(400);
            });

            await f.Host.Scenario(s =>
            {
                s.AsPerson(admin);
                s.Post.Url($"/api/agents/{sharedAgentId}/private-room");
                s.StatusCodeShouldBe(400);
            });

            // 5b. Scope host strictly to allowedRoom.
            await f.Host.Scenario(s =>
            {
                s.AsPerson(admin);
                s.Put.Json(new WorkspaceHostScopeInput(
                    RoomScope: "SelectedRooms",
                    AllowedRoomIds: [allowedRoom],
                    AllowedBoardIds: [],
                    AllowScheduledJobs: false,
                    AllowSubagents: true))
                    .ToUrl($"/api/admin/workspace-hosts/{paired.DeviceId}/scope");
                s.StatusCodeShouldBe(200);
            });

            // 6. GET /api/rooms/{sharedRoomId}/workspace-binding checks:
            //    Outsider -> 404, non-admin member -> 200 (no eligible hosts leaked), admin -> 200 (eligible host visible).
            await f.Host.Scenario(s =>
            {
                s.AsPerson(outsider);
                s.Get.Url($"/api/rooms/{allowedRoom}/workspace-binding");
                s.StatusCodeShouldBe(404);
            });

            var memberView = (await f.Host.Scenario(s =>
            {
                s.AsPerson(member);
                s.Get.Url($"/api/rooms/{allowedRoom}/workspace-binding");
                s.StatusCodeShouldBe(200);
            })).ReadAsJson<RoomWorkspaceBindingView>()!;
            memberView.IsSharedRoom.ShouldBeTrue();
            memberView.CanManageBinding.ShouldBeFalse();
            memberView.AllowWorkspaceHosts.ShouldBeTrue();
            memberView.EligibleDevices.ShouldBeEmpty();

            var adminView = (await f.Host.Scenario(s =>
            {
                s.AsPerson(admin);
                s.Get.Url($"/api/rooms/{allowedRoom}/workspace-binding");
                s.StatusCodeShouldBe(200);
            })).ReadAsJson<RoomWorkspaceBindingView>()!;
            adminView.IsSharedRoom.ShouldBeTrue();
            adminView.CanManageBinding.ShouldBeTrue();
            adminView.EligibleDevices.ShouldContain(d => d.Id == paired.DeviceId);

            // 7. PUT /api/rooms/{sharedRoomId}/workspace-binding checks:
            //    Outsider -> 404, non-admin member -> 403, unscoped room -> 403, allowed room -> 200.
            await f.Host.Scenario(s =>
            {
                s.AsPerson(outsider);
                s.Put.Json(new PutRoomWorkspaceBindingRequest("node_worktree", paired.DeviceId, "teamrepo"))
                    .ToUrl($"/api/rooms/{allowedRoom}/workspace-binding");
                s.StatusCodeShouldBe(404);
            });

            await f.Host.Scenario(s =>
            {
                s.AsPerson(member);
                s.Put.Json(new PutRoomWorkspaceBindingRequest("node_worktree", paired.DeviceId, "teamrepo"))
                    .ToUrl($"/api/rooms/{allowedRoom}/workspace-binding");
                s.StatusCodeShouldBe(403);
            });

            await f.Host.Scenario(s =>
            {
                s.AsPerson(admin);
                s.Put.Json(new PutRoomWorkspaceBindingRequest("node_worktree", paired.DeviceId, "teamrepo"))
                    .ToUrl($"/api/rooms/{unscopedRoom}/workspace-binding");
                s.StatusCodeShouldBe(403);
            });

            var bound = (await f.Host.Scenario(s =>
            {
                s.AsPerson(admin);
                s.Put.Json(new PutRoomWorkspaceBindingRequest("node_worktree", paired.DeviceId, "teamrepo"))
                    .ToUrl($"/api/rooms/{allowedRoom}/workspace-binding");
                s.StatusCodeShouldBe(200);
            })).ReadAsJson<RoomWorkspaceBindingView>()!;
            bound.TargetKind.ShouldBe("node_worktree");
            bound.DeviceId.ShouldBe(paired.DeviceId);
            bound.RootAlias.ShouldBe("teamrepo");

            // 8. Execute ws_run via INodeBridge: allowed room succeeds, unscoped room rejected, desktop device_exec rejected.
            var bridge = f.Host.Services.GetRequiredService<INodeBridge>();
            var allowedThread = await f.StartThreadAsync(admin, allowedRoom, "Allowed Thread");
            var allowedTurn = new TurnContext(
                new OrgId(orgId),
                new RoomId(allowedRoom),
                new ThreadId(allowedThread),
                new PersonId(admin),
                new HashSet<PersonId> { new(admin), new(member) },
                new AgentId("jules"),
                ActingAgent: null,
                InitiatedBy: [new Initiator(InitiatorKind.Person, admin.ToString())],
                Turn: new TurnId(Guid.NewGuid()));

            var runArgs = JsonSerializer.Serialize(
                new WsRunArgs(
                    WorkspaceKey.ForRoom(allowedRoom),
                    "teamrepo",
                    WsTargetMode.Worktree,
                    "echo WS_HOST_EXEC_OK",
                    Stdin: null,
                    TimeoutSeconds: 15),
                NodeProtocolJsonContext.Default.WsRunArgs);

            var okRes = await bridge.InvokeWorkspaceAsync(
                new NodeWorkspaceCallRequest(
                    orgId,
                    admin,
                    paired.DeviceId,
                    WorkspaceKey.ForRoom(allowedRoom),
                    RequireDirectAllowed: false,
                    NodeWorkspaceToolNames.Run,
                    runArgs,
                    Turn: allowedTurn),
                CancellationToken.None);
            okRes.Ok.ShouldBeTrue(okRes.ErrorMessage);
            okRes.PayloadJson.ShouldContain("WS_HOST_EXEC_OK");

            var unscopedThread = await f.StartThreadAsync(admin, unscopedRoom, "Unscoped Thread");
            var unscopedTurn = new TurnContext(
                new OrgId(orgId),
                new RoomId(unscopedRoom),
                new ThreadId(unscopedThread),
                new PersonId(admin),
                new HashSet<PersonId> { new(admin), new(member) },
                new AgentId("jules"),
                ActingAgent: null,
                InitiatedBy: [new Initiator(InitiatorKind.Person, admin.ToString())],
                Turn: new TurnId(Guid.NewGuid()));
            var unscopedArgs = JsonSerializer.Serialize(
                new WsRunArgs(
                    WorkspaceKey.ForRoom(unscopedRoom),
                    "teamrepo",
                    WsTargetMode.Worktree,
                    "echo SHOULD_FAIL",
                    Stdin: null,
                    TimeoutSeconds: 15),
                NodeProtocolJsonContext.Default.WsRunArgs);

            var deniedRoomRes = await bridge.InvokeWorkspaceAsync(
                new NodeWorkspaceCallRequest(
                    orgId,
                    admin,
                    paired.DeviceId,
                    WorkspaceKey.ForRoom(unscopedRoom),
                    RequireDirectAllowed: false,
                    NodeWorkspaceToolNames.Run,
                    unscopedArgs,
                    Turn: unscopedTurn),
                CancellationToken.None);
            deniedRoomRes.Ok.ShouldBeFalse();
            deniedRoomRes.ErrorCode.ShouldBe("unauthorized_context");

            var deniedDesktopRes = await bridge.InvokeWorkspaceAsync(
                new NodeWorkspaceCallRequest(
                    orgId,
                    admin,
                    paired.DeviceId,
                    WorkspaceKey.ForRoom(allowedRoom),
                    RequireDirectAllowed: false,
                    NodeToolNames.Exec,
                    "{}",
                    Turn: allowedTurn),
                CancellationToken.None);
            deniedDesktopRes.Ok.ShouldBeFalse();
            deniedDesktopRes.ErrorCode.ShouldBe("tool_not_allowed");

            // 9. Pause & unpause.
            var pausedRes = (await f.Host.Scenario(s =>
            {
                s.AsPerson(admin);
                s.Put.Json(new SetDevicePausedRequest(true))
                    .ToUrl($"/api/admin/workspace-hosts/{paired.DeviceId}/paused");
                s.StatusCodeShouldBe(200);
            })).ReadAsJson<DevicePausedView>()!;
            pausedRes.Paused.ShouldBeTrue();

            var unpausedRes = (await f.Host.Scenario(s =>
            {
                s.AsPerson(admin);
                s.Put.Json(new SetDevicePausedRequest(false))
                    .ToUrl($"/api/admin/workspace-hosts/{paired.DeviceId}/paused");
                s.StatusCodeShouldBe(200);
            })).ReadAsJson<DevicePausedView>()!;
            unpausedRes.Paused.ShouldBeFalse();

            // 10. Kill-switch PUT /api/admin/workspace-hosts { allowWorkspaceHosts: false }
            //     emits OrgWorkspaceHostsDisabled, disconnects host, archives wh-* agent, reverts r-* binding!
            var tracked = await f.Host.TrackActivity().ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            {
                await f.Host.Scenario(s =>
                {
                    s.AsPerson(admin);
                    s.Put.Json(new PutWorkspaceHostsRequest(false)).ToUrl("/api/admin/workspace-hosts");
                    s.StatusCodeShouldBe(200);
                });
            }));
            tracked.Sent.MessagesOf<OrgWorkspaceHostsDisabled>().ShouldContain(m => m.OrgId == orgId);

            await WaitUntilAsync(async () =>
            {
                await using var q = f.Query();
                var agent = await q.LoadAsync<AgentDefinition>(sharedAgentId);
                var binding = await new WorkspaceBindingStore(q).GetForRoomAsync(orgId, allowedRoom, CancellationToken.None);
                var registry = f.Host.Services.GetRequiredService<NodeConnectionRegistry>();
                return agent?.ArchivedAt is not null
                    && binding is null
                    && registry.GetWorkspaceHostOverlay(paired.DeviceId) is null;
            });
        }
        finally
        {
            await DisconnectAsync(hostConn.Cts, hostConn.RunTask);
        }
    }

    private const string MockLoopbackAcpPythonScript = """
import json, sys, urllib.request, urllib.error, uuid

sessions = {}

def send(obj):
    sys.stdout.write(json.dumps(obj) + "\n")
    sys.stdout.flush()

def mcp_post(url, token, payload):
    data = json.dumps(payload).encode("utf-8")
    req = urllib.request.Request(
        url,
        data=data,
        method="POST",
        headers={
            "Content-Type": "application/json",
            "Accept": "application/json, text/event-stream",
            "Authorization": f"Bearer {token}",
        },
    )
    try:
        with urllib.request.urlopen(req, timeout=15) as resp:
            raw = resp.read().decode("utf-8")
            return json.loads(raw)
    except urllib.error.HTTPError as e:
        return {"error": {"code": e.code, "message": e.read().decode("utf-8", "replace")}}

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
        sessions[sid] = {"mcpServers": params.get("mcpServers") or []}
        send({"jsonrpc": "2.0", "id": mid, "result": {"sessionId": sid}})
    elif method == "session/prompt":
        sid = params.get("sessionId")
        servers = sessions.get(sid, {}).get("mcpServers") or []
        parts = []
        if servers:
            srv = servers[0]
            url = srv.get("url")
            auth_val = ""
            for h in (srv.get("headers") or []):
                if h.get("name", "").lower() == "authorization":
                    val = h.get("value", "")
                    auth_val = val[7:] if val.lower().startswith("bearer ") else val

            mcp_post(url, auth_val, {"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {
                "protocolVersion": "2025-03-26",
                "clientInfo": {"name": "mock-acp", "version": "1.0"},
                "capabilities": {},
            }})
            listed = mcp_post(url, auth_val, {"jsonrpc": "2.0", "id": 2, "method": "tools/list", "params": {}})
            names = [t.get("name") for t in (listed.get("result", {}).get("tools") or [])]
            parts.append(f"listed_knowledge_search={'knowledge_search' in names}")
            parts.append(f"listed_memory_save={'memory_save' in names}")
            parts.append(f"listed_list_add={'list_add' in names}")
            parts.append(f"listed_render_card={'render_card' in names}")
            parts.append(f"listed_terminal={'terminal' in names}")
            parts.append(f"listed_admin_users={'admin_users' in names}")

            ks = mcp_post(url, auth_val, {"jsonrpc": "2.0", "id": 3, "method": "tools/call", "params": {
                "name": "knowledge_search",
                "arguments": {"query": "AURORA-LOOPBACK-7741"},
            }})
            ks_res = ks.get("result") or {}
            ks_text = " ".join(c.get("text", "") for c in (ks_res.get("content") or []))
            parts.append(f"knowledge_ok={not ks_res.get('isError', True)} ks_text={ks_text}")

            ms = mcp_post(url, auth_val, {"jsonrpc": "2.0", "id": 4, "method": "tools/call", "params": {
                "name": "memory_save",
                "arguments": {"text": "Member prefers AURORA-MEM-992 loopback tests."},
            }})
            ms_res = ms.get("result") or {}
            parts.append(f"memory_ok={not ms_res.get('isError', True)}")

            la = mcp_post(url, auth_val, {"jsonrpc": "2.0", "id": 5, "method": "tools/call", "params": {
                "name": "list_add",
                "arguments": {"name": "Loopback List", "items": ["verify-mcp"]},
            }})
            la_res = la.get("result") or {}
            parts.append(f"list_ok={not la_res.get('isError', True)}")

            rc = mcp_post(url, auth_val, {"jsonrpc": "2.0", "id": 6, "method": "tools/call", "params": {
                "name": "render_card",
                "arguments": {
                    "title": "Loopback Status Card",
                    "blocks": [{"type": "callout", "tone": "success", "text": "Loopback MCP active"}],
                },
            }})
            rc_res = rc.get("result") or {}
            parts.append(f"card_ok={not rc_res.get('isError', True)}")

            term = mcp_post(url, auth_val, {"jsonrpc": "2.0", "id": 7, "method": "tools/call", "params": {
                "name": "terminal",
                "arguments": {"command": "id"},
            }})
            term_err = bool(term.get("error")) or bool((term.get("result") or {}).get("isError"))
            parts.append(f"terminal_err={term_err}")

            adm = mcp_post(url, auth_val, {"jsonrpc": "2.0", "id": 8, "method": "tools/call", "params": {
                "name": "admin_users",
                "arguments": {},
            }})
            adm_err = bool(adm.get("error")) or bool((adm.get("result") or {}).get("isError"))
            parts.append(f"admin_err={adm_err}")
        else:
            parts.append("no_mcp_servers")

        send({"jsonrpc": "2.0", "method": "session/update", "params": {
            "sessionId": sid,
            "update": {
                "sessionUpdate": "agent_message_chunk",
                "content": {"type": "text", "text": " | ".join(parts)},
            },
        }})
        send({"jsonrpc": "2.0", "id": mid, "result": {"stopReason": "end_turn"}})
""";
}
