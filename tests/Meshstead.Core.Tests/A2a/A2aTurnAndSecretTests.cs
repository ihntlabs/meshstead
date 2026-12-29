using System.Security.Cryptography;
using Meshstead.Agents;
using Meshstead.Connections;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Tools.A2a;
using Meshstead.Turns;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshstead.Core.Tests.A2a;

public sealed class A2aTurnAndSecretTests
{
    private sealed class RecordingNotifier : ITurnNotifier
    {
        public List<string> Deltas { get; } = [];
        public List<MessageRecord> Messages { get; } = [];
        public List<TurnContext> Completions { get; } = [];
        public List<(string UserMessage, string Detail)> Failures { get; } = [];

        public Task TurnStarted(TurnContext ctx, bool listening = false) => Task.CompletedTask;
        public Task Delta(TurnContext ctx, string text) { Deltas.Add(text); return Task.CompletedTask; }
        public Task MessagePosted(MessageRecord record) { Messages.Add(record); return Task.CompletedTask; }
        public Task TurnCompleted(TurnContext ctx) { Completions.Add(ctx); return Task.CompletedTask; }
        public Task TurnFailed(TurnContext ctx, string userMessage, string detail) { Failures.Add((userMessage, detail)); return Task.CompletedTask; }
        public Task StepRetrying(TurnContext ctx) => Task.CompletedTask;
        public Task ToolStarted(TurnContext ctx, string callId, string tool) => Task.CompletedTask;
        public Task ToolFinished(TurnContext ctx, string callId, ToolOutcome outcome) => Task.CompletedTask;
        public Task TurnPart(TurnContext ctx, TurnPartAdded part, long seq) => Task.CompletedTask;
        public Task ApprovalRequested(TurnContext ctx, PendingApproval approval, bool listening = false) => Task.CompletedTask;
        public Task ApprovalResolved(TurnContext ctx, PendingApproval approval, bool granted, string reason, Guid? by) => Task.CompletedTask;
        public Task StandingApprovalTakenBack(Guid owner, Guid ruleId) => Task.CompletedTask;
        public Task PromptCacheChanged(TurnContext ctx, PromptCacheState? state) => Task.CompletedTask;
        public Task ChecklistUpdated(TurnContext ctx, IReadOnlyList<ChecklistItem> tasks) => Task.CompletedTask;
    }

    private sealed class FakeSessionAccess : IExternalAgentSessionAccess
    {
        public ExternalAgentSession? Stored { get; set; }
        public List<(Guid ThreadId, string AgentId, Guid DeviceId)> Reads { get; } = [];
        public List<ExternalAgentSession> Writes { get; } = [];

        public Task<ExternalAgentSession?> GetAsync(Guid orgId, Guid threadId, string agentId, Guid deviceId, CancellationToken ct)
        {
            Reads.Add((threadId, agentId, deviceId));
            return Task.FromResult(Stored);
        }

        public Task SaveAsync(ExternalAgentSession incoming, CancellationToken ct)
        {
            Writes.Add(incoming);
            Stored = incoming;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeSecretReader(string? token) : IA2aAgentSecretReader
    {
        public Task<string?> OpenAuthTokenAsync(AgentDefinition agent, CancellationToken ct) =>
            Task.FromResult(token);
    }

    private sealed class FakeA2aClient(
        Func<A2aTurnRequest, Func<A2aTurnUpdate, CancellationToken, ValueTask>, CancellationToken, Task<A2aTurnResult>> send) : IA2aAgentClient
    {
        public List<string> CancelledTaskIds { get; } = [];

        public Task<A2aDiscoveredCard> DiscoverAsync(A2aDiscoveryRequest request, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<A2aTurnResult> SendTurnAsync(A2aTurnRequest request, Func<A2aTurnUpdate, CancellationToken, ValueTask> onUpdate, CancellationToken ct) =>
            send(request, onUpdate, ct);

        public Task CancelTaskAsync(A2aAgentConfig config, string taskId, A2aAuthCredentials? auth, CancellationToken ct)
        {
            CancelledTaskIds.Add(taskId);
            return Task.CompletedTask;
        }
    }

    private static SecretKey MakeSecretKey()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"ms-a2a-key-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, SecretKey.FileName);
        var bytes = RandomNumberGenerator.GetBytes(SecretKey.Length);
        File.WriteAllBytes(path, bytes);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead);
        return SecretKey.LoadOrCreate(dir, NullLogger.Instance);
    }

