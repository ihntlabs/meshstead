using System.Text.Json;
using Meshstead.Devices;
using Meshstead.NodeProtocol;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.WorkspaceBindings;

namespace Meshstead.Core.Tests.WorkspaceBindings;

public sealed class RoutingSandboxClientTests
{
    private static readonly Guid Org = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Owner = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid Device = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid Room = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid Thread = Guid.Parse("55555555-5555-5555-5555-555555555555");
    private static readonly Guid Turn = Guid.Parse("66666666-6666-6666-6666-666666666666");
    private static readonly string PersonalKey = WorkspaceKey.ForPerson(Owner, "codex");

    private static TurnContext SampleTurn() =>
        new(
            new OrgId(Org),
            new RoomId(Room),
            new ThreadId(Thread),
            new PersonId(Owner),
            new HashSet<PersonId> { new(Owner) },
            new AgentId("codex"),
            ActingAgent: null,
            [new Initiator(InitiatorKind.Person, Owner.ToString("D"))],
            new TurnId(Turn));

    private static WorkspaceBinding WorktreeBinding(GitCheckpointMode checkpointMode = GitCheckpointMode.Off) =>
        new()
        {
            Id = Guid.NewGuid(),
            OrgId = Org,
            WorkspaceKey = PersonalKey,
            TargetKind = WorkspaceTargetKind.NodeWorktree,
            OwnerPersonId = Owner,
            DeviceId = Device,
            RootAlias = "demo",
            WorktreeBranch = "meshstead/demo",
            GitCheckpointMode = checkpointMode,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

    private static WorkspaceBinding DirectBinding() =>
        new()
        {
            Id = Guid.NewGuid(),
            OrgId = Org,
            WorkspaceKey = PersonalKey,
            TargetKind = WorkspaceTargetKind.NodeDirect,
            OwnerPersonId = Owner,
            DeviceId = Device,
            RootAlias = "demo",
            GitCheckpointMode = GitCheckpointMode.Off,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

    private sealed class RecordingSandboxClient : ISandboxClient
    {
        public List<string> Calls { get; } = [];

        public Task<RunResult> RunAsync(string workspace, RunRequest request, CancellationToken ct)
        {
            Calls.Add($"Run:{workspace}");
            return Task.FromResult(new RunResult(0, "inner-out", "", RunEnd.Exited, false));
        }

        public Task<FileContent?> ReadFileAsync(string workspace, string path, CancellationToken ct)
        {
            Calls.Add($"Read:{workspace}");
            return Task.FromResult<FileContent?>(new FileContent("inner-file", 10, false, false));
        }

        public Task<WriteFileResult> WriteFileAsync(string workspace, string path, WriteFileRequest request, CancellationToken ct)
        {
            Calls.Add($"Write:{workspace}");
            return Task.FromResult(new WriteFileResult(CheckpointState.None));
        }

        public Task<FileListing?> ListAsync(string workspace, string path, CancellationToken ct)
        {
            Calls.Add($"List:{workspace}");
            return Task.FromResult<FileListing?>(new FileListing([], false));
        }

        public Task<bool> RestoreAsync(string workspace, string checkpoint, bool replaceCopy, CancellationToken ct)
        {
            Calls.Add($"Restore:{workspace}");
            return Task.FromResult(true);
        }

        public Task<SandboxStatus> StatusAsync(CancellationToken ct)
        {
            Calls.Add("Status");
            return Task.FromResult(new SandboxStatus("1.0", true, [], SandboxProtocol.Current));
        }

        public Task<SandboxExport?> ExportAsync(string workspace, string path, long maxBytes, CancellationToken ct)
        {
            Calls.Add($"Export:{workspace}");
            return Task.FromResult<SandboxExport?>(null);
        }

        public Task<WorkspaceUsage> UsageAsync(string workspace, CancellationToken ct)
        {
            Calls.Add($"Usage:{workspace}");
            return Task.FromResult(new WorkspaceUsage(0, 0, false));
        }

        public Task<SandboxZip> ZipAsync(string workspace, CancellationToken ct)
        {
            Calls.Add($"Zip:{workspace}");
            return Task.FromResult(new SandboxZip(new MemoryStream(), new NoopDisposable()));
        }

        public Task StopAsync(string workspace, CancellationToken ct)
        {
            Calls.Add($"Stop:{workspace}");
            return Task.CompletedTask;
        }

        public Task DeleteWorkspaceAsync(string workspace, CancellationToken ct)
        {
            Calls.Add($"Delete:{workspace}");
            return Task.CompletedTask;
        }

        public Task DeleteCheckpointsAsync(string workspace, IReadOnlyList<string> ids, CancellationToken ct)
        {
            Calls.Add($"DeleteCheckpoints:{workspace}");
            return Task.CompletedTask;
        }

        public Task<WorkspaceManifest?> ManifestAsync(string workspace, CancellationToken ct)
        {
            Calls.Add($"Manifest:{workspace}");
            return Task.FromResult<WorkspaceManifest?>(new WorkspaceManifest([], false));
        }

        public Task<ListeningPorts> ListPortsAsync(string workspace, CancellationToken ct)
        {
            Calls.Add($"ListPorts:{workspace}");
            return Task.FromResult(new ListeningPorts([8080], Running: true));
        }

        public Task<Stream> OpenTcpAsync(string workspace, int port, CancellationToken ct)
        {
            Calls.Add($"OpenTcp:{workspace}");
            return Task.FromResult<Stream>(new MemoryStream());
        }

        public Task<IReadOnlyList<string>?> ListWorkspacesAsync(CancellationToken ct)
        {
            Calls.Add("ListWorkspaces");
            return Task.FromResult<IReadOnlyList<string>?>(["r-0123456789abcdef0123456789abcdef"]);
        }

        private sealed class NoopDisposable : IDisposable
        {
            public void Dispose() { }
        }
    }

    private sealed class RecordingNodeBridge(Func<NodeWorkspaceCallRequest, NodeWorkspaceCallResult> responder) : INodeBridge
    {
        public List<NodeWorkspaceCallRequest> WorkspaceCalls { get; } = [];

        public IReadOnlyList<NodeBridgeDevice> GetAvailableDevices(Guid orgId, Guid personId) => [];
        public Task<NodeBridgeCallResult> InvokeAsync(NodeBridgeCallRequest request, Func<NodeBridgeStatusUpdate, Task>? onStatus, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task CancelAsync(Guid deviceId, string callKey, string reason, CancellationToken ct) => Task.CompletedTask;
        public Task CancelForTurnAsync(Guid turnId, string reason, CancellationToken ct) => Task.CompletedTask;
        public Task CancelForDeviceAsync(Guid deviceId, string reason, CancellationToken ct) => Task.CompletedTask;
        public IReadOnlyList<LanBridgeDevice> GetAvailableLanBridges(Guid orgId) => [];
        public Task<NodeBridgeCallResult> InvokeLanBridgeAsync(LanBridgeCallRequest request, Func<NodeBridgeStatusUpdate, Task>? onStatus, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<NodeWorkspaceCallResult> InvokeWorkspaceAsync(NodeWorkspaceCallRequest request, CancellationToken ct)
        {
            WorkspaceCalls.Add(request);
            return Task.FromResult(responder(request));
        }
    }

    [Fact]
    public async Task FastPath_BypassesNonPersonalAndStatusWithoutLookup()
    {
        var inner = new RecordingSandboxClient();
        var bridge = new RecordingNodeBridge(_ => throw new ShouldAssertException("Bridge should never be called"));
        var lookups = 0;
        var client = new RoutingSandboxClient(inner, bridge, (_, _) =>
        {
            lookups++;
            return Task.FromResult<WorkspaceBinding?>(WorktreeBinding());
        });

        await client.StatusAsync(CancellationToken.None);
        (await client.ListWorkspacesAsync(CancellationToken.None)).ShouldBe(["r-0123456789abcdef0123456789abcdef"]);
        await client.RunAsync(WorkspaceKey.ForScratch(Guid.NewGuid()), new RunRequest("echo hi", null, 30), CancellationToken.None);
        await client.RunAsync(WorkspaceKey.ForMcp(Org, "playwright"), new RunRequest("echo hi", null, 30), CancellationToken.None);
        await client.RunAsync("not-a-valid-key", new RunRequest("echo hi", null, 30), CancellationToken.None);

        lookups.ShouldBe(0);
        bridge.WorkspaceCalls.ShouldBeEmpty();
        inner.Calls.Count.ShouldBe(5);
    }

    [Fact]
    public async Task SharedRoomBinding_LooksUpAndRoutesToNodeBridge_WhileUnboundDelegatesToInner()
    {
        var inner = new RecordingSandboxClient();
        var sharedKey = WorkspaceKey.ForRoom(Room);
        var hostDevice = Guid.NewGuid();
        var bridge = new RecordingNodeBridge(req =>
        {
            req.WorkspaceKey.ShouldBe(sharedKey);
            req.DeviceId.ShouldBe(hostDevice);
            req.Tool.ShouldBe(NodeWorkspaceToolNames.Run);
            var payload = JsonSerializer.Serialize(new WsRunReply(0, "host-out", "", false, false, false), NodeProtocolJsonContext.Default.WsRunReply);
            return new NodeWorkspaceCallResult(true, payload);
        });

        WorkspaceBinding? current = null;
        var lookups = new List<string>();
        var client = new RoutingSandboxClient(inner, bridge, (key, _) =>
        {
            lookups.Add(key);
            return Task.FromResult(current);
        });

        // Unbound r-* looks up and falls back to Inner.
        var unbound = await client.RunAsync(sharedKey, new RunRequest("echo hi", null, 30), CancellationToken.None);
        unbound.Stdout.ShouldBe("inner-out");
        lookups.ShouldBe([sharedKey]);
        bridge.WorkspaceCalls.ShouldBeEmpty();

        // Bound r-* routes through INodeBridge.InvokeWorkspaceAsync.
        current = new WorkspaceBinding
        {
            Id = Guid.NewGuid(),
            OrgId = Org,
            WorkspaceKey = sharedKey,
            RoomId = Room,
            OwnerPersonId = Owner,
            DeviceId = hostDevice,
            TargetKind = WorkspaceTargetKind.NodeWorktree,
            RootAlias = "team-repo",
            WorktreeBranch = "meshstead/team",
        };
        using var _ = WorkspaceExecutionContext.PushTurn(SampleTurn(), parentSubagentRunId: null, delegationDepth: 0);
        var bound = await client.RunAsync(sharedKey, new RunRequest("echo hi", null, 30), CancellationToken.None);
        bound.Stdout.ShouldBe("host-out");
        lookups.Count.ShouldBe(2);
        bridge.WorkspaceCalls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task UnboundAndManagedSandboxBindings_DelegateToInner()
    {
        var inner = new RecordingSandboxClient();
        var bridge = new RecordingNodeBridge(_ => throw new ShouldAssertException("Bridge should never be called"));
        WorkspaceBinding? current = null;
        var client = new RoutingSandboxClient(inner, bridge, (_, _) => Task.FromResult(current));

        (await client.ReadFileAsync(PersonalKey, "README.md", CancellationToken.None))!.Text.ShouldBe("inner-file");

        current = new WorkspaceBinding
        {
            OrgId = Org,
            WorkspaceKey = PersonalKey,
            TargetKind = WorkspaceTargetKind.ManagedSandbox,
            OwnerPersonId = Owner,
            DeviceId = Device,
        };
        (await client.ReadFileAsync(PersonalKey, "README.md", CancellationToken.None))!.Text.ShouldBe("inner-file");

        bridge.WorkspaceCalls.ShouldBeEmpty();
        inner.Calls.Count.ShouldBe(2);
    }

    [Fact]
    public async Task MissingCallerContext_FailsClosedWithSandboxBadRequestException()
    {
        var inner = new RecordingSandboxClient();
        var bridge = new RecordingNodeBridge(_ => throw new ShouldAssertException("Bridge should never be called"));
        var client = new RoutingSandboxClient(inner, bridge, (_, _) => Task.FromResult<WorkspaceBinding?>(WorktreeBinding()));

        WorkspaceExecutionContext.Current.ShouldBeNull();
        var ex = await Should.ThrowAsync<SandboxBadRequestException>(
            () => client.ReadFileAsync(PersonalKey, "README.md", CancellationToken.None));

        ex.Title.ShouldBe(RoutingSandboxClient.MissingContextRefusal);
        bridge.WorkspaceCalls.ShouldBeEmpty();
    }

    [Fact]
    public async Task CallerContexts_PropagateCorrectlyAndRestoreOnDispose()
    {
        var inner = new RecordingSandboxClient();
        var bridge = new RecordingNodeBridge(req => req.Tool switch
        {
            NodeWorkspaceToolNames.ReadFile => new NodeWorkspaceCallResult(
                true,
                JsonSerializer.Serialize(new WsReadFileReply(true, "ok", 2, false, false), NodeProtocolJsonContext.Default.WsReadFileReply)),
            NodeWorkspaceToolNames.ProcessGet => new NodeWorkspaceCallResult(
                true,
                JsonSerializer.Serialize(new WsProcessGetReply(false, null, "", "", false), NodeProtocolJsonContext.Default.WsProcessGetReply)),
            NodeWorkspaceToolNames.ProcessStopWorkspace => new NodeWorkspaceCallResult(
                true,
                JsonSerializer.Serialize(new WsProcessStopWorkspaceReply(1), NodeProtocolJsonContext.Default.WsProcessStopWorkspaceReply)),
            _ => throw new ShouldAssertException($"Unexpected tool: {req.Tool}"),
        });
        var client = new RoutingSandboxClient(inner, bridge, (_, _) => Task.FromResult<WorkspaceBinding?>(DirectBinding()));
        var turn = SampleTurn();
        var subagentId = Guid.NewGuid();

        using (WorkspaceExecutionContext.PushTurn(turn, subagentId, delegationDepth: 2))
        {
            await client.ReadFileAsync(PersonalKey, "a.txt", CancellationToken.None);

            using (var viewerScope = WorkspaceExecutionContext.PushViewer(Owner))
            {
                await client.ReadFileAsync(PersonalKey, "b.txt", CancellationToken.None);
                viewerScope.Dispose();
                viewerScope.Dispose(); // double dispose must be a no-op
            }

            // Previous Turn scope restored cleanly after Viewer popped.
            using (WorkspaceExecutionContext.PushBackgroundProcessPoll())
            {
                await client.GetProcessAsync(PersonalKey, "proc-1", 50, CancellationToken.None);
            }

            await client.ReadFileAsync(PersonalKey, "c.txt", CancellationToken.None);
        }

        WorkspaceExecutionContext.Current.ShouldBeNull();
        await client.StopAsync(PersonalKey, CancellationToken.None);

        bridge.WorkspaceCalls.Count.ShouldBe(5);
        bridge.WorkspaceCalls[0].Turn.ShouldBe(turn);
        bridge.WorkspaceCalls[0].ParentSubagentRunId.ShouldBe(subagentId);
        bridge.WorkspaceCalls[0].DelegationDepth.ShouldBe(2);
        bridge.WorkspaceCalls[0].RequireDirectAllowed.ShouldBeTrue();

        bridge.WorkspaceCalls[1].ViewerPersonId.ShouldBe(Owner);
        bridge.WorkspaceCalls[1].Turn.ShouldBeNull();

        bridge.WorkspaceCalls[2].IsBackgroundProcessPoll.ShouldBeTrue();
        bridge.WorkspaceCalls[2].Tool.ShouldBe(NodeWorkspaceToolNames.ProcessGet);

        bridge.WorkspaceCalls[3].Turn.ShouldBe(turn);
        bridge.WorkspaceCalls[4].IsLifecycleCleanup.ShouldBeTrue();
        bridge.WorkspaceCalls[4].Tool.ShouldBe(NodeWorkspaceToolNames.ProcessStopWorkspace);
    }

    [Fact]
    public async Task Wall3_StripsCodeModeTokenAndGitTransports_AndRefusesSecretEnvironment()
    {
        var inner = new RecordingSandboxClient();
        var bridge = new RecordingNodeBridge(_ => new NodeWorkspaceCallResult(
            true,
            JsonSerializer.Serialize(new WsRunReply(0, "hello", "", false, false, true), NodeProtocolJsonContext.Default.WsRunReply)));
        var client = new RoutingSandboxClient(inner, bridge, (_, _) => Task.FromResult<WorkspaceBinding?>(WorktreeBinding(GitCheckpointMode.GitStash)));

        using var _ = WorkspaceExecutionContext.PushTurn(SampleTurn());

        var secretToken = "cm_secret_token_should_never_leave_server_0123456789";
        var gitHost = "git.internal.example";
        var res = await client.RunAsync(
            PersonalKey,
            new RunRequest(
                "echo hello",
                Stdin: null,
                TimeoutSeconds: 60,
                Checkpoint: Turn.ToString("N"),
                GitTransports: [new GitTransport("github", gitHost)],
                CodeModeToken: secretToken),
            CancellationToken.None);

        res.ExitCode.ShouldBe(0);
        res.Stdout.ShouldBe("hello");
        res.End.ShouldBe(RunEnd.Exited);
        res.Checkpoint.ShouldBe(CheckpointState.Created);

        bridge.WorkspaceCalls.Count.ShouldBe(1);
        var sent = bridge.WorkspaceCalls[0];
        sent.RequireDirectAllowed.ShouldBeFalse();
        sent.ArgumentsJson.ShouldNotContain(secretToken);
        sent.ArgumentsJson.ShouldNotContain(gitHost);
        var parsedArgs = JsonSerializer.Deserialize(sent.ArgumentsJson, NodeProtocolJsonContext.Default.WsRunArgs)!;
        parsedArgs.Mode.ShouldBe(WsTargetMode.Worktree);
        parsedArgs.CheckpointMode.ShouldBe(WsGitCheckpointMode.GitStash);
        parsedArgs.CheckpointId.ShouldBe(Turn.ToString("N"));

        var runSecretEx = await Should.ThrowAsync<SandboxBadRequestException>(
            () => client.RunAsync(
                PersonalKey,
                new RunRequest("env", null, 30, SecretEnvironment: new Dictionary<string, string> { ["API_KEY"] = "super-secret" }),
                CancellationToken.None));
        runSecretEx.Title.ShouldBe(RoutingSandboxClient.SecretInjectionRefusal);

        var procSecretEx = await Should.ThrowAsync<SandboxBadRequestException>(
            () => client.StartProcessAsync(
                PersonalKey,
                new StartProcessRequest("server", SecretEnvironment: new Dictionary<string, string> { ["API_KEY"] = "super-secret" }),
                CancellationToken.None));
        procSecretEx.Title.ShouldBe(RoutingSandboxClient.SecretInjectionRefusal);

        bridge.WorkspaceCalls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task DeleteWorkspaceAsync_NeverRemovesHostFilesOnDirect_RemovesWorktreeOnlyOnWorktree()
    {
        var inner = new RecordingSandboxClient();
        var bridge = new RecordingNodeBridge(req => req.Tool switch
        {
            NodeWorkspaceToolNames.ProcessStopWorkspace => new NodeWorkspaceCallResult(
                true,
                JsonSerializer.Serialize(new WsProcessStopWorkspaceReply(0), NodeProtocolJsonContext.Default.WsProcessStopWorkspaceReply)),
            NodeWorkspaceToolNames.WorktreeRemove => new NodeWorkspaceCallResult(
                true,
                JsonSerializer.Serialize(new WsWorktreeRemoveReply(true), NodeProtocolJsonContext.Default.WsWorktreeRemoveReply)),
            _ => throw new ShouldAssertException($"Unexpected tool: {req.Tool}"),
        });

        var binding = DirectBinding();
        var client = new RoutingSandboxClient(inner, bridge, (_, _) => Task.FromResult<WorkspaceBinding?>(binding));

        await client.DeleteWorkspaceAsync(PersonalKey, CancellationToken.None);
        bridge.WorkspaceCalls.Select(c => c.Tool).ShouldBe([NodeWorkspaceToolNames.ProcessStopWorkspace]);
        bridge.WorkspaceCalls.ShouldAllBe(c => c.IsLifecycleCleanup);

        bridge.WorkspaceCalls.Clear();
        binding = WorktreeBinding();
        await client.DeleteWorkspaceAsync(PersonalKey, CancellationToken.None);
        bridge.WorkspaceCalls.Select(c => c.Tool).ShouldBe([NodeWorkspaceToolNames.ProcessStopWorkspace, NodeWorkspaceToolNames.WorktreeRemove]);
        bridge.WorkspaceCalls.ShouldAllBe(c => c.IsLifecycleCleanup);
    }

    [Fact]
    public async Task StopAndDelete_AreBestEffortWhenDeviceOffline()
    {
        var inner = new RecordingSandboxClient();
        var bridge = new RecordingNodeBridge(_ => new NodeWorkspaceCallResult(false, "", null, "device_offline", "Device is offline."));
        var client = new RoutingSandboxClient(inner, bridge, (_, _) => Task.FromResult<WorkspaceBinding?>(WorktreeBinding()));

        await client.StopAsync(PersonalKey, CancellationToken.None);
        await client.DeleteWorkspaceAsync(PersonalKey, CancellationToken.None);

        bridge.WorkspaceCalls.Count.ShouldBe(2);
    }

    [Fact]
    public async Task UnsupportedOperations_ReturnExpectedDefaultsOrExceptions()
    {
        var inner = new RecordingSandboxClient();
        var bridge = new RecordingNodeBridge(_ => throw new ShouldAssertException("Bridge should never be called"));
        var client = new RoutingSandboxClient(inner, bridge, (_, _) => Task.FromResult<WorkspaceBinding?>(WorktreeBinding()));

        (await client.ManifestAsync(PersonalKey, CancellationToken.None)).ShouldBeNull();
        await client.DeleteCheckpointsAsync(PersonalKey, ["abc"], CancellationToken.None);
        var ports = await client.ListPortsAsync(PersonalKey, CancellationToken.None);
        ports.Ports.ShouldBeEmpty();
        ports.Running.ShouldBeFalse();

        (await Should.ThrowAsync<SandboxBadRequestException>(
            () => client.RestoreAsync(PersonalKey, Turn.ToString("N"), CancellationToken.None)))
            .Title.ShouldBe(RoutingSandboxClient.RestoreRefusal);

        (await Should.ThrowAsync<SandboxBadRequestException>(
            () => client.RestoreAsync(PersonalKey, Turn.ToString("N"), replaceCopy: true, CancellationToken.None)))
            .Title.ShouldBe(RoutingSandboxClient.RestoreRefusal);

        (await Should.ThrowAsync<SandboxBadRequestException>(
            () => client.OpenTcpAsync(PersonalKey, 5173, CancellationToken.None)))
            .Title.ShouldBe(RoutingSandboxClient.OpenTcpRefusal);

        (await Should.ThrowAsync<SandboxUnavailableException>(
            () => client.ZipAsync(PersonalKey, CancellationToken.None)))
            .Message.ShouldBe(RoutingSandboxClient.ZipRefusal);

        bridge.WorkspaceCalls.ShouldBeEmpty();
        inner.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task FileSearchExportUsageAndProcessRoundTrips_MapProperly()
    {
        var now = DateTimeOffset.UtcNow;
        var procReply = new WsProcessInfoReply("p1", "npm run dev", ".", BackgroundProcessStatuses.Running, null, now, null);
        var inner = new RecordingSandboxClient();
        var bridge = new RecordingNodeBridge(req => req.Tool switch
        {
            NodeWorkspaceToolNames.WriteFile => new NodeWorkspaceCallResult(
                true, JsonSerializer.Serialize(new WsWriteFileReply(true), NodeProtocolJsonContext.Default.WsWriteFileReply)),
            NodeWorkspaceToolNames.EditFile => new NodeWorkspaceCallResult(
                true, JsonSerializer.Serialize(new WsEditFileReply(2, false), NodeProtocolJsonContext.Default.WsEditFileReply)),
            NodeWorkspaceToolNames.List => new NodeWorkspaceCallResult(
                true, JsonSerializer.Serialize(new WsListReply(true, [new WsFileEntry("a.cs", "file", 42)], false), NodeProtocolJsonContext.Default.WsListReply)),
            NodeWorkspaceToolNames.SearchFiles => new NodeWorkspaceCallResult(
                true, JsonSerializer.Serialize(new WsSearchFilesReply([new WsSearchMatch("a.cs", 3, "match")], true), NodeProtocolJsonContext.Default.WsSearchFilesReply)),
            NodeWorkspaceToolNames.ExportFile => new NodeWorkspaceCallResult(
                true, JsonSerializer.Serialize(new WsExportFileReply(true, 4, false), NodeProtocolJsonContext.Default.WsExportFileReply), BinaryBytes: [1, 2, 3, 4]),
            NodeWorkspaceToolNames.Usage => new NodeWorkspaceCallResult(
                true, JsonSerializer.Serialize(new WsUsageReply(10, 4096, true), NodeProtocolJsonContext.Default.WsUsageReply)),
            NodeWorkspaceToolNames.ProcessStart => new NodeWorkspaceCallResult(
                true, JsonSerializer.Serialize(procReply, NodeProtocolJsonContext.Default.WsProcessInfoReply)),
            NodeWorkspaceToolNames.ProcessList => new NodeWorkspaceCallResult(
                true, JsonSerializer.Serialize(new WsProcessListReply([procReply]), NodeProtocolJsonContext.Default.WsProcessListReply)),
            NodeWorkspaceToolNames.ProcessGet => new NodeWorkspaceCallResult(
                true, JsonSerializer.Serialize(new WsProcessGetReply(true, procReply, "out", "err", false), NodeProtocolJsonContext.Default.WsProcessGetReply)),
            NodeWorkspaceToolNames.ProcessInput => new NodeWorkspaceCallResult(
                true, JsonSerializer.Serialize(new WsProcessInputReply(true), NodeProtocolJsonContext.Default.WsProcessInputReply)),
            NodeWorkspaceToolNames.ProcessKill => new NodeWorkspaceCallResult(
                true, JsonSerializer.Serialize(new WsProcessKillReply(true), NodeProtocolJsonContext.Default.WsProcessKillReply)),
            _ => throw new ShouldAssertException($"Unexpected tool: {req.Tool}"),
        });

        var client = new RoutingSandboxClient(inner, bridge, (_, _) => Task.FromResult<WorkspaceBinding?>(WorktreeBinding(GitCheckpointMode.GitStash)));
        using var _ = WorkspaceExecutionContext.PushTurn(SampleTurn());

        (await client.WriteFileAsync(PersonalKey, "a.cs", new WriteFileRequest("hi", Turn.ToString("N")), CancellationToken.None))
            .Checkpoint.ShouldBe(CheckpointState.Created);

        var edit = await client.EditFileAsync(PersonalKey, "a.cs", new EditFileRequest("a", "b", ReplaceAll: true), CancellationToken.None);
        edit.Outcome.ShouldBe(EditFileOutcome.Applied);
        edit.Replacements.ShouldBe(2);

        var list = await client.ListAsync(PersonalKey, ".", CancellationToken.None);
        list!.Entries.Single().Name.ShouldBe("a.cs");

        var search = await client.SearchFilesAsync(PersonalKey, new SearchFilesRequest(".", "match"), CancellationToken.None);
        search.Engine.ShouldBe("node");
        search.Truncated.ShouldBeTrue();
        search.Matches.Single().Line.ShouldBe(3);

        await using (var export = await client.ExportAsync(PersonalKey, "out.bin", 1024, CancellationToken.None))
        {
            export.ShouldNotBeNull();
            export.Size.ShouldBe(4);
            using var ms = new MemoryStream();
            await export.Content.CopyToAsync(ms);
            ms.ToArray().ShouldBe([1, 2, 3, 4]);
        }

        var usage = await client.UsageAsync(PersonalKey, CancellationToken.None);
        usage.Files.ShouldBe(10);
        usage.Bytes.ShouldBe(4096);
        usage.Cut.ShouldBeTrue();

        (await client.StartProcessAsync(PersonalKey, new StartProcessRequest("npm run dev"), CancellationToken.None)).Process.Id.ShouldBe("p1");
        (await client.ListProcessesAsync(PersonalKey, CancellationToken.None)).Processes.Single().Id.ShouldBe("p1");
        var logs = await client.GetProcessAsync(PersonalKey, "p1", 50, CancellationToken.None);
        logs!.Stdout.ShouldBe("out");
        (await client.SendProcessInputAsync(PersonalKey, "p1", new ProcessInputRequest("q\n"), CancellationToken.None)).ShouldBeTrue();
        var killed = await client.KillProcessAsync(PersonalKey, "p1", CancellationToken.None);
        killed!.Status.ShouldBe(BackgroundProcessStatuses.Killed);
    }

    [Fact]
    public async Task ErrorCodeMapping_MapsOfflinePausedAndRefusals()
    {
        var inner = new RecordingSandboxClient();
        var next = new NodeWorkspaceCallResult(false, "", null, "device_offline", "WSL offline.");
        var bridge = new RecordingNodeBridge(_ => next);
        var client = new RoutingSandboxClient(inner, bridge, (_, _) => Task.FromResult<WorkspaceBinding?>(WorktreeBinding()));
        using var _ = WorkspaceExecutionContext.PushTurn(SampleTurn());

        var offlineEx = await Should.ThrowAsync<SandboxUnavailableException>(
            () => client.ReadFileAsync(PersonalKey, "a.txt", CancellationToken.None));
        offlineEx.ShouldNotBeOfType<SandboxBadRequestException>();
        offlineEx.Message.ShouldBe("WSL offline.");

        next = new NodeWorkspaceCallResult(false, "", null, "device_paused", "Paused.");
        var pausedEx = await Should.ThrowAsync<SandboxUnavailableException>(
            () => client.ReadFileAsync(PersonalKey, "a.txt", CancellationToken.None));
        pausedEx.ShouldNotBeOfType<SandboxBadRequestException>();

        next = new NodeWorkspaceCallResult(false, "", null, nameof(NodeToolErrorCode.PathDenied), "Escaped root.");
        var badEx = await Should.ThrowAsync<SandboxBadRequestException>(
            () => client.ReadFileAsync(PersonalKey, "../secret", CancellationToken.None));
        badEx.Title.ShouldBe("Escaped root.");

        next = new NodeWorkspaceCallResult(false, "", null, nameof(NodeToolErrorCode.AmbiguousMatch), "Matched twice.");
        var editRes = await client.EditFileAsync(PersonalKey, "a.txt", new EditFileRequest("x", "y"), CancellationToken.None);
        editRes.Outcome.ShouldBe(EditFileOutcome.MultipleMatches);
    }

    [Fact]
    public void HasManagedSandbox_ReflectsInnerClient()
    {
        var bridge = new RecordingNodeBridge(_ => throw new ShouldAssertException("Unused"));
        ISandboxClient withoutManaged = new RoutingSandboxClient(new NoSandboxClient(), bridge, (_, _) => Task.FromResult<WorkspaceBinding?>(null));
        ISandboxClient withManaged = new RoutingSandboxClient(new RecordingSandboxClient(), bridge, (_, _) => Task.FromResult<WorkspaceBinding?>(null));

        ((RoutingSandboxClient)withoutManaged).HasManagedSandbox.ShouldBeFalse();
        ((RoutingSandboxClient)withManaged).HasManagedSandbox.ShouldBeTrue();

        (withoutManaged is not (NoSandboxClient or RoutingSandboxClient { HasManagedSandbox: false })).ShouldBeFalse();
        (withManaged is not (NoSandboxClient or RoutingSandboxClient { HasManagedSandbox: false })).ShouldBeTrue();
    }

    [Fact]
    public async Task NodeClone_RoutesToCloneMode_AndDeleteInvokesCloneRemove()
    {
        var inner = new RecordingSandboxClient();
        var bridge = new RecordingNodeBridge(req => req.Tool switch
        {
            NodeWorkspaceToolNames.ReadFile => new NodeWorkspaceCallResult(
                true, JsonSerializer.Serialize(new WsReadFileReply(true, "hello clone", 11, false, false), NodeProtocolJsonContext.Default.WsReadFileReply)),
            NodeWorkspaceToolNames.ProcessStopWorkspace => new NodeWorkspaceCallResult(
                true, JsonSerializer.Serialize(new WsProcessStopWorkspaceReply(0), NodeProtocolJsonContext.Default.WsProcessStopWorkspaceReply)),
            NodeWorkspaceToolNames.CloneRemove => new NodeWorkspaceCallResult(
                true, JsonSerializer.Serialize(new WsCloneRemoveReply(true), NodeProtocolJsonContext.Default.WsCloneRemoveReply)),
            _ => throw new ShouldAssertException($"Unexpected tool: {req.Tool}"),
        });

        var cloneBinding = new WorkspaceBinding
        {
            Id = Guid.NewGuid(),
            OrgId = Org,
            WorkspaceKey = PersonalKey,
            TargetKind = WorkspaceTargetKind.NodeClone,
            OwnerPersonId = Owner,
            DeviceId = Device,
            RootAlias = "demo",
            WorktreeBranch = "meshstead/clone-test",
            GitCheckpointMode = GitCheckpointMode.Off,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

        var client = new RoutingSandboxClient(inner, bridge, (_, _) => Task.FromResult<WorkspaceBinding?>(cloneBinding));
        using (WorkspaceExecutionContext.PushTurn(SampleTurn()))
        {
            var file = await client.ReadFileAsync(PersonalKey, "README.md", CancellationToken.None);
            file!.Text.ShouldBe("hello clone");

            var readReq = bridge.WorkspaceCalls[0];
            readReq.Tool.ShouldBe(NodeWorkspaceToolNames.ReadFile);
            readReq.RequireDirectAllowed.ShouldBeFalse();
            var readArgs = JsonSerializer.Deserialize(readReq.ArgumentsJson, NodeProtocolJsonContext.Default.WsReadFileArgs)!;
            readArgs.Mode.ShouldBe(WsTargetMode.Clone);
            readArgs.RootAlias.ShouldBe("demo");
            readArgs.WorktreeBranch.ShouldBe("meshstead/clone-test");
        }

        bridge.WorkspaceCalls.Clear();
        await client.DeleteWorkspaceAsync(PersonalKey, CancellationToken.None);
        bridge.WorkspaceCalls.Select(c => c.Tool).ShouldBe([
            NodeWorkspaceToolNames.ProcessStopWorkspace,
            NodeWorkspaceToolNames.CloneRemove,
        ]);
        var removeArgs = JsonSerializer.Deserialize(
            bridge.WorkspaceCalls[1].ArgumentsJson,
            NodeProtocolJsonContext.Default.WsCloneRemoveArgs)!;
        removeArgs.WorkspaceKey.ShouldBe(PersonalKey);
        removeArgs.RootAlias.ShouldBe("demo");
    }
}
