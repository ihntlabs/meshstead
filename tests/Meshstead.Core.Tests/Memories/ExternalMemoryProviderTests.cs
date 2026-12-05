using System.Net;
using System.Text;
using System.Text.Json;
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
    public async Task honcho_and_generic_http_adapters_follow_expected_endpoints()
    {
        var orgId = Guid.NewGuid();
        var honchoConfig = new ExternalMemoryConfig
        {
            OrgId = orgId,
            ProviderKind = ExternalMemoryProviderKind.Honcho,
            BaseUrl = "https://honcho.test",
            Mode = ExternalMemoryMode.ReplaceRecall,
            TimeoutSeconds = 3,
        };

        var handler = new StubHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/query", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"results":[{"content":"Honcho fact"}]}""", Encoding.UTF8, "application/json")
                });
            }
            if (req.RequestUri!.AbsolutePath.EndsWith("/recall", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"memories":[{"text":"Generic fact"}]}""", Encoding.UTF8, "application/json")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        var current = honchoConfig;
        var provider = new HttpExternalMemoryProvider(
            (_, _) => Task.FromResult<ExternalMemoryConfig?>(current),
            new StubProtector(),
            () => new HttpClient(handler),
            TimeProvider.System,
            NullLogger<HttpExternalMemoryProvider>.Instance);

        var scopeKey = ExternalMemoryScopeKey.ForRoom(orgId, Guid.NewGuid());
        var honchoRecall = await provider.RecallAsync(new ExternalMemoryRecallRequest(orgId, scopeKey, "fact"), CancellationToken.None);
        honchoRecall.Succeeded.ShouldBeTrue();
        honchoRecall.Mode.ShouldBe(ExternalMemoryMode.ReplaceRecall);
        honchoRecall.Memories.Single().Text.ShouldBe("Honcho fact");
        handler.Requests[0].Url.AbsolutePath.ShouldBe($"/v1/workspaces/{Uri.EscapeDataString(scopeKey)}/query");

        current = new ExternalMemoryConfig
        {
            OrgId = orgId,
            ProviderKind = ExternalMemoryProviderKind.GenericHttp,
            BaseUrl = "https://generic.test",
            TimeoutSeconds = 3,
        };
        var genericRecall = await provider.RecallAsync(new ExternalMemoryRecallRequest(orgId, scopeKey, "fact"), CancellationToken.None);
        genericRecall.Succeeded.ShouldBeTrue();
        genericRecall.Memories.Single().Text.ShouldBe("Generic fact");
        handler.Requests[1].Url.AbsolutePath.ShouldBe("/recall");
    }

    [Fact]
    public async Task timeout_and_server_error_degrade_gracefully_without_throwing()
    {
        var orgId = Guid.NewGuid();
        var config = new ExternalMemoryConfig
        {
            OrgId = orgId,
            ProviderKind = ExternalMemoryProviderKind.GenericHttp,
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
}
