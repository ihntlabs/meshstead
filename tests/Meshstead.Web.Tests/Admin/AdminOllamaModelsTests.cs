using System.Net;
using System.Text;
using System.Text.Json;
using Meshstead.Agents;
using Meshstead.Memories;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Web.Admin.Ollama;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshstead.Web.Tests.Admin;

[Collection("meshstead")]
public class AdminOllamaModelsTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<Guid> SetupAdminAsync() => (await f.SetupOrgAsync("Ollama Admin")).PersonId;

    private async Task<Person> LoadPersonAsync(Guid personId)
    {
        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        await using var q = store.QuerySession();
        return (await q.LoadAsync<Person>(personId))!;
    }

    private async Task SeedProviderAsync(
        Guid orgId,
        string name = "ollama",
        string kind = ProviderKinds.OpenAiCompatible,
        string? baseUrl = "http://localhost:11434/v1",
        string? protectedKey = null)
    {
        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        await using var session = store.LightweightSession();
        session.Store(new StoredProvider
        {
            Id = name,
            OrgId = orgId,
            Kind = kind,
            BaseUrl = baseUrl,
            ProtectedKey = protectedKey,
            UpdatedAt = f.Clock.GetUtcNow(),
        });
        await session.SaveChangesAsync();
    }

    private async Task<OllamaModelPull> SeedPullAsync(
        Guid orgId,
        Guid requestedBy,
        string providerName,
        string modelName,
        OllamaModelPullStatus status,
        DateTimeOffset updatedAt)
    {
        var id = Guid.NewGuid();
        var isActive = status is OllamaModelPullStatus.Queued or OllamaModelPullStatus.Running;
        var pull = new OllamaModelPull
        {
            Id = id,
            OrgId = orgId,
            ProviderName = providerName,
            ModelName = modelName,
            ActiveKey = isActive
                ? OllamaModelPull.LiveActiveKey(providerName, modelName)
                : OllamaModelPull.TerminalActiveKey(providerName, modelName, id),
            Status = status,
            Phase = isActive ? status.ToString() : status.ToString(),
            RequestedBy = requestedBy,
            StartedAt = updatedAt,
            UpdatedAt = updatedAt,
            CompletedAt = isActive ? null : updatedAt,
        };
        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        await using var session = store.LightweightSession();
        session.Store(pull);
        await session.SaveChangesAsync();
        return pull;
    }

    [Fact]
    public async Task cross_org_stored_provider_returns_404_on_all_five_endpoints()
    {
        var admin = await SetupAdminAsync();
        var otherOrgId = Guid.NewGuid();
        await SeedProviderAsync(otherOrgId, "other-ollama");
        var pull = await SeedPullAsync(otherOrgId, Guid.NewGuid(), "other-ollama", "llama3.2:latest", OllamaModelPullStatus.Queued, f.Clock.GetUtcNow());

        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url("/api/admin/providers/other-ollama/ollama/models");
            s.StatusCodeShouldBe(404);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Delete.Url("/api/admin/providers/other-ollama/ollama/models?model=llama3.2:latest");
            s.StatusCodeShouldBe(404);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url("/api/admin/providers/other-ollama/ollama/pulls");
            s.StatusCodeShouldBe(404);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new { model = "llama3.2:3b" }).ToUrl("/api/admin/providers/other-ollama/ollama/pulls");
            s.StatusCodeShouldBe(404);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Delete.Url($"/api/admin/providers/other-ollama/ollama/pulls/{pull.Id}");
            s.StatusCodeShouldBe(404);
        });
    }

    [Fact]
    public async Task configured_provider_precedes_colliding_cross_org_stored_provider()
    {
        var adminOrgId = Guid.NewGuid();
        var otherOrgId = Guid.NewGuid();
        await SeedProviderAsync(otherOrgId, "ollama", baseUrl: "http://127.0.0.1:9999/v1");

        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        var protector = f.Host.Services.GetRequiredService<ISecretProtector>();
        var resolver = f.Host.Services.GetRequiredService<IHostResolver>();
        var floor = f.Host.Services.GetRequiredService<GuardFloor>();
        var directory = new ProviderDirectory(
            new Dictionary<string, ProviderSettings>(StringComparer.OrdinalIgnoreCase)
            {
                ["Ollama"] = new(ProviderKinds.OpenAiCompatible, "http://localhost:11434/v1", null),
            },
            store,
            protector);

        await using var q = store.QuerySession();
        var (idProblem, idProvider) = await OllamaProviderAccess.ResolveIdentityAsync("ollama", adminOrgId, directory, q, protector, CancellationToken.None);
        idProblem.ShouldBeNull();
        idProvider.ShouldNotBeNull();
        idProvider.Source.ShouldBe(ProviderDirectory.FromConfig);
        idProvider.Name.ShouldBe("ollama");

        var (netProblem, netProvider, baseUri) = await OllamaProviderAccess.ResolveNetworkEligibleAsync("ollama", adminOrgId, directory, q, protector, resolver, floor, CancellationToken.None);
        netProblem.ShouldBeNull();
        netProvider!.Source.ShouldBe(ProviderDirectory.FromConfig);
        baseUri.ShouldNotBeNull();
        baseUri.AbsoluteUri.ShouldBe("http://localhost:11434/");
    }

    [Fact]
    public async Task list_models_serializes_string_enums_and_matches_agents_and_capabilities()
    {
        var admin = await SetupAdminAsync();
        var adminPerson = await LoadPersonAsync(admin);
        await SeedProviderAsync(adminPerson.OrgId, "ollama");

        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        await using (var session = store.LightweightSession())
        {
            var org = await session.LoadAsync<Organization>(adminPerson.OrgId);
            org!.SkillReviewOff = false;
            org.SkillReviewModel = new ProviderChoice("ollama", "qwen2.5-coder:7b");
            session.Update(org);

            session.Store(new EmbeddingConfig
            {
                OrgId = adminPerson.OrgId,
                Disabled = false,
                Provider = "ollama",
                Model = "nomic-embed-text",
                UpdatedAt = f.Clock.GetUtcNow(),
                UpdatedBy = admin,
            });

            session.Store(
                new AgentDefinition
                {
                    Id = "primary-agent",
                    OrgId = adminPerson.OrgId,
                    DisplayName = "Alpha",
                    Provider = "ollama",
                    Model = "llama3.2",
                },
                new AgentDefinition
                {
                    Id = "fallback-agent",
                    OrgId = adminPerson.OrgId,
                    DisplayName = "Beta",
                    Provider = "other",
                    Model = "other-model",
                    Fallbacks = [new ProviderChoice("ollama", "llama3.2:latest")],
                },
                new AgentDefinition
                {
                    Id = "escalation-agent",
                    OrgId = adminPerson.OrgId,
                    DisplayName = "Gamma",
                    Provider = "other",
                    Model = "other-model",
                    EscalationModel = new ProviderChoice("ollama", "qwen2.5-coder:7b"),
                },
                new AgentDefinition
                {
                    Id = "archived-agent",
                    OrgId = adminPerson.OrgId,
                    DisplayName = "Archived",
                    Provider = "ollama",
                    Model = "llama3.2:latest",
                    ArchivedAt = f.Clock.GetUtcNow(),
                },
                new AgentDefinition
                {
                    Id = "personal-ext",
                    OrgId = adminPerson.OrgId,
                    DisplayName = "PersonalExt",
                    Provider = "ollama",
                    Model = "llama3.2:latest",
                    Runtime = AgentRuntimeKind.ExternalAcp,
                    OwnerPersonId = admin,
                });
            await session.SaveChangesAsync();
        }

        f.Ollama.ServeTags(
            """{"models":[{"name":"llama3.2:latest","size":2000,"digest":"sha256:111"},{"name":"nomic-embed-text:latest","size":500,"digest":"sha256:222"},{"name":"qwen2.5-coder:7b","size":4000,"digest":"sha256:333"}]}""");

        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url("/api/admin/providers/ollama/ollama/models");
            s.StatusCodeShouldBe(200);
        });
        var body = res.ReadAsText();
        body.ShouldContain("\"status\":\"Ok\"");

        var view = res.ReadAsJson<OllamaCatalogView>()!;
        view.Provider.ShouldBe("ollama");
        view.Status.ShouldBe(OllamaCatalogStatus.Ok);

        var llama = view.Models.Single(m => m.Model == "llama3.2:latest");
        llama.ReferencedByAgents.ShouldBe(["Alpha", "Beta"]);
        llama.ReferencedByCapabilities.ShouldBeEmpty();

        var embed = view.Models.Single(m => m.Model == "nomic-embed-text:latest");
        embed.ReferencedByCapabilities.ShouldBe(["Semantic embeddings"]);

        var coder = view.Models.Single(m => m.Model == "qwen2.5-coder:7b");
        coder.ReferencedByAgents.ShouldBe(["Gamma"]);
        coder.ReferencedByCapabilities.ShouldBe(["Skill review model"]);

        // Turning off SkillReviewOff and disabling EmbeddingConfig clears both capabilities.
        await using (var session = store.LightweightSession())
        {
            var org = await session.LoadAsync<Organization>(adminPerson.OrgId);
            org!.SkillReviewOff = true;
            session.Update(org);

            var emb = await session.LoadAsync<EmbeddingConfig>(adminPerson.OrgId);
            emb!.Disabled = true;
            session.Update(emb);
            await session.SaveChangesAsync();
        }

        var afterOff = (await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url("/api/admin/providers/ollama/ollama/models");
            s.StatusCodeShouldBe(200);
        })).ReadAsJson<OllamaCatalogView>()!;

        afterOff.Models.Single(m => m.Model == "nomic-embed-text:latest").ReferencedByCapabilities.ShouldBeEmpty();
        afterOff.Models.Single(m => m.Model == "qwen2.5-coder:7b").ReferencedByCapabilities.ShouldBeEmpty();

        // NotOllama string enum wire check.
        f.Ollama.ServeTags("""{"error":"not found"}""", HttpStatusCode.NotFound);
        var notOllamaText = (await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url("/api/admin/providers/ollama/ollama/models");
            s.StatusCodeShouldBe(200);
        })).ReadAsText();
        notOllamaText.ShouldContain("\"status\":\"NotOllama\"");
    }

    [Fact]
    public async Task list_models_falls_back_to_embedding_settings_when_no_db_config_exists()
    {
        var admin = await SetupAdminAsync();
        var adminPerson = await LoadPersonAsync(admin);
        await SeedProviderAsync(adminPerson.OrgId, "ollama");

        var load = await ListOllamaModelsEndpoint.LoadAsync(
            "ollama",
            adminPerson,
            f.Host.Services.GetRequiredService<IDocumentStore>().QuerySession(),
            f.Host.Services.GetRequiredService<ProviderDirectory>(),
            f.Host.Services.GetRequiredService<ISecretProtector>(),
            f.Host.Services.GetRequiredService<IHostResolver>(),
            f.Host.Services.GetRequiredService<GuardFloor>(),
            CancellationToken.None);
        load.Problem.ShouldBeNull();

        f.Ollama.ServeTags("""{"models":[{"name":"nomic-embed-text:latest","size":500,"digest":"sha256:222"}]}""");
        var view = await ListOllamaModelsEndpoint.Get(
            load,
            f.Host.Services.GetRequiredService<IOllamaAdminClient>(),
            new EmbeddingSettings { Provider = "ollama", Model = "nomic-embed-text" },
            CancellationToken.None);

        view.Models.Single().ReferencedByCapabilities.ShouldBe(["Semantic embeddings"]);
    }

    [Fact]
    public async Task start_pull_enforces_duplicate_409_concurrent_3_cap_and_reclaims_stale_rows()
    {
        var admin = await SetupAdminAsync();
        var adminPerson = await LoadPersonAsync(admin);
        await SeedProviderAsync(adminPerson.OrgId, "ollama");

        var pullStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePull = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Ollama.Respond(async (req, ct) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/api/pull", StringComparison.OrdinalIgnoreCase))
            {
                pullStarted.TrySetResult();
                await releasePull.Task.WaitAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"status\":\"success\"}\n", Encoding.UTF8, "application/x-ndjson"),
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(TestOllamaTransport.DefaultTagsJson, Encoding.UTF8, "application/json"),
            };
        });

        try
        {
            // Seed a stale active row (> 135 min) for the exact same model to prove auto-reclaim works immediately.
            var stale = await SeedPullAsync(
                adminPerson.OrgId,
                admin,
                "ollama",
                "model-1:latest",
                OllamaModelPullStatus.Running,
                f.Clock.GetUtcNow() - OllamaModelPull.StaleActiveCutoff - TimeSpan.FromMinutes(1));

            // Fire 4 concurrent POSTs for distinct models: exactly 3 must succeed (202) and 1 must get 409.
            var models = new[] { "model-1", "model-2", "model-3", "model-4" };
            var tasks = models.Select(async m =>
            {
                var res = await f.Host.Scenario(s =>
                {
                    s.AsPerson(admin);
                    s.Post.Json(new { model = m }).ToUrl("/api/admin/providers/ollama/ollama/pulls");
                    s.IgnoreStatusCode();
                });
                return (Model: m, Status: res.Context.Response.StatusCode, Body: res.ReadAsText());
            }).ToArray();

            var results = await Task.WhenAll(tasks);
            var accepted = results.Where(r => r.Status == 202).ToList();
            var rejected = results.Where(r => r.Status == 409).ToList();
            accepted.Count.ShouldBe(3);
            rejected.Count.ShouldBe(1);
            accepted[0].Body.ShouldContain("\"status\":\"Queued\"");

            // Duplicate active pull for one of the accepted models gets 409.
            await f.Host.Scenario(s =>
            {
                s.AsPerson(admin);
                s.Post.Json(new { model = accepted[0].Model }).ToUrl("/api/admin/providers/ollama/ollama/pulls");
                s.StatusCodeShouldBe(409);
            });

            // Stale row was reclaimed as Failed with terminal ActiveKey.
            var store = f.Host.Services.GetRequiredService<IDocumentStore>();
            await using var q = store.QuerySession();
            var reclaimed = await q.LoadAsync<OllamaModelPull>(stale.Id);
            reclaimed.ShouldNotBeNull();
            reclaimed.Status.ShouldBe(OllamaModelPullStatus.Failed);
            reclaimed.ActiveKey.ShouldBe(OllamaModelPull.TerminalActiveKey("ollama", "model-1:latest", stale.Id));

            var audits = await q.Query<OrgAudit>()
                .Where(a => a.OrgId == adminPerson.OrgId && a.Kind == OrgAuditKind.OllamaModelPullStarted)
                .ToListAsync();
            audits.Count.ShouldBe(3);
        }
        finally
        {
            releasePull.TrySetResult();
            await WaitForPullsToSettleAsync(adminPerson.OrgId);
        }
    }

    [Fact]
    public async Task cancel_races_progress_ticks_cleanly_is_idempotent_and_works_when_provider_is_broken()
    {
        var admin = await SetupAdminAsync();
        var adminPerson = await LoadPersonAsync(admin);
        await SeedProviderAsync(adminPerson.OrgId, "ollama");

        var progressWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var streamGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var pullId = (await SeedPullAsync(
            adminPerson.OrgId,
            admin,
            "ollama",
            "race-model:latest",
            OllamaModelPullStatus.Queued,
            f.Clock.GetUtcNow())).Id;

        var fakeOllama = new ControlledOllamaClient(async (onProgress, ct) =>
        {
            await onProgress(new OllamaPullProgressUpdate("downloading sha256:aaa", "sha256:aaa", 50, 100, 50), ct);
            progressWritten.TrySetResult();
            await streamGate.Task.WaitAsync(ct);
            return new OllamaPullResult(true);
        });

        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        var handlerTask = RunOllamaModelPullHandler.HandleAsync(
            new RunOllamaModelPull(pullId),
            store,
            f.Host.Services.GetRequiredService<ProviderDirectory>(),
            f.Host.Services.GetRequiredService<ISecretProtector>(),
            fakeOllama,
            f.Host.Services.GetRequiredService<OllamaPullCancellationRegistry>(),
            f.Host.Services.GetRequiredService<IHostResolver>(),
            f.Host.Services.GetRequiredService<GuardFloor>(),
            f.Host.Services.GetRequiredService<IHostApplicationLifetime>(),
            f.Clock,
            NullLogger<RunOllamaModelPull>.Instance,
            CancellationToken.None);

        await progressWritten.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Break the provider's URL/key while the pull is active: list & cancel MUST still succeed (identity-only).
        await using (var s = store.LightweightSession())
        {
            var p = await s.LoadAsync<StoredProvider>("ollama");
            p!.BaseUrl = "not-a-valid-url";
            p.ProtectedKey = "corrupt-ciphertext";
            s.Update(p);
            await s.SaveChangesAsync();
        }

        // First cancel returns 204 and writes exactly one audit row.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Delete.Url($"/api/admin/providers/ollama/ollama/pulls/{pullId}");
            s.StatusCodeShouldBe(204);
        });

        // Second cancel is idempotent (204) and writes zero duplicate audit rows.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Delete.Url($"/api/admin/providers/ollama/ollama/pulls/{pullId}");
            s.StatusCodeShouldBe(204);
        });

        // Listing pull history also works despite broken provider URL/key.
        var listRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url("/api/admin/providers/ollama/ollama/pulls");
            s.StatusCodeShouldBe(200);
        });
        listRes.ReadAsJson<List<OllamaModelPullView>>()!.Single().Status.ShouldBe(OllamaModelPullStatus.Cancelled);

        streamGate.TrySetResult();
        await handlerTask.WaitAsync(TimeSpan.FromSeconds(10));

        await using var q = store.QuerySession();
        var finalPull = await q.LoadAsync<OllamaModelPull>(pullId);
        finalPull!.Status.ShouldBe(OllamaModelPullStatus.Cancelled);

        var cancelAudits = await q.Query<OrgAudit>()
            .Where(a => a.OrgId == adminPerson.OrgId && a.Kind == OrgAuditKind.OllamaModelPullCancelled)
            .ToListAsync();
        cancelAudits.Count.ShouldBe(1);
    }

    [Fact]
    public async Task delete_model_handles_active_pull_409_not_found_404_upstream_502_and_success_audit()
    {
        var admin = await SetupAdminAsync();
        var adminPerson = await LoadPersonAsync(admin);
        await SeedProviderAsync(adminPerson.OrgId, "ollama");

        // Active pull for llama3.2:latest blocks deleting bare "llama3.2" via canonical Equivalence.
        await SeedPullAsync(adminPerson.OrgId, admin, "ollama", "llama3.2:latest", OllamaModelPullStatus.Running, f.Clock.GetUtcNow());
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Delete.Url("/api/admin/providers/ollama/ollama/models?model=llama3.2");
            s.StatusCodeShouldBe(409);
        });

        // Upstream 404 returns fixed RFC 404 body.
        f.Ollama.ServeDelete(HttpStatusCode.NotFound);
        var notFound = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Delete.Url("/api/admin/providers/ollama/ollama/models?model=absent-model");
            s.StatusCodeShouldBe(404);
        });
        using (var doc = JsonDocument.Parse(notFound.ReadAsText()))
        {
            doc.RootElement.GetProperty("title").GetString().ShouldBe("Not Found");
            doc.RootElement.GetProperty("status").GetInt32().ShouldBe(404);
        }

        // Upstream 500 returns 502.
        f.Ollama.ServeDelete(HttpStatusCode.InternalServerError, """{"error":"disk busy"}""");
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Delete.Url("/api/admin/providers/ollama/ollama/models?model=busy-model");
            s.StatusCodeShouldBe(502);
        });

        // Upstream 200 returns 204 and inserts OrgAuditKind.OllamaModelRemoved.
        f.Ollama.ServeDelete(HttpStatusCode.OK);
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Delete.Url("/api/admin/providers/ollama/ollama/models?model=unused-model");
            s.StatusCodeShouldBe(204);
        });

        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        await using var q = store.QuerySession();
        var audits = await q.Query<OrgAudit>()
            .Where(a => a.OrgId == adminPerson.OrgId && a.Kind == OrgAuditKind.OllamaModelRemoved)
            .ToListAsync();
        audits.Count.ShouldBe(1);
    }

    [Fact]
    public async Task delete_provider_cancels_active_ollama_pulls()
    {
        var admin = await SetupAdminAsync();
        var adminPerson = await LoadPersonAsync(admin);
        await SeedProviderAsync(adminPerson.OrgId, "ollama");
        var pull = await SeedPullAsync(adminPerson.OrgId, admin, "ollama", "llama3.2:latest", OllamaModelPullStatus.Running, f.Clock.GetUtcNow());
        var registry = f.Host.Services.GetRequiredService<OllamaPullCancellationRegistry>();
        using var activeCts = new CancellationTokenSource();
        using var registration = registry.Register(pull.Id, adminPerson.OrgId, "ollama", activeCts);

        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Delete.Url("/api/admin/providers/ollama");
            s.StatusCodeShouldBe(204);
        });

        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        await using var q = store.QuerySession();
        var cancelled = await q.LoadAsync<OllamaModelPull>(pull.Id);
        cancelled.ShouldNotBeNull();
        cancelled.Status.ShouldBe(OllamaModelPullStatus.Cancelled);
        cancelled.ActiveKey.ShouldBe(OllamaModelPull.TerminalActiveKey("ollama", "llama3.2:latest", pull.Id));

        activeCts.IsCancellationRequested.ShouldBeTrue();
        registry.IsCancelRequested(pull.Id).ShouldBeTrue();
    }

    [Fact]
    public async Task handler_separates_graceful_shutdown_rethrow_from_step_timeout_and_idle_timeout()
    {
        var admin = await SetupAdminAsync();
        var adminPerson = await LoadPersonAsync(admin);
        await SeedProviderAsync(adminPerson.OrgId, "ollama");

        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        var directory = f.Host.Services.GetRequiredService<ProviderDirectory>();
        var protector = f.Host.Services.GetRequiredService<ISecretProtector>();
        var cancellations = f.Host.Services.GetRequiredService<OllamaPullCancellationRegistry>();
        var resolver = f.Host.Services.GetRequiredService<IHostResolver>();
        var floor = f.Host.Services.GetRequiredService<GuardFloor>();

        // 1. Graceful ApplicationStopping leaves row active and rethrows for durable redelivery.
        var shutdownPull = await SeedPullAsync(adminPerson.OrgId, admin, "ollama", "shutdown-model:latest", OllamaModelPullStatus.Queued, f.Clock.GetUtcNow());
        using var stoppingCts = new CancellationTokenSource();
        var fakeLifetime = new TestHostLifetime(stoppingCts.Token);
        var shutdownClient = new ControlledOllamaClient(async (_, ct) =>
        {
            stoppingCts.Cancel();
            await Task.Delay(Timeout.Infinite, ct);
            return new OllamaPullResult(true);
        });

        await Should.ThrowAsync<OperationCanceledException>(() =>
            RunOllamaModelPullHandler.HandleAsync(
                new RunOllamaModelPull(shutdownPull.Id),
                store, directory, protector, shutdownClient, cancellations, resolver, floor, fakeLifetime, f.Clock,
                NullLogger<RunOllamaModelPull>.Instance, CancellationToken.None));

        await using (var q = store.QuerySession())
        {
            var row = await q.LoadAsync<OllamaModelPull>(shutdownPull.Id);
            row!.Status.ShouldBe(OllamaModelPullStatus.Running);
        }

        // 2. Step timeout (ct cancelled while ApplicationStopping is NOT cancelled) marks Failed.
        var stepPull = await SeedPullAsync(adminPerson.OrgId, admin, "ollama", "timeout-model:latest", OllamaModelPullStatus.Queued, f.Clock.GetUtcNow());
        using var stepCts = new CancellationTokenSource();
        var stepClient = new ControlledOllamaClient(async (_, ct) =>
        {
            stepCts.Cancel();
            await Task.Delay(Timeout.Infinite, ct);
            return new OllamaPullResult(true);
        });

        await RunOllamaModelPullHandler.HandleAsync(
            new RunOllamaModelPull(stepPull.Id),
            store, directory, protector, stepClient, cancellations, resolver, floor,
            f.Host.Services.GetRequiredService<IHostApplicationLifetime>(), f.Clock,
            NullLogger<RunOllamaModelPull>.Instance, stepCts.Token);

        await using (var q = store.QuerySession())
        {
            var row = await q.LoadAsync<OllamaModelPull>(stepPull.Id);
            row!.Status.ShouldBe(OllamaModelPullStatus.Failed);
            row.Error.ShouldBe("The model pull exceeded the 2-hour time limit.");
        }

        // 3. Per-line idle timeout marks Failed with the idle timeout message.
        var idlePull = await SeedPullAsync(adminPerson.OrgId, admin, "ollama", "idle-model:latest", OllamaModelPullStatus.Queued, f.Clock.GetUtcNow());
        var idleClient = new ControlledOllamaClient((_, _) => throw new OllamaStreamIdleTimeoutException());

        await RunOllamaModelPullHandler.HandleAsync(
            new RunOllamaModelPull(idlePull.Id),
            store, directory, protector, idleClient, cancellations, resolver, floor,
            f.Host.Services.GetRequiredService<IHostApplicationLifetime>(), f.Clock,
            NullLogger<RunOllamaModelPull>.Instance, CancellationToken.None);

        await using (var q = store.QuerySession())
        {
            var row = await q.LoadAsync<OllamaModelPull>(idlePull.Id);
            row!.Status.ShouldBe(OllamaModelPullStatus.Failed);
            row.Error.ShouldBe("The pull timed out after 5 minutes without progress from Ollama.");
        }
    }

    [Fact]
    public async Task handler_marks_unexpected_exception_failed_with_fixed_copy()
    {
        var admin = await SetupAdminAsync();
        var adminPerson = await LoadPersonAsync(admin);
        await SeedProviderAsync(adminPerson.OrgId, "ollama");

        var pull = await SeedPullAsync(adminPerson.OrgId, admin, "ollama", "boom:latest", OllamaModelPullStatus.Queued, f.Clock.GetUtcNow());
        var client = new ControlledOllamaClient((_, _) => throw new InvalidOperationException("super-secret-upstream-detail"));

        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        await RunOllamaModelPullHandler.HandleAsync(
            new RunOllamaModelPull(pull.Id),
            store,
            f.Host.Services.GetRequiredService<ProviderDirectory>(),
            f.Host.Services.GetRequiredService<ISecretProtector>(),
            client,
            f.Host.Services.GetRequiredService<OllamaPullCancellationRegistry>(),
            f.Host.Services.GetRequiredService<IHostResolver>(),
            f.Host.Services.GetRequiredService<GuardFloor>(),
            f.Host.Services.GetRequiredService<IHostApplicationLifetime>(),
            f.Clock,
            NullLogger<RunOllamaModelPull>.Instance,
            CancellationToken.None);

        await using var q = store.QuerySession();
        var row = await q.LoadAsync<OllamaModelPull>(pull.Id);
        row!.Status.ShouldBe(OllamaModelPullStatus.Failed);
        row.Error.ShouldBe("The model pull stopped due to an unexpected internal error.");
        row.ActiveKey.ShouldBe(OllamaModelPull.TerminalActiveKey("ollama", "boom:latest", pull.Id));
    }

    [Fact]
    public async Task handler_marks_startup_network_ineligible_provider_failed()
    {
        var admin = await SetupAdminAsync();
        var adminPerson = await LoadPersonAsync(admin);
        await SeedProviderAsync(adminPerson.OrgId, "ollama", baseUrl: "http://metadata.google.internal/v1");

        var pull = await SeedPullAsync(adminPerson.OrgId, admin, "ollama", "blocked:latest", OllamaModelPullStatus.Queued, f.Clock.GetUtcNow());
        var client = new ControlledOllamaClient((_, _) => throw new ShouldAssertException("Must not call PullModelAsync when ineligible"));

        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        await RunOllamaModelPullHandler.HandleAsync(
            new RunOllamaModelPull(pull.Id),
            store,
            f.Host.Services.GetRequiredService<ProviderDirectory>(),
            f.Host.Services.GetRequiredService<ISecretProtector>(),
            client,
            f.Host.Services.GetRequiredService<OllamaPullCancellationRegistry>(),
            f.Host.Services.GetRequiredService<IHostResolver>(),
            f.Host.Services.GetRequiredService<GuardFloor>(),
            f.Host.Services.GetRequiredService<IHostApplicationLifetime>(),
            f.Clock,
            NullLogger<RunOllamaModelPull>.Instance,
            CancellationToken.None);

        await using var q = store.QuerySession();
        var row = await q.LoadAsync<OllamaModelPull>(pull.Id);
        row!.Status.ShouldBe(OllamaModelPullStatus.Failed);
        row.Error.ShouldNotBeNullOrWhiteSpace();
        row.ActiveKey.ShouldBe(OllamaModelPull.TerminalActiveKey("ollama", "blocked:latest", pull.Id));
    }

    [Fact]
    public async Task handler_persists_succeeded_bytes_and_failed_rescrubbed_error()
    {
        var admin = await SetupAdminAsync();
        var adminPerson = await LoadPersonAsync(admin);
        var protector = f.Host.Services.GetRequiredService<ISecretProtector>();
        const string secretKey = "sk-ollama-secret-123456";
        await SeedProviderAsync(adminPerson.OrgId, "ollama", protectedKey: protector.Protect(secretKey));

        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        var directory = f.Host.Services.GetRequiredService<ProviderDirectory>();
        var cancellations = f.Host.Services.GetRequiredService<OllamaPullCancellationRegistry>();
        var resolver = f.Host.Services.GetRequiredService<IHostResolver>();
        var floor = f.Host.Services.GetRequiredService<GuardFloor>();
        var lifetime = f.Host.Services.GetRequiredService<IHostApplicationLifetime>();

        // Succeeded sets Percent=100, CompletedBytes=TotalBytes, and terminal ActiveKey.
        var okPull = await SeedPullAsync(adminPerson.OrgId, admin, "ollama", "ok-model:latest", OllamaModelPullStatus.Queued, f.Clock.GetUtcNow());
        var okClient = new ControlledOllamaClient(async (onProgress, ct) =>
        {
            await onProgress(new OllamaPullProgressUpdate("downloading sha256:aaa", "sha256:aaa", 750, 1000, 75), ct);
            return new OllamaPullResult(true);
        });

        await RunOllamaModelPullHandler.HandleAsync(
            new RunOllamaModelPull(okPull.Id),
            store, directory, protector, okClient, cancellations, resolver, floor, lifetime, f.Clock,
            NullLogger<RunOllamaModelPull>.Instance, CancellationToken.None);

        await using (var q = store.QuerySession())
        {
            var row = await q.LoadAsync<OllamaModelPull>(okPull.Id);
            row!.Status.ShouldBe(OllamaModelPullStatus.Succeeded);
            row.Percent.ShouldBe(100);
            row.TotalBytes.ShouldBe(1000);
            row.CompletedBytes.ShouldBe(1000);
            row.ActiveKey.ShouldBe(OllamaModelPull.TerminalActiveKey("ollama", "ok-model:latest", okPull.Id));
        }

        // Failed re-scrubs result.Error with provider.ApiKey.
        var failPull = await SeedPullAsync(adminPerson.OrgId, admin, "ollama", "fail-model:latest", OllamaModelPullStatus.Queued, f.Clock.GetUtcNow());
        var failClient = new ControlledOllamaClient((_, _) =>
            Task.FromResult(new OllamaPullResult(false, $"upstream rejected key {secretKey}")));

        await RunOllamaModelPullHandler.HandleAsync(
            new RunOllamaModelPull(failPull.Id),
            store, directory, protector, failClient, cancellations, resolver, floor, lifetime, f.Clock,
            NullLogger<RunOllamaModelPull>.Instance, CancellationToken.None);

        await using (var q = store.QuerySession())
        {
            var row = await q.LoadAsync<OllamaModelPull>(failPull.Id);
            row!.Status.ShouldBe(OllamaModelPullStatus.Failed);
            row.Error.ShouldNotBeNull();
            row.Error.ShouldNotContain(secretKey);
            row.Error.ShouldContain("[key]");
            row.ActiveKey.ShouldBe(OllamaModelPull.TerminalActiveKey("ollama", "fail-model:latest", failPull.Id));
        }
    }

    [Fact]
    public async Task http_cancel_queued_pull_before_handler_starts_prevents_execution()
    {
        var admin = await SetupAdminAsync();
        var adminPerson = await LoadPersonAsync(admin);
        await SeedProviderAsync(adminPerson.OrgId, "ollama");

        var queued = await SeedPullAsync(adminPerson.OrgId, admin, "ollama", "queued-cancel:latest", OllamaModelPullStatus.Queued, f.Clock.GetUtcNow());

        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Delete.Url($"/api/admin/providers/ollama/ollama/pulls/{queued.Id}");
            s.StatusCodeShouldBe(204);
        });

        var client = new ControlledOllamaClient((_, _) => throw new ShouldAssertException("Must not start cancelled pull"));
        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        await RunOllamaModelPullHandler.HandleAsync(
            new RunOllamaModelPull(queued.Id),
            store,
            f.Host.Services.GetRequiredService<ProviderDirectory>(),
            f.Host.Services.GetRequiredService<ISecretProtector>(),
            client,
            f.Host.Services.GetRequiredService<OllamaPullCancellationRegistry>(),
            f.Host.Services.GetRequiredService<IHostResolver>(),
            f.Host.Services.GetRequiredService<GuardFloor>(),
            f.Host.Services.GetRequiredService<IHostApplicationLifetime>(),
            f.Clock,
            NullLogger<RunOllamaModelPull>.Instance,
            CancellationToken.None);

        await using var q = store.QuerySession();
        var row = await q.LoadAsync<OllamaModelPull>(queued.Id);
        row!.Status.ShouldBe(OllamaModelPullStatus.Cancelled);

        var audits = await q.Query<OrgAudit>()
            .Where(a => a.OrgId == adminPerson.OrgId && a.Kind == OrgAuditKind.OllamaModelPullCancelled)
            .ToListAsync();
        audits.Count.ShouldBe(1);
    }

    [Fact]
    public async Task configured_provider_casing_is_consistent_across_start_list_and_delete()
    {
        var admin = await SetupAdminAsync();
        var adminPerson = await LoadPersonAsync(admin);
        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        var protector = f.Host.Services.GetRequiredService<ISecretProtector>();
        var resolver = f.Host.Services.GetRequiredService<IHostResolver>();
        var floor = f.Host.Services.GetRequiredService<GuardFloor>();
        var directory = new ProviderDirectory(
            new Dictionary<string, ProviderSettings>(StringComparer.OrdinalIgnoreCase)
            {
                ["Ollama"] = new(ProviderKinds.OpenAiCompatible, "http://localhost:11434/v1", null),
            },
            store,
            protector);

        // Start with mixed-case route "Ollama".
        await using (var startSession = store.LightweightSession())
        {
            var startLoad = await StartOllamaModelPullEndpoint.LoadAsync(
                "Ollama",
                new StartOllamaModelPullRequest("llama3.2"),
                adminPerson,
                startSession,
                directory,
                protector,
                resolver,
                floor,
                f.Clock,
                CancellationToken.None);
            startLoad.Problem.ShouldBeNull();
            var (accepted, ops, _) = StartOllamaModelPullEndpoint.Post(new StartOllamaModelPullRequest("llama3.2"), startLoad, adminPerson, f.Clock);
            accepted.Provider.ShouldBe("ollama");
            foreach (var op in ops)
                op.Execute(startSession);
            await startSession.SaveChangesAsync();
        }

        // List with lowercase route "ollama" finds the pull.
        await using (var querySession = store.QuerySession())
        {
            var listLoad = await ListOllamaModelPullsEndpoint.LoadAsync(
                "ollama",
                adminPerson,
                querySession,
                directory,
                protector,
                CancellationToken.None);
            listLoad.Problem.ShouldBeNull();
            var views = ListOllamaModelPullsEndpoint.Get(listLoad);
            views.Count.ShouldBe(1);
            views[0].Provider.ShouldBe("ollama");
        }

        // Delete with lowercase route "ollama" sees the active pull and refuses with 409.
        var (deleteProblem, deleteReady) = await DeleteOllamaModelEndpoint.LoadAsync(
            "ollama",
            "llama3.2:latest",
            adminPerson,
            store,
            directory,
            protector,
            f.Host.Services.GetRequiredService<IOllamaAdminClient>(),
            resolver,
            floor,
            f.Clock,
            CancellationToken.None);
        deleteReady.ShouldBeNull();
        deleteProblem.Status.ShouldBe(409);
    }

    private async Task WaitForPullsToSettleAsync(Guid orgId)
    {
        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            await using var q = store.QuerySession();
            var active = await q.Query<OllamaModelPull>()
                .Where(p => p.OrgId == orgId && (p.Status == OllamaModelPullStatus.Queued || p.Status == OllamaModelPullStatus.Running))
                .CountAsync();
            if (active == 0)
                return;
            await Task.Delay(50);
        }
    }

    private sealed class ControlledOllamaClient(
        Func<Func<OllamaPullProgressUpdate, CancellationToken, Task>, CancellationToken, Task<OllamaPullResult>> pull)
        : IOllamaAdminClient
    {
        public Task<OllamaCatalogResult> ListModelsAsync(Uri ollamaBaseUri, string? apiKey, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<OllamaPullResult> PullModelAsync(
            Uri ollamaBaseUri,
            string? apiKey,
            string canonicalModel,
            Func<OllamaPullProgressUpdate, CancellationToken, Task> onProgress,
            CancellationToken ct) =>
            pull(onProgress, ct);

        public Task<OllamaDeleteResult> DeleteModelAsync(Uri ollamaBaseUri, string? apiKey, string submittedModel, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class TestHostLifetime(CancellationToken stopping) : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => stopping;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }
}
