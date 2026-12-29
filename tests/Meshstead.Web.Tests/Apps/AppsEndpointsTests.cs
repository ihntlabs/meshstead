using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Apps;
using Meshstead.Artifacts;
using Meshstead.Messages.Apps;
using Meshstead.Orgs;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Apps;

[Collection("meshstead")]
public class AppsEndpointsTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed record SeededWorld(
        Guid OrgId,
        Guid Admin,
        Guid Owner,
        Guid MemberInGroup,
        Guid Outsider,
        Guid GroupId,
        Guid PersonalAppId,
        Guid GroupAppId,
        Guid OrgAppId,
        string V1ArtifactId,
        string V2ArtifactId);

    private async Task<SeededWorld> SeedAsync()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var owner = (await f.AddPersonAsync(admin, "Owner")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        var outsider = (await f.AddPersonAsync(admin, "Outsider")).PersonId;

        Guid orgId;
        var groupId = Guid.NewGuid();
        var personalId = Guid.NewGuid();
        var groupAppId = Guid.NewGuid();
        var orgAppId = Guid.NewGuid();
        var v1Artifact = ArtifactIds.New();
        var v2Artifact = ArtifactIds.New();
        var now = DateTimeOffset.UtcNow;

        var files = f.Host.Services.GetRequiredService<IArtifactFileStore>();
        var v1Bytes = Encoding.UTF8.GetBytes("<!doctype html><html><body>v1</body></html>");
        var v2Bytes = Encoding.UTF8.GetBytes("<!doctype html><html><body>v2</body></html>");
        var v1Stored = (await files.WriteAsync(orgAppId, v1Artifact, new MemoryStream(v1Bytes), AppBundleLimits.MaxBundleBytes, CancellationToken.None))!;
        var v2Stored = (await files.WriteAsync(orgAppId, v2Artifact, new MemoryStream(v2Bytes), AppBundleLimits.MaxBundleBytes, CancellationToken.None))!;
        var personalArtifact = ArtifactIds.New();
        var personalStored = (await files.WriteAsync(personalId, personalArtifact, new MemoryStream(v1Bytes), AppBundleLimits.MaxBundleBytes, CancellationToken.None))!;

        await using var s = f.Host.DocumentStore().LightweightSession();
        orgId = (await s.LoadAsync<Person>(admin))!.OrgId;

        s.Store(new OrgGroup
        {
            Id = groupId,
            OrgId = orgId,
            Name = "Garden Crew",
            Slug = "garden-crew",
            Members = [owner, member],
            CreatedAt = now,
            UpdatedAt = now,
        });

        s.Store(new MeshsteadApp
        {
            Id = personalId,
            OrgId = orgId,
            Slug = "my-notes",
            Name = "My Notes",
            Description = "Private notes",
            Icon = "book-open",
            ScopeKind = AppScopeKind.Personal,
            OwnerPersonId = owner,
            CurrentVersion = 1,
            CurrentArtifactId = personalArtifact,
            BundleBytes = personalStored.Size,
            BundleSha256 = personalStored.Sha256,
            Versions = [new AppVersionRecord { Version = 1, ArtifactId = personalArtifact, BundleBytes = personalStored.Size, BundleSha256 = personalStored.Sha256, PublishedByPersonId = owner, PublishedAt = now }],
            CreatedAt = now,
            UpdatedAt = now,
        });

        s.Store(new MeshsteadApp
        {
            Id = groupAppId,
            OrgId = orgId,
            Slug = "garden-tracker",
            Name = "Garden Tracker",
            ScopeKind = AppScopeKind.Group,
            OwnerPersonId = owner,
            GroupIds = [groupId],
            CurrentVersion = 1,
            CurrentArtifactId = ArtifactIds.New(),
            BundleBytes = v1Stored.Size,
            BundleSha256 = v1Stored.Sha256,
            Versions = [],
            CreatedAt = now,
            UpdatedAt = now,
        });

        s.Store(new MeshsteadApp
        {
            Id = orgAppId,
            OrgId = orgId,
            Slug = "homelab-status",
            Name = "Homelab Status",
            Description = "Status board",
            Icon = "gauge",
            ScopeKind = AppScopeKind.Org,
            OwnerPersonId = owner,
            CurrentVersion = 2,
            CurrentArtifactId = v2Artifact,
            BundleBytes = v2Stored.Size,
            BundleSha256 = v2Stored.Sha256,
            Versions =
            [
                new AppVersionRecord { Version = 1, ArtifactId = v1Artifact, BundleBytes = v1Stored.Size, BundleSha256 = v1Stored.Sha256, ChangeNote = "Initial", PublishedByPersonId = owner, PublishedAt = now.AddMinutes(-10) },
                new AppVersionRecord { Version = 2, ArtifactId = v2Artifact, BundleBytes = v2Stored.Size, BundleSha256 = v2Stored.Sha256, ChangeNote = "Add gauges", PublishedByPersonId = owner, PublishedAt = now },
            ],
            CreatedAt = now.AddMinutes(-10),
            UpdatedAt = now,
        });

        await s.SaveChangesAsync();
        return new SeededWorld(orgId, admin, owner, member, outsider, groupId, personalId, groupAppId, orgAppId, v1Artifact, v2Artifact);
    }

    [Fact]
    public async Task list_get_and_bundle_respect_visibility_and_headers()
    {
        var w = await SeedAsync();

        var ownerList = await f.Host.Scenario(s => { s.AsPerson(w.Owner); s.Get.Url("/api/apps"); s.StatusCodeShouldBe(200); });
        using var ownerDoc = JsonDocument.Parse(ownerList.ReadAsText());
        ownerDoc.RootElement.GetArrayLength().ShouldBe(3);

        var outsiderList = await f.Host.Scenario(s => { s.AsPerson(w.Outsider); s.Get.Url("/api/apps"); s.StatusCodeShouldBe(200); });
        using var outsiderDoc = JsonDocument.Parse(outsiderList.ReadAsText());
        outsiderDoc.RootElement.GetArrayLength().ShouldBe(1);
        outsiderDoc.RootElement[0].GetProperty("id").GetGuid().ShouldBe(w.OrgAppId);
        outsiderDoc.RootElement[0].GetProperty("canManage").GetBoolean().ShouldBeFalse();
        outsiderDoc.RootElement[0].GetProperty("canWriteData").GetBoolean().ShouldBeFalse();
        outsiderDoc.RootElement[0].GetProperty("viewersCanEditData").GetBoolean().ShouldBeFalse();

        // Admin cannot see owner's Personal app
        await f.Host.Scenario(s => { s.AsPerson(w.Admin); s.Get.Url($"/api/apps/{w.PersonalAppId}"); s.StatusCodeShouldBe(404); });

        // Group member sees group app + org app
        var memberList = await f.Host.Scenario(s => { s.AsPerson(w.MemberInGroup); s.Get.Url("/api/apps"); s.StatusCodeShouldBe(200); });
        using var memberDoc = JsonDocument.Parse(memberList.ReadAsText());
        memberDoc.RootElement.GetArrayLength().ShouldBe(2);

        // Bundle endpoint sets strict headers and returns HTML + version + sha256
        var bundleRes = await f.Host.Scenario(s => { s.AsPerson(w.Outsider); s.Get.Url($"/api/apps/{w.OrgAppId}/bundle"); s.StatusCodeShouldBe(200); });
        bundleRes.Context.Response.Headers.CacheControl.ToString().ShouldBe("private, no-store");
        bundleRes.Context.Response.Headers.XContentTypeOptions.ToString().ShouldBe("nosniff");
        using var bundleDoc = JsonDocument.Parse(bundleRes.ReadAsText());
        bundleDoc.RootElement.GetProperty("html").GetString()!.ShouldContain("v2");
        bundleDoc.RootElement.GetProperty("version").GetInt32().ShouldBe(2);
    }

    [Fact]
    public async Task update_rollback_and_delete_work_and_cascade_bundle_cleanup()
    {
        var w = await SeedAsync();

        // Non-owner member cannot update Org app
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Outsider);
            s.Put.Json(new { name = "Hacked", description = "", icon = "wrench", scopeKind = "Org", groupIds = Array.Empty<Guid>() })
                .ToUrl($"/api/apps/{w.OrgAppId}");
            s.StatusCodeShouldBe(403);
        });

        // Owner updates Org app metadata & scope to Group
        var updated = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Owner);
            s.Put.Json(new { name = "Homelab v2", description = "Updated", icon = "sparkles", scopeKind = "Group", groupIds = new[] { w.GroupId } })
                .ToUrl($"/api/apps/{w.OrgAppId}");
            s.StatusCodeShouldBe(200);
        });
        using var updatedDoc = JsonDocument.Parse(updated.ReadAsText());
        updatedDoc.RootElement.GetProperty("name").GetString().ShouldBe("Homelab v2");
        updatedDoc.RootElement.GetProperty("scopeKind").GetString().ShouldBe("Group");
        updatedDoc.RootElement.GetProperty("groupNames")[0].GetString().ShouldBe("Garden Crew");

        // Rollback to v1 creates v3 pointing to v1 HTML
        var rolled = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Owner);
            s.Post.Json(new { version = 1 }).ToUrl($"/api/apps/{w.OrgAppId}/rollback");
            s.StatusCodeShouldBe(200);
        });
        using var rolledDoc = JsonDocument.Parse(rolled.ReadAsText());
        rolledDoc.RootElement.GetProperty("currentVersion").GetInt32().ShouldBe(3);

        var bundleAfter = await f.Host.Scenario(s => { s.AsPerson(w.Owner); s.Get.Url($"/api/apps/{w.OrgAppId}/bundle"); s.StatusCodeShouldBe(200); });
        using var bundleAfterDoc = JsonDocument.Parse(bundleAfter.ReadAsText());
        bundleAfterDoc.RootElement.GetProperty("html").GetString()!.ShouldContain("v1");
        bundleAfterDoc.RootElement.GetProperty("version").GetInt32().ShouldBe(3);

        // Seed state document then delete app -> removes app, state docs, and dispatches DeleteAppBundles
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Owner);
            s.Put.Json(new { value = new { count = 7 } }).ToUrl($"/api/apps/{w.OrgAppId}/state/counter");
            s.StatusCodeShouldBe(200);
        });

        var tracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30))
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
                await f.Host.Scenario(s =>
                {
                    s.AsPerson(w.Owner);
                    s.Delete.Url($"/api/apps/{w.OrgAppId}");
                    s.StatusCodeShouldBe(204);
                })));

        tracked.Sent.MessagesOf<DeleteAppBundles>().ShouldContain(m => m.AppId == w.OrgAppId);

        await using var q = f.Query();
        (await q.LoadAsync<MeshsteadApp>(w.OrgAppId)).ShouldBeNull();
        (await q.Query<AppStateDocument>().CountAsync(d => d.AppId == w.OrgAppId)).ShouldBe(0);
    }

    [Fact]
    public async Task state_kv_validates_key_size_and_key_cap()
    {
        var w = await SeedAsync();

        // Read-only viewer (outsider on Org app with ViewersCanEditData = false) gets 403; non-reader gets 404.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Outsider);
            s.Put.Json(new { value = new { items = new[] { "tomato" } } }).ToUrl($"/api/apps/{w.OrgAppId}/state/plants");
            s.StatusCodeShouldBe(403);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Outsider);
            s.Put.Json(new { value = 1 }).ToUrl($"/api/apps/{w.GroupAppId}/state/plants");
            s.StatusCodeShouldBe(404);
        });

        // Owner can write & read state
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Owner);
            s.Put.Json(new { value = new { items = new[] { "tomato", "basil" } } }).ToUrl($"/api/apps/{w.OrgAppId}/state/plants");
            s.StatusCodeShouldBe(200);
        });

        // Read-only viewer cannot delete existing state (403)
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Outsider);
            s.Delete.Url($"/api/apps/{w.OrgAppId}/state/plants");
            s.StatusCodeShouldBe(403);
        });

        var stateRes = await f.Host.Scenario(s => { s.AsPerson(w.Owner); s.Get.Url($"/api/apps/{w.OrgAppId}/state"); s.StatusCodeShouldBe(200); });
        using var stateDoc = JsonDocument.Parse(stateRes.ReadAsText());
        stateDoc.RootElement.GetProperty("entries").GetProperty("plants").GetProperty("items")[0].GetString().ShouldBe("tomato");

        // Invalid key -> 400
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Owner);
            s.Put.Json(new { value = 1 }).ToUrl($"/api/apps/{w.OrgAppId}/state/bad%20key");
            s.StatusCodeShouldBe(400);
        });

        // Oversized value (> 64 KiB) -> 400
        var huge = new string('x', AppStateDocument.MaxValueBytes + 10);
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Owner);
            s.Put.Json(new { value = huge }).ToUrl($"/api/apps/{w.OrgAppId}/state/big");
            s.StatusCodeShouldBe(400);
        });

        // Fill up to MaxKeysPerApp (already have 1 key: "plants")
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var now = DateTimeOffset.UtcNow;
            for (var i = 1; i < AppStateDocument.MaxKeysPerApp; i++)
            {
                s.Store(new AppStateDocument
                {
                    Id = Guid.NewGuid(),
                    OrgId = w.OrgId,
                    AppId = w.OrgAppId,
                    Key = $"k_{i}",
                    ValueJson = "1",
                    UpdatedBy = w.Owner,
                    UpdatedAt = now,
                });
            }
            await s.SaveChangesAsync();
        }

        // Updating existing key still succeeds at cap
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Owner);
            s.Put.Json(new { value = 42 }).ToUrl($"/api/apps/{w.OrgAppId}/state/plants");
            s.StatusCodeShouldBe(200);
        });

        // Adding 201st key -> 409 Conflict
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Owner);
            s.Put.Json(new { value = 1 }).ToUrl($"/api/apps/{w.OrgAppId}/state/overflow");
            s.StatusCodeShouldBe(409);
        });

        // Delete existing key -> 204
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Owner);
            s.Delete.Url($"/api/apps/{w.OrgAppId}/state/plants");
            s.StatusCodeShouldBe(204);
        });
    }

    [Fact]
    public async Task sqlite_db_endpoints_enforce_access_isolation_and_read_only_query()
    {
        var w = await SeedAsync();

        // Query before any exec returns empty result without creating data.db
        var emptyRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Outsider);
            s.Post.Json(new { sql = "SELECT 1 AS n" }).ToUrl($"/api/apps/{w.OrgAppId}/db/query");
            s.StatusCodeShouldBe(200);
        });
        using var emptyDoc = JsonDocument.Parse(emptyRes.ReadAsText());
        emptyDoc.RootElement.GetProperty("rowCount").GetInt32().ShouldBe(0);

        // Read-only viewer gets 403 on /db/exec; non-reader gets 404.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Outsider);
            s.Post.Json(new { sql = "CREATE TABLE blocked (id INTEGER PRIMARY KEY)" }).ToUrl($"/api/apps/{w.OrgAppId}/db/exec");
            s.StatusCodeShouldBe(403);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Outsider);
            s.Post.Json(new { sql = "CREATE TABLE blocked (id INTEGER PRIMARY KEY)" }).ToUrl($"/api/apps/{w.GroupAppId}/db/exec");
            s.StatusCodeShouldBe(404);
        });

        // Manager (owner) exec creates schema & inserts parameterized row
        var execRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Owner);
            s.Post.Json(new
            {
                sql = "CREATE TABLE meals (id INTEGER PRIMARY KEY, title TEXT); INSERT INTO meals (title) VALUES (?);",
                @params = new[] { "Tacos" },
            }).ToUrl($"/api/apps/{w.OrgAppId}/db/exec");
            s.StatusCodeShouldBe(200);
        });
        using var execDoc = JsonDocument.Parse(execRes.ReadAsText());
        execDoc.RootElement.GetProperty("rowsAffected").GetInt32().ShouldBe(1);
        execDoc.RootElement.GetProperty("lastInsertRowId").GetInt64().ShouldBe(1);

        // Query reads back row
        var queryRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Owner);
            s.Post.Json(new { sql = "SELECT title FROM meals WHERE id = ?", @params = new[] { 1 } })
                .ToUrl($"/api/apps/{w.OrgAppId}/db/query");
            s.StatusCodeShouldBe(200);
        });
        using var queryDoc = JsonDocument.Parse(queryRes.ReadAsText());
        queryDoc.RootElement.GetProperty("rows")[0].GetProperty("title").GetString().ShouldBe("Tacos");

        // Write attempted via /db/query is blocked (400)
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Owner);
            s.Post.Json(new { sql = "DELETE FROM meals" }).ToUrl($"/api/apps/{w.OrgAppId}/db/query");
            s.StatusCodeShouldBe(400);
        });

        // Personal app DB is invisible to admin (404)
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Admin);
            s.Post.Json(new { sql = "SELECT 1" }).ToUrl($"/api/apps/{w.PersonalAppId}/db/query");
            s.StatusCodeShouldBe(404);
        });

        // Cleanup via DeleteAppBundlesHandler removes sqlite database
        var sqlite = f.Host.Services.GetRequiredService<AppSqliteService>();
        File.Exists(sqlite.GetDatabasePath(w.OrgAppId)).ShouldBeTrue();
        await f.Host.InvokeAsync(new DeleteAppBundles(w.OrgAppId));
        File.Exists(sqlite.GetDatabasePath(w.OrgAppId)).ShouldBeFalse();
    }

    [Fact]
    public async Task app_files_endpoints_sniff_bytes_set_sandbox_headers_enforce_quotas_and_cleanup_on_delete()
    {
        var w = await SeedAsync();

        // Read-only viewer gets 403 on file upload; non-reader gets 404.
        var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00 };
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Outsider);
            s.Post.Json(new
            {
                fileName = "denied.png",
                contentType = "image/png",
                dataBase64 = Convert.ToBase64String(pngBytes),
            }).ToUrl($"/api/apps/{w.OrgAppId}/files");
            s.StatusCodeShouldBe(403);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Outsider);
            s.Post.Json(new
            {
                fileName = "hidden.png",
                contentType = "image/png",
                dataBase64 = Convert.ToBase64String(pngBytes),
            }).ToUrl($"/api/apps/{w.GroupAppId}/files");
            s.StatusCodeShouldBe(404);
        });

        // PNG magic bytes uploaded by owner even with wrong declared content type -> stored as image/png
        var uploadRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Owner);
            s.Post.Json(new
            {
                fileName = "../../garden/photo.bin",
                contentType = "application/octet-stream",
                dataBase64 = Convert.ToBase64String(pngBytes),
            }).ToUrl($"/api/apps/{w.OrgAppId}/files");
            s.StatusCodeShouldBe(201);
        });
        using var uploadDoc = JsonDocument.Parse(uploadRes.ReadAsText());
        var fileId = uploadDoc.RootElement.GetProperty("id").GetGuid();
        uploadDoc.RootElement.GetProperty("fileName").GetString().ShouldBe("photo.bin");
        uploadDoc.RootElement.GetProperty("contentType").GetString().ShouldBe("image/png");

        // SVG rejected even disguised as image/png -> 400
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Owner);
            s.Post.Json(new
            {
                fileName = "evil.png",
                contentType = "image/png",
                dataBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("<svg onload='alert(1)'></svg>")),
            }).ToUrl($"/api/apps/{w.OrgAppId}/files");
            s.StatusCodeShouldBe(400);
        });

        // List returns uploaded file
        var listRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Owner);
            s.Get.Url($"/api/apps/{w.OrgAppId}/files");
            s.StatusCodeShouldBe(200);
        });
        using var listDoc = JsonDocument.Parse(listRes.ReadAsText());
        listDoc.RootElement.GetArrayLength().ShouldBe(1);

        // GET streams bytes with strict sandboxed headers
        var getRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Owner);
            s.Get.Url($"/api/apps/{w.OrgAppId}/files/{fileId}");
            s.StatusCodeShouldBe(200);
        });
        getRes.Context.Response.Headers.XContentTypeOptions.ToString().ShouldBe("nosniff");
        getRes.Context.Response.Headers.CacheControl.ToString().ShouldBe("private, no-store");
        getRes.Context.Response.Headers["Cross-Origin-Resource-Policy"].ToString().ShouldBe("same-origin");
        getRes.Context.Response.Headers.ContentSecurityPolicy.ToString().ShouldBe("sandbox; default-src 'none'");
        getRes.Context.Response.Headers.ContentDisposition.ToString().ShouldStartWith("attachment");
        getRes.Context.Response.ContentType.ShouldBe("image/png");

        // Delete app cascades deletion of AppFileDocument rows
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Owner);
            s.Delete.Url($"/api/apps/{w.OrgAppId}");
            s.StatusCodeShouldBe(204);
        });

        await using var q = f.Query();
        (await q.Query<AppFileDocument>().CountAsync(d => d.AppId == w.OrgAppId)).ShouldBe(0);
    }

    [Fact]
    public async Task app_file_upload_enforces_configured_file_count_and_total_byte_caps()
    {
        var w = await SeedAsync();
        var limits = f.Host.Services.GetRequiredService<AppStorageSettings>();
        limits.MaxFilesPerApp = 5;
        limits.MaxFileBytes = 64;
        limits.MaxTotalFileBytesPerApp = 200;

        // Per-file limit enforced (65 > 64 -> 400)
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Owner);
            s.Post.Json(new
            {
                fileName = "too-big.txt",
                dataBase64 = Convert.ToBase64String(new byte[65]),
            }).ToUrl($"/api/apps/{w.OrgAppId}/files");
            s.StatusCodeShouldBe(400);
        });

        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var now = DateTimeOffset.UtcNow;
            for (var i = 0; i < 5; i++)
            {
                s.Store(new AppFileDocument
                {
                    Id = Guid.NewGuid(),
                    OrgId = w.OrgId,
                    AppId = w.OrgAppId,
                    ArtifactId = ArtifactIds.New(),
                    FileName = $"f{i}.txt",
                    ContentType = "text/plain",
                    SizeBytes = 10,
                    Sha256 = "abc",
                    UploadedBy = w.Owner,
                    CreatedAt = now,
                });
            }
            await s.SaveChangesAsync();
        }

        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Owner);
            s.Post.Json(new
            {
                fileName = "overflow.txt",
                dataBase64 = Convert.ToBase64String("hi"u8),
            }).ToUrl($"/api/apps/{w.OrgAppId}/files");
            s.StatusCodeShouldBe(409);
        });

        // Increase file count cap and verify total byte cap (50 + 50 = 100 <= 200, then +110 > 200 -> 409)
        limits.MaxFilesPerApp = 10;
        limits.MaxFileBytes = 150;
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Owner);
            s.Post.Json(new
            {
                fileName = "fits.txt",
                dataBase64 = Convert.ToBase64String(Enumerable.Repeat((byte)'a', 50).ToArray()),
            }).ToUrl($"/api/apps/{w.OrgAppId}/files");
            s.StatusCodeShouldBe(201);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Owner);
            s.Post.Json(new
            {
                fileName = "over-total.txt",
                dataBase64 = Convert.ToBase64String(Enumerable.Repeat((byte)'b', 110).ToArray()),
            }).ToUrl($"/api/apps/{w.OrgAppId}/files");
            s.StatusCodeShouldBe(409);
        });

        // /api/apps/limits reflects live configured limits
        var limitsRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Owner);
            s.Get.Url("/api/apps/limits");
            s.StatusCodeShouldBe(200);
        });
        using var limitsDoc = JsonDocument.Parse(limitsRes.ReadAsText());
        limitsDoc.RootElement.GetProperty("maxFilesPerApp").GetInt32().ShouldBe(10);
        limitsDoc.RootElement.GetProperty("maxFileBytes").GetInt32().ShouldBe(150);
        limitsDoc.RootElement.GetProperty("maxTotalFileBytesPerApp").GetInt64().ShouldBe(200);
    }

    [Fact]
    public async Task viewers_can_edit_data_toggle_enables_viewer_dml_and_state_while_keeping_ddl_manager_only_and_clears_on_personal()
    {
        var w = await SeedAsync();

        // Owner enables ViewersCanEditData on Org app
        var enableRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Owner);
            s.Put.Json(new
            {
                name = "Homelab Status",
                description = "Status board",
                icon = "gauge",
                scopeKind = "Org",
                groupIds = Array.Empty<Guid>(),
                viewersCanEditData = true,
            }).ToUrl($"/api/apps/{w.OrgAppId}");
            s.StatusCodeShouldBe(200);
        });
        using (var doc = JsonDocument.Parse(enableRes.ReadAsText()))
        {
            doc.RootElement.GetProperty("viewersCanEditData").GetBoolean().ShouldBeTrue();
            doc.RootElement.GetProperty("canWriteData").GetBoolean().ShouldBeTrue();
        }

        // Viewer (Outsider) sees canWriteData = true
        var viewerDetail = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Outsider);
            s.Get.Url($"/api/apps/{w.OrgAppId}");
            s.StatusCodeShouldBe(200);
        });
        using (var doc = JsonDocument.Parse(viewerDetail.ReadAsText()))
        {
            doc.RootElement.GetProperty("viewersCanEditData").GetBoolean().ShouldBeTrue();
            doc.RootElement.GetProperty("canManage").GetBoolean().ShouldBeFalse();
            doc.RootElement.GetProperty("canWriteData").GetBoolean().ShouldBeTrue();
        }

        // Viewer can now PUT & DELETE state and upload & delete files
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Outsider);
            s.Put.Json(new { value = new { ok = true } }).ToUrl($"/api/apps/{w.OrgAppId}/state/viewer-key");
            s.StatusCodeShouldBe(200);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Outsider);
            s.Delete.Url($"/api/apps/{w.OrgAppId}/state/viewer-key");
            s.StatusCodeShouldBe(204);
        });

        var uploadRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Outsider);
            s.Post.Json(new
            {
                fileName = "note.txt",
                contentType = "text/plain",
                dataBase64 = Convert.ToBase64String("hello"u8),
            }).ToUrl($"/api/apps/{w.OrgAppId}/files");
            s.StatusCodeShouldBe(201);
        });
        using var uploadDoc = JsonDocument.Parse(uploadRes.ReadAsText());
        var uploadedFileId = uploadDoc.RootElement.GetProperty("id").GetGuid();

        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Outsider);
            s.Delete.Url($"/api/apps/{w.OrgAppId}/files/{uploadedFileId}");
            s.StatusCodeShouldBe(204);
        });

        // Viewer still cannot initialize DB or run DDL (403)
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Outsider);
            s.Post.Json(new { sql = "CREATE TABLE tasks (id INTEGER PRIMARY KEY AUTOINCREMENT, title TEXT)" })
                .ToUrl($"/api/apps/{w.OrgAppId}/db/exec");
            s.StatusCodeShouldBe(403);
        });

        // Manager initializes DB
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Owner);
            s.Post.Json(new { sql = "CREATE TABLE tasks (id INTEGER PRIMARY KEY AUTOINCREMENT, title TEXT)" })
                .ToUrl($"/api/apps/{w.OrgAppId}/db/exec");
            s.StatusCodeShouldBe(200);
        });

        // Viewer can run DML (INSERT/UPDATE/DELETE)
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Outsider);
            s.Post.Json(new { sql = "INSERT INTO tasks (title) VALUES (?)", @params = new[] { "Check NAS" } })
                .ToUrl($"/api/apps/{w.OrgAppId}/db/exec");
            s.StatusCodeShouldBe(200);
        });

        // Viewer is still blocked from schema changes (ALTER / DROP) with 403
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Outsider);
            s.Post.Json(new { sql = "DROP TABLE tasks" }).ToUrl($"/api/apps/{w.OrgAppId}/db/exec");
            s.StatusCodeShouldBe(403);
        });

        // Switching scope to Personal clears ViewersCanEditData even if request passes true
        var personalRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Owner);
            s.Put.Json(new
            {
                name = "Homelab Status",
                description = "Status board",
                icon = "gauge",
                scopeKind = "Personal",
                groupIds = Array.Empty<Guid>(),
                viewersCanEditData = true,
            }).ToUrl($"/api/apps/{w.OrgAppId}");
            s.StatusCodeShouldBe(200);
        });
        using (var doc = JsonDocument.Parse(personalRes.ReadAsText()))
        {
            doc.RootElement.GetProperty("scopeKind").GetString().ShouldBe("Personal");
            doc.RootElement.GetProperty("viewersCanEditData").GetBoolean().ShouldBeFalse();
        }

        // Group app with ViewersCanEditData = true widened to Org without viewersCanEditData resets it to false.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Owner);
            s.Put.Json(new
            {
                name = "Garden Tracker",
                description = "",
                icon = "layout-grid",
                scopeKind = "Group",
                groupIds = new[] { w.GroupId },
                viewersCanEditData = true,
            }).ToUrl($"/api/apps/{w.GroupAppId}");
            s.StatusCodeShouldBe(200);
        });

        var widenedOmitted = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Owner);
            s.Put.Json(new
            {
                name = "Garden Tracker",
                description = "",
                icon = "layout-grid",
                scopeKind = "Org",
                groupIds = Array.Empty<Guid>(),
            }).ToUrl($"/api/apps/{w.GroupAppId}");
            s.StatusCodeShouldBe(200);
        });
        using (var doc = JsonDocument.Parse(widenedOmitted.ReadAsText()))
        {
            doc.RootElement.GetProperty("scopeKind").GetString().ShouldBe("Org");
            doc.RootElement.GetProperty("viewersCanEditData").GetBoolean().ShouldBeFalse();
        }

        // Explicit viewersCanEditData = true during Group -> Org widening preserves true.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Owner);
            s.Put.Json(new
            {
                name = "Garden Tracker",
                description = "",
                icon = "layout-grid",
                scopeKind = "Group",
                groupIds = new[] { w.GroupId },
                viewersCanEditData = true,
            }).ToUrl($"/api/apps/{w.GroupAppId}");
            s.StatusCodeShouldBe(200);
        });

        var widenedExplicit = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Owner);
            s.Put.Json(new
            {
                name = "Garden Tracker",
                description = "",
                icon = "layout-grid",
                scopeKind = "Org",
                groupIds = Array.Empty<Guid>(),
                viewersCanEditData = true,
            }).ToUrl($"/api/apps/{w.GroupAppId}");
            s.StatusCodeShouldBe(200);
        });
        using (var doc = JsonDocument.Parse(widenedExplicit.ReadAsText()))
        {
            doc.RootElement.GetProperty("scopeKind").GetString().ShouldBe("Org");
            doc.RootElement.GetProperty("viewersCanEditData").GetBoolean().ShouldBeTrue();
        }
    }
}
