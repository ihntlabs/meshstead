using System.Reflection;
using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Delivery;
using Meshstead.Devices;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;
using Meshstead.Subagents;
using Meshstead.Tools;
using Meshstead.Tools.Subagents;
using Meshstead.Turns;
using Meshstead.WorkspaceBindings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Meshstead.Core.Tests.Agents;

public sealed class ExternalAgentTurnTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 14, 0, 0, TimeSpan.Zero);

    private static (Guid OrgId, Guid OwnerId, Guid OtherMemberId, Guid AdminId, Guid DeviceId, Guid RoomId, Guid ThreadId, Guid TriggerId, Guid TurnId) Ids() =>
        (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

    private static AgentDefinition MakeExternalAgent(Guid orgId, Guid ownerId, Guid deviceId, string slug = "claude") => new()
    {
        Id = ExternalAgentIds.ForPersonalNode(deviceId, slug),
        OrgId = orgId,
        DisplayName = "Claude Code",
        Runtime = AgentRuntimeKind.ExternalAcp,
        OwnerPersonId = ownerId,
        Provider = "external-acp",
        Model = "claude-code",
        External = new ExternalAgentConfig(deviceId, "Work Laptop", slug, "claude-code", "myrepo", ["tool-a"]),
    };

    private static OrgSnapshot MakeSnapshot(Guid orgId, Guid ownerId, Guid otherMemberId, Guid adminId) =>
        new(
            new OrgId(orgId),
            new Dictionary<PersonId, OrgRole>
            {
                [new PersonId(ownerId)] = OrgRole.Member,
                [new PersonId(otherMemberId)] = OrgRole.Member,
                [new PersonId(adminId)] = OrgRole.Admin,
            },
            new Dictionary<RoomId, IReadOnlySet<PersonId>>(),
            GroupMembers: new Dictionary<Guid, IReadOnlySet<PersonId>>());

    private static RunExternalAgentTurnHandler.TurnSnapshot MakeTurnSnapshot(
        Guid orgId,
        Guid ownerId,
        Guid otherMemberId,
        Guid adminId,
        Guid deviceId,
        Guid roomId,
        Guid threadId,
        Guid triggerId,
        Guid turnId,
        RoomKind roomKind = RoomKind.Private,
        bool allowPersonalDevices = true,
        bool allowExternalNodeAgents = true,
        Guid? agentOwnerOverride = null,
        IReadOnlyList<Initiator>? initiatedBy = null,
        bool includeDevice = true,
        DateTimeOffset? deviceRevokedAt = null,
        string triggerText = "Hello ACP")
    {
        var agent = MakeExternalAgent(orgId, agentOwnerOverride ?? ownerId, deviceId);
        var orgSnapshot = MakeSnapshot(orgId, ownerId, otherMemberId, adminId);
        var orgDoc = new Organization
        {
            Id = orgId,
            Name = "Test Org",
            AllowPersonalDevices = allowPersonalDevices,
            AllowExternalNodeAgents = allowExternalNodeAgents,
        };
        var room = new Room
        {
            Id = roomId,
            OrgId = orgId,
            Kind = roomKind,
            People = roomKind == RoomKind.Private ? [ownerId] : [ownerId, otherMemberId],
            Agents = [agent.Id],
        };
        var speaker = new Person
        {
            Id = ownerId,
            OrgId = orgId,
            DisplayName = "Jeff",
            Role = OrgRole.Member,
        };
        var trigger = new MessageRecord
        {
            Id = triggerId,
            ThreadId = threadId,
            RoomId = roomId,
            OrgId = orgId,
            AuthorKind = AuthorKind.Person,
            AuthorId = ownerId.ToString(),
            Text = triggerText,
            Scope = Scope.Room(new RoomId(roomId)).ToString(),
            At = Now,
        };
        var record = new TurnRecord
        {
            Id = turnId,
            ThreadId = threadId,
            Agent = agent.Id,
            Status = TurnStatus.Started,
            Speaker = ownerId,
            TriggerMessageId = triggerId,
            Step = 0,
            Audience = room.People.ToList(),
            InitiatedBy = initiatedBy?.ToList() ?? [Initiators.Person(new PersonId(ownerId))],
        };
        var ctx = new TurnContext(
            new OrgId(orgId),
            new RoomId(roomId),
            new ThreadId(threadId),
            new PersonId(ownerId),
            new HashSet<PersonId> { new(ownerId) },
            new AgentId(agent.Id),
            ActingAgent: null,
            InitiatedBy: record.InitiatedBy,
            new TurnId(turnId));
        var loaded = new LoadedTurn(
            record,
            ctx,
            trigger,
            agent,
            orgSnapshot,
            new Dictionary<PersonId, string> { [new PersonId(ownerId)] = "Jeff" },
            new Dictionary<string, string> { [agent.Id] = agent.DisplayName },
            new Dictionary<PersonId, string>())
        {
            Organization = orgDoc,
            Room = room,
            RoomKind = room.Kind,
            Speaker = speaker,
            Thread = new ConversationThread { Id = threadId, RoomId = roomId, OrgId = orgId },
        };
        UserDevice? device = includeDevice
            ? new UserDevice
            {
                Id = deviceId,
                OrgId = orgId,
                PersonId = ownerId,
                Kind = NodeDeviceKind.Personal,
                Name = "Work Laptop",
                RevokedAt = deviceRevokedAt,
            }
            : null;
        return new RunExternalAgentTurnHandler.TurnSnapshot(loaded, device);
    }

    [Fact]
    public void can_access_agent_locks_personal_agent_to_owner_even_against_org_admins()
    {
        var (orgId, ownerId, otherMemberId, adminId, deviceId, _, _, _, _) = Ids();
        var personal = MakeExternalAgent(orgId, ownerId, deviceId);
        personal.GroupIds.ShouldBeEmpty();
        var snapshot = MakeSnapshot(orgId, ownerId, otherMemberId, adminId);
        var noGroups = new HashSet<Guid>();

        // 4-arg overload: owner allowed, other member and Org Admin BOTH denied
        GroupAccess.CanAccessAgent(personal, ownerId, OrgRole.Member, noGroups).ShouldBeTrue();
        GroupAccess.CanAccessAgent(personal, otherMemberId, OrgRole.Member, noGroups).ShouldBeFalse();
        GroupAccess.CanAccessAgent(personal, adminId, OrgRole.Admin, noGroups).ShouldBeFalse();

        // OrgSnapshot overload: owner allowed, other member and Org Admin BOTH denied
        GroupAccess.CanAccessAgent(personal, new PersonId(ownerId), snapshot).ShouldBeTrue();
        GroupAccess.CanAccessAgent(personal, new PersonId(otherMemberId), snapshot).ShouldBeFalse();
        GroupAccess.CanAccessAgent(personal, new PersonId(adminId), snapshot).ShouldBeFalse();

        // Native org-wide agent remains accessible to members and admins
        var native = new AgentDefinition { Id = "helper", OrgId = orgId };
        GroupAccess.CanAccessAgent(native, otherMemberId, OrgRole.Member, noGroups).ShouldBeTrue();
        GroupAccess.CanAccessAgent(native, adminId, OrgRole.Admin, noGroups).ShouldBeTrue();
    }

    [Theory]
    [InlineData("a")]
    [InlineData("claude")]
    [InlineData("My_Super--Long-Slug-1234567890")]
    [InlineData("trailing-dash---")]
    [InlineData("---")]
    [InlineData("gemini-cli")]
    public void external_agent_ids_are_deterministic_and_valid_agent_ids(string rawSlug)
    {
        var deviceId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var first = ExternalAgentIds.ForPersonalNode(deviceId, rawSlug);
        var second = ExternalAgentIds.ForPersonalNode(deviceId, rawSlug);

        first.ShouldBe(second);
        first.StartsWith("acp-", StringComparison.Ordinal).ShouldBeTrue();
        first.EndsWith("-", StringComparison.Ordinal).ShouldBeFalse();
        AgentId.IsValid(first).ShouldBeTrue($"'{first}' should satisfy AgentId regex");
    }

    [Fact]
    public void with_provider_choice_deep_copies_external_loopback_mcp_tools()
    {
        var (orgId, ownerId, _, _, deviceId, _, _, _, _) = Ids();
        var original = MakeExternalAgent(orgId, ownerId, deviceId);
        original.IsPersonalExternal.ShouldBeTrue();

        var copy = original.WithProviderChoice(new ProviderChoice("other", "other-model"));
        copy.External.ShouldNotBeNull();
        copy.External!.LoopbackMcpTools.ShouldNotBeNull();
        copy.External.LoopbackMcpTools!.Add("tool-b");

        original.External!.LoopbackMcpTools!.ShouldBe(["tool-a"]);
        copy.External.LoopbackMcpTools.ShouldBe(["tool-a", "tool-b"]);
    }

    [Fact]
    public async Task delegate_task_tool_refuses_personal_external_agent()
    {
        var (orgId, ownerId, _, _, deviceId, roomId, threadId, _, turnId) = Ids();
        var parent = new AgentDefinition
        {
            Id = "coder",
            OrgId = orgId,
            DisplayName = "Coder",
            Tools = ["read_file", SubagentDelegationPolicy.DelegateTaskToolName],
        };
        var target = MakeExternalAgent(orgId, ownerId, deviceId);
        var org = new Organization { Id = orgId, Name = "Org" };

        var querySession = ProxyFactory.Create<IQuerySession>((method, args) =>
        {
            if (method.Name == nameof(IQuerySession.LoadAsync))
            {
                var t = method.GetGenericArguments()[0];
                if (t == typeof(Organization)) return Task.FromResult<Organization?>(org);
                if (t == typeof(AgentDefinition))
                {
                    var key = args?[0] as string;
                    if (key == parent.Id) return Task.FromResult<AgentDefinition?>(parent);
                    if (key == target.Id) return Task.FromResult<AgentDefinition?>(target);
                    return Task.FromResult<AgentDefinition?>(null);
                }
            }
            if (method.Name == nameof(IAsyncDisposable.DisposeAsync))
                return ValueTask.CompletedTask;
            throw new NotSupportedException($"Unexpected call: {method.Name}");
        });

        var store = ProxyFactory.Create<IDocumentStore>((method, _) =>
        {
            if (method.Name == nameof(IDocumentStore.QuerySession))
                return querySession;
            throw new NotSupportedException($"Unexpected call: {method.Name}");
        });

        var services = new ServiceCollection()
            .AddSingleton(store)
            .BuildServiceProvider();

        var ctx = new TurnContext(
            new OrgId(orgId),
            new RoomId(roomId),
            new ThreadId(threadId),
            new PersonId(ownerId),
            new HashSet<PersonId> { new(ownerId) },
            new AgentId(parent.Id),
            ActingAgent: null,
            InitiatedBy: [Initiators.Person(new PersonId(ownerId))],
            new TurnId(turnId));

        var call = new ToolCall("c1", DelegateTaskTool.Name, JsonSerializer.Serialize(new { task = "run it", agent = target.Id }));
        var need = await new DelegateTaskTool().ApprovalNeededAsync(call, ctx, services, CancellationToken.None);

        need.ShouldNotBeNull();
        need.Failure.ShouldNotBeNull();
        need.Failure.ShouldContain("Personal bridged device agents cannot be invoked as subagents.");
    }

    [Fact]
    public async Task run_external_agent_turn_streams_scrubs_saves_checklist_and_upserts_session()
    {
        var (orgId, ownerId, otherMemberId, adminId, deviceId, roomId, threadId, triggerId, turnId) = Ids();
        var snap = MakeTurnSnapshot(orgId, ownerId, otherMemberId, adminId, deviceId, roomId, threadId, triggerId, turnId);
        var secret = "sk-live-secret-9876543210";
        var zwspSplit = "sk-live-\u200Bsecret-9876543210";

        var eventsWritten = new List<object>();
        var notifier = new RecordingTurnNotifier();
        var sessionAccess = new InMemorySessionAccess();
        var bindingReader = new InMemoryBindingReader(new WorkspaceBinding
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            OwnerPersonId = ownerId,
            DeviceId = deviceId,
            WorkspaceKey = WorkspaceKey.ForPerson(ownerId, snap.Loaded.Agent.Id),
            TargetKind = WorkspaceTargetKind.NodeWorktree,
            RootAlias = "myrepo",
            WorktreeBranch = "feat/acp",
        });

        NodeAcpTurnRequest? capturedRequest = null;
        var bridge = new FakeNodeBridge((req, onEvent, _) =>
        {
            capturedRequest = req;
            return EmitAsync();

            async Task<NodeAcpTurnResult> EmitAsync()
            {
                await onEvent(new NodeAcpTurnUpdate("k1", 1, "text_delta", Text: $"Hello {zwspSplit}"), CancellationToken.None);
                await onEvent(new NodeAcpTurnUpdate("k1", 2, "thought_delta", Text: "internal thought"), CancellationToken.None);
                await onEvent(new NodeAcpTurnUpdate("k1", 3, "tool_started", ToolCallId: "t1", ToolTitle: "bash"), CancellationToken.None);
                await onEvent(new NodeAcpTurnUpdate("k1", 4, "plan", Plan: [new("Inspect repo", "in_progress"), new("Run tests", "completed")]), CancellationToken.None);
                await onEvent(new NodeAcpTurnUpdate("k1", 5, "tool_updated", ToolCallId: "t1", ToolStatus: "completed"), CancellationToken.None);
                return new NodeAcpTurnResult(true, "acp-sess-123", $"Done {zwspSplit}", "end_turn", ReCreatedSession: false);
            }
        });

        var ops = new RunExternalAgentTurnHandler.ExternalTurnOps(
            LoadAsync: (_, _, _) => Task.FromResult<RunExternalAgentTurnHandler.TurnSnapshot?>(snap),
            WriteAsync: async (_, _, guard, body, _) =>
            {
                if (!guard(snap.Loaded.Record)) return false;
                var outbox = new List<object>();
                var scheduled = new List<(object Message, DateTimeOffset At)>();
                await body(eventsWritten, snap.Loaded.Thread, snap.Loaded.Record, outbox, scheduled);
                return true;
            },
            DecideLocalPermissionAsync: (_, _, _, _) => throw new InvalidOperationException("Not expected"),
            AnnounceApprovalAsync: _ => Task.CompletedTask,
            ReadRecentHistoryAsync: (_, _, _, _) => Task.FromResult("User: prior message"),
            LoadSecretsAsync: _ => Task.FromResult<HeldSecrets?>(HeldSecrets.Of([secret])),
            NodeBridge: bridge,
            Notifier: notifier,
            ExternalSessions: sessionAccess,
            WorkspaceBindings: bindingReader,
            Settings: new TurnSettings(),
            Clock: new FixedClock(Now),
            Logger: NullLogger.Instance);

        await RunExternalAgentTurnHandler.ExecuteCoreAsync(new RunExternalAgentTurn(threadId, turnId), ops, CancellationToken.None);

        capturedRequest.ShouldNotBeNull();
        capturedRequest!.BoundRootAlias.ShouldBe("myrepo");
        capturedRequest.BoundMode.ShouldBe(1);
        capturedRequest.WorktreeBranch.ShouldBe("feat/acp");

        notifier.Deltas.Count.ShouldBe(1);
        notifier.Deltas[0].ShouldNotContain(secret);
        notifier.Deltas[0].ShouldNotContain("\u200B");
        notifier.StartedTools.ShouldBe([("t1", "bash")]);
        notifier.FinishedTools.ShouldBe([("t1", ToolOutcome.Succeeded)]);
        notifier.Checklists.Count.ShouldBe(1);
        notifier.Checklists[0].Select(t => (t.Title, t.Status)).ShouldBe([("Inspect repo", ChecklistStatus.InProgress), ("Run tests", ChecklistStatus.Done)]);
        notifier.PostedMessages.Count.ShouldBe(1);
        notifier.PostedMessages[0].Text.ShouldNotContain(secret);
        notifier.CompletedCount.ShouldBe(1);

        eventsWritten.OfType<TurnChecklistUpdated>().Count().ShouldBe(1);
        eventsWritten.OfType<TurnStepDecided>().Count().ShouldBe(1);
        eventsWritten.OfType<MessagePosted>().Count().ShouldBe(1);
        eventsWritten.OfType<TurnCompleted>().Count().ShouldBe(1);

        sessionAccess.Saved.Count.ShouldBe(1);
        sessionAccess.Saved[0].AcpSessionId.ShouldBe("acp-sess-123");
        sessionAccess.Saved[0].WorkspaceRootAlias.ShouldBe("myrepo");
    }

    [Fact]
    public async Task run_external_agent_turn_ignores_workspace_binding_on_different_device()
    {
        var (orgId, ownerId, otherMemberId, adminId, deviceId, roomId, threadId, triggerId, turnId) = Ids();
        var snap = MakeTurnSnapshot(orgId, ownerId, otherMemberId, adminId, deviceId, roomId, threadId, triggerId, turnId);
        NodeAcpTurnRequest? capturedRequest = null;
        var bridge = new FakeNodeBridge((req, _, _) =>
        {
            capturedRequest = req;
            return Task.FromResult(new NodeAcpTurnResult(true, "s1", "ok", "end_turn", false));
        });

        var ops = MakeSimpleOps(snap, bridge, new InMemoryBindingReader(new WorkspaceBinding
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            OwnerPersonId = ownerId,
            DeviceId = Guid.NewGuid(), // different device
            WorkspaceKey = WorkspaceKey.ForPerson(ownerId, snap.Loaded.Agent.Id),
            TargetKind = WorkspaceTargetKind.NodeDirect,
            RootAlias = "other-repo",
        }));

        await RunExternalAgentTurnHandler.ExecuteCoreAsync(new RunExternalAgentTurn(threadId, turnId), ops, CancellationToken.None);

        capturedRequest.ShouldNotBeNull();
        capturedRequest!.BoundRootAlias.ShouldBeNull();
        capturedRequest.WorkspaceKey.ShouldBeNull();
    }

    [Theory]
    [InlineData("shared_room")]
    [InlineData("job_initiator")]
    [InlineData("org_external_disabled")]
    [InlineData("org_personal_disabled")]
    [InlineData("wrong_owner")]
    [InlineData("missing_device")]
    [InlineData("revoked_device")]
    public async Task run_external_agent_turn_enforces_wall1_rejections(string caseName)
    {
        var (orgId, ownerId, otherMemberId, adminId, deviceId, roomId, threadId, triggerId, turnId) = Ids();
        var snap = caseName switch
        {
            "shared_room" => MakeTurnSnapshot(orgId, ownerId, otherMemberId, adminId, deviceId, roomId, threadId, triggerId, turnId, roomKind: RoomKind.Shared),
            "job_initiator" => MakeTurnSnapshot(orgId, ownerId, otherMemberId, adminId, deviceId, roomId, threadId, triggerId, turnId, initiatedBy: [Initiators.Job(Guid.NewGuid())]),
            "org_external_disabled" => MakeTurnSnapshot(orgId, ownerId, otherMemberId, adminId, deviceId, roomId, threadId, triggerId, turnId, allowExternalNodeAgents: false),
            "org_personal_disabled" => MakeTurnSnapshot(orgId, ownerId, otherMemberId, adminId, deviceId, roomId, threadId, triggerId, turnId, allowPersonalDevices: false),
            "wrong_owner" => MakeTurnSnapshot(orgId, ownerId, otherMemberId, adminId, deviceId, roomId, threadId, triggerId, turnId, agentOwnerOverride: otherMemberId),
            "missing_device" => MakeTurnSnapshot(orgId, ownerId, otherMemberId, adminId, deviceId, roomId, threadId, triggerId, turnId, includeDevice: false),
            "revoked_device" => MakeTurnSnapshot(orgId, ownerId, otherMemberId, adminId, deviceId, roomId, threadId, triggerId, turnId, deviceRevokedAt: Now),
            _ => throw new ArgumentOutOfRangeException(nameof(caseName)),
        };

        var invoked = false;
        var eventsWritten = new List<object>();
        var notifier = new RecordingTurnNotifier();
        var bridge = new FakeNodeBridge((_, _, _) =>
        {
            invoked = true;
            return Task.FromResult(new NodeAcpTurnResult(true, "s1", "should not run", "end_turn", false));
        });

        var ops = new RunExternalAgentTurnHandler.ExternalTurnOps(
            LoadAsync: (_, _, _) => Task.FromResult<RunExternalAgentTurnHandler.TurnSnapshot?>(snap),
            WriteAsync: async (_, _, guard, body, _) =>
            {
                if (!guard(snap.Loaded.Record)) return false;
                await body(eventsWritten, snap.Loaded.Thread, snap.Loaded.Record, [], []);
                return true;
            },
            DecideLocalPermissionAsync: (_, _, _, _) => throw new InvalidOperationException("Not expected"),
            AnnounceApprovalAsync: _ => Task.CompletedTask,
            ReadRecentHistoryAsync: (_, _, _, _) => Task.FromResult(""),
            LoadSecretsAsync: _ => Task.FromResult<HeldSecrets?>(HeldSecrets.Of([])),
            NodeBridge: bridge,
            Notifier: notifier,
            ExternalSessions: new InMemorySessionAccess(),
            WorkspaceBindings: NoWorkspaceBindingReader.Instance,
            Settings: new TurnSettings(),
            Clock: new FixedClock(Now),
            Logger: NullLogger.Instance);

        await RunExternalAgentTurnHandler.ExecuteCoreAsync(new RunExternalAgentTurn(threadId, turnId), ops, CancellationToken.None);

        invoked.ShouldBeFalse();
        eventsWritten.OfType<TurnFailed>().Count().ShouldBe(1);
        notifier.FailedCount.ShouldBe(1);
    }

    [Fact]
    public async Task run_external_agent_turn_handles_dual_surface_permission_request_and_local_resolution()
    {
        var (orgId, ownerId, otherMemberId, adminId, deviceId, roomId, threadId, triggerId, turnId) = Ids();
        var snap = MakeTurnSnapshot(orgId, ownerId, otherMemberId, adminId, deviceId, roomId, threadId, triggerId, turnId);
        var eventsWritten = new List<object>();
        var outboxMessages = new List<object>();
        var scheduledMessages = new List<(object Message, DateTimeOffset At)>();
        var localDecisions = new List<(string CallId, string Mode)>();
        var announced = 0;
        var notifier = new RecordingTurnNotifier();

        var bridge = new FakeNodeBridge(async (_, onEvent, _) =>
        {
            var prompt = new NodeAcpPermissionPromptUpdate(
                "perm-1",
                "Run npm test",
                "bash",
                [new("allow_once", "Allow once", "allow_once"), new("allow_always", "Allow always", "allow_always")]);
            await onEvent(new NodeAcpTurnUpdate("k1", 1, "permission_request", Permission: prompt), CancellationToken.None);
            await onEvent(new NodeAcpTurnUpdate("k1", 2, "permission_resolved_locally", Permission: prompt, LocallyGranted: true, LocalMode: "turn"), CancellationToken.None);
            return new NodeAcpTurnResult(true, "sess-perm", "Tests passed", "end_turn", false);
        });

        var ops = new RunExternalAgentTurnHandler.ExternalTurnOps(
            LoadAsync: (_, _, _) => Task.FromResult<RunExternalAgentTurnHandler.TurnSnapshot?>(snap),
            WriteAsync: async (_, _, guard, body, _) =>
            {
                if (!guard(snap.Loaded.Record)) return false;
                await body(eventsWritten, snap.Loaded.Thread, snap.Loaded.Record, outboxMessages, scheduledMessages);
                return true;
            },
            DecideLocalPermissionAsync: (_, callId, mode, _) =>
            {
                localDecisions.Add((callId, mode));
                var asked = eventsWritten.OfType<ApprovalRequested>().Single();
                return Task.FromResult(new ApprovalOutcome(ApprovalAnswer.Decided, PendingApproval.From(asked), ApprovalDecision.Grant(ownerId, ApprovalMode.Turn), snap.Loaded.Record));
            },
            AnnounceApprovalAsync: _ =>
            {
                announced++;
                return Task.CompletedTask;
            },
            ReadRecentHistoryAsync: (_, _, _, _) => Task.FromResult(""),
            LoadSecretsAsync: _ => Task.FromResult<HeldSecrets?>(HeldSecrets.Of([])),
            NodeBridge: bridge,
            Notifier: notifier,
            ExternalSessions: new InMemorySessionAccess(),
            WorkspaceBindings: NoWorkspaceBindingReader.Instance,
            Settings: new TurnSettings(),
            Clock: new FixedClock(Now),
            Logger: NullLogger.Instance);

        await RunExternalAgentTurnHandler.ExecuteCoreAsync(new RunExternalAgentTurn(threadId, turnId), ops, CancellationToken.None);

        var approval = eventsWritten.OfType<ApprovalRequested>().Single();
        approval.Target.ShouldBe(AcpApprovals.Target);
        approval.TurnKey.ShouldBe(AcpApprovals.TurnKey);
        approval.TurnLabel.ShouldBe(AcpApprovals.TurnLabel);
        approval.StandingKey.ShouldBeNull();
        approval.CallId.ShouldBe("perm-1");

        outboxMessages.OfType<RequestDelivery>().Single().Kind.ShouldBe(DeliveryKind.ApprovalRequested);
        var scheduledExpire = scheduledMessages.Single();
        scheduledExpire.Message.ShouldBeOfType<ExpireApproval>().ShouldSatisfyAllConditions(
            e => e.ThreadId.ShouldBe(threadId),
            e => e.TurnId.ShouldBe(turnId),
            e => e.CallId.ShouldBe("perm-1"));
        scheduledExpire.At.ShouldBe(approval.ExpiresAt);
        notifier.ApprovalsRequested.Count.ShouldBe(1);

        localDecisions.ShouldBe([("perm-1", "turn")]);
        announced.ShouldBe(1);
        outboxMessages.OfType<ExecuteTool>().ShouldBeEmpty();
        outboxMessages.OfType<DecideNext>().ShouldBeEmpty();
        eventsWritten.OfType<TurnCompleted>().Count().ShouldBe(1);
    }

    [Fact]
    public async Task run_external_agent_turn_maps_cancel_to_stopped_and_offline_to_failed()
    {
        var (orgId, ownerId, otherMemberId, adminId, deviceId, roomId, threadId, triggerId, turnId) = Ids();
        var snap = MakeTurnSnapshot(orgId, ownerId, otherMemberId, adminId, deviceId, roomId, threadId, triggerId, turnId);

        var stopEvents = new List<object>();
        var stopBridge = new FakeNodeBridge((_, _, _) =>
            Task.FromResult(new NodeAcpTurnResult(false, null, "", "cancelled", false, "cancelled", "stopped")));
        var stopOps = MakeSimpleOps(snap, stopBridge, NoWorkspaceBindingReader.Instance, stopEvents);
        await RunExternalAgentTurnHandler.ExecuteCoreAsync(new RunExternalAgentTurn(threadId, turnId), stopOps, CancellationToken.None);
        stopEvents.OfType<TurnPassed>().Single().Reason.ShouldBe(StopReasons.Stopped);

        var offlineEvents = new List<object>();
        var offlineNotifier = new RecordingTurnNotifier();
        var offlineBridge = new FakeNodeBridge((_, _, _) =>
            Task.FromResult(new NodeAcpTurnResult(false, null, "", null, false, "device_offline", "offline")));
        var offlineOps = MakeSimpleOps(snap, offlineBridge, NoWorkspaceBindingReader.Instance, offlineEvents, offlineNotifier);
        await RunExternalAgentTurnHandler.ExecuteCoreAsync(new RunExternalAgentTurn(threadId, turnId), offlineOps, CancellationToken.None);
        offlineEvents.OfType<TurnFailed>().Count().ShouldBe(1);
        offlineNotifier.LastFailureUserMessage.ShouldNotBeNull();
        offlineNotifier.LastFailureUserMessage.ShouldContain("Work Laptop is offline");
    }

    [Fact]
    public void turn_lease_extends_for_awaiting_approval_and_heartbeat_event()
    {
        var settings = new TurnSettings { Timeout = TimeSpan.FromSeconds(120) };
        var expiresAt = Now + TimeSpan.FromHours(2);
        var record = new TurnRecord
        {
            Id = Guid.NewGuid(),
            ThreadId = Guid.NewGuid(),
            StartedAt = Now,
            LastActivityAt = Now,
            OpenCalls =
            [
                new OpenCall
                {
                    Step = 1,
                    CallId = "perm-1",
                    Tool = "acp:bash",
                    AwaitingApproval = true,
                    ExpiresAt = expiresAt,
                },
            ],
        };

        TurnLease.End(record, settings).ShouldBe(expiresAt + TurnSettings.CallMargin);

        var laterHeartbeat = Now + TimeSpan.FromHours(3);
        var projection = new TurnRecordProjection();
        var extendedEvent = new JasperFx.Events.Event<TurnLeaseExtended>(new TurnLeaseExtended(record.Id, laterHeartbeat))
        {
            StreamId = record.ThreadId,
        };
        var updated = projection.Evolve(record, record.Id, extendedEvent);
        updated.LastActivityAt.ShouldBe(laterHeartbeat);
        TurnLease.End(updated, settings).ShouldBe(laterHeartbeat + TurnSettings.Lease(settings.Timeout));

        var docHeartbeat = laterHeartbeat + TimeSpan.FromMinutes(15);
        var leaseDoc = new TurnLeaseRecord
        {
            Id = record.Id,
            ThreadId = record.ThreadId,
            LastActivityAt = docHeartbeat,
            UpdatedAt = docHeartbeat,
        };
        TurnLease.End(updated, settings, leaseDoc).ShouldBe(docHeartbeat + TurnSettings.Lease(settings.Timeout));
    }

    [Fact]
    public async Task run_external_agent_turn_emits_lease_heartbeat_and_closes_pending_approvals_on_failure_and_stop()
    {
        var (orgId, ownerId, otherMemberId, adminId, deviceId, roomId, threadId, triggerId, turnId) = Ids();

        // 1. Heartbeat updates TurnLeaseRecord (without appending TurnLeaseExtended), then failure closes dangling pending approvals.
        var failSnap = MakeTurnSnapshot(orgId, ownerId, otherMemberId, adminId, deviceId, roomId, threadId, triggerId, turnId);
        var failEvents = new List<object>();
        var heartbeats = new List<(Guid ThreadId, Guid TurnId, DateTimeOffset At)>();
        var failNotifier = new RecordingTurnNotifier();
        var failBridge = new FakeNodeBridge(async (_, onEvent, _) =>
        {
            var prompt = new NodeAcpPermissionPromptUpdate("perm-fail", "Edit file", "write", [new("allow_once", "Allow once", "allow_once")]);
            await onEvent(new NodeAcpTurnUpdate("k1", 1, "permission_request", Permission: prompt), CancellationToken.None);
            await Task.Delay(75);
            return new NodeAcpTurnResult(false, null, "", null, false, "node_disconnect", "Socket closed");
        });
        var failOps = new RunExternalAgentTurnHandler.ExternalTurnOps(
            LoadAsync: (_, _, _) => Task.FromResult<RunExternalAgentTurnHandler.TurnSnapshot?>(failSnap),
            WriteAsync: async (_, _, guard, body, _) =>
            {
                if (!guard(failSnap.Loaded.Record)) return false;
                var local = new List<object>();
                await body(local, failSnap.Loaded.Thread, failSnap.Loaded.Record, [], []);
                failEvents.AddRange(local);
                foreach (var ev in local.OfType<ApprovalRequested>())
                    failSnap.Loaded.Thread!.Apply(ev);
                return true;
            },
            DecideLocalPermissionAsync: (_, _, _, _) => throw new InvalidOperationException("Not expected"),
            AnnounceApprovalAsync: _ => Task.CompletedTask,
            ReadRecentHistoryAsync: (_, _, _, _) => Task.FromResult(""),
            LoadSecretsAsync: _ => Task.FromResult<HeldSecrets?>(HeldSecrets.Of([])),
            NodeBridge: failBridge,
            Notifier: failNotifier,
            ExternalSessions: new InMemorySessionAccess(),
            WorkspaceBindings: NoWorkspaceBindingReader.Instance,
            Settings: new TurnSettings(),
            Clock: new FixedClock(Now),
            Logger: NullLogger.Instance,
            HeartbeatInterval: TimeSpan.FromMilliseconds(20),
            HeartbeatLeaseAsync: (hbThreadId, hbTurnId, hbAt, _) =>
            {
                lock (heartbeats) heartbeats.Add((hbThreadId, hbTurnId, hbAt));
                return Task.FromResult(true);
            });

        await RunExternalAgentTurnHandler.ExecuteCoreAsync(new RunExternalAgentTurn(threadId, turnId), failOps, CancellationToken.None);

        heartbeats.ShouldNotBeEmpty();
        failEvents.OfType<TurnLeaseExtended>().ShouldBeEmpty();
        var failDecided = failEvents.OfType<ApprovalDecided>().Single();
        failDecided.CallId.ShouldBe("perm-fail");
        failDecided.Granted.ShouldBeFalse();
        failDecided.Reason.ShouldBe("interrupted");
        failEvents.OfType<ToolCallCompleted>().Single().Outcome.ShouldBe(ToolOutcome.Failed);
        failNotifier.ApprovalsResolved.ShouldBe([("perm-fail", false, "interrupted")]);
        failNotifier.FinishedTools.ShouldBe([("perm-fail", ToolOutcome.Failed)]);

        // 2. Stop/cancel also closes dangling pending approvals with StopReasons.Stopped.
        var stopSnap = MakeTurnSnapshot(orgId, ownerId, otherMemberId, adminId, deviceId, roomId, threadId, triggerId, turnId);
        var stopEvents = new List<object>();
        var stopNotifier = new RecordingTurnNotifier();
        var stopBridge = new FakeNodeBridge(async (_, onEvent, _) =>
        {
            var prompt = new NodeAcpPermissionPromptUpdate("perm-stop", "Run build", "bash", [new("allow_once", "Allow once", "allow_once")]);
            await onEvent(new NodeAcpTurnUpdate("k2", 1, "permission_request", Permission: prompt), CancellationToken.None);
            return new NodeAcpTurnResult(false, null, "", "cancelled", false, "cancelled", "stopped");
        });
        var stopOps = new RunExternalAgentTurnHandler.ExternalTurnOps(
            LoadAsync: (_, _, _) => Task.FromResult<RunExternalAgentTurnHandler.TurnSnapshot?>(stopSnap),
            WriteAsync: async (_, _, guard, body, _) =>
            {
                if (!guard(stopSnap.Loaded.Record)) return false;
                var local = new List<object>();
                await body(local, stopSnap.Loaded.Thread, stopSnap.Loaded.Record, [], []);
                stopEvents.AddRange(local);
                foreach (var ev in local.OfType<ApprovalRequested>())
                    stopSnap.Loaded.Thread!.Apply(ev);
                return true;
            },
            DecideLocalPermissionAsync: (_, _, _, _) => throw new InvalidOperationException("Not expected"),
            AnnounceApprovalAsync: _ => Task.CompletedTask,
            ReadRecentHistoryAsync: (_, _, _, _) => Task.FromResult(""),
            LoadSecretsAsync: _ => Task.FromResult<HeldSecrets?>(HeldSecrets.Of([])),
            NodeBridge: stopBridge,
            Notifier: stopNotifier,
            ExternalSessions: new InMemorySessionAccess(),
            WorkspaceBindings: NoWorkspaceBindingReader.Instance,
            Settings: new TurnSettings(),
            Clock: new FixedClock(Now),
            Logger: NullLogger.Instance);

        await RunExternalAgentTurnHandler.ExecuteCoreAsync(new RunExternalAgentTurn(threadId, turnId), stopOps, CancellationToken.None);

        var stopDecided = stopEvents.OfType<ApprovalDecided>().Single();
        stopDecided.CallId.ShouldBe("perm-stop");
        stopDecided.Granted.ShouldBeFalse();
        stopDecided.Reason.ShouldBe(StopReasons.Stopped);
        stopEvents.OfType<ToolCallCompleted>().Single().Outcome.ShouldBe(ToolOutcome.Denied);
        stopNotifier.ApprovalsResolved.ShouldBe([("perm-stop", false, StopReasons.Stopped)]);
        stopNotifier.FinishedTools.ShouldBe([("perm-stop", ToolOutcome.Denied)]);
    }

    [Fact]
    public async Task run_external_agent_turn_executes_loopback_mcp_tools_and_emits_render_card_part()
    {
        var (orgId, ownerId, otherMemberId, adminId, deviceId, roomId, threadId, triggerId, turnId) = Ids();
        var snap = MakeTurnSnapshot(orgId, ownerId, otherMemberId, adminId, deviceId, roomId, threadId, triggerId, turnId);
        var eventsWritten = new List<object>();
        var notifier = new RecordingTurnNotifier();
        var cardPart = new TurnPartAdded(
            turnId,
            Step: 0,
            PartId: "uc-123456789abc",
            Kind: TurnPartKinds.UiCard,
            KindVersion: TurnPartKinds.UiCardVersion,
            CallId: "lb-1",
            Summary: "Status card",
            DataJson: """{"title":"Status card","blocks":[]}""",
            Scope: Scope.Room(new RoomId(roomId)).ToString(),
            At: Now);

        var loopbackCalls = new List<(string ToolName, int CallCountSoFar)>();
        var loopbackExecutor = new StubLoopbackExecutor(
            [
                new NodeAcpLoopbackToolSpecInfo("knowledge_search", "Search knowledge", "{}"),
                new NodeAcpLoopbackToolSpecInfo("render_card", "Render card", "{}"),
            ],
            (toolName, _, callCountSoFar) =>
            {
                loopbackCalls.Add((toolName, callCountSoFar));
                return toolName == "render_card"
                    ? Task.FromResult(new LoopbackMcpToolExecutionResult(true, "Rendered card: Status card", false, [cardPart]))
                    : Task.FromResult(new LoopbackMcpToolExecutionResult(true, "Found 2 docs", false));
            });

        NodeAcpTurnRequest? capturedRequest = null;
        NodeAcpLoopbackToolOutcome? searchOutcome = null;
        NodeAcpLoopbackToolOutcome? cardOutcome = null;
        var bridge = new FakeNodeBridge(async (req, _, ct) =>
        {
            capturedRequest = req;
            req.LoopbackTools.ShouldNotBeNull();
            req.OnLoopbackToolCall.ShouldNotBeNull();
            searchOutcome = await req.OnLoopbackToolCall!(new NodeAcpLoopbackToolCall("k1", "r1", "knowledge_search", "{}"), ct);
            cardOutcome = await req.OnLoopbackToolCall!(new NodeAcpLoopbackToolCall("k1", "r2", "render_card", "{}"), ct);
            return new NodeAcpTurnResult(true, "sess-lb", "Done", "end_turn", false);
        });

        var ops = new RunExternalAgentTurnHandler.ExternalTurnOps(
            LoadAsync: (_, _, _) => Task.FromResult<RunExternalAgentTurnHandler.TurnSnapshot?>(snap),
            WriteAsync: async (_, _, guard, body, _) =>
            {
                if (!guard(snap.Loaded.Record)) return false;
                await body(eventsWritten, snap.Loaded.Thread, snap.Loaded.Record, [], []);
                return true;
            },
            DecideLocalPermissionAsync: (_, _, _, _) => throw new InvalidOperationException("Not expected"),
            AnnounceApprovalAsync: _ => Task.CompletedTask,
            ReadRecentHistoryAsync: (_, _, _, _) => Task.FromResult(""),
            LoadSecretsAsync: _ => Task.FromResult<HeldSecrets?>(HeldSecrets.Of([])),
            NodeBridge: bridge,
            Notifier: notifier,
            ExternalSessions: new InMemorySessionAccess(),
            WorkspaceBindings: NoWorkspaceBindingReader.Instance,
            Settings: new TurnSettings(),
            Clock: new FixedClock(Now),
            Logger: NullLogger.Instance,
            LoopbackExecutor: loopbackExecutor,
            AppendPartsAsync: (_, _, parts, _) =>
            {
                eventsWritten.AddRange(parts);
                return Task.FromResult<IReadOnlyList<AppendedPart>>(parts.Select((p, i) => new AppendedPart(p, 10 + i)).ToList());
            });

        await RunExternalAgentTurnHandler.ExecuteCoreAsync(new RunExternalAgentTurn(threadId, turnId), ops, CancellationToken.None);

        capturedRequest!.LoopbackTools!.Select(t => t.Name).ShouldBe(["knowledge_search", "render_card"]);
        searchOutcome.ShouldBe(new NodeAcpLoopbackToolOutcome(true, "Found 2 docs", false));
        cardOutcome.ShouldBe(new NodeAcpLoopbackToolOutcome(true, "Rendered card: Status card", false));
        loopbackCalls.ShouldBe([("knowledge_search", 0), ("render_card", 1)]);
        eventsWritten.OfType<TurnPartAdded>().Single().PartId.ShouldBe("uc-123456789abc");
        notifier.TurnParts.Count.ShouldBe(1);
        notifier.TurnParts[0].Seq.ShouldBe(10);
    }

    [Fact]
    public async Task run_external_agent_turn_routes_workspace_host_agent_in_scoped_shared_room()
    {
        var (orgId, ownerId, otherMemberId, adminId, deviceId, roomId, threadId, triggerId, turnId) = Ids();
        var hostSnap = MakeWorkspaceHostTurnSnapshot(orgId, ownerId, otherMemberId, adminId, deviceId, roomId, threadId, triggerId, turnId, allowedRooms: [roomId]);
        var sharedKey = WorkspaceKey.ForRoom(roomId);
        var bindingReader = new InMemoryBindingReader(new WorkspaceBinding
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            RoomId = roomId,
            OwnerPersonId = adminId,
            DeviceId = deviceId,
            WorkspaceKey = sharedKey,
            TargetKind = WorkspaceTargetKind.NodeWorktree,
            RootAlias = "team-repo",
            WorktreeBranch = "feat/shared",
        });

        NodeAcpTurnRequest? capturedRequest = null;
        var bridge = new FakeNodeBridge((req, _, _) =>
        {
            capturedRequest = req;
            return Task.FromResult(new NodeAcpTurnResult(true, "wh-sess", "Shared OK", "end_turn", false));
        });

        var eventsWritten = new List<object>();
        var ops = MakeSimpleOps(hostSnap, bridge, bindingReader, eventsWritten);
        await RunExternalAgentTurnHandler.ExecuteCoreAsync(new RunExternalAgentTurn(threadId, turnId), ops, CancellationToken.None);

        capturedRequest.ShouldNotBeNull();
        capturedRequest!.WorkspaceKey.ShouldBe(sharedKey);
        capturedRequest.BoundRootAlias.ShouldBe("team-repo");
        capturedRequest.BoundMode.ShouldBe(1);
        capturedRequest.WorktreeBranch.ShouldBe("feat/shared");
        eventsWritten.OfType<TurnCompleted>().Count().ShouldBe(1);
    }

    [Theory]
    [InlineData("private_room")]
    [InlineData("unselected_shared_room")]
    [InlineData("workspace_hosts_disabled")]
    [InlineData("external_agents_disabled")]
    [InlineData("personal_device_kind")]
    public async Task run_external_agent_turn_rejects_invalid_workspace_host_turns(string caseName)
    {
        var (orgId, ownerId, otherMemberId, adminId, deviceId, roomId, threadId, triggerId, turnId) = Ids();
        var snap = caseName switch
        {
            "private_room" => MakeWorkspaceHostTurnSnapshot(orgId, ownerId, otherMemberId, adminId, deviceId, roomId, threadId, triggerId, turnId, roomKind: RoomKind.Private, allowedRooms: [roomId]),
            "unselected_shared_room" => MakeWorkspaceHostTurnSnapshot(orgId, ownerId, otherMemberId, adminId, deviceId, roomId, threadId, triggerId, turnId, allowedRooms: [Guid.NewGuid()]),
            "workspace_hosts_disabled" => MakeWorkspaceHostTurnSnapshot(orgId, ownerId, otherMemberId, adminId, deviceId, roomId, threadId, triggerId, turnId, allowedRooms: [roomId], allowWorkspaceHosts: false),
            "external_agents_disabled" => MakeWorkspaceHostTurnSnapshot(orgId, ownerId, otherMemberId, adminId, deviceId, roomId, threadId, triggerId, turnId, allowedRooms: [roomId], allowExternalNodeAgents: false),
            "personal_device_kind" => MakeWorkspaceHostTurnSnapshot(orgId, ownerId, otherMemberId, adminId, deviceId, roomId, threadId, triggerId, turnId, allowedRooms: [roomId], deviceKind: NodeDeviceKind.Personal),
            _ => throw new ArgumentOutOfRangeException(nameof(caseName)),
        };

        var invoked = false;
        var eventsWritten = new List<object>();
        var bridge = new FakeNodeBridge((_, _, _) =>
        {
            invoked = true;
            return Task.FromResult(new NodeAcpTurnResult(true, "s1", "nope", "end_turn", false));
        });

        var ops = MakeSimpleOps(snap, bridge, NoWorkspaceBindingReader.Instance, eventsWritten);
        await RunExternalAgentTurnHandler.ExecuteCoreAsync(new RunExternalAgentTurn(threadId, turnId), ops, CancellationToken.None);

        invoked.ShouldBeFalse();
        eventsWritten.OfType<TurnFailed>().Count().ShouldBe(1);
    }

    private static RunExternalAgentTurnHandler.TurnSnapshot MakeWorkspaceHostTurnSnapshot(
        Guid orgId,
        Guid ownerId,
        Guid otherMemberId,
        Guid adminId,
        Guid deviceId,
        Guid roomId,
        Guid threadId,
        Guid triggerId,
        Guid turnId,
        RoomKind roomKind = RoomKind.Shared,
        List<Guid>? allowedRooms = null,
        bool allowWorkspaceHosts = true,
        bool allowExternalNodeAgents = true,
        NodeDeviceKind deviceKind = NodeDeviceKind.WorkspaceHost)
    {
        var agent = new AgentDefinition
        {
            Id = ExternalAgentIds.ForWorkspaceHost(deviceId, "claude"),
            OrgId = orgId,
            DisplayName = "Shared Claude",
            Runtime = AgentRuntimeKind.ExternalAcp,
            OwnerPersonId = null,
            Provider = "external-acp",
            Model = "claude-code",
            External = new ExternalAgentConfig(deviceId, "Build Box", "claude", "claude-code"),
        };
        var orgSnapshot = MakeSnapshot(orgId, ownerId, otherMemberId, adminId);
        var orgDoc = new Organization
        {
            Id = orgId,
            Name = "Test Org",
            AllowWorkspaceHosts = allowWorkspaceHosts,
            AllowExternalNodeAgents = allowExternalNodeAgents,
        };
        var room = new Room
        {
            Id = roomId,
            OrgId = orgId,
            Kind = roomKind,
            People = roomKind == RoomKind.Private ? [ownerId] : [ownerId, otherMemberId],
            Agents = [agent.Id],
        };
        var speaker = new Person { Id = ownerId, OrgId = orgId, DisplayName = "Jeff", Role = OrgRole.Member };
        var trigger = new MessageRecord
        {
            Id = triggerId,
            ThreadId = threadId,
            RoomId = roomId,
            OrgId = orgId,
            AuthorKind = AuthorKind.Person,
            AuthorId = ownerId.ToString(),
            Text = "Hello host",
            Scope = Scope.Room(new RoomId(roomId)).ToString(),
            At = Now,
        };
        var record = new TurnRecord
        {
            Id = turnId,
            ThreadId = threadId,
            Agent = agent.Id,
            Status = TurnStatus.Started,
            Speaker = ownerId,
            TriggerMessageId = triggerId,
            Step = 0,
            Audience = room.People.ToList(),
            InitiatedBy = [Initiators.Person(new PersonId(ownerId))],
        };
        var ctx = new TurnContext(
            new OrgId(orgId),
            new RoomId(roomId),
            new ThreadId(threadId),
            new PersonId(ownerId),
            room.People.Select(p => new PersonId(p)).ToHashSet(),
            new AgentId(agent.Id),
            ActingAgent: null,
            InitiatedBy: record.InitiatedBy,
            new TurnId(turnId));
        var loaded = new LoadedTurn(
            record,
            ctx,
            trigger,
            agent,
            orgSnapshot,
            new Dictionary<PersonId, string> { [new PersonId(ownerId)] = "Jeff" },
            new Dictionary<string, string> { [agent.Id] = agent.DisplayName },
            new Dictionary<PersonId, string>())
        {
            Organization = orgDoc,
            Room = room,
            RoomKind = room.Kind,
            Speaker = speaker,
            Thread = new ConversationThread { Id = threadId, RoomId = roomId, OrgId = orgId },
        };
        var device = new UserDevice
        {
            Id = deviceId,
            OrgId = orgId,
            PersonId = adminId,
            Kind = deviceKind,
            Name = "Build Box",
            HostScope = new WorkspaceHostScope
            {
                RoomScope = LanBridgeRoomScopeMode.SelectedRooms,
                AllowedRoomIds = allowedRooms ?? [],
            },
        };
        return new RunExternalAgentTurnHandler.TurnSnapshot(loaded, device);
    }

    private static RunExternalAgentTurnHandler.ExternalTurnOps MakeSimpleOps(
        RunExternalAgentTurnHandler.TurnSnapshot snap,
        INodeBridge bridge,
        IWorkspaceBindingReader bindingReader,
        List<object>? eventsWritten = null,
        RecordingTurnNotifier? notifier = null)
    {
        eventsWritten ??= [];
        notifier ??= new RecordingTurnNotifier();
        return new RunExternalAgentTurnHandler.ExternalTurnOps(
            LoadAsync: (_, _, _) => Task.FromResult<RunExternalAgentTurnHandler.TurnSnapshot?>(snap),
            WriteAsync: async (_, _, guard, body, _) =>
            {
                if (!guard(snap.Loaded.Record)) return false;
                await body(eventsWritten, snap.Loaded.Thread, snap.Loaded.Record, [], []);
                return true;
            },
            DecideLocalPermissionAsync: (_, _, _, _) => throw new InvalidOperationException("Not expected"),
            AnnounceApprovalAsync: _ => Task.CompletedTask,
            ReadRecentHistoryAsync: (_, _, _, _) => Task.FromResult(""),
            LoadSecretsAsync: _ => Task.FromResult<HeldSecrets?>(HeldSecrets.Of([])),
            NodeBridge: bridge,
            Notifier: notifier,
            ExternalSessions: new InMemorySessionAccess(),
            WorkspaceBindings: bindingReader,
            Settings: new TurnSettings(),
            Clock: new FixedClock(Now),
            Logger: NullLogger.Instance);
    }

    private sealed class StubLoopbackExecutor(
        IReadOnlyList<NodeAcpLoopbackToolSpecInfo> specs,
        Func<string, string, int, Task<LoopbackMcpToolExecutionResult>> execute) : ILoopbackMcpToolExecutor
    {
        public IReadOnlyList<NodeAcpLoopbackToolSpecInfo> BuildToolSpecs(AgentDefinition agent, Organization org) => specs;

        public Task<LoopbackMcpToolExecutionResult> ExecuteAsync(
            TurnContext ctx,
            AgentDefinition agent,
            Organization org,
            string toolName,
            string argumentsJson,
            int callCountSoFar,
            CancellationToken ct) =>
            execute(toolName, argumentsJson, callCountSoFar);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class InMemorySessionAccess : IExternalAgentSessionAccess
    {
        public List<ExternalAgentSession> Saved { get; } = [];
        public Task<ExternalAgentSession?> GetAsync(Guid orgId, Guid threadId, string agentId, Guid deviceId, CancellationToken ct) =>
            Task.FromResult(Saved.LastOrDefault(s => s.OrgId == orgId && s.ThreadId == threadId && s.AgentId == agentId && s.DeviceId == deviceId));
        public Task SaveAsync(ExternalAgentSession incoming, CancellationToken ct)
        {
            Saved.Add(incoming);
            return Task.CompletedTask;
        }
    }

    private sealed class InMemoryBindingReader(WorkspaceBinding? binding) : IWorkspaceBindingReader
    {
        public Task<WorkspaceBinding?> GetAsync(Guid orgId, string workspaceKey, CancellationToken ct) =>
            Task.FromResult(binding is not null && binding.OrgId == orgId && binding.WorkspaceKey == workspaceKey ? binding : null);
    }

    private sealed class FakeNodeBridge(
        Func<NodeAcpTurnRequest, Func<NodeAcpTurnUpdate, CancellationToken, ValueTask>, CancellationToken, Task<NodeAcpTurnResult>> invoke) : INodeBridge
    {
        public IReadOnlyList<NodeBridgeDevice> GetAvailableDevices(Guid orgId, Guid personId) => [];
        public Task<NodeBridgeCallResult> InvokeAsync(NodeBridgeCallRequest request, Func<NodeBridgeStatusUpdate, Task>? onStatus, CancellationToken ct) => throw new NotSupportedException();
        public Task CancelAsync(Guid deviceId, string callKey, string reason, CancellationToken ct) => Task.CompletedTask;
        public Task CancelForTurnAsync(Guid turnId, string reason, CancellationToken ct) => Task.CompletedTask;
        public Task CancelForDeviceAsync(Guid deviceId, string reason, CancellationToken ct) => Task.CompletedTask;
        public IReadOnlyList<LanBridgeDevice> GetAvailableLanBridges(Guid orgId) => [];
        public Task<NodeBridgeCallResult> InvokeLanBridgeAsync(LanBridgeCallRequest request, Func<NodeBridgeStatusUpdate, Task>? onStatus, CancellationToken ct) => throw new NotSupportedException();
        public Task<NodeAcpTurnResult> InvokeAcpTurnAsync(NodeAcpTurnRequest request, Func<NodeAcpTurnUpdate, CancellationToken, ValueTask> onEvent, CancellationToken ct) =>
            invoke(request, onEvent, ct);
    }

    private sealed class RecordingTurnNotifier : ITurnNotifier
    {
        public List<string> Deltas { get; } = [];
        public List<(string CallId, string Tool)> StartedTools { get; } = [];
        public List<(string CallId, ToolOutcome Outcome)> FinishedTools { get; } = [];
        public List<IReadOnlyList<ChecklistItem>> Checklists { get; } = [];
        public List<PendingApproval> ApprovalsRequested { get; } = [];
        public List<(string CallId, bool Granted, string Reason)> ApprovalsResolved { get; } = [];
        public List<MessageRecord> PostedMessages { get; } = [];
        public int CompletedCount { get; private set; }
        public int FailedCount { get; private set; }
        public string? LastFailureUserMessage { get; private set; }

        public Task TurnStarted(TurnContext ctx, bool listening = false) => Task.CompletedTask;
        public Task Delta(TurnContext ctx, string text) { Deltas.Add(text); return Task.CompletedTask; }
        public Task MessagePosted(MessageRecord record) { PostedMessages.Add(record); return Task.CompletedTask; }
        public Task TurnCompleted(TurnContext ctx) { CompletedCount++; return Task.CompletedTask; }
        public Task TurnFailed(TurnContext ctx, string userMessage, string detail) { FailedCount++; LastFailureUserMessage = userMessage; return Task.CompletedTask; }
        public Task StepRetrying(TurnContext ctx) => Task.CompletedTask;
        public Task ToolStarted(TurnContext ctx, string callId, string tool) { StartedTools.Add((callId, tool)); return Task.CompletedTask; }
        public Task ToolFinished(TurnContext ctx, string callId, ToolOutcome outcome) { FinishedTools.Add((callId, outcome)); return Task.CompletedTask; }
        public List<(TurnPartAdded Part, long Seq)> TurnParts { get; } = [];
        public Task TurnPart(TurnContext ctx, TurnPartAdded part, long seq) { TurnParts.Add((part, seq)); return Task.CompletedTask; }
        public Task ApprovalRequested(TurnContext ctx, PendingApproval approval, bool listening = false) { ApprovalsRequested.Add(approval); return Task.CompletedTask; }
        public Task ApprovalResolved(TurnContext ctx, PendingApproval approval, bool granted, string reason, Guid? by) { ApprovalsResolved.Add((approval.CallId, granted, reason)); return Task.CompletedTask; }
        public Task StandingApprovalTakenBack(Guid owner, Guid ruleId) => Task.CompletedTask;
        public Task PromptCacheChanged(TurnContext ctx, PromptCacheState? state) => Task.CompletedTask;
        public Task ChecklistUpdated(TurnContext ctx, IReadOnlyList<ChecklistItem> tasks) { Checklists.Add(tasks); return Task.CompletedTask; }
    }

    private class ProxyFactory : DispatchProxy
    {
        private Func<MethodInfo, object?[]?, object?> _handler = null!;

        public static T Create<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class
        {
            var proxy = Create<T, ProxyFactory>();
            ((ProxyFactory)(object)proxy)._handler = handler;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            _handler(targetMethod!, args);
    }
}
