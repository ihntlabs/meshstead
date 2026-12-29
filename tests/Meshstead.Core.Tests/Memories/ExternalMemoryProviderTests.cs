using System.Net;
using System.Text;
using System.Text.Json;
using Meshstead.Agent.Memories;
using Meshstead.Agents;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Meshstead.Core.Tests.Memories;

public sealed class ExternalMemoryProviderTests
{
    private sealed class StubProtector : ISecretProtector
    {
        public string Protect(string plaintext) => $"enc:{plaintext}";
        public bool TryUnprotect(string ciphertext, out string plaintext)
        {
            if (ciphertext.StartsWith("enc:", StringComparison.Ordinal))
            {
                plaintext = ciphertext["enc:".Length..];
                return true;
            }
            plaintext = "";
            return false;
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public List<(HttpMethod Method, Uri Url, string? Auth, string? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), body));
            return await respond(request, cancellationToken);
        }
    }

    [Fact]
    public void scope_keys_strictly_isolate_orgs_people_rooms_and_agents()
    {
        var orgA = Guid.NewGuid();
        var orgB = Guid.NewGuid();
        var person1 = Guid.NewGuid();
        var person2 = Guid.NewGuid();
        var room1 = Guid.NewGuid();
        var agent1 = Guid.NewGuid();

        var p1Key = ExternalMemoryScopeKey.ForPrivate(orgA, person1, "prod");
        var p2Key = ExternalMemoryScopeKey.ForPrivate(orgA, person2, "prod");
        var orgBKey = ExternalMemoryScopeKey.ForPrivate(orgB, person1, "prod");
        var roomKey = ExternalMemoryScopeKey.ForRoom(orgA, room1, "prod");
        var agentKey = ExternalMemoryScopeKey.ForAgent(orgA, agent1, "prod");

        p1Key.ShouldStartWith($"prod:org:{orgA:N}:private:{person1:N}");
        p2Key.ShouldNotBe(p1Key);
        orgBKey.ShouldNotBe(p1Key);
        roomKey.ShouldBe($"prod:org:{orgA:N}:room:{room1:N}");
        agentKey.ShouldBe($"prod:org:{orgA:N}:agent:{agent1:N}");

        var privateRoomId = Room.PrivateRoomId(new PersonId(person1), new AgentId("agent-1"));
        var privateCtx = new TurnContext(
            new OrgId(orgA), new RoomId(privateRoomId), new ThreadId(Guid.NewGuid()), new PersonId(person1),
            new HashSet<PersonId> { new(person1) }, new AgentId("agent-1"), null,
            [new Initiator(InitiatorKind.Person, person1.ToString())], new TurnId(Guid.NewGuid()));
        ExternalMemoryScopeKey.ForTurn(privateCtx).ShouldBe($"org:{orgA:N}:private:{person1:N}");

        var sharedCtx = privateCtx with
        {
            Room = new RoomId(room1),
            Audience = new HashSet<PersonId> { new(person1), new(person2) }
        };
        ExternalMemoryScopeKey.ForTurn(sharedCtx).ShouldBe($"org:{orgA:N}:room:{room1:N}");
    }

    [Fact]
    public async Task hindsight_adapter_recalls_and_retains_with_scoped_bank_and_bearer_auth()
    {
        var orgId = Guid.NewGuid();
        var config = new ExternalMemoryConfig
        {
            OrgId = orgId,
            ProviderKind = ExternalMemoryProviderKind.Hindsight,
            BaseUrl = "https://hindsight.test",
            BankPrefix = "acme",
            EncryptedApiKey = "enc:hs-secret-key",
            Mode = ExternalMemoryMode.Augment,
            TimeoutSeconds = 3,
        };

        var handler = new StubHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/memories/recall", StringComparison.Ordinal))
            {
                var json = JsonSerializer.Serialize(new
                {
                    results = new[] { new { id = "m1", text = "Prefers dark mode", timestamp = "2026-12-01T00:00:00Z" } }
                });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        var provider = new HttpExternalMemoryProvider(
            (id, _) => Task.FromResult<ExternalMemoryConfig?>(id == orgId ? config : null),
            new StubProtector(),
            () => new HttpClient(handler),
            TimeProvider.System,
            NullLogger<HttpExternalMemoryProvider>.Instance);

        var scopeKey = ExternalMemoryScopeKey.ForPrivate(orgId, Guid.NewGuid());
        var recall = await provider.RecallAsync(new ExternalMemoryRecallRequest(orgId, scopeKey, "dark mode"), CancellationToken.None);
        recall.Configured.ShouldBeTrue();
        recall.Succeeded.ShouldBeTrue();
        recall.Mode.ShouldBe(ExternalMemoryMode.Augment);
        recall.Memories.Count.ShouldBe(1);
        recall.Memories[0].Text.ShouldBe("Prefers dark mode");

        var retained = await provider.RetainAsync(new ExternalMemoryRetainRequest(orgId, scopeKey, "Uses Vim"), CancellationToken.None);
        retained.ShouldBeTrue();

        handler.Requests.Count.ShouldBe(2);
        handler.Requests[0].Url.AbsolutePath.ShouldBe($"/v1/default/banks/{Uri.EscapeDataString($"acme:{scopeKey}")}/memories/recall");
        handler.Requests[0].Auth.ShouldBe("Bearer hs-secret-key");
        handler.Requests[1].Url.AbsolutePath.ShouldBe($"/v1/default/banks/{Uri.EscapeDataString($"acme:{scopeKey}")}/memories");
        handler.Requests[1].Body!.ShouldContain("Uses Vim");
    }

    [Fact]
    public async Task unconfigured_or_non_hindsight_provider_returns_not_configured()
    {
        var orgId = Guid.NewGuid();
        var config = new ExternalMemoryConfig
        {
            OrgId = orgId,
            ProviderKind = ExternalMemoryProviderKind.Mcp,
            Mode = ExternalMemoryMode.ReplaceRecall,
            TimeoutSeconds = 3,
        };

        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var provider = new HttpExternalMemoryProvider(
            (_, _) => Task.FromResult<ExternalMemoryConfig?>(config),
            new StubProtector(),
            () => new HttpClient(handler),
            TimeProvider.System,
            NullLogger<HttpExternalMemoryProvider>.Instance);

        var scopeKey = ExternalMemoryScopeKey.ForRoom(orgId, Guid.NewGuid());
        var recall = await provider.RecallAsync(new ExternalMemoryRecallRequest(orgId, scopeKey, "fact"), CancellationToken.None);
        recall.Configured.ShouldBeFalse();
        recall.Succeeded.ShouldBeFalse();
        handler.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task timeout_and_server_error_degrade_gracefully_without_throwing()
    {
        var orgId = Guid.NewGuid();
        var config = new ExternalMemoryConfig
        {
            OrgId = orgId,
            ProviderKind = ExternalMemoryProviderKind.Hindsight,
            BaseUrl = "https://slow.test",
            Mode = ExternalMemoryMode.ReplaceRecall,
            TimeoutSeconds = 1,
        };

        var slowHandler = new StubHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var slowProvider = new HttpExternalMemoryProvider(
            (_, _) => Task.FromResult<ExternalMemoryConfig?>(config),
            new StubProtector(),
            () => new HttpClient(slowHandler),
            TimeProvider.System,
            NullLogger<HttpExternalMemoryProvider>.Instance);

        var timedOut = await slowProvider.RecallAsync(new ExternalMemoryRecallRequest(orgId, "org:1:private:2", "hi"), CancellationToken.None);
        timedOut.Configured.ShouldBeTrue();
        timedOut.Succeeded.ShouldBeFalse();
        timedOut.Memories.ShouldBeEmpty();

        var errHandler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        var errProvider = new HttpExternalMemoryProvider(
            (_, _) => Task.FromResult<ExternalMemoryConfig?>(config),
            new StubProtector(),
            () => new HttpClient(errHandler),
            TimeProvider.System,
            NullLogger<HttpExternalMemoryProvider>.Instance);

        var failed = await errProvider.RecallAsync(new ExternalMemoryRecallRequest(orgId, "org:1:private:2", "hi"), CancellationToken.None);
        failed.Configured.ShouldBeTrue();
        failed.Succeeded.ShouldBeFalse();

        var health = await errProvider.CheckHealthAsync(config, CancellationToken.None);
        health.Configured.ShouldBeTrue();
        health.Reachable.ShouldBeFalse();
        health.StatusCode.ShouldBe(500);
    }

    [Fact]
    public async Task hindsight_retain_includes_document_id_and_forget_handles_docs_404_405_501_500_and_bank_safety()
    {
        var orgId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var config = new ExternalMemoryConfig
        {
            OrgId = orgId,
            ProviderKind = ExternalMemoryProviderKind.Hindsight,
            BaseUrl = "https://hindsight.test",
            BankPrefix = "acme",
            EncryptedApiKey = "enc:hs-secret-key",
            Mode = ExternalMemoryMode.Augment,
            TimeoutSeconds = 3,
        };

        var statusToReturn = HttpStatusCode.OK;
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(statusToReturn)));
        var provider = new HttpExternalMemoryProvider(
            (_, _) => Task.FromResult<ExternalMemoryConfig?>(config),
            new StubProtector(),
            () => new HttpClient(handler),
            TimeProvider.System,
            NullLogger<HttpExternalMemoryProvider>.Instance);

        var scopeKey = ExternalMemoryScopeKey.ForRoom(orgId, roomId);
        var docId = ExternalMemoryDocumentId.ForNote(Guid.NewGuid());

        (await provider.RetainAsync(new ExternalMemoryRetainRequest(orgId, scopeKey, "Keep this", DocumentId: docId), CancellationToken.None)).ShouldBeTrue();
        handler.Requests[0].Body!.ShouldContain($"\"document_id\":\"{docId}\"");

        // Per-document DELETE with Bearer auth; 404 treated as idempotent Deleted.
        statusToReturn = HttpStatusCode.NotFound;
        var docForget = await provider.ForgetAsync(new ExternalMemoryForgetRequest(orgId, scopeKey, [docId], RoomId: roomId, IsPrivateChat: false), CancellationToken.None);
        docForget.Outcome.ShouldBe(ExternalMemoryForgetOutcome.Deleted);
        docForget.DeletedCount.ShouldBe(1);
        handler.Requests[1].Method.ShouldBe(HttpMethod.Delete);
        handler.Requests[1].Auth.ShouldBe("Bearer hs-secret-key");
        handler.Requests[1].Url.AbsolutePath.ShouldBe($"/v1/default/banks/{Uri.EscapeDataString($"acme:{scopeKey}")}/documents/{Uri.EscapeDataString(docId)}");

        // 405 and 501 return NotSupported.
        statusToReturn = HttpStatusCode.MethodNotAllowed;
        (await provider.ForgetAsync(new ExternalMemoryForgetRequest(orgId, scopeKey, [docId], RoomId: roomId, IsPrivateChat: false), CancellationToken.None))
            .Outcome.ShouldBe(ExternalMemoryForgetOutcome.NotSupported);
        statusToReturn = HttpStatusCode.NotImplemented;
        (await provider.ForgetAsync(new ExternalMemoryForgetRequest(orgId, scopeKey, [docId], RoomId: roomId, IsPrivateChat: false), CancellationToken.None))
            .Outcome.ShouldBe(ExternalMemoryForgetOutcome.NotSupported);

        // 500 returns Failed (so Wolverine retries).
        statusToReturn = HttpStatusCode.InternalServerError;
        (await provider.ForgetAsync(new ExternalMemoryForgetRequest(orgId, scopeKey, [docId], RoomId: roomId, IsPrivateChat: false), CancellationToken.None))
            .Outcome.ShouldBe(ExternalMemoryForgetOutcome.Failed);

        // DeleteEntireBank on unmapped dedicated room bank deletes whole bank.
        handler.Requests.Clear();
        statusToReturn = HttpStatusCode.OK;
        var bankDelete = await provider.ForgetAsync(
            new ExternalMemoryForgetRequest(orgId, scopeKey, [docId], RoomId: roomId, IsPrivateChat: false, DeleteEntireBank: true),
            CancellationToken.None);
        bankDelete.Outcome.ShouldBe(ExternalMemoryForgetOutcome.Deleted);
        handler.Requests.ShouldHaveSingleItem().Url.AbsolutePath.ShouldBe($"/v1/default/banks/{Uri.EscapeDataString($"acme:{scopeKey}")}");

        // DeleteEntireBank on an admin-mapped custom bank MUST NOT delete the whole bank; falls back to per-document delete.
        config.BankMappings.Add(new ExternalMemoryBankMapping
        {
            Id = "map1",
            TargetKind = "room",
            TargetId = roomId,
            BankId = "shared-custom-bank",
            ReadOnly = false,
        });
        handler.Requests.Clear();
        var mappedDelete = await provider.ForgetAsync(
            new ExternalMemoryForgetRequest(orgId, scopeKey, [docId], RoomId: roomId, IsPrivateChat: false, DeleteEntireBank: true),
            CancellationToken.None);
        mappedDelete.Outcome.ShouldBe(ExternalMemoryForgetOutcome.Deleted);
        handler.Requests.ShouldHaveSingleItem().Url.AbsolutePath.ShouldBe($"/v1/default/banks/shared-custom-bank/documents/{Uri.EscapeDataString(docId)}");
    }

    [Fact]
    public async Task forget_deletes_entire_dedicated_private_and_private_agent_banks_and_falls_back_when_mapped()
    {
        var orgId = Guid.NewGuid();
        var personId = Guid.NewGuid();
        var config = new ExternalMemoryConfig
        {
            OrgId = orgId,
            ProviderKind = ExternalMemoryProviderKind.Hindsight,
            BaseUrl = "https://hindsight.test",
            BankPrefix = "acme",
            EncryptedApiKey = "enc:hs-secret-key",
            Mode = ExternalMemoryMode.Augment,
            TimeoutSeconds = 3,
        };

        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var provider = new HttpExternalMemoryProvider(
            (_, _) => Task.FromResult<ExternalMemoryConfig?>(config),
            new StubProtector(),
            () => new HttpClient(handler),
            TimeProvider.System,
            NullLogger<HttpExternalMemoryProvider>.Instance);

        var privateScopeKey = ExternalMemoryScopeKey.ForPrivate(orgId, personId);
        var docId = ExternalMemoryDocumentId.ForNote(Guid.NewGuid());

        // 1. Unmapped dedicated person-wide private bank deletes the whole bank URL.
        var wholePrivate = await provider.ForgetAsync(
            new ExternalMemoryForgetRequest(orgId, privateScopeKey, [docId], PersonId: personId, IsPrivateChat: true, DeleteEntireBank: true),
            CancellationToken.None);
        wholePrivate.Outcome.ShouldBe(ExternalMemoryForgetOutcome.Deleted);
        handler.Requests.ShouldHaveSingleItem().Url.AbsolutePath
            .ShouldBe($"/v1/default/banks/{Uri.EscapeDataString($"acme:{privateScopeKey}")}");

        // 2. Unmapped dedicated per-agent private bank (IsolatePrivateByAgent) deletes the whole agent-scoped private bank URL.
        config.IsolatePrivateByAgent = true;
        handler.Requests.Clear();
        var privateAgentScopeKey = ExternalMemoryScopeKey.ForPrivateAgent(orgId, personId, "coder");
        var wholePrivateAgent = await provider.ForgetAsync(
            new ExternalMemoryForgetRequest(
                orgId,
                privateAgentScopeKey,
                [docId],
                AgentId: "coder",
                PersonId: personId,
                IsPrivateChat: true,
                DeleteEntireBank: true),
            CancellationToken.None);
        wholePrivateAgent.Outcome.ShouldBe(ExternalMemoryForgetOutcome.Deleted);
        handler.Requests.ShouldHaveSingleItem().Url.AbsolutePath
            .ShouldBe($"/v1/default/banks/{Uri.EscapeDataString($"acme:{privateAgentScopeKey}")}");

        // 3. Admin-mapped private bank MUST NOT delete the mapped bank; falls back to per-document deletion.
        config.IsolatePrivateByAgent = false;
        config.BankMappings.Add(new ExternalMemoryBankMapping
        {
            Id = "priv-map",
            TargetKind = "private",
            TargetId = personId,
            BankId = "shared-vip-bank",
            ReadOnly = false,
        });
        handler.Requests.Clear();
        var mappedPrivate = await provider.ForgetAsync(
            new ExternalMemoryForgetRequest(orgId, privateScopeKey, [docId], PersonId: personId, IsPrivateChat: true, DeleteEntireBank: true),
            CancellationToken.None);
        mappedPrivate.Outcome.ShouldBe(ExternalMemoryForgetOutcome.Deleted);
        handler.Requests.ShouldHaveSingleItem().Url.AbsolutePath
            .ShouldBe($"/v1/default/banks/shared-vip-bank/documents/{Uri.EscapeDataString(docId)}");
    }

    private sealed class StubExternalMemoryProvider(ExternalMemoryForgetResult forgetResult) : IExternalMemoryProvider
    {
        public Task<ExternalMemoryRecallResult> RecallAsync(ExternalMemoryRecallRequest request, CancellationToken ct) =>
            Task.FromResult(ExternalMemoryRecallResult.NotConfigured);

        public Task<bool> RetainAsync(ExternalMemoryRetainRequest request, CancellationToken ct) =>
            Task.FromResult(false);

        public Task<ExternalMemoryForgetResult> ForgetAsync(ExternalMemoryForgetRequest request, CancellationToken ct) =>
            Task.FromResult(forgetResult);

        public Task<ExternalMemoryHealthResult> CheckHealthAsync(ExternalMemoryConfig config, CancellationToken ct) =>
            Task.FromResult(new ExternalMemoryHealthResult(false, false, null, 0));

        public Task<bool> ConsolidateAsync(Guid orgId, string bankKey, CancellationToken ct) =>
            Task.FromResult(false);
    }

    [Fact]
    public void resolve_target_scopes_person_room_and_agent_without_shared_flag_bleed()
    {
        var orgId = Guid.NewGuid();
        var personId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var groupId = Guid.NewGuid();
        IReadOnlySet<Guid> groups = new HashSet<Guid> { groupId };

        var personTarget = ExternalMemoryBankResolver.ResolveTarget(orgId, Scope.Person(new PersonId(personId)).ToString(), "  coder  ", groups);
        personTarget.ShouldNotBeNull();
        personTarget.ScopeKey.ShouldBe(ExternalMemoryScopeKey.ForPrivate(orgId, personId));
        personTarget.AgentId.ShouldBe("coder");
        personTarget.PersonId.ShouldBe(personId);
        personTarget.RoomId.ShouldBeNull();
        personTarget.IsPrivateChat.ShouldBeTrue();
        personTarget.SharedAgentMemory.ShouldBeFalse();
        personTarget.ExcludePrivateWritesFromShared.ShouldBeFalse();
        personTarget.AudienceGroupIds.ShouldBe(groups);

        var roomTarget = ExternalMemoryBankResolver.ResolveTarget(orgId, Scope.Room(new RoomId(roomId)).ToString(), "planner", groups);
        roomTarget.ShouldNotBeNull();
        roomTarget.ScopeKey.ShouldBe(ExternalMemoryScopeKey.ForRoom(orgId, roomId));
        roomTarget.AgentId.ShouldBe("planner");
        roomTarget.PersonId.ShouldBeNull();
        roomTarget.RoomId.ShouldBe(roomId);
        roomTarget.IsPrivateChat.ShouldBeFalse();
        roomTarget.SharedAgentMemory.ShouldBeFalse();
        roomTarget.ExcludePrivateWritesFromShared.ShouldBeFalse();

        var agentTarget = ExternalMemoryBankResolver.ResolveTarget(orgId, Scope.Agent(new AgentId("shared-agent")).ToString(), null, groups);
        agentTarget.ShouldNotBeNull();
        agentTarget.ScopeKey.ShouldBe(ExternalMemoryScopeKey.ForAgent(orgId, "shared-agent"));
        agentTarget.AgentId.ShouldBe("shared-agent");
        agentTarget.PersonId.ShouldBeNull();
        agentTarget.RoomId.ShouldBeNull();
        agentTarget.IsPrivateChat.ShouldBeFalse();
        agentTarget.SharedAgentMemory.ShouldBeTrue();
        agentTarget.ExcludePrivateWritesFromShared.ShouldBeFalse();
    }

    [Fact]
    public async Task forget_handler_logs_and_returns_on_not_supported_and_throws_on_failed()
    {
        var orgId = Guid.NewGuid();
        var msg = new ForgetExternalMemory(orgId, ExternalMemoryScopeKey.ForPrivate(orgId, Guid.NewGuid()), ["meshstead:note:1"]);

        await ForgetExternalMemoryHandler.HandleAsync(
            msg,
            new StubExternalMemoryProvider(ExternalMemoryForgetResult.NotSupported("no forget tool")),
            NullLogger<ForgetExternalMemory>.Instance,
            CancellationToken.None);

        await Should.ThrowAsync<ExternalMemoryForgetTransientException>(() =>
            ForgetExternalMemoryHandler.HandleAsync(
                msg,
                new StubExternalMemoryProvider(ExternalMemoryForgetResult.Failed("HTTP 503")),
                NullLogger<ForgetExternalMemory>.Instance,
                CancellationToken.None));
    }
}
