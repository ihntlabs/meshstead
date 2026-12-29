using System.Security.Cryptography;
using System.Text;
using Meshstead.Knowledge;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Web.Knowledge;
using Microsoft.Extensions.Configuration;
using Wolverine.Tracking;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Meshstead.Web.Tests;

[Collection("meshstead")]
public class KnowledgeSyncTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static string CreateTempDir(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"meshstead-knsync-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class RecordingEmbedDispatcher : IKnowledgeEmbeddingDispatcher
    {
        public List<(Guid OrgId, Guid CollectionId, Guid DocumentId, string ContentHash)> Dispatched { get; } = [];

        public ValueTask DispatchEmbedAsync(Guid orgId, Guid collectionId, Guid documentId, string contentHash, CancellationToken ct)
        {
            Dispatched.Add((orgId, collectionId, documentId, contentHash));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class AllowFileAndHttpValidator : IKnowledgeGitUrlValidator
    {
        public Task<GitUrlValidationResult> ValidateAsync(Guid orgId, string? gitRepoUrl, CancellationToken ct) =>
            Task.FromResult(new GitUrlValidationResult(!string.IsNullOrWhiteSpace(gitRepoUrl), null));
    }

    [Fact]
    public async Task directory_sync_parses_obsidian_vault_ignores_globs_propagates_deltas_and_blocks_escapes()
    {
        var fam = await f.FamilyAsync();
        var orgId = await f.OrgOfAsync(fam.Jeff);

        var allowedRoot = CreateTempDir("allowed");
        var outsideRoot = CreateTempDir("outside");
        var vaultDir = Path.Combine(allowedRoot, "vault");
        Directory.CreateDirectory(vaultDir);
        Directory.CreateDirectory(Path.Combine(vaultDir, ".obsidian"));
        Directory.CreateDirectory(Path.Combine(vaultDir, "notes"));

        try
        {
            await File.WriteAllTextAsync(Path.Combine(vaultDir, ".obsidian", "workspace.md"), "# Internal\nIgnored");
            await File.WriteAllTextAsync(Path.Combine(outsideRoot, "secret.md"), "# Secret\nOutside root");

            var note1Path = Path.Combine(vaultDir, "notes", "arch.md");
            await File.WriteAllTextAsync(note1Path, """
                ---
                title: Architecture Overview
                tags: [architecture, core]
                aliases: [Arch]
                ---
                # Ignored H1
                See [[Database Design|DB]] and #infra for details.
                """);

            // Symlink inside vault pointing outside AllowedSourceRoots
            var escapingSymlink = Path.Combine(vaultDir, "notes", "escape.md");
            File.CreateSymbolicLink(escapingSymlink, Path.Combine(outsideRoot, "secret.md"));

            var colId = Guid.NewGuid();
            await using (var s = f.Host.DocumentStore().LightweightSession())
            {
                KnowledgeStore.StoreCollection(s, new KnowledgeCollection
                {
                    Id = colId,
                    OrgId = orgId,
                    Slug = "obsidian-vault",
                    Name = "Obsidian Vault",
                    ScopeKind = KnowledgeScopeKind.Org,
                    Source = new KnowledgeSourceConfig
                    {
                        Kind = KnowledgeSourceKind.Directory,
                        DirectoryPath = vaultDir,
                    },
                    CreatedBy = fam.Jeff,
                    CreatedAt = f.Clock.GetUtcNow(),
                    UpdatedAt = f.Clock.GetUtcNow(),
                });
                await s.SaveChangesAsync();
            }

            // Empty AllowedSourceRoots must fail closed with clear admin message
            var emptyOpts = Options.Create(new KnowledgeSyncOptions { AllowedSourceRoots = [] });
            emptyOpts.Value.TryValidateDirectoryPath(vaultDir, out _, out var emptyErr).ShouldBeFalse();
            emptyErr.ShouldNotBeNullOrWhiteSpace();
            emptyErr.ShouldContain("AllowedSourceRoots");

            // Outside AllowedSourceRoots must be rejected
            var syncOpts = Options.Create(new KnowledgeSyncOptions { AllowedSourceRoots = [allowedRoot] });
            syncOpts.Value.TryValidateDirectoryPath(outsideRoot, out _, out var outsideErr).ShouldBeFalse();
            outsideErr.ShouldNotBeNullOrWhiteSpace();

            var embedder = new RecordingEmbedDispatcher();
            var syncer = new DirectoryKnowledgeSyncer(syncOpts, f.Clock, embedder);

            // 1. Initial sync
            await using (var s = f.Host.DocumentStore().LightweightSession())
            {
                var store = new KnowledgeStore(s);
                var col = (await store.GetCollectionAsync(orgId, colId, CancellationToken.None))!;
                var res = await syncer.SyncAsync(s, store, col, CancellationToken.None);

                res.Upserted.ShouldBe(1);
                res.Unchanged.ShouldBe(0);
                res.Deleted.ShouldBe(0);
                res.Errors.ShouldBeEmpty();
            }

            embedder.Dispatched.Count.ShouldBe(1);

            await using (var scope = f.Host.Services.CreateAsyncScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<KnowledgeStore>();
                var docs = await store.ListAllDocumentsInCollectionAsync(orgId, colId, CancellationToken.None);
                docs.Count.ShouldBe(1);
                var doc = docs[0];
                doc.Path.ShouldBe("notes/arch.md");
                doc.Title.ShouldBe("Architecture Overview");
                doc.Tags.ShouldContain("architecture");
                doc.Tags.ShouldContain("core");
                doc.Tags.ShouldContain("infra");
                doc.Aliases.ShouldContain("Arch");
                doc.Links.ShouldContain("Database Design");
            }

            // 2. Incremental no-op
            embedder.Dispatched.Clear();
            await using (var s = f.Host.DocumentStore().LightweightSession())
            {
                var store = new KnowledgeStore(s);
                var col = (await store.GetCollectionAsync(orgId, colId, CancellationToken.None))!;
                var res = await syncer.SyncAsync(s, store, col, CancellationToken.None);

                res.Upserted.ShouldBe(0);
                res.Unchanged.ShouldBe(1);
                res.Deleted.ShouldBe(0);
            }
            embedder.Dispatched.ShouldBeEmpty();

            // 3. Edit propagation + new file
            await File.WriteAllTextAsync(note1Path, "# Updated\nNew architecture body.");
            await File.WriteAllTextAsync(Path.Combine(vaultDir, "readme.txt"), "Plain text note");
            await using (var s = f.Host.DocumentStore().LightweightSession())
            {
                var store = new KnowledgeStore(s);
                var col = (await store.GetCollectionAsync(orgId, colId, CancellationToken.None))!;
                var res = await syncer.SyncAsync(s, store, col, CancellationToken.None);

                res.Upserted.ShouldBe(2);
                res.Unchanged.ShouldBe(0);
                res.Deleted.ShouldBe(0);
            }

            // 4. Delete propagation
            File.Delete(note1Path);
            await using (var s = f.Host.DocumentStore().LightweightSession())
            {
                var store = new KnowledgeStore(s);
                var col = (await store.GetCollectionAsync(orgId, colId, CancellationToken.None))!;
                var res = await syncer.SyncAsync(s, store, col, CancellationToken.None);

                res.Upserted.ShouldBe(0);
                res.Unchanged.ShouldBe(1);
                res.Deleted.ShouldBe(1);
            }

            // 5. Inbox writeback
            await using (var scope = f.Host.Services.CreateAsyncScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<KnowledgeStore>();
                var col = (await store.GetCollectionAsync(orgId, colId, CancellationToken.None))!;
                col.Source.WritebackSubfolder = "Inbox";

                var gitSyncer = new GitKnowledgeSyncer(
                    syncOpts,
                    scope.ServiceProvider.GetRequiredService<IConfiguration>(),
                    scope.ServiceProvider.GetRequiredService<ISecretProtector>(),
                    new AllowFileAndHttpValidator(),
                    f.Clock);

                var wb = new KnowledgeWritebackService(
                    syncOpts,
                    gitSyncer,
                    scope.ServiceProvider.GetRequiredService<ISecretProtector>(),
                    new AllowFileAndHttpValidator());

                var inboxDoc = new KnowledgeDocument
                {
                    Path = "Inbox/agent-note.md",
                    Content = "# Agent Note\nCaptured from chat.",
                };
                var wbRes = await wb.TryWritebackAsync(col, inboxDoc, CancellationToken.None);
                wbRes.Attempted.ShouldBeTrue();
                wbRes.Succeeded.ShouldBeTrue();

                var writtenPath = Path.Combine(vaultDir, "Inbox", "agent-note.md");
                File.Exists(writtenPath).ShouldBeTrue();
                (await File.ReadAllTextAsync(writtenPath)).ShouldBe("# Agent Note\nCaptured from chat.");

                // Non-Inbox path is not written back
                var otherRes = await wb.TryWritebackAsync(col, new KnowledgeDocument { Path = "notes/other.md", Content = "x" }, CancellationToken.None);
                otherRes.Attempted.ShouldBeFalse();
                otherRes.Succeeded.ShouldBeTrue();
            }
        }
        finally
        {
            if (Directory.Exists(allowedRoot)) Directory.Delete(allowedRoot, recursive: true);
            if (Directory.Exists(outsideRoot)) Directory.Delete(outsideRoot, recursive: true);
        }
    }

    [Fact]
    public async Task git_sync_clones_branch_scans_prefix_pulls_deltas_deletes_and_writes_back_inbox()
    {
        var fam = await f.FamilyAsync();
        var orgId = await f.OrgOfAsync(fam.Jeff);

        var workRoot = CreateTempDir("git-work");
        var bareRepo = Path.Combine(workRoot, "bare.git");
        var seedRepo = Path.Combine(workRoot, "seed");
        var dataDir = Path.Combine(workRoot, "data");
        Directory.CreateDirectory(bareRepo);
        Directory.CreateDirectory(seedRepo);
        Directory.CreateDirectory(dataDir);

        try
        {
            // Initialize bare repo + seed commit on branch 'docs'
            (await GitKnowledgeSyncer.RunGitAsync(bareRepo, null, ["init", "--bare"], CancellationToken.None)).ExitCode.ShouldBe(0);
            (await GitKnowledgeSyncer.RunGitAsync(seedRepo, null, ["init", "-b", "docs"], CancellationToken.None)).ExitCode.ShouldBe(0);
            (await GitKnowledgeSyncer.RunGitAsync(seedRepo, null, ["remote", "add", "origin", bareRepo], CancellationToken.None)).ExitCode.ShouldBe(0);

            Directory.CreateDirectory(Path.Combine(seedRepo, "kb", "guides"));
            await File.WriteAllTextAsync(Path.Combine(seedRepo, "README.md"), "# Root README (outside prefix)");
            await File.WriteAllTextAsync(Path.Combine(seedRepo, "kb", "guides", "intro.md"), "# Intro\nHello Git KB");

            (await GitKnowledgeSyncer.RunGitAsync(seedRepo, null, ["add", "."], CancellationToken.None)).ExitCode.ShouldBe(0);
            (await GitKnowledgeSyncer.RunGitAsync(seedRepo, null, ["-c", "user.name=Test", "-c", "user.email=test@local", "commit", "-m", "init"], CancellationToken.None)).ExitCode.ShouldBe(0);
            (await GitKnowledgeSyncer.RunGitAsync(seedRepo, null, ["push", "-u", "origin", "docs"], CancellationToken.None)).ExitCode.ShouldBe(0);

            var colId = Guid.NewGuid();
            await using (var s = f.Host.DocumentStore().LightweightSession())
            {
                KnowledgeStore.StoreCollection(s, new KnowledgeCollection
                {
                    Id = colId,
                    OrgId = orgId,
                    Slug = "git-kb",
                    Name = "Git KB",
                    ScopeKind = KnowledgeScopeKind.Org,
                    Source = new KnowledgeSourceConfig
                    {
                        Kind = KnowledgeSourceKind.Git,
                        GitRepoUrl = new Uri(bareRepo).AbsoluteUri,
                        GitBranch = "docs",
                        PathPrefix = "kb",
                        WritebackSubfolder = "Inbox",
                    },
                    CreatedBy = fam.Jeff,
                    CreatedAt = f.Clock.GetUtcNow(),
                    UpdatedAt = f.Clock.GetUtcNow(),
                });
                await s.SaveChangesAsync();
            }

            var testConfig = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Meshstead:DataDir"] = dataDir })
                .Build();

            await using var scope = f.Host.Services.CreateAsyncScope();
            var protector = scope.ServiceProvider.GetRequiredService<ISecretProtector>();
            var opts = Options.Create(new KnowledgeSyncOptions());
            var embedder = new RecordingEmbedDispatcher();
            var syncer = new GitKnowledgeSyncer(opts, testConfig, protector, new AllowFileAndHttpValidator(), f.Clock, embedder);

            // 1. Initial clone + PathPrefix scan
            await using (var s = f.Host.DocumentStore().LightweightSession())
            {
                var store = new KnowledgeStore(s);
                var col = (await store.GetCollectionAsync(orgId, colId, CancellationToken.None))!;
                var res = await syncer.SyncAsync(s, store, col, CancellationToken.None);

                res.Upserted.ShouldBe(1);
                res.Deleted.ShouldBe(0);
                res.Errors.ShouldBeEmpty();
            }

            await using (var readScope = f.Host.Services.CreateAsyncScope())
            {
                var store = readScope.ServiceProvider.GetRequiredService<KnowledgeStore>();
                var docs = await store.ListAllDocumentsInCollectionAsync(orgId, colId, CancellationToken.None);
                docs.Count.ShouldBe(1);
                docs[0].Path.ShouldBe("guides/intro.md");
            }

            // 2. Push a new file & delete intro.md in seedRepo -> delta pull + delete propagation
            File.Delete(Path.Combine(seedRepo, "kb", "guides", "intro.md"));
            await File.WriteAllTextAsync(Path.Combine(seedRepo, "kb", "guides", "v2.md"), "# V2\nUpdated");
            (await GitKnowledgeSyncer.RunGitAsync(seedRepo, null, ["add", "-A"], CancellationToken.None)).ExitCode.ShouldBe(0);
            (await GitKnowledgeSyncer.RunGitAsync(seedRepo, null, ["-c", "user.name=Test", "-c", "user.email=test@local", "commit", "-m", "update"], CancellationToken.None)).ExitCode.ShouldBe(0);
            (await GitKnowledgeSyncer.RunGitAsync(seedRepo, null, ["push", "origin", "docs"], CancellationToken.None)).ExitCode.ShouldBe(0);

            await using (var s = f.Host.DocumentStore().LightweightSession())
            {
                var store = new KnowledgeStore(s);
                var col = (await store.GetCollectionAsync(orgId, colId, CancellationToken.None))!;
                var res = await syncer.SyncAsync(s, store, col, CancellationToken.None);

                res.Upserted.ShouldBe(1);
                res.Deleted.ShouldBe(1);
                res.Errors.ShouldBeEmpty();
            }

            // 3. Inbox writeback commits & pushes to bare repo
            await using (var wbScope = f.Host.Services.CreateAsyncScope())
            {
                var store = wbScope.ServiceProvider.GetRequiredService<KnowledgeStore>();
                var col = (await store.GetCollectionAsync(orgId, colId, CancellationToken.None))!;
                var wb = new KnowledgeWritebackService(opts, syncer, protector, new AllowFileAndHttpValidator());

                var wbRes = await wb.TryWritebackAsync(col, new KnowledgeDocument
                {
                    Path = "Inbox/summary.md",
                    Content = "# Summary\nPushed by Meshstead.",
                }, CancellationToken.None);

                wbRes.Attempted.ShouldBeTrue();
                wbRes.Succeeded.ShouldBeTrue();
            }

            // Verify commit landed in bareRepo by pulling into seedRepo
            (await GitKnowledgeSyncer.RunGitAsync(seedRepo, null, ["pull", "--ff-only", "origin", "docs"], CancellationToken.None)).ExitCode.ShouldBe(0);
            var pushedFile = Path.Combine(seedRepo, "kb", "Inbox", "summary.md");
            File.Exists(pushedFile).ShouldBeTrue();
            (await File.ReadAllTextAsync(pushedFile)).ShouldBe("# Summary\nPushed by Meshstead.");
        }
        finally
        {
            if (Directory.Exists(workRoot)) Directory.Delete(workRoot, recursive: true);
        }
    }

    [Fact]
    public async Task git_url_validator_blocks_ssrf_and_allows_pinned_internal_destination()
    {
        var fam = await f.FamilyAsync();
        var orgId = await f.OrgOfAsync(fam.Jeff);

        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Store(new InternalDestination
            {
                Id = Guid.NewGuid(),
                OrgId = orgId,
                Host = "192.168.50.10",
                Port = 3000,
                Addresses = ["192.168.50.10"],
                AllowedBy = fam.Jeff,
                AllowedAt = f.Clock.GetUtcNow(),
            });
            await s.SaveChangesAsync();
        }

        await using var scope = f.Host.Services.CreateAsyncScope();
        var validator = scope.ServiceProvider.GetRequiredService<IKnowledgeGitUrlValidator>();

        (await validator.ValidateAsync(orgId, "file:///etc/passwd", CancellationToken.None)).Allowed.ShouldBeFalse();
        (await validator.ValidateAsync(orgId, "http://127.0.0.1/repo.git", CancellationToken.None)).Allowed.ShouldBeFalse();
        (await validator.ValidateAsync(orgId, "http://169.254.169.254/latest/meta-data", CancellationToken.None)).Allowed.ShouldBeFalse();
        (await validator.ValidateAsync(orgId, "http://192.168.50.99:3000/org/repo.git", CancellationToken.None)).Allowed.ShouldBeFalse();
        (await validator.ValidateAsync(orgId, "https://user:pass@github.com/org/repo.git", CancellationToken.None)).Allowed.ShouldBeFalse();

        // Pinned LAN Gitea/Forgejo is allowed
        (await validator.ValidateAsync(orgId, "http://192.168.50.10:3000/org/repo.git", CancellationToken.None)).Allowed.ShouldBeTrue();
        // Public IP is allowed
        (await validator.ValidateAsync(orgId, "https://93.184.216.34/org/repo.git", CancellationToken.None)).Allowed.ShouldBeTrue();
    }

    [Fact]
    public async Task source_endpoints_and_webhooks_enforce_auth_and_verify_secrets()
    {
        var fam = await f.FamilyAsync();
        var orgId = await f.OrgOfAsync(fam.Jeff);

        var colId = Guid.NewGuid();
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            KnowledgeStore.StoreCollection(s, new KnowledgeCollection
            {
                Id = colId,
                OrgId = orgId,
                Slug = "endpoint-test",
                Name = "Endpoint Test",
                ScopeKind = KnowledgeScopeKind.Org,
                CreatedBy = fam.Jeff,
                CreatedAt = f.Clock.GetUtcNow(),
                UpdatedAt = f.Clock.GetUtcNow(),
            });
            await s.SaveChangesAsync();
        }

        // Empty AllowedSourceRoots rejects directory source via PUT
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                kind = "directory",
                directoryPath = "/tmp/some-vault",
                syncIntervalMinutes = 15,
            }).ToUrl($"/api/knowledge/collections/{colId}/source");
            s.StatusCodeShouldBe(400);
        });

        var tempAllowed = CreateTempDir("endpoint-vault");
        await File.WriteAllTextAsync(Path.Combine(tempAllowed, "hello.md"), "# Hello\nFrom endpoint");

        var syncOpts = f.Host.Services.GetRequiredService<IOptions<KnowledgeSyncOptions>>();
        syncOpts.Value.AllowedSourceRoots.Add(tempAllowed);
        try
        {
            // Configure directory source + rotate webhook secret + seal auth token
            var putRes = await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Put.Json(new
                {
                    kind = "directory",
                    directoryPath = tempAllowed,
                    authToken = "ghp_superSecretToken1234",
                    rotateWebhookSecret = true,
                    syncIntervalMinutes = 10,
                    writebackSubfolder = "Inbox",
                }).ToUrl($"/api/knowledge/collections/{colId}/source");
                s.StatusCodeShouldBe(200);
            });

            var putBody = putRes.ReadAsJson<UpdateKnowledgeSourceResponse>();
            putBody.ShouldNotBeNull();
            putBody.Source.Kind.ShouldBe("directory");
            putBody.Source.HasAuthToken.ShouldBeTrue();
            putBody.Source.AuthTokenLast4.ShouldBe("1234");
            putBody.Source.HasWebhookSecret.ShouldBeTrue();
            putBody.WebhookSecret.ShouldNotBeNullOrWhiteSpace();
            var secret = putBody.WebhookSecret!;

            // KnowledgeSourceKnownSecrets exposes the sealed PAT
            var known = f.Host.Services.GetServices<IKnownSecrets>().OfType<KnowledgeSourceKnownSecrets>().Single();
            var listed = await known.ListAsync(CancellationToken.None);
            listed.ShouldContain("ghp_superSecretToken1234");

            // Invalid webhook secret -> 401
            await f.Host.Scenario(s =>
            {
                s.Post.Json(new { ref_name = "main" }).ToUrl($"/api/knowledge/webhooks/{colId}");
                s.WithRequestHeader("X-Meshstead-Webhook-Secret", "wrong-secret");
                s.StatusCodeShouldBe(401);
            });

            // Valid X-Meshstead-Webhook-Secret -> 202 Accepted and queues SyncKnowledgeCollection
            await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
                .ExecuteAndWaitAsync((Func<Wolverine.IMessageContext, Task>)(_ => f.Host.Scenario(s =>
                {
                    s.Post.Json(new { event_type = "sync" }).ToUrl($"/api/knowledge/webhooks/{colId}");
                    s.WithRequestHeader("X-Meshstead-Webhook-Secret", secret);
                    s.StatusCodeShouldBe(202);
                })));

            // Valid GitHub X-Hub-Signature-256 -> 202 Accepted and queues SyncKnowledgeCollection
            var payload = "{\"ref\":\"refs/heads/main\"}";
            var sigHex = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(payload)));
            await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
                .ExecuteAndWaitAsync((Func<Wolverine.IMessageContext, Task>)(_ => f.Host.Scenario(s =>
                {
                    s.Post.Text(payload).ContentType("application/json").ToUrl($"/api/knowledge/webhooks/{colId}");
                    s.WithRequestHeader("X-Hub-Signature-256", $"sha256={sigHex}");
                    s.StatusCodeShouldBe(202);
                })));

            // Oversized webhook body (>256 KiB) -> 413 Payload Too Large
            var oversizedPayload = new string('x', KnowledgeWebhookEndpoint.MaxWebhookBodyBytes + 64);
            await f.Host.Scenario(s =>
            {
                s.Post.Text(oversizedPayload).ContentType("application/json").ToUrl($"/api/knowledge/webhooks/{colId}");
                s.WithRequestHeader("X-Meshstead-Webhook-Secret", secret);
                s.StatusCodeShouldBe(413);
            });

            // Manual POST /api/knowledge/collections/{id}/sync -> 200 (confirms hello.md was synced by the queued webhook)
            var manualRes = await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Url($"/api/knowledge/collections/{colId}/sync");
                s.StatusCodeShouldBe(200);
            });
            var manualBody = manualRes.ReadAsJson<TriggerKnowledgeSyncResponse>();
            manualBody.ShouldNotBeNull();
            manualBody.Unchanged.ShouldBe(1);
        }
        finally
        {
            syncOpts.Value.AllowedSourceRoots.Remove(tempAllowed);
            if (Directory.Exists(tempAllowed)) Directory.Delete(tempAllowed, recursive: true);
        }
    }
}