    private static (LoadedTurn Loaded, Guid OrgId, Guid PersonId, Guid RoomId, Guid ThreadId, Guid TurnId) MakeLoadedTurn(
        AgentDefinition? agentOverride = null,
        string triggerText = "Hello peer")
    {
        var orgId = Guid.NewGuid();
        var personId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var threadId = Guid.NewGuid();
        var turnId = Guid.NewGuid();
        var triggerId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var agent = agentOverride ?? new AgentDefinition
        {
            Id = "hermes",
            OrgId = orgId,
            DisplayName = "Hermes",
            Runtime = AgentRuntimeKind.ExternalA2a,
            A2a = new A2aAgentConfig(
                BaseUrl: "https://hermes.example.com",
                RpcEndpointUrl: "https://hermes.example.com/rpc",
                AgentCardUrl: "https://hermes.example.com/.well-known/agent-card.json",
                AllowInternalNetwork: false,
                AllowSelfHost: false,
                PinnedAddresses: ["93.184.216.34"],
                SecretBlobId: Guid.NewGuid(),
                AuthScheme: A2aAuthSchemes.Bearer,
                AuthHeaderName: null,
                CachedCardName: "Hermes",
                CachedCardDescription: "Peer",
                CachedProtocolVersion: "1.0",
                CachedStreamingSupported: true,
                CachedSkills: [new A2aSkillSummary("chat", "Chat")],
                LastDiscoveredAt: now),
        };

        var org = new Organization { Id = orgId, Name = "Acme" };
        var orgSnap = new OrgSnapshot(
            new OrgId(orgId),
            new Dictionary<PersonId, OrgRole> { [new PersonId(personId)] = OrgRole.Member },
            new Dictionary<RoomId, IReadOnlySet<PersonId>> { [new RoomId(roomId)] = new HashSet<PersonId> { new(personId) } },
            GroupMembers: new Dictionary<Guid, IReadOnlySet<PersonId>>());
        var room = new Room
        {
            Id = roomId,
            OrgId = orgId,
            Kind = RoomKind.Shared,
            Name = "General",
            People = [personId],
            Agents = [agent.Id],
        };
        var trigger = new MessageRecord
        {
            Id = triggerId,
            ThreadId = threadId,
            RoomId = roomId,
            OrgId = orgId,
            AuthorKind = AuthorKind.Person,
            AuthorId = personId.ToString(),
            Text = triggerText,
            Scope = Scope.Room(new RoomId(roomId)).ToString(),
            At = now,
        };
        var ctx = new TurnContext(
            new OrgId(orgId),
            new RoomId(roomId),
            new ThreadId(threadId),
            new PersonId(personId),
            new HashSet<PersonId> { new(personId) },
            new AgentId(agent.Id),
            null,
            [new Initiator(InitiatorKind.Person, personId.ToString())],
            new TurnId(turnId));
        var record = new TurnRecord
        {
            Id = turnId,
            ThreadId = threadId,
            Agent = agent.Id,
            Status = TurnStatus.Started,
            StartedAt = now,
            Step = 0,
        };

        var loaded = new LoadedTurn(
            record,
            ctx,
            trigger,
            agent,
            orgSnap,
            new Dictionary<PersonId, string> { [new PersonId(personId)] = "Alice" },
            new Dictionary<string, string> { [agent.Id] = agent.DisplayName },
            new Dictionary<PersonId, string> { [new PersonId(personId)] = "UTC" })
        {
            OrgName = "Acme",
            RoomKind = RoomKind.Shared,
            Organization = org,
            Room = room,
        };

        return (loaded, orgId, personId, roomId, threadId, turnId);
    }

