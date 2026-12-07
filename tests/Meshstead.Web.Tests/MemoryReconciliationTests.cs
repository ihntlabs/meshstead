using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Marten;
using Meshstead.Agents;
using Meshstead.Memories;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Secrets;
using Meshstead.Turns;
using Meshstead.Web.Admin;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests;

[Collection("meshstead")]
public sealed class MemoryReconciliationTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed class StubChatClient(string jsonResponse) : IChatClient
    {
        public int Calls { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, jsonResponse)));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            EmptyAsync(cancellationToken);

        private static async IAsyncEnumerable<ChatResponseUpdate> EmptyAsync([EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class StubChatClientFactory(IChatClient client) : IAgentChatClientFactory
    {
        public Task<bool> HasProviderAsync(string provider, CancellationToken ct) => Task.FromResult(true);
        public Task<IChatClient> CreateAsync(AgentDefinition agent, CancellationToken ct) => Task.FromResult(client);
        public Task<ProviderModels> ListModelsAsync(string provider, CancellationToken ct) => Task.FromResult(new ProviderModels(["stub-model"]));
        public Task<int?> ContextWindowAsync(string provider, string model, CancellationToken ct) => Task.FromResult<int?>(16384);
    }

    private sealed class LocalHindsightServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        public string BaseUrl { get; }
        public List<string> ConsolidatedBanks { get; } = [];

        private LocalHindsightServer(WebApplication app, string baseUrl)
        {
            _app = app;
            BaseUrl = baseUrl;
        }

        public static async Task<LocalHindsightServer> StartAsync()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();

            var baseUrl = $"http://127.0.0.1:{port}";
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls(baseUrl);
            var app = builder.Build();
            var server = new LocalHindsightServer(app, baseUrl);

            app.MapPost("/v1/default/banks/{bankId}/consolidate", (string bankId) =>
            {
                server.ConsolidatedBanks.Add(bankId);
                return Results.Ok(new { consolidated = true });
            });

            await app.StartAsync();
            return server;
        }

        public async ValueTask DisposeAsync() => await _app.DisposeAsync();
    }

    [Fact]
    public async Task admin_endpoints_enforce_authorization_and_queue_manual_reconciliation()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;

        await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Get.Url("/api/admin/memory/reconciliation");
            s.StatusCodeShouldBe(403);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Post.Url("/api/admin/memory/reconciliation/run");
            s.StatusCodeShouldBe(403);
        });

        var initialRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url("/api/admin/memory/reconciliation");
            s.StatusCodeShouldBeOk();
        });
        var initial = await initialRes.ReadAsJsonAsync<MemoryReconciliationStatusView>();
        initial.ShouldNotBeNull();
        initial.ScheduleName.ShouldBe(ReconcileMemories.ScheduleName);
        initial.Cron.ShouldBe("15 3 * * *");
        initial.LastRun.ShouldBeNull();

        var tracked = await f.Host.ExecuteAndWaitAsync(async () =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(admin);
                s.Post.Url("/api/admin/memory/reconciliation/run");
                s.StatusCodeShouldBe(202);
            });
        });

        tracked.Sent.SingleMessage<ReconcileMemories>().Manual.ShouldBeTrue();

        var afterRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url("/api/admin/memory/reconciliation");
            s.StatusCodeShouldBeOk();
        });
        var after = await afterRes.ReadAsJsonAsync<MemoryReconciliationStatusView>();
        after.ShouldNotBeNull();
        after.LastRun.ShouldNotBeNull();
        after.LastRun.Trigger.ShouldBe(MemoryReconciliationRun.TriggerManual);
        after.LastRun.Status.ShouldBe(MemoryReconciliationRun.StatusSucceeded);
    }

    [Fact]
    public async Task reconciler_deduplicates_notes_and_learned_supersedes_via_llm_and_consolidates_hindsight()
    {
        var setup = await f.SetupOrgAsync("Admin");
        var personId = setup.PersonId;
        await f.CreateAgentAsync(personId);
        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        Guid orgId;
        await using (var qOrg = store.QuerySession())
        {
            orgId = (await qOrg.LoadAsync<Person>(personId))!.OrgId;
        }
        var now = new DateTimeOffset(2026, 12, 7, 3, 15, 0, TimeSpan.Zero);

        var noteOld = new Memory
        {
            Id = Guid.NewGuid(), OrgId = orgId, Scope = $"person:{personId:N}",
            Agent = "jules", AllAgents = false, Text = "Likes tea", At = now.AddDays(-2),
        };
        var noteNew = new Memory
        {
            Id = Guid.NewGuid(), OrgId = orgId, Scope = $"person:{personId:N}",
            Agent = "jules", AllAgents = false, Text = "likes   tea", At = now.AddDays(-1),
        };

        var learnedDupOld = new LearnedMemory
        {
            Id = Guid.NewGuid(), OrgId = orgId, Home = $"person:{personId:N}",
            Agent = "jules", Text = "Lives in Seattle", Sources = [Guid.NewGuid()], At = now.AddDays(-5),
        };
        var learnedDupNew = new LearnedMemory
        {
            Id = Guid.NewGuid(), OrgId = orgId, Home = $"person:{personId:N}",
            Agent = "jules", Text = "lives in   seattle", Sources = [Guid.NewGuid()], At = now.AddDays(-4),
        };
        var learnedOutdated = new LearnedMemory
        {
            Id = Guid.NewGuid(), OrgId = orgId, Home = $"person:{personId:N}",
            Agent = "jules", Text = "Uses VS Code", Sources = [Guid.NewGuid()], At = now.AddDays(-3),
        };
        var learnedCurrent = new LearnedMemory
        {
            Id = Guid.NewGuid(), OrgId = orgId, Home = $"person:{personId:N}",
            Agent = "jules", Text = "Switched to Neovim", Sources = [Guid.NewGuid()], At = now.AddDays(-1),
        };

        await using var server = await LocalHindsightServer.StartAsync();

        await using (var session = store.LightweightSession())
        {
            session.Store(noteOld, noteNew);
            session.Store(learnedDupOld, learnedDupNew, learnedOutdated, learnedCurrent);
            session.Store(new ExternalMemoryConfig
            {
                OrgId = orgId,
                ProviderKind = ExternalMemoryProviderKind.Hindsight,
                BaseUrl = server.BaseUrl,
                TimeoutSeconds = 5,
            });
            await session.SaveChangesAsync();
        }

        var llmJson = $$"""{"supersede":[{"olderId":"{{learnedOutdated.Id}}","newerId":"{{learnedCurrent.Id}}"}]}""";
        var stubClient = new StubChatClient(llmJson);
        var reconciler = new MemoryReconciler(
            store,
            new StubChatClientFactory(stubClient),
            f.Host.Services.GetRequiredService<TurnSettings>(),
            f.Host.Services.GetServices<IKnownSecrets>(),
            f.Host.Services.GetRequiredService<IExternalMemoryProvider>(),
            f.Host.Services.GetRequiredService<TimeProvider>(),
            f.Host.Services.GetRequiredService<ProviderSkips>(),
            NullLogger<MemoryReconciler>.Instance);

        await reconciler.ReconcileAsync(now, orgId, manual: false, CancellationToken.None);

        stubClient.Calls.ShouldBe(1);
        server.ConsolidatedBanks.ShouldContain($"org:{orgId:N}:private:{personId:N}");

        await using var q = store.QuerySession();
        var remainingNotes = await MemoryStore.AllForOrgAsync(q, orgId, CancellationToken.None);
        remainingNotes.Select(n => n.Id).ShouldBe([noteNew.Id]);

        var activeLearned = await LearnedStore.AllActiveForOrgAsync(q, orgId, CancellationToken.None);
        activeLearned.Select(l => l.Id).ShouldBe([learnedCurrent.Id, learnedDupNew.Id], ignoreOrder: true);

        var run = await q.LoadAsync<MemoryReconciliationRun>(orgId);
        run.ShouldNotBeNull();
        run.Status.ShouldBe(MemoryReconciliationRun.StatusSucceeded);
        run.Trigger.ShouldBe(MemoryReconciliationRun.TriggerScheduled);
        run.NotesDeduplicated.ShouldBe(1);
        run.LearnedDeduplicated.ShouldBe(1);
        run.LearnedSuperseded.ShouldBe(1);
        run.ExternalBanksConsolidated.ShouldBeGreaterThanOrEqualTo(1);
        run.AgentsProcessed.ShouldBe(1);
    }
}
