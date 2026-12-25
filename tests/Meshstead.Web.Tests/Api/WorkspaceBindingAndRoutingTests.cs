using System.Diagnostics;
using System.Text.Json;
using Marten;
using Meshstead.Devices;
using Meshstead.Messages;
using Meshstead.Node;
using Meshstead.NodeProtocol;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Turns;
using Meshstead.Web.Admin;
using Meshstead.Web.Devices;
using Meshstead.Web.WorkspaceBindings;
using Meshstead.WorkspaceBindings;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public sealed class WorkspaceBindingAndRoutingTests(MeshsteadFixture f) : IAsyncLifetime
{
    private string _tempRoot = "";
    private string _fakeHome = "";
    private string _repoDir = "";
    private string _plainDir = "";
    private string _configDir = "";

    public async ValueTask InitializeAsync()
    {
        await f.ResetAsync();
        _tempRoot = Path.Combine(Path.GetTempPath(), "meshstead-ws-it-" + Guid.NewGuid().ToString("N")[..8]);
        _fakeHome = Path.Combine(_tempRoot, "home");
        _repoDir = Path.Combine(_fakeHome, "src", "myrepo");
        _plainDir = Path.Combine(_fakeHome, "src", "plain");
        _configDir = Path.Combine(_fakeHome, ".config", "meshstead-node");
        Directory.CreateDirectory(_repoDir);
        Directory.CreateDirectory(_plainDir);
        Directory.CreateDirectory(_configDir);
        InitGitRepo(_repoDir);
        await File.WriteAllTextAsync(Path.Combine(_plainDir, "note.txt"), "hello direct workspace\n");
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
        File.WriteAllText(Path.Combine(dir, "README.md"), "# demo repo\n");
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

    private async Task<NodePairExchangeResponse> PairDeviceAsync(Guid ownerId, string name = "WSL Dev")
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
            s.Post.Json(new NodePairExchangeRequest(created.Code, name, "Linux", "X64", "0.1.0-test"))
                .ToUrl("/api/node/pair/exchange");
            s.StatusCodeShouldBe(200);
        });
        return exchangeRes.ReadAsJson<NodePairExchangeResponse>()!;
    }

    private async Task<(SignalRNodeClient Client, NodeWorkspaceExecutor Exec, CancellationTokenSource Cts, Task RunTask)> ConnectWorkspaceNodeAsync(
        Guid ownerId,
        NodePairExchangeResponse paired,
        NodeWorkspacePosture posture = NodeWorkspacePosture.DevToolchain,
        bool allowGitWorktrees = true,
        params NodeWorkspaceRootConfig[] roots)
    {
        var policy = NodePolicy.Create(new NodePolicyConfig
        {
            WorkspacePosture = posture,
            AllowGitWorktrees = allowGitWorktrees,
            WorkspaceRoots = [.. roots],
        }, _fakeHome, _configDir);
        var exec = new NodeWorkspaceExecutor(policy);
        var approvals = new LocalApprovalQueue();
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
            workspaceExecutor: exec);

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runTask = Task.Run(() => client.RunOnceAsync(cts.Token, connected));
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await WaitUntilAsync(async () =>
        {
            var res = await f.Host.Scenario(s => { s.AsPerson(ownerId); s.Get.Url("/api/me/devices"); s.StatusCodeShouldBe(200); });
            var body = res.ReadAsJson<MyDevicesResponse>();
            return body?.Devices.Any(d => d.Id == paired.DeviceId && d.Online && d.WorkspaceRoots is { Count: > 0 }) == true;
        });

        return (client, exec, cts, runTask);
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> predicate, int timeoutMs = 5_000)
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
    public async Task unauthenticated_requests_return_401()
    {
        var roomId = Guid.NewGuid();
        await f.Host.Scenario(s => { s.Get.Url($"/api/rooms/{roomId}/workspace-binding"); s.StatusCodeShouldBe(401); });
        await f.Host.Scenario(s => { s.Put.Json(new { targetKind = "managed_sandbox" }).ToUrl($"/api/rooms/{roomId}/workspace-binding"); s.StatusCodeShouldBe(401); });
        await f.Host.Scenario(s => { s.Put.Json(new { allowDirectNodeWorkspaces = false }).ToUrl("/api/admin/direct-node-workspaces"); s.StatusCodeShouldBe(401); });
    }

    [Fact]
    public async Task private_room_gate_returns_404_first_and_me_devices_exposes_workspace_roots_without_host_paths()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        var outsider = (await f.AddPersonAsync(admin, "Outsider")).PersonId;
        await f.CreateAgentAsync(admin);

        var privateRoom = await f.PrivateRoomAsync(member);
        var sharedRoom = await f.CreateSharedRoomAsync(member, "Shared", [outsider], ["jules"]);
        var paired = await PairDeviceAsync(member, "WSL Laptop");

        var (_, exec, cts, runTask) = await ConnectWorkspaceNodeAsync(
            member,
            paired,
            NodeWorkspacePosture.DevToolchain,
            allowGitWorktrees: true,
            new NodeWorkspaceRootConfig("myrepo", _repoDir),
            new NodeWorkspaceRootConfig("plain", _plainDir));

        try
        {
            // Non-member and shared room return fixed 404 even with an invalid body.
            var outsiderGet = await f.Host.Scenario(s =>
            {
                s.AsPerson(outsider);
                s.Get.Url($"/api/rooms/{privateRoom}/workspace-binding");
                s.IgnoreStatusCode();
            });
            outsiderGet.Context.Response.StatusCode.ShouldBe(404);
            (await outsiderGet.ReadAsTextAsync()).ShouldBe(ProblemBodies.NotFound);

            // Non-admin member in a shared room gets fixed 403 on PUT even with an invalid body; outsider gets 404.
            var sharedPut = await f.Host.Scenario(s =>
            {
                s.AsPerson(member);
                s.Put.Json(new { targetKind = "bogus" }).ToUrl($"/api/rooms/{sharedRoom}/workspace-binding");
                s.IgnoreStatusCode();
            });
            sharedPut.Context.Response.StatusCode.ShouldBe(403);
            (await sharedPut.ReadAsTextAsync()).ShouldBe(ProblemBodies.Forbidden);

            // GET /api/me/devices returns posture + roots with NO raw host paths.
            var devRes = await f.Host.Scenario(s =>
            {
                s.AsPerson(member);
                s.Get.Url("/api/me/devices");
                s.StatusCodeShouldBe(200);
            });
            var devRaw = await devRes.ReadAsTextAsync();
            devRaw.ShouldNotContain(_tempRoot);
            devRaw.ShouldNotContain(_repoDir);
            var devices = devRes.ReadAsJson<MyDevicesResponse>()!;
            var dev = devices.Devices.Single(d => d.Id == paired.DeviceId);
            dev.WorkspacePosture.ShouldBe("DevToolchain");
            dev.AllowGitWorktrees.ShouldBeTrue();
            dev.WorkspaceRoots.ShouldNotBeNull();
            dev.WorkspaceRoots.Count.ShouldBe(2);
            dev.WorkspaceRoots.ShouldContain(r => r.Alias == "myrepo" && r.IsGitRepo && r.DisplayLeaf == "myrepo");
            dev.WorkspaceRoots.ShouldContain(r => r.Alias == "plain" && !r.IsGitRepo && r.DisplayLeaf == "plain");
        }
        finally
        {
            await cts.CancelAsync();
            try { await runTask; } catch (OperationCanceledException) { }
            await exec.DisposeAsync();
            cts.Dispose();
        }
    }

    [Fact]
    public async Task double_put_upserts_binding_with_version_concurrency_and_admin_toggle_cascades_direct_only()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        var member2 = (await f.AddPersonAsync(admin, "Member Two")).PersonId;
        await f.CreateAgentAsync(admin);

        var room1 = await f.PrivateRoomAsync(member);
        var room2 = await f.PrivateRoomAsync(member2);
        var paired1 = await PairDeviceAsync(member, "WSL One");
        var paired2 = await PairDeviceAsync(member2, "WSL Two");

        var (_, exec1, cts1, run1) = await ConnectWorkspaceNodeAsync(
            member, paired1, NodeWorkspacePosture.DevToolchain, true,
            new NodeWorkspaceRootConfig("myrepo", _repoDir),
            new NodeWorkspaceRootConfig("plain", _plainDir));
        var (_, exec2, cts2, run2) = await ConnectWorkspaceNodeAsync(
            member2, paired2, NodeWorkspacePosture.DevToolchain, true,
            new NodeWorkspaceRootConfig("myrepo", _repoDir),
            new NodeWorkspaceRootConfig("plain", _plainDir));

        try
        {
            // Member cannot toggle admin switch (403).
            await f.Host.Scenario(s =>
            {
                s.AsPerson(member);
                s.Put.Json(new DirectNodeWorkspacesSettingRequest(false)).ToUrl("/api/admin/direct-node-workspaces");
                s.StatusCodeShouldBe(403);
            });

            // Double-PUT on room1: insert node_direct, then upsert node_direct (different branch/checkpoint) — no PK 23505!
            var put1 = await f.Host.Scenario(s =>
            {
                s.AsPerson(member);
                s.Put.Json(new PutRoomWorkspaceBindingRequest("node_direct", paired1.DeviceId, "plain", GitCheckpointMode: "off"))
                    .ToUrl($"/api/rooms/{room1}/workspace-binding");
                s.StatusCodeShouldBe(200);
            });
            put1.ReadAsJson<RoomWorkspaceBindingView>()!.TargetKind.ShouldBe("node_direct");

            Guid initialId;
            Guid initialVersion;
            await using (var q = f.Query())
            {
                var b = (await new WorkspaceBindingStore(q).ListByOwnerAsync(await f.OrgOfAsync(member), member, CancellationToken.None)).Single();
                initialId = b.Id;
                initialVersion = b.Version;
            }

            // Second PUT upserts the same WorkspaceBinding (preserving Id, advancing Version).
            var put2 = await f.Host.Scenario(s =>
            {
                s.AsPerson(member);
                s.Put.Json(new PutRoomWorkspaceBindingRequest("node_direct", paired1.DeviceId, "myrepo", GitCheckpointMode: "git_stash"))
                    .ToUrl($"/api/rooms/{room1}/workspace-binding");
                s.StatusCodeShouldBe(200);
            });
            var view2 = put2.ReadAsJson<RoomWorkspaceBindingView>()!;
            view2.TargetKind.ShouldBe("node_direct");
            view2.RootAlias.ShouldBe("myrepo");
            view2.GitCheckpointMode.ShouldBe("git_stash");

            await using (var q = f.Query())
            {
                var b = (await new WorkspaceBindingStore(q).ListByOwnerAsync(await f.OrgOfAsync(member), member, CancellationToken.None)).Single();
                b.Id.ShouldBe(initialId);
                b.Version.ShouldNotBe(initialVersion);
            }

            // Bind room2 to node_worktree on myrepo.
            var putWorktree = await f.Host.Scenario(s =>
            {
                s.AsPerson(member2);
                s.Put.Json(new PutRoomWorkspaceBindingRequest("node_worktree", paired2.DeviceId, "myrepo", WorktreeBranch: "feat/demo-ws", GitCheckpointMode: "git_stash"))
                    .ToUrl($"/api/rooms/{room2}/workspace-binding");
                s.StatusCodeShouldBe(200);
            });
            var wtView = putWorktree.ReadAsJson<RoomWorkspaceBindingView>()!;
            wtView.TargetKind.ShouldBe("node_worktree");
            wtView.WorktreeBranch.ShouldBe("meshstead/feat/demo-ws");

            // Admin disables direct node workspaces -> cascades NodeDirect removal while preserving NodeWorktree!
            await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            {
                var toggle = await f.Host.Scenario(s =>
                {
                    s.AsPerson(admin);
                    s.Put.Json(new DirectNodeWorkspacesSettingRequest(false)).ToUrl("/api/admin/direct-node-workspaces");
                    s.StatusCodeShouldBe(200);
                });
                toggle.ReadAsJson<DirectNodeWorkspacesSettingView>()!.AllowDirectNodeWorkspaces.ShouldBeFalse();
            }));

            // GET /api/admin/org reflects AllowDirectNodeWorkspaces = false.
            var orgRes = await f.Host.Scenario(s =>
            {
                s.AsPerson(admin);
                s.Get.Url("/api/admin/org");
                s.StatusCodeShouldBe(200);
            });
            orgRes.ReadAsJson<OrgSettingsView>()!.AllowDirectNodeWorkspaces.ShouldBeFalse();

            // room1 (NodeDirect) was cascaded back to managed_sandbox.
            var room1Get = await f.Host.Scenario(s =>
            {
                s.AsPerson(member);
                s.Get.Url($"/api/rooms/{room1}/workspace-binding");
                s.StatusCodeShouldBe(200);
            });
            room1Get.ReadAsJson<RoomWorkspaceBindingView>()!.TargetKind.ShouldBe("managed_sandbox");

            // room2 (NodeWorktree) was PRESERVED intact!
            var room2Get = await f.Host.Scenario(s =>
            {
                s.AsPerson(member2);
                s.Get.Url($"/api/rooms/{room2}/workspace-binding");
                s.StatusCodeShouldBe(200);
            });
            room2Get.ReadAsJson<RoomWorkspaceBindingView>()!.TargetKind.ShouldBe("node_worktree");

            // New node_direct bind is refused with 403.
            await f.Host.Scenario(s =>
            {
                s.AsPerson(member);
                s.Put.Json(new PutRoomWorkspaceBindingRequest("node_direct", paired1.DeviceId, "plain"))
                    .ToUrl($"/api/rooms/{room1}/workspace-binding");
                s.StatusCodeShouldBe(403);
            });

            // Revoking paired2 removes room2's NodeWorktree binding immediately.
            await f.Host.Scenario(s =>
            {
                s.AsPerson(member2);
                s.Delete.Url($"/api/me/devices/{paired2.DeviceId}");
                s.StatusCodeShouldBe(204);
            });

            var room2AfterRevoke = await f.Host.Scenario(s =>
            {
                s.AsPerson(member2);
                s.Get.Url($"/api/rooms/{room2}/workspace-binding");
                s.StatusCodeShouldBe(200);
            });
            room2AfterRevoke.ReadAsJson<RoomWorkspaceBindingView>()!.TargetKind.ShouldBe("managed_sandbox");
        }
        finally
        {
            await cts1.CancelAsync();
            await cts2.CancelAsync();
            try { await run1; } catch (OperationCanceledException) { }
            try { await run2; } catch (OperationCanceledException) { }
            await exec1.DisposeAsync();
            await exec2.DisposeAsync();
            cts1.Dispose();
            cts2.Dispose();
        }
    }

    [Fact]
    public async Task routing_sandbox_client_executes_ws_run_read_and_chunked_export_over_node_hub()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        var other = (await f.AddPersonAsync(admin, "Other")).PersonId;
        await f.CreateAgentAsync(admin);

        var privateRoom = await f.PrivateRoomAsync(member);
        var sharedRoom = await f.CreateSharedRoomAsync(member, "Team", [other], ["jules"]);
        var orgId = await f.OrgOfAsync(member);
        var workspaceKey = WorkspaceKey.ForPerson(member, "jules");

        // Prepare binary file larger than one Base64 chunk (256 KiB+).
        var binaryBytes = new byte[NodeLimits.MaxBinaryChunkRawBytes + 4096];
        Random.Shared.NextBytes(binaryBytes);
        var binaryPath = Path.Combine(_plainDir, "payload.bin");
        await File.WriteAllBytesAsync(binaryPath, binaryBytes);

        var paired = await PairDeviceAsync(member, "WSL Runner");
        var (_, exec, cts, runTask) = await ConnectWorkspaceNodeAsync(
            member,
            paired,
            NodeWorkspacePosture.DevToolchain,
            allowGitWorktrees: true,
            new NodeWorkspaceRootConfig("plain", _plainDir));

        try
        {
            // Bind member's private room to node_direct on "plain".
            await f.Host.Scenario(s =>
            {
                s.AsPerson(member);
                s.Put.Json(new PutRoomWorkspaceBindingRequest("node_direct", paired.DeviceId, "plain"))
                    .ToUrl($"/api/rooms/{privateRoom}/workspace-binding");
                s.StatusCodeShouldBe(200);
            });

            var privateTurn = new TurnContext(
                new OrgId(orgId),
                new RoomId(privateRoom),
                new ThreadId(Guid.NewGuid()),
                new PersonId(member),
                new HashSet<PersonId> { new(member) },
                new AgentId("jules"),
                ActingAgent: null,
                InitiatedBy: [Initiators.Person(new PersonId(member))],
                Turn: new TurnId(Guid.NewGuid()));

            await using var scope = f.Host.Services.CreateAsyncScope();
            var sandbox = new RoutingSandboxClient(
                f.Sandbox,
                scope.ServiceProvider.GetRequiredService<INodeBridge>(),
                scope.ServiceProvider.GetRequiredService<IDocumentStore>());

            // 1. Missing caller context fails closed.
            await Should.ThrowAsync<SandboxBadRequestException>(
                () => sandbox.ReadFileAsync(workspaceKey, "note.txt", cts.Token));

            // 2. Agent turn: ws_run + ws_read_file + chunked binary ws_export_file.
            using (WorkspaceExecutionContext.PushTurn(privateTurn))
            {
                var run = await sandbox.RunAsync(workspaceKey, new RunRequest("echo ws-ok && cat note.txt", null, 30), cts.Token);
                run.ExitCode.ShouldBe(0);
                run.Stdout.ShouldContain("ws-ok");
                run.Stdout.ShouldContain("hello direct workspace");

                var file = await sandbox.ReadFileAsync(workspaceKey, "note.txt", cts.Token);
                file.ShouldNotBeNull();
                file.Text.ShouldContain("hello direct workspace");

                await using var exported = await sandbox.ExportAsync(workspaceKey, "payload.bin", 1024 * 1024, cts.Token);
                exported.ShouldNotBeNull();
                exported.Size.ShouldBe(binaryBytes.Length);
                using var ms = new MemoryStream();
                await exported.Content.CopyToAsync(ms, cts.Token);
                ms.ToArray().ShouldBe(binaryBytes);
            }

            // 3. Viewer context: owner can read/export, non-owner rejected.
            using (WorkspaceExecutionContext.PushViewer(member))
            {
                var viewed = await sandbox.ReadFileAsync(workspaceKey, "note.txt", cts.Token);
                viewed.ShouldNotBeNull();
                viewed.Text.ShouldContain("hello direct workspace");
            }
            using (WorkspaceExecutionContext.PushViewer(other))
            {
                await Should.ThrowAsync<SandboxBadRequestException>(
                    () => sandbox.ReadFileAsync(workspaceKey, "note.txt", cts.Token));
            }

            // 4. Wall-1: subagent delegation and shared room rejected deterministically.
            using (WorkspaceExecutionContext.PushTurn(privateTurn, parentSubagentRunId: Guid.NewGuid(), delegationDepth: 1))
            {
                await Should.ThrowAsync<SandboxBadRequestException>(
                    () => sandbox.RunAsync(workspaceKey, new RunRequest("echo nope", null, 30), cts.Token));
            }
            var sharedTurn = privateTurn with { Room = new RoomId(sharedRoom) };
            using (WorkspaceExecutionContext.PushTurn(sharedTurn))
            {
                await Should.ThrowAsync<SandboxBadRequestException>(
                    () => sandbox.RunAsync(workspaceKey, new RunRequest("echo nope", null, 30), cts.Token));
            }

            // 5. Paused device returns device_paused (mapped to SandboxUnavailableException).
            var registry = f.Host.Services.GetRequiredService<NodeConnectionRegistry>();
            registry.SetPaused(paired.DeviceId, true);
            try
            {
                using (WorkspaceExecutionContext.PushTurn(privateTurn))
                {
                    await Should.ThrowAsync<SandboxUnavailableException>(
                        () => sandbox.RunAsync(workspaceKey, new RunRequest("echo paused", null, 30), cts.Token));
                }
            }
            finally
            {
                registry.SetPaused(paired.DeviceId, false);
            }

            // 6. Non-destructive DeleteWorkspaceAsync on NodeDirect NEVER deletes host files!
            await sandbox.DeleteWorkspaceAsync(workspaceKey, cts.Token);
            File.Exists(Path.Combine(_plainDir, "note.txt")).ShouldBeTrue();
            File.Exists(binaryPath).ShouldBeTrue();
        }
        finally
        {
            await cts.CancelAsync();
            try { await runTask; } catch (OperationCanceledException) { }
            await exec.DisposeAsync();
            cts.Dispose();
        }
    }
}