    [Fact]
    public void AgentDefinition_WithProviderChoice_ClonesA2aCollections_AndIsNotPersonalExternal()
    {
        var original = new AgentDefinition
        {
            Id = "peer",
            OrgId = Guid.NewGuid(),
            Runtime = AgentRuntimeKind.ExternalA2a,
            OwnerPersonId = Guid.NewGuid(), // Even if set, IsPersonalExternal is strictly ExternalAcp only.
            A2a = new A2aAgentConfig(
                "https://peer.example.com",
                "https://peer.example.com/rpc",
                "https://peer.example.com/.well-known/agent-card.json",
                false,
                false,
                ["1.2.3.4"],
                null,
                A2aAuthSchemes.None,
                null,
                "Peer",
                null,
                "1.0",
                true,
                [new A2aSkillSummary("s1", "Skill 1")],
                DateTimeOffset.UtcNow),
        };

        original.IsPersonalExternal.ShouldBeFalse();
        var copy = original.WithProviderChoice(new ProviderChoice("other", "model"));
        copy.A2a!.PinnedAddresses.Add("5.6.7.8");
        copy.A2a.CachedSkills.Add(new A2aSkillSummary("s2", "Skill 2"));

        original.A2a!.PinnedAddresses.Count.ShouldBe(1);
        original.A2a.CachedSkills.Count.ShouldBe(1);
    }

    [Fact]
    public void SecretBox_A2aBinding_RoundTripsAndRejectsTamperedOriginOrAgent()
    {
        var key = MakeSecretKey();
        var orgId = Guid.NewGuid();
        const string token = "a2a-secret-bearer-token-987654";

        var binding = A2aAgentSecretStore.BindOf(orgId, "hermes", A2aAgentSecretStore.CanonicalOrigin("https://hermes.example.com/subpath"));
        binding.Origins.ShouldBe(["https://hermes.example.com:443"]);
        binding.ConnectionId.ShouldBe(A2aAgentSecretStore.DeterministicGuid(orgId, "hermes"));

        var sealedSecret = SecretBox.Seal(token, binding, key);

        SecretBox.TryOpen(sealedSecret, binding, key, out var opened).ShouldBeTrue();
        opened.ShouldBe(token);

        var wrongOrigin = A2aAgentSecretStore.BindOf(orgId, "hermes", A2aAgentSecretStore.CanonicalOrigin("https://evil.example.com"));
        SecretBox.TryOpen(sealedSecret, wrongOrigin, key, out _).ShouldBeFalse();

        var wrongAgent = A2aAgentSecretStore.BindOf(orgId, "other-peer", A2aAgentSecretStore.CanonicalOrigin("https://hermes.example.com"));
        SecretBox.TryOpen(sealedSecret, wrongAgent, key, out _).ShouldBeFalse();
    }

    [Fact]
    public void RunTurnHandler_RoutesByRuntimeKind()
    {
        var threadId = Guid.NewGuid();
        var turnId = Guid.NewGuid();

        RunTurnHandler.FirstStepMessage(AgentRuntimeKind.Native, threadId, turnId).ShouldBeOfType<DecideNext>();
        RunTurnHandler.FirstStepMessage(AgentRuntimeKind.ExternalAcp, threadId, turnId).ShouldBeOfType<RunExternalAgentTurn>();
        RunTurnHandler.FirstStepMessage(AgentRuntimeKind.ExternalA2a, threadId, turnId).ShouldBeOfType<RunA2aAgentTurn>();
    }

