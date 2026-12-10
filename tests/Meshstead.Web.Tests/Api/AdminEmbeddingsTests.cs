using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Connections;
using Meshstead.Mcp;
using Meshstead.Memories;
using Meshstead.Providers;
using Meshstead.Tools;
using Meshstead.Tools.Mcp;
using Meshstead.Tools.Memories;
using Meshstead.Web.Admin;
using Meshstead.Web.Knowledge;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public sealed class AdminEmbeddingsTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();

    public ValueTask DisposeAsync()
    {
        f.Provider.Reset();
        f.Host.Services.GetRequiredService<DynamicEmbedder>().InvalidateCache();
        return ValueTask.CompletedTask;
    }

    private sealed class LocalOpenAiEmbedServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        public string BaseUrl { get; }
        public int Dimensions { get; set; } = 4;

        private LocalOpenAiEmbedServer(WebApplication app, string baseUrl)
        {
            _app = app;
            BaseUrl = baseUrl;
        }

        public static async Task<LocalOpenAiEmbedServer> StartAsync()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();

            var baseUrl = $"http://127.0.0.1:{port}/v1";
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
            var app = builder.Build();
            var server = new LocalOpenAiEmbedServer(app, baseUrl);

            app.MapPost("/v1/embeddings", async ctx =>
            {
                var vec = new float[server.Dimensions];
                vec[0] = 1f;
                var json = JsonSerializer.Serialize(new
                {
                    @object = "list",
                    data = new[] { new { @object = "embedding", index = 0, embedding = vec } },
                    model = "nomic-embed-text",
                    usage = new { prompt_tokens = 3, total_tokens = 3 },
                });
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync(json);
            });

            await app.StartAsync();
            return server;
        }

        public async ValueTask DisposeAsync() => await _app.DisposeAsync();
    }

    [Fact]
    public async Task admin_can_configure_test_toggle_and_reembed_with_local_blank_key_provider()
    {
        await using var localEmbed = await LocalOpenAiEmbedServer.StartAsync();
        var setup = await f.SetupOrgAsync("Admin");
        var admin = setup.PersonId;

        // Initially off
        var initialRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url("/api/admin/embeddings");
            s.StatusCodeShouldBeOk();
        });
        var initial = await initialRes.ReadAsJsonAsync<EmbeddingsView>();
        initial!.Enabled.ShouldBeFalse();
        initial.Source.ShouldBe("off");

        // Add local OpenAI-compatible provider (with placeholder key as required by PutProviderEndpoint)
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new { kind = ProviderKinds.OpenAiCompatible, baseUrl = localEmbed.BaseUrl, apiKey = "sk-local-ollama-123456" })
                .ToUrl("/api/admin/providers/ollama");
            s.StatusCodeShouldBe(204);
        });

        // Also verify OpenAiEmbedder/DynamicEmbedder works when a StoredProvider has no API key
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Store(new StoredProvider { Id = "ollama-nokey", Kind = ProviderKinds.OpenAiCompatible, BaseUrl = localEmbed.BaseUrl });
            await s.SaveChangesAsync();
        }
        var noKeyTest = await f.Host.Services.GetRequiredService<DynamicEmbedder>().TestAsync("ollama-nokey", "nomic-embed-text", CancellationToken.None);
        noKeyTest.Ok.ShouldBeTrue();
        noKeyTest.Dimensions.ShouldBe(4);

        // Test before saving
        var testRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new { provider = "ollama", model = "nomic-embed-text" }).ToUrl("/api/admin/embeddings/test");
            s.StatusCodeShouldBeOk();
        });
        var testView = await testRes.ReadAsJsonAsync<EmbeddingsTestView>();
        testView!.Ok.ShouldBeTrue();
        testView.Dimensions.ShouldBe(4);
        testView.Key.ShouldBe("ollama/nomic-embed-text/4");

        // Enable runtime embeddings
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new { enabled = true, provider = "ollama", model = "nomic-embed-text" })
                .ToUrl("/api/admin/embeddings");
            s.StatusCodeShouldBe(204);
        });

        // Verify GET /api/admin/embeddings & GET /api/knowledge/capabilities reflect enabled state
        var afterRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url("/api/admin/embeddings");
            s.StatusCodeShouldBeOk();
        });
        var after = await afterRes.ReadAsJsonAsync<EmbeddingsView>();
        after!.Enabled.ShouldBeTrue();
        after.Provider.ShouldBe("ollama");
        after.Model.ShouldBe("nomic-embed-text");
        after.Source.ShouldBe("stored");

        var capsRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url("/api/knowledge/capabilities");
            s.StatusCodeShouldBeOk();
        });
        var caps = await capsRes.ReadAsJsonAsync<KnowledgeCapabilitiesView>();
        caps!.EmbeddingsEnabled.ShouldBeTrue();
        caps.EmbeddingsProvider.ShouldBe("ollama");
        caps.EmbeddingsModel.ShouldBe("nomic-embed-text");

        // Runtime IEmbedder now produces vectors without host restart
        var embedder = f.Host.Services.GetRequiredService<IEmbedder>();
        var batch = (await embedder.EmbedAsync(["hello"], CancellationToken.None)).ShouldNotBeNull();
        batch.Key.ShouldBe("ollama/nomic-embed-text/4");

        // Switching to a different model with different dimensions works at runtime
        localEmbed.Dimensions = 8;
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new { enabled = true, provider = "ollama", model = "bge-m3" })
                .ToUrl("/api/admin/embeddings");
            s.StatusCodeShouldBe(204);
        });
        var batch2 = (await embedder.EmbedAsync(["hello"], CancellationToken.None)).ShouldNotBeNull();
        batch2.Key.ShouldBe("ollama/bge-m3/8");

        // Re-embed all knowledge succeeds
        var reembedRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new { }).ToUrl("/api/admin/embeddings/reembed");
            s.StatusCodeShouldBeOk();
        });
        var reembed = await reembedRes.ReadAsJsonAsync<ReembedAllResponse>();
        reembed!.DocumentsQueued.ShouldBe(0);

        // Disable embeddings
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new { enabled = false }).ToUrl("/api/admin/embeddings");
            s.StatusCodeShouldBe(204);
        });
        (await embedder.EmbedAsync(["hello"], CancellationToken.None)).ShouldBeNull();

        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new { }).ToUrl("/api/admin/embeddings/reembed");
            s.StatusCodeShouldBe(400);
        });
    }

    [Fact]
    public async Task mcp_external_memory_hook_saves_validates_and_recalls_via_mcp_server()
    {
        var setup = await f.SetupOrgAsync("Admin");
        var admin = setup.PersonId;
        var orgId = await f.OrgOfAsync(admin);

        // Seed an MCP server in Marten with recall + retain tools
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Store(new McpServer
            {
                Id = Guid.NewGuid(),
                OrgId = orgId,
                Slug = "mem0",
                Name = "Mem0 Memory",
                Transport = McpTransportKind.Stdio,
                Enabled = true,
                Tools =
                [
                    new McpToolSpec("search_memory", "mcp_mem0_search_memory", "Search", "{}", ToolEffect.Read, true, false),
                    new McpToolSpec("add_memory", "mcp_mem0_add_memory", "Add", "{}", ToolEffect.Write, false, false),
                ],
                UpdatedAt = f.Clock.GetUtcNow(),
            });
            await s.SaveChangesAsync();
        }

        // Validation rejects missing server or missing tool
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new { providerKind = "Mcp", mcpServerSlug = "missing", mcpRecallTool = "search_memory" })
                .ToUrl("/api/admin/memory-provider");
            s.StatusCodeShouldBe(400);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new { providerKind = "Mcp", mcpServerSlug = "mem0", mcpRecallTool = "missing_tool" })
                .ToUrl("/api/admin/memory-provider");
            s.StatusCodeShouldBe(400);
        });

        // Save valid MCP hook config
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new
            {
                providerKind = "Mcp",
                mcpServerSlug = "mem0",
                mcpRecallTool = "search_memory",
                mcpRecallQueryArg = "query",
                mcpRetainTool = "add_memory",
                mcpRetainTextArg = "content",
                mcpScopeArg = "user_id",
                mode = "Augment",
                timeoutSeconds = 5,
            }).ToUrl("/api/admin/memory-provider");
            s.StatusCodeShouldBe(204);
        });

        var viewRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url("/api/admin/memory-provider");
            s.StatusCodeShouldBeOk();
        });
        var view = await viewRes.ReadAsJsonAsync<ExternalMemoryProviderView>();
        view!.ProviderKind.ShouldBe("Mcp");
        view.McpServerSlug.ShouldBe("mem0");
        view.McpRecallTool.ShouldBe("search_memory");
        view.McpRecallQueryArg.ShouldBe("query");
        view.McpRetainTool.ShouldBe("add_memory");
        view.McpRetainTextArg.ShouldBe("content");
        view.McpScopeArg.ShouldBe("user_id");

        // Test endpoint checks stdio MCP server + tools
        var testRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new { }).ToUrl("/api/admin/memory-provider/test");
            s.StatusCodeShouldBeOk();
        });
        var test = await testRes.ReadAsJsonAsync<ExternalMemoryTestView>();
        test!.Configured.ShouldBeTrue();
        test.Reachable.ShouldBeTrue();
    }

    private sealed class StubMcpHttpClient : IMcpClient
    {
        public List<(string Tool, string ArgsJson)> Calls { get; } = [];
        public Func<string, string, McpCallResult>? OnCall { get; set; }

        public Task<McpSyncResult> DiscoverToolsAsync(
            string slug, string serverName, Uri endpoint, McpAuthKind authKind,
            string? authHeaderName, string? secret, IReadOnlyList<ApprovedDestination> destinations, CancellationToken ct) =>
            Task.FromResult(new McpSyncResult([]));

        public Task<McpCallResult> CallToolAsync(
            McpServer server, string? secret, IReadOnlyList<ApprovedDestination> destinations,
            string remoteToolName, string argumentsJson, CancellationToken ct, IMcpElicitationHandler? elicitationHandler = null)
        {
            Calls.Add((remoteToolName, argumentsJson));
            return Task.FromResult(OnCall?.Invoke(remoteToolName, argumentsJson)
                ?? new McpCallResult(false, "[]"));
        }
    }

    private sealed class StubMcpStdioClient : IMcpStdioClient
    {
        public Task<McpSyncResult> DiscoverToolsAsync(
            OrgId org, string slug, string command, IReadOnlyList<string> args,
            IReadOnlyDictionary<string, string> env, CancellationToken ct,
            IReadOnlyDictionary<string, string>? plainEnv = null) =>
            Task.FromResult(new McpSyncResult([]));

        public Task<McpCallResult> CallToolAsync(
            OrgId org, RoomId? room, McpServer server, IReadOnlyDictionary<string, string> env,
            string remoteToolName, string argumentsJson, CancellationToken ct,
            IReadOnlyDictionary<string, string>? plainEnv = null, string? workspaceKeyOverride = null, IMcpElicitationHandler? elicitationHandler = null) =>
            Task.FromResult(new McpCallResult(false, ""));
    }

    [Fact]
    public async Task mcp_external_memory_provider_recalls_json_and_markdown_merges_banks_and_retains()
    {
        var setup = await f.SetupOrgAsync("Admin");
        var orgId = await f.OrgOfAsync(setup.PersonId);
        var store = f.Host.DocumentStore();

        await using (var s = store.LightweightSession())
        {
            s.Store(new McpServer
            {
                Id = Guid.NewGuid(),
                OrgId = orgId,
                Slug = "mem0_http",
                Name = "Mem0 HTTP",
                Transport = McpTransportKind.Http,
                Url = "https://mcp.mem0.test/mcp",
                AuthKind = McpAuthKind.None,
                Enabled = true,
                Tools =
                [
                    new McpToolSpec("search_memory", "mcp_mem0_search_memory", "Search", "{}", ToolEffect.Read, true, false),
                    new McpToolSpec("add_memory", "mcp_mem0_add_memory", "Add", "{}", ToolEffect.Write, false, false),
                ],
                UpdatedAt = f.Clock.GetUtcNow(),
            });
            s.Store(new ExternalMemoryConfig
            {
                OrgId = orgId,
                ProviderKind = ExternalMemoryProviderKind.Mcp,
                McpServerSlug = "mem0_http",
                McpRecallTool = "search_memory",
                McpRecallQueryArg = "query",
                McpRetainTool = "add_memory",
                McpRetainTextArg = "content",
                McpScopeArg = "user_id",
                Mode = ExternalMemoryMode.Augment,
                TimeoutSeconds = 5,
                BankMappings =
                [
                    new() { Id = "ro1", TargetKind = "org", TargetId = orgId, BankId = "shared-family", ReadOnly = true },
                ],
            });
            await s.SaveChangesAsync();
        }

        var stubHttp = new StubMcpHttpClient
        {
            OnCall = (tool, argsJson) =>
            {
                if (tool == "search_memory")
                {
                    return argsJson.Contains("shared-family", StringComparison.Ordinal)
                        ? new McpCallResult(false, "- Family dog is named Milo")
                        : new McpCallResult(false, """{"results":[{"id":"m1","memory":"Likes pour-over coffee"}]}""");
                }
                return new McpCallResult(false, "ok");
            },
        };

        await using var testScope = f.Host.Services.CreateAsyncScope();
        var mcpProvider = new McpExternalMemoryProvider(
            store,
            testScope.ServiceProvider.GetRequiredService<McpServerStore>(),
            stubHttp,
            new StubMcpStdioClient(),
            testScope.ServiceProvider.GetRequiredService<InternalDestinations>(),
            NullLogger<McpExternalMemoryProvider>.Instance);

        var scopeKey = ExternalMemoryScopeKey.ForPrivate(orgId, setup.PersonId);
        var recalled = await mcpProvider.RecallAsync(
            new ExternalMemoryRecallRequest(orgId, scopeKey, "coffee and dog", Limit: 10, PersonId: setup.PersonId, IsPrivateChat: true),
            CancellationToken.None);

        recalled.Configured.ShouldBeTrue();
        recalled.Succeeded.ShouldBeTrue();
        recalled.Memories.Select(m => m.Text).ShouldBe(["Likes pour-over coffee", "- Family dog is named Milo"], ignoreOrder: true);
        stubHttp.Calls.Count(c => c.Tool == "search_memory").ShouldBe(2);

        var retained = await mcpProvider.RetainAsync(
            new ExternalMemoryRetainRequest(orgId, scopeKey, "Prefers oat milk", PersonId: setup.PersonId, IsPrivateChat: true),
            CancellationToken.None);
        retained.ShouldBeTrue();
        var retainCall = stubHttp.Calls.Single(c => c.Tool == "add_memory");
        retainCall.ArgsJson.ShouldContain("\"content\":\"Prefers oat milk\"");
        retainCall.ArgsJson.ShouldContain($"\"user_id\":\"{scopeKey}\"");

        // Error from MCP tool degrades gracefully
        stubHttp.OnCall = (_, _) => new McpCallResult(IsError: true, "boom");
        var failed = await mcpProvider.RecallAsync(
            new ExternalMemoryRecallRequest(orgId, scopeKey, "coffee", Limit: 10, PersonId: setup.PersonId, IsPrivateChat: true),
            CancellationToken.None);
        failed.Configured.ShouldBeTrue();
        failed.Succeeded.ShouldBeFalse();
    }
}
