using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Meshstead.Skills;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class SkillPackTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed record Org(Guid Admin, Guid Member, Guid Outsider, Guid SharedRoom, string Agent);

    private async Task<Org> SetupAsync()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        var outsider = (await f.AddPersonAsync(admin, "Outsider")).PersonId;
        await f.CreateAgentAsync(admin);
        var room = await f.CreateSharedRoomAsync(admin, "Shared", [member], ["jules"]);
        return new Org(admin, member, outsider, room, "jules");
    }

    private async Task<HttpResponseMessage> UploadAsync(
        Guid person,
        string agent,
        byte[] bytes,
        string fileName,
        string contentType,
        string? scope = null,
        Guid? roomId = null)
    {
        using var client = f.Host.Server.CreateClient();
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(bytes);
        fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        form.Add(fileContent, "file", fileName);
        if (scope is not null) form.Add(new StringContent(scope), "scope");
        if (roomId is not null) form.Add(new StringContent(roomId.Value.ToString()), "roomId");
        using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/agents/{agent}/skills/import") { Content = form };
        req.Headers.Add(TestAuthHandler.HeaderName, person.ToString());
        return await client.SendAsync(req);
    }

    [Fact]
    public async Task json_import_and_export_round_trip_md_and_zip()
    {
        var org = await SetupAsync();
        const string markdown = "---\nname: release-check\ndescription: Verify release artifacts\nlicense: MIT\n---\n\n1. Run tests.\n2. Tag release.";
        var files = new[] { new SkillFile("references/checklist.md", "# Checklist\n- Tests green") };

        var importRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(org.Admin);
            s.Post.Json(new { markdown, files, scope = "library" }).ToUrl($"/api/agents/{org.Agent}/skills/import");
            s.StatusCodeShouldBe(200);
        });

        using var importedJson = JsonDocument.Parse(await importRes.ReadAsTextAsync());
        var skillId = importedJson.RootElement.GetProperty("skillId").GetGuid();
        importedJson.RootElement.GetProperty("name").GetString().ShouldBe("release-check");
        importedJson.RootElement.GetProperty("version").GetInt32().ShouldBe(1);
        importedJson.RootElement.GetProperty("dropped").EnumerateArray().Select(e => e.GetString()).ShouldBe(["frontmatter:license"]);

        // Export as Markdown
        var mdRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(org.Member);
            s.Get.Url($"/api/skills/{skillId}/export?format=md");
            s.StatusCodeShouldBe(200);
        });
        var mdText = await mdRes.ReadAsTextAsync();
        var parsedMd = SkillPackCodec.ParseMarkdown(mdText);
        parsedMd.Ok.ShouldBeTrue(parsedMd.Error);
        parsedMd.Value!.Name.ShouldBe("release-check");
        parsedMd.Value.Description.ShouldBe("Verify release artifacts");
        parsedMd.Value.Body.ShouldBe("1. Run tests.\n2. Tag release.");

        // Export as ZIP
        using var client = f.Host.Server.CreateClient();
        using var req = new HttpRequestMessage(HttpMethod.Get, $"/api/skills/{skillId}/export?format=zip");
        req.Headers.Add(TestAuthHandler.HeaderName, org.Member.ToString());
        using var zipResp = await client.SendAsync(req);
        zipResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var zipBytes = await zipResp.Content.ReadAsByteArrayAsync();
        using var ms = new MemoryStream(zipBytes);
        var parsedZip = SkillPackCodec.ParseZip(ms);
        parsedZip.Ok.ShouldBeTrue(parsedZip.Error);
        parsedZip.Value!.Files.ShouldBe(files);
    }

    [Fact]
    public async Task multipart_zip_import_and_undo_preserve_version_history()
    {
        var org = await SetupAsync();

        var v1Zip = SkillPackCodec.SerializeZip(
            "ops-guide",
            "Version one description",
            "Step 1",
            [new SkillFile("scripts/run.sh", "echo v1")]);
        using var r1 = await UploadAsync(org.Member, org.Agent, v1Zip, "ops-guide.zip", "application/zip", scope: "room", roomId: org.SharedRoom);
        r1.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var j1 = JsonDocument.Parse(await r1.Content.ReadAsStringAsync());
        var skillId = j1.RootElement.GetProperty("skillId").GetGuid();
        j1.RootElement.GetProperty("version").GetInt32().ShouldBe(1);

        // Re-import v2 via multipart .md
        var v2Md = Encoding.UTF8.GetBytes("---\nname: ops-guide\ndescription: Version two description\n---\n\nStep 2");
        using var r2 = await UploadAsync(org.Member, org.Agent, v2Md, "SKILL.md", "text/markdown", scope: "room", roomId: org.SharedRoom);
        r2.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var j2 = JsonDocument.Parse(await r2.Content.ReadAsStringAsync());
        j2.RootElement.GetProperty("version").GetInt32().ShouldBe(2);

        // Read skill page to get changeId of v2
        var pageRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(org.Member);
            s.Get.Url($"/api/skills/{skillId}");
            s.StatusCodeShouldBe(200);
        });
        using var pageJson = JsonDocument.Parse(await pageRes.ReadAsTextAsync());
        var v2ChangeId = pageJson.RootElement.GetProperty("history")[0].GetProperty("changeId").GetGuid();

        // Undo v2 -> restores v1
        await f.Host.Scenario(s =>
        {
            s.AsPerson(org.Member);
            s.Post.Url($"/api/skill-changes/{v2ChangeId}/undo");
            s.StatusCodeShouldBe(204);
        });

        var afterUndo = await f.Host.Scenario(s =>
        {
            s.AsPerson(org.Member);
            s.Get.Url($"/api/skills/{skillId}");
            s.StatusCodeShouldBe(200);
        });
        using var afterJson = JsonDocument.Parse(await afterUndo.ReadAsTextAsync());
        afterJson.RootElement.GetProperty("row").GetProperty("description").GetString().ShouldBe("Version one description");
        afterJson.RootElement.GetProperty("body").GetString().ShouldBe("Step 1");
    }

    [Fact]
    public async Task authority_and_visibility_gates_refuse_before_validation()
    {
        var org = await SetupAsync();

        // Non-admin cannot import to library scope, even with invalid payload (403, not 400)
        await f.Host.Scenario(s =>
        {
            s.AsPerson(org.Member);
            s.Post.Json(new { markdown = "invalid", scope = "library" }).ToUrl($"/api/agents/{org.Agent}/skills/import");
            s.StatusCodeShouldBe(403);
        });

        // Legacy scope = "agent" is rejected with 400 for admin.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(org.Admin);
            s.Post.Json(new { markdown = "---\nname: bad-scope\ndescription: Desc\n---\n\nBody", scope = "agent" })
                .ToUrl($"/api/agents/{org.Agent}/skills/import");
            s.StatusCodeShouldBe(400);
        });

        // Outsider cannot import to a room they are not in (404, not 400)
        await f.Host.Scenario(s =>
        {
            s.AsPerson(org.Outsider);
            s.Post.Json(new { markdown = "invalid", scope = "room", roomId = org.SharedRoom }).ToUrl($"/api/agents/{org.Agent}/skills/import");
            s.StatusCodeShouldBe(404);
        });

        // Import a room skill as member
        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(org.Member);
            s.Post.Json(new { markdown = "---\nname: room-only\ndescription: Room skill\n---\n\nBody", scope = "room", roomId = org.SharedRoom })
                .ToUrl($"/api/agents/{org.Agent}/skills/import");
            s.StatusCodeShouldBe(200);
        });
        using var doc = JsonDocument.Parse(await res.ReadAsTextAsync());
        var skillId = doc.RootElement.GetProperty("skillId").GetGuid();

        // Outsider cannot export room skill (404 even with invalid ?format=bad)
        await f.Host.Scenario(s =>
        {
            s.AsPerson(org.Outsider);
            s.Get.Url($"/api/skills/{skillId}/export?format=bad");
            s.StatusCodeShouldBe(404);
        });

        // Authorized member gets 400 on invalid format
        await f.Host.Scenario(s =>
        {
            s.AsPerson(org.Member);
            s.Get.Url($"/api/skills/{skillId}/export?format=bad");
            s.StatusCodeShouldBe(400);
        });
    }

    [Fact]
    public async Task zip_slip_upload_is_rejected_with_400()
    {
        var org = await SetupAsync();
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var e1 = archive.CreateEntry("bad/SKILL.md");
            using (var s = e1.Open()) s.Write("---\nname: bad-zip\ndescription: Desc\n---\n\nBody"u8);
            var e2 = archive.CreateEntry("../../../evil.txt");
            using (var s = e2.Open()) s.Write("nope"u8);
        }

        using var resp = await UploadAsync(org.Admin, org.Agent, ms.ToArray(), "bad.zip", "application/zip", scope: "library");
        resp.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task non_json_content_type_and_invalid_room_id_return_400()
    {
        var org = await SetupAsync();

        // Non-JSON/non-form Content-Type returns 400 (never 500)
        using var client = f.Host.Server.CreateClient();
        using var plainReq = new HttpRequestMessage(HttpMethod.Post, $"/api/agents/{org.Agent}/skills/import")
        {
            Content = new StringContent("hello", Encoding.UTF8, "text/plain"),
        };
        plainReq.Headers.Add(TestAuthHandler.HeaderName, org.Admin.ToString());
        using var plainResp = await client.SendAsync(plainReq);
        plainResp.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        // Multipart scope=room with malformed roomId returns 400 with clear message
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent("---\nname: room-skill\ndescription: Desc\n---\n\nBody"u8.ToArray());
        fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse("text/markdown");
        form.Add(fileContent, "file", "SKILL.md");
        form.Add(new StringContent("room"), "scope");
        form.Add(new StringContent("not-a-guid"), "roomId");
        using var roomReq = new HttpRequestMessage(HttpMethod.Post, $"/api/agents/{org.Agent}/skills/import") { Content = form };
        roomReq.Headers.Add(TestAuthHandler.HeaderName, org.Member.ToString());
        using var roomResp = await client.SendAsync(roomReq);
        roomResp.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await roomResp.Content.ReadAsStringAsync()).ShouldContain("roomId must be a valid GUID.");
    }

    [Fact]
    public async Task shared_import_supports_json_and_multipart_for_admin_and_rejects_non_admin_and_bad_agents()
    {
        var org = await SetupAsync();

        // Non-admin gets 403 even with invalid payload.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(org.Member);
            s.Post.Json(new { markdown = "", allAgents = true }).ToUrl("/api/skills/shared/import");
            s.StatusCodeShouldBe(403);
        });

        // Unknown agent returns 400.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(org.Admin);
            s.Post.Json(new
            {
                markdown = "---\nname: org-pack\ndescription: Org pack\n---\n\n1. Step.",
                allAgents = false,
                sharedAgents = new[] { "missing-agent" },
            }).ToUrl("/api/skills/shared/import");
            s.StatusCodeShouldBe(400);
        });

        // Valid JSON org import -> 200.
        var jsonImport = await f.Host.Scenario(s =>
        {
            s.AsPerson(org.Admin);
            s.Post.Json(new
            {
                markdown = "---\nname: org-pack\ndescription: Org pack\n---\n\n1. Step.",
                allAgents = false,
                sharedAgents = new[] { org.Agent },
            }).ToUrl("/api/skills/shared/import");
            s.StatusCodeShouldBe(200);
        });
        using var doc = JsonDocument.Parse(await jsonImport.ReadAsTextAsync());
        var skillId = doc.RootElement.GetProperty("skillId").GetGuid();
        doc.RootElement.GetProperty("version").GetInt32().ShouldBe(1);

        // Multipart .md re-import updates same org skill to v2 and toggles allAgents = true.
        using var client = f.Host.Server.CreateClient();
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent("---\nname: org-pack\ndescription: Org pack v2\n---\n\n1. Step 2."u8.ToArray());
        fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse("text/markdown");
        form.Add(fileContent, "file", "SKILL.md");
        form.Add(new StringContent("true"), "allAgents");
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/skills/shared/import") { Content = form };
        req.Headers.Add(TestAuthHandler.HeaderName, org.Admin.ToString());
        using var resp = await client.SendAsync(req);
        resp.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var doc2 = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        doc2.RootElement.GetProperty("skillId").GetGuid().ShouldBe(skillId);
        doc2.RootElement.GetProperty("version").GetInt32().ShouldBe(2);
    }
}