    [Fact]
    public async Task RunA2aAgentTurnHandler_MultiTurnPersistsContext_AndScrubsTokenAnsiAndBidi()
    {
        const string secretToken = "sk-a2a-supersecret-token-xyz123";
        var (loaded, _, _, _, threadId, turnId) = MakeLoadedTurn(triggerText: "Hello peer");
        var notifier = new RecordingNotifier();
        var sessions = new FakeSessionAccess();
        var registry = new A2aTurnCancellationRegistry();
        var events = new List<object>();
        var requests = new List<A2aTurnRequest>();

        var client = new FakeA2aClient(async (req, onUpdate, _) =>
        {
            requests.Add(req);
            await onUpdate(new A2aTurnUpdate(A2aTurnUpdateKind.ContextUpdated, ContextId: "ctx-1", TaskId: "task-1"), CancellationToken.None);
            await onUpdate(new A2aTurnUpdate(
                A2aTurnUpdateKind.TextDelta,
                Text: $"\u001b[31mLeak:\u001b[0m \u202Esk\u200B-a2a-supersecret-token-xyz123 ok",
                ContextId: "ctx-1",
                TaskId: "task-1"), CancellationToken.None);
            return new A2aTurnResult(
                true,
                $"\u001b[32mDone\u001b[0m \u202E{secretToken}",
                "ctx-1",
                "task-1",
                "completed");
        });

        var ops = new RunA2aAgentTurnHandler.A2aTurnOps(
            LoadAsync: (_, _, _) => Task.FromResult<LoadedTurn?>(loaded),
            WriteAsync: (_, _, _, body, _) =>
            {
                var task = body(events, null, loaded.Record);
                return task.AsTask().ContinueWith(_ => true);
            },
            ReadRecentHistoryAsync: (_, _, _, _) => Task.FromResult("User: prior message"),
            LoadSecretsAsync: _ => Task.FromResult<IReadOnlyList<string>?>([secretToken]),
            Client: client,
            SecretReader: new FakeSecretReader(secretToken),
            Notifier: notifier,
            ExternalSessions: sessions,
            CancellationRegistry: registry,
            Settings: new TurnSettings { Timeout = TimeSpan.FromSeconds(60) },
            Clock: TimeProvider.System,
            Logger: NullLogger.Instance);

        await RunA2aAgentTurnHandler.ExecuteCoreAsync(new RunA2aAgentTurn(threadId, turnId), ops, CancellationToken.None);

        // Turn 1 sends fallback history when contextId is null and persists A2aContextId with DeviceId = Guid.Empty.
        requests.Count.ShouldBe(1);
        requests[0].FallbackHistorySummary.ShouldBe("User: prior message");
        sessions.Reads.ShouldBe([(threadId, "hermes", Guid.Empty)]);
        sessions.Writes.Count.ShouldBe(1);
        sessions.Writes[0].DeviceId.ShouldBe(Guid.Empty);
        sessions.Writes[0].A2aContextId.ShouldBe("ctx-1");
        sessions.Writes[0].A2aLastTaskId.ShouldBe("task-1");

        // Wall-3 scrubbing removes token, ANSI escapes, and bidi overrides from streamed deltas and final message.
        notifier.Deltas.Count.ShouldBe(1);
        notifier.Deltas[0].ShouldNotContain(secretToken);
        notifier.Deltas[0].ShouldNotContain("\u001b");
        notifier.Deltas[0].ShouldNotContain("\u202E");
        notifier.Deltas[0].ShouldNotContain("\u200B");

        notifier.Messages.Count.ShouldBe(1);
        notifier.Messages[0].Text.ShouldNotContain(secretToken);
        notifier.Messages[0].Text.ShouldNotContain("\u001b");
        notifier.Messages[0].Text.ShouldNotContain("\u202E");
        notifier.Completions.Count.ShouldBe(1);
        events.OfType<TurnCompleted>().Count().ShouldBe(1);

        // Turn 2 reuses A2aContextId and skips fallback history.
        await RunA2aAgentTurnHandler.ExecuteCoreAsync(new RunA2aAgentTurn(threadId, turnId), ops, CancellationToken.None);
        requests.Count.ShouldBe(2);
        requests[1].ExistingContextId.ShouldBe("ctx-1");
        requests[1].FallbackHistorySummary.ShouldBeNull();
    }

