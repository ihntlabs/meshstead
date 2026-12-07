using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;
using Meshstead.Knowledge;
using Meshstead.Orgs;
using Meshstead.Web.Knowledge;

namespace Meshstead.Web.Tests;

[Collection("meshstead")]
public class KnowledgeApiTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task collection_crud_and_scope_authorization_work_end_to_end()
    {
        var fam = await f.FamilyAsync(); // Jeff = Admin, Amanda = Member
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var manager = (await f.AddPersonAsync(fam.Jeff, "Manager")).PersonId;

        var groupId = Guid.NewGuid();
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Store(new OrgGroup
            {
                Id = groupId,
                OrgId = orgId,
                Name = "Engineering",
                Slug = "engineering",
                Members = [fam.Amanda, manager],
                Managers = [manager],
                CreatedAt = f.Clock.GetUtcNow(),
                UpdatedAt = f.Clock.GetUtcNow(),
            });
            await s.SaveChangesAsync();
        }

        // Member cannot create Org collection -> 403
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Json(new { name = "Org Docs", scopeKind = "Org" }).ToUrl("/api/knowledge/collections");
            s.StatusCodeShouldBe(403);
        });

        // Admin creates Org collection -> 201
        var orgRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { name = "Company Handbook", description = "All hands", scopeKind = "Org" })
                .ToUrl("/api/knowledge/collections");
            s.StatusCodeShouldBe(201);
        });
        var orgCol = orgRes.ReadAsJson<KnowledgeCollectionView>();
        orgCol.Slug.ShouldBe("company-handbook");
        orgCol.CanManage.ShouldBeTrue();
        orgCol.Source.Kind.ShouldBe("manual");

        // Group manager creates Group collection -> 201
        var grpRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(manager);
            s.Post.Json(new { name = "Eng Notes", scopeKind = "Group", groupIds = new[] { groupId } })
                .ToUrl("/api/knowledge/collections");
            s.StatusCodeShouldBe(201);
        });
        var grpCol = grpRes.ReadAsJson<KnowledgeCollectionView>();
        grpCol.ScopeKind.ShouldBe(KnowledgeScopeKind.Group);

        // Member creates Personal collection -> 201
        var personalRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Json(new { name = "Amanda Scratch", scopeKind = "Personal" })
                .ToUrl("/api/knowledge/collections");
            s.StatusCodeShouldBe(201);
        });
        var personalCol = personalRes.ReadAsJson<KnowledgeCollectionView>();
        personalCol.ScopeKind.ShouldBe(KnowledgeScopeKind.Personal);

        // Admin lists collections: sees Org + Group, does NOT see Amanda's Personal
        var adminList = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/knowledge/collections");
            s.StatusCodeShouldBe(200);
        })).ReadAsJson<List<KnowledgeCollectionView>>();
        adminList.Select(c => c.Id).ShouldContain(orgCol.Id);
        adminList.Select(c => c.Id).ShouldContain(grpCol.Id);
        adminList.Select(c => c.Id).ShouldNotContain(personalCol.Id);

        // Amanda lists collections: sees Org (canManage=false), Group (canManage=false), Personal (canManage=true)
        var memberList = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url("/api/knowledge/collections");
            s.StatusCodeShouldBe(200);
        })).ReadAsJson<List<KnowledgeCollectionView>>();
        memberList.Single(c => c.Id == orgCol.Id).CanManage.ShouldBeFalse();
        memberList.Single(c => c.Id == grpCol.Id).CanManage.ShouldBeFalse();
        memberList.Single(c => c.Id == personalCol.Id).CanManage.ShouldBeTrue();

        // Amanda cannot update or delete Org collection -> 403
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Put.Json(new { name = "Hacked" }).ToUrl($"/api/knowledge/collections/{orgCol.Id}");
            s.StatusCodeShouldBe(403);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Delete.Url($"/api/knowledge/collections/{orgCol.Id}");
            s.StatusCodeShouldBe(403);
        });

        // Admin updates and deletes Org collection
        var updated = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { name = "Updated Handbook", description = "v2" })
                .ToUrl($"/api/knowledge/collections/{orgCol.Id}");
            s.StatusCodeShouldBe(200);
        })).ReadAsJson<KnowledgeCollectionView>();
        updated.Name.ShouldBe("Updated Handbook");

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Delete.Url($"/api/knowledge/collections/{orgCol.Id}");
            s.StatusCodeShouldBe(204);
        });
    }

    [Fact]
    public async Task documents_upload_zip_delta_sync_and_search_work()
    {
        var fam = await f.FamilyAsync();
        var col = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { name = "Vault", scopeKind = "Org" }).ToUrl("/api/knowledge/collections");
            s.StatusCodeShouldBe(201);
        })).ReadAsJson<KnowledgeCollectionView>();

        // 1. Upsert Obsidian markdown document
        var md = """
            ---
            title: Architecture Overview
            tags: [architecture, backend]
            aliases: [Arch]
            ---
            # System Design
            We use [[Event Sourcing]] and #marten for persistence.
            """;
        var doc = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { path = "docs/arch.md", content = md })
                .ToUrl($"/api/knowledge/collections/{col.Id}/documents");
            s.StatusCodeShouldBe(200);
        })).ReadAsJson<KnowledgeDocumentDetailView>();
        doc.Title.ShouldBe("Architecture Overview");
        doc.Tags.ShouldContain("architecture");
        doc.Tags.ShouldContain("marten");
        doc.Aliases.ShouldContain("Arch");
        doc.Links.ShouldContain("Event Sourcing");

        // 2. List with prefix & tag filters
        var byTag = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url($"/api/knowledge/collections/{col.Id}/documents?prefix=docs/&tag=marten");
            s.StatusCodeShouldBe(200);
        })).ReadAsJson<List<KnowledgeDocumentSummaryView>>();
        byTag.Count.ShouldBe(1);
        byTag[0].Path.ShouldBe("docs/arch.md");

        // 3. Get content
        var fetched = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url($"/api/knowledge/collections/{col.Id}/documents/content?path=docs/arch.md");
            s.StatusCodeShouldBe(200);
        })).ReadAsJson<KnowledgeDocumentDetailView>();
        fetched.ContentHash.ShouldBe(doc.ContentHash);

        // 4. Multipart ZIP upload with zip-slip entry and .obsidian ignored entry
        byte[] zipBytes;
        using (var ms = new MemoryStream())
        {
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                AddZipEntry(zip, "notes/deploy.md", "# Deploy\nZero-downtime rolling deploy.");
                AddZipEntry(zip, ".obsidian/workspace.json", "{}");
                AddZipEntry(zip, "../evil.md", "should be rejected");
            }
            zipBytes = ms.ToArray();
        }

        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(zipBytes);
        fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse("application/zip");
        form.Add(fileContent, "files", "vault.zip");

        var uploadHttpRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.MultipartFormData(form).ToUrl($"/api/knowledge/collections/{col.Id}/upload");
            s.StatusCodeShouldBe(200);
        });
        var uploadResult = uploadHttpRes.ReadAsJson<KnowledgeUploadResult>();
        uploadResult.Uploaded.ShouldBe(1);
        uploadResult.Documents.Single().Path.ShouldBe("notes/deploy.md");
        uploadResult.Errors.ShouldContain(e => e.Contains("evil.md"));

        // 5. Delta-push plan + apply
        var plan = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new
            {
                files = new[]
                {
                    new { path = "docs/arch.md", sha256 = doc.ContentHash }, // unchanged
                    new { path = "notes/new.md", sha256 = "0000" }, // new
                },
                deleteMissing = true,
            }).ToUrl($"/api/knowledge/collections/{col.Id}/sync/plan");
            s.StatusCodeShouldBe(200);
        })).ReadAsJson<DeltaSyncPlanResponse>();
        plan.UnchangedCount.ShouldBe(1);
        plan.UploadPaths.ShouldBe(["notes/new.md"]);
        plan.DeletePaths.ShouldBe(["notes/deploy.md"]);

        var apply = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new
            {
                upserts = new[] { new { path = "notes/new.md", content = "# Runbook\nRestart the worker pod." } },
                deletes = new[] { "notes/deploy.md" },
            }).ToUrl($"/api/knowledge/collections/{col.Id}/sync/apply");
            s.StatusCodeShouldBe(200);
        })).ReadAsJson<DeltaSyncApplyResponse>();
        apply.Upserted.ShouldBe(1);
        apply.Deleted.ShouldBe(1);
        apply.QueuedEmbeddings.ShouldBe(1);

        // 6. Search
        var search = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Json(new { query = "worker pod" }).ToUrl($"/api/knowledge/collections/{col.Id}/search");
            s.StatusCodeShouldBe(200);
        })).ReadAsJson<KnowledgeSearchResponse>();
        search.Results.ShouldNotBeEmpty();
        search.Results[0].DocumentPath.ShouldBe("notes/new.md");

        // 7. Re-embed
        var reembed = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/knowledge/collections/{col.Id}/reembed");
            s.StatusCodeShouldBe(200);
        })).ReadAsJson<KnowledgeReembedResponse>();
        reembed.Queued.ShouldBe(2); // docs/arch.md + notes/new.md
    }

    [Fact]
    public async Task agent_knowledge_collection_ids_are_validated_and_persisted()
    {
        var fam = await f.FamilyAsync();
        var col = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { name = "Agent KB", scopeKind = "Org" }).ToUrl("/api/knowledge/collections");
            s.StatusCodeShouldBe(201);
        })).ReadAsJson<KnowledgeCollectionView>();

        // Unknown collection ID -> 400
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new
            {
                id = "kb-agent",
                displayName = "KB Agent",
                soul = "Helpful",
                provider = "fake",
                model = "fake-1",
                knowledgeCollectionIds = new[] { Guid.NewGuid() },
            }).ToUrl("/api/agents");
            s.StatusCodeShouldBe(400);
        });

        // Create with valid collection ID -> 201
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new
            {
                id = "kb-agent",
                displayName = "KB Agent",
                soul = "Helpful",
                provider = "fake",
                model = "fake-1",
                knowledgeCollectionIds = new[] { col.Id },
            }).ToUrl("/api/agents");
            s.StatusCodeShouldBe(201);
        });

        var agents = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/agents");
            s.StatusCodeShouldBe(200);
        })).ReadAsJson<List<AdminAgentSummary>>();
        var created = agents.Single(a => a.Id == "kb-agent");
        created.KnowledgeCollectionIds.ShouldBe([col.Id]);

        // Update clears collection IDs
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                displayName = "KB Agent",
                soul = "Helpful",
                provider = "fake",
                model = "fake-1",
                knowledgeCollectionIds = Array.Empty<Guid>(),
            }).ToUrl("/api/agents/kb-agent");
            s.StatusCodeShouldBe(204);
        });

        var afterUpdate = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/agents");
            s.StatusCodeShouldBe(200);
        })).ReadAsJson<List<AdminAgentSummary>>();
        afterUpdate.Single(a => a.Id == "kb-agent").KnowledgeCollectionIds.ShouldBeEmpty();
    }

    private sealed record AdminAgentSummary(string Id, string DisplayName, List<Guid>? KnowledgeCollectionIds);

    private static void AddZipEntry(ZipArchive zip, string path, string content)
    {
        var entry = zip.CreateEntry(path);
        using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
        writer.Write(content);
    }
}
