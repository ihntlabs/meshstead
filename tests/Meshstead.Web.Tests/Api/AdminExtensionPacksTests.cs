using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Extensions;
using Meshstead.Orgs;
using Meshstead.Skills;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class AdminExtensionPacksTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static byte[] BuildPackZip(string mcpUrl, bool includeScript = true)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddEntry(archive, "plugin.json", """
                {
                  "id": "demo-pack",
                  "name": "Demo Pack",
                  "version": "1.0.0",
                  "description": "Portable demo pack with MCP app and skill.",
                  "category": "Developer"
                }
                """);
            AddEntry(archive, ".mcp.json", $$"""
                {
                  "mcpServers": {
                    "demo_srv": {
                      "name": "Demo Server",
                      "url": "{{mcpUrl}}",
                      "authKind": "bearer"
                    }
                  }
                }
                """);
            AddEntry(archive, "skills/demo-skill/SKILL.md", """
                ---
                name: demo-skill
                description: Guides usage of the demo pack.
                ---

                Use `mcp_demo_srv_inspect` when reviewing items.
                """);
            if (includeScript)
                AddEntry(archive, "skills/demo-skill/scripts/check.sh", "#!/bin/sh\necho ok\n");
        }
        return ms.ToArray();
    }

    private static void AddEntry(ZipArchive archive, string path, string content)
    {
        var entry = archive.CreateEntry(path);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    [Fact]
    public async Task non_admin_gets_403_on_extension_pack_endpoints()
    {
        var fam = await f.FamilyAsync();

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url("/api/admin/extension-packs");
            s.StatusCodeShouldBe(403);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url("/api/admin/extension-packs/catalog");
            s.StatusCodeShouldBe(403);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Json(new { catalogSlug = "context7" }).ToUrl("/api/admin/extension-packs/preview");
            s.StatusCodeShouldBe(403);
        });
    }

    [Fact]
    public async Task preview_install_toggle_and_uninstall_portable_extension_pack_with_mcp_app()
    {
        var fam = await f.FamilyAsync();
        const string secret = "ext-pack-secret-999";

        f.Ha.Handle("/ext-mcp", req =>
        {
            using var doc = JsonDocument.Parse(req.Body);
            var method = doc.RootElement.GetProperty("method").GetString();
            var id = doc.RootElement.TryGetProperty("id", out var idEl) ? idEl.GetInt32() : 1;
            if (method == "initialize")
            {
                return (200, "Content-Type: application/json\r\n",
                    Encoding.UTF8.GetBytes($$"""{"jsonrpc":"2.0","id":{{id}},"result":{"protocolVersion":"2025-03-26","capabilities":{} } }"""));
            }
            if (method == "notifications/initialized")
                return (202, "", []);
            if (method == "tools/list")
            {
                return (200, "Content-Type: application/json\r\n",
                    Encoding.UTF8.GetBytes($$"""
                    {
                      "jsonrpc": "2.0",
                      "id": {{id}},
                      "result": {
                        "tools": [
                          {
                            "name": "inspect",
                            "description": "Inspect item",
                            "inputSchema": { "type": "object", "properties": {} },
                            "annotations": { "readOnlyHint": true },
                            "_meta": { "ui": { "resourceUri": "ui://demo/widget.html" } }
                          }
                        ]
                      }
                    }
                    """));
            }
            return (400, "", []);
        });

        const string mcpUrl = "http://192.168.1.50:8931/ext-mcp";
        var zipBytes = BuildPackZip(mcpUrl);

        // 1. Catalog returns starter packs.
        var catalogText = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/admin/extension-packs/catalog");
            s.StatusCodeShouldBe(200);
        })).ReadAsText();
        catalogText.ShouldContain("linear");
        catalogText.ShouldContain("playwright");

        // 2. Preview discloses capabilities without persisting anything.
        using (var client = f.Host.Server.CreateClient())
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test");
            client.DefaultRequestHeaders.Add(TestAuthHandler.HeaderName, fam.Jeff.ToString());
            using var form = new MultipartFormDataContent();
            var fileContent = new ByteArrayContent(zipBytes);
            fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse("application/zip");
            form.Add(fileContent, "file", "demo-pack.zip");

            var previewResp = await client.PostAsync("/api/admin/extension-packs/preview", form);
            previewResp.EnsureSuccessStatusCode();
            var previewBody = await previewResp.Content.ReadAsStringAsync();
            previewBody.ShouldContain("demo-pack");
            previewBody.ShouldContain("demo-skill/scripts/check.sh");
            previewBody.ShouldContain("demo_srv");
        }

        (await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Get.Url("/api/admin/extension-packs"); }))
            .ReadAsText().ShouldBe("[]");

        // 3. Install pack (defaults to Untrusted MCP trust, creates McpServer + Skill + ExtensionPack + OrgAudit).
        using (var client = f.Host.Server.CreateClient())
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test");
            client.DefaultRequestHeaders.Add(TestAuthHandler.HeaderName, fam.Jeff.ToString());
            using var form = new MultipartFormDataContent();
            var fileContent = new ByteArrayContent(zipBytes);
            fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse("application/zip");
            form.Add(fileContent, "file", "demo-pack.zip");
            form.Add(new StringContent(JsonSerializer.Serialize(new
            {
                allAgents = true,
                serverSecrets = new Dictionary<string, string> { ["demo_srv"] = secret },
            })), "options");

            var installResp = await client.PostAsync("/api/admin/extension-packs/install", form);
            installResp.EnsureSuccessStatusCode();
            var installBody = await installResp.Content.ReadAsStringAsync();
            installBody.ShouldContain("demo-pack");
            installBody.ShouldContain("\"toolCount\":1");
            installBody.ShouldContain("\"mcpAppCount\":1");
            installBody.ShouldContain("demo-skill");
            installBody.ShouldNotContain(secret);
        }

        var mcpList = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/admin/mcp");
        })).ReadAsText();
        mcpList.ShouldContain("demo_srv");
        mcpList.ShouldContain("\"trust\":\"untrusted\"");

        // 4. Duplicate install returns 409 Conflict.
        using (var client = f.Host.Server.CreateClient())
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test");
            client.DefaultRequestHeaders.Add(TestAuthHandler.HeaderName, fam.Jeff.ToString());
            using var form = new MultipartFormDataContent();
            var fileContent = new ByteArrayContent(zipBytes);
            fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse("application/zip");
            form.Add(fileContent, "file", "demo-pack.zip");
            form.Add(new StringContent(JsonSerializer.Serialize(new
            {
                serverSecrets = new Dictionary<string, string> { ["demo_srv"] = secret },
            })), "options");
            var dupResp = await client.PostAsync("/api/admin/extension-packs/install", form);
            ((int)dupResp.StatusCode).ShouldBe(409);
        }

        // 5. Toggle enabled cascades to owned McpServer.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { enabled = false }).ToUrl("/api/admin/extension-packs/demo-pack/enabled");
            s.StatusCodeShouldBe(200);
        });
        (await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Get.Url("/api/admin/mcp"); }))
            .ReadAsText().ShouldContain("\"enabled\":false");

        // 6. Uninstall removes pack, owned MCP server, and bundled library skill.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Delete.Url("/api/admin/extension-packs/demo-pack?removeSkills=true");
            s.StatusCodeShouldBe(204);
        });
        (await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Get.Url("/api/admin/extension-packs"); }))
            .ReadAsText().ShouldBe("[]");
        (await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Get.Url("/api/admin/mcp"); }))
            .ReadAsText().ShouldBe("[]");

        await using var q = f.Query();
        var orgId = (await q.LoadAsync<Person>(fam.Jeff))!.OrgId;
        var librarySkills = await SkillStore.ListLibraryNamesAsync(q, orgId, CancellationToken.None);
        librarySkills.ShouldNotContain("demo-skill");
        var audits = await q.Query<OrgAudit>().Where(a => a.OrgId == orgId).ToListAsync();
        audits.ShouldContain(a => a.Kind == OrgAuditKind.ExtensionPackInstalled);
        audits.ShouldContain(a => a.Kind == OrgAuditKind.ExtensionPackRemoved);
    }
}