    [Fact]
    public async Task RunA2aAgentTurnHandler_EmitsLeaseHeartbeat_AndCancelsRemoteTaskOnce()
    {
        var (loaded, _, _, _, threadId, turnId) = MakeLoadedTurn();
        var notifier = new RecordingNotifier();
        var sessions = new FakeSessionAccess();
        var registry = new A2aTurnCancellationRegistry();
        var events = new List<object>();
        var heartbeats = new List<(Guid ThreadId, Guid TurnId, DateTimeOffset At)>();
        var started = new TaskCompletionSource();

        var client = new FakeA2aClient(async (_, onUpdate, ct) =>
        {
            await onUpdate(new A2aTurnUpdate(A2aTurnUpdateKind.ContextUpdated, ContextId: "ctx-h", TaskId: "task-h"), ct);
            started.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new A2aTurnResult(true, "never", "ctx-h", "task-h", "completed");
        });

        var ops = new RunA2aAgentTurnHandler.A2aTurnOps(
            LoadAsync: (_, _, _) => Task.FromResult<LoadedTurn?>(loaded),
            WriteAsync: (_, _, _, body, _) =>
            {
                var task = body(events, null, loaded.Record);
                return task.AsTask().ContinueWith(_ => true);
            },
            ReadRecentHistoryAsync: (_, _, _, _) => Task.FromResult(""),
            LoadSecretsAsync: _ => Task.FromResult<IReadOnlyList<string>?>([]),
            Client: client,
            SecretReader: new FakeSecretReader("tok-123456"),
            Notifier: notifier,
            ExternalSessions: sessions,
            CancellationRegistry: registry,
            Settings: new TurnSettings { Timeout = TimeSpan.FromSeconds(60) },
            Clock: TimeProvider.System,
            Logger: NullLogger.Instance,
            HeartbeatInterval: TimeSpan.FromMilliseconds(25),
            HeartbeatLeaseAsync: (hbThreadId, hbTurnId, hbAt, _) =>
            {
                lock (heartbeats) heartbeats.Add((hbThreadId, hbTurnId, hbAt));
                return Task.FromResult(true);
            });

        var runTask = RunA2aAgentTurnHandler.ExecuteCoreAsync(new RunA2aAgentTurn(threadId, turnId), ops, CancellationToken.None);
        await started.Task;
        await Task.Delay(TimeSpan.FromMilliseconds(90));

        var cancelled = await registry.CancelAsync(turnId, CancellationToken.None);
        cancelled.ShouldBeTrue();
        await runTask;

        heartbeats.Count.ShouldBeGreaterThan(0);
        events.OfType<TurnLeaseExtended>().ShouldBeEmpty();
        client.CancelledTaskIds.ShouldBe(["task-h"]);
        events.OfType<TurnPassed>().Any(p => p.Reason == StopReasons.Stopped).ShouldBeTrue();
        registry.ActiveCount.ShouldBe(0);
    }

    [Fact]
    public async Task RunA2aAgentTurnHandler_RefusesArchivedOrUnauthorizedAgent()
    {
        var (loaded, _, _, _, threadId, turnId) = MakeLoadedTurn();
        loaded.Agent.ArchivedAt = DateTimeOffset.UtcNow;

        var notifier = new RecordingNotifier();
        var events = new List<object>();
        var ops = new RunA2aAgentTurnHandler.A2aTurnOps(
            LoadAsync: (_, _, _) => Task.FromResult<LoadedTurn?>(loaded),
            WriteAsync: (_, _, _, body, _) => body(events, null, loaded.Record).AsTask().ContinueWith(_ => true),
            ReadRecentHistoryAsync: (_, _, _, _) => Task.FromResult(""),
            LoadSecretsAsync: _ => Task.FromResult<IReadOnlyList<string>?>([]),
            Client: new FakeA2aClient((_, _, _) => throw new InvalidOperationException("Should not call remote peer")),
            SecretReader: new FakeSecretReader("tok"),
            Notifier: notifier,
            ExternalSessions: new FakeSessionAccess(),
            CancellationRegistry: new A2aTurnCancellationRegistry(),
            Settings: new TurnSettings { Timeout = TimeSpan.FromSeconds(60) },
            Clock: TimeProvider.System,
            Logger: NullLogger.Instance);

        await RunA2aAgentTurnHandler.ExecuteCoreAsync(new RunA2aAgentTurn(threadId, turnId), ops, CancellationToken.None);
        events.OfType<TurnFailed>().Count().ShouldBe(1);
        notifier.Failures.Count.ShouldBe(1);
    }
}
